using System.Net;
using System.Text;
using Coordboard.Client;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;

namespace Coord.Client.Tests;

/// <summary>
/// CB-4427: <c>mcp</c> and <c>wait</c> without an agent's name take the one agent of this computer, also when it comes only with
/// a later sign-in, and find the client's key from a shell outside its keyring session. The <c>mcp</c> side is in
/// <see cref="PortMoveTests"/>, beside the other first-call tests.
/// </summary>
public sealed class OnlyAgentTests
{
    private const string Agent = "claude-main";

    private static ClientConfig Config(string[] first, params (string Project, string[] Agents)[] more) => new()
    {
        Server = "https://board.test",
        Project = "CB",
        Agents = first.ToDictionary(h => h, _ => new AgentLocalConfig()),
        Projects = [.. more.Select(m => new EnrolmentConfig { Server = "https://board.test", Project = m.Project, Agents = m.Agents.ToDictionary(h => h, _ => new AgentLocalConfig()) })],
    };

    [Fact]
    public void One_agent_is_taken_whichever_project_it_is_in()
    {
        OnlyAgent.In(Config([Agent]), "mcp").Agent!.ToString().ShouldBe(Agent);
        OnlyAgent.In(Config([], ("BIM", [Agent])), "mcp").Agent!.ToString().ShouldBe($"BIM/{Agent}");
        OnlyAgent.In(Config([Agent], ("BIM", ["kilo-1"])), "wait", "bim").Agent!.ToString().ShouldBe("BIM/kilo-1");
        OnlyAgent.In(Config([Agent], ("BIM", ["kilo-1"])), "wait", "cb").Agent!.ToString().ShouldBe(Agent);
    }

    [Fact]
    public void Several_agents_are_named_and_none_is_picked()
    {
        var (agent, why, several) = OnlyAgent.In(Config([Agent], ("BIM", ["kilo-1"])), "mcp");
        agent.ShouldBeNull();
        several.ShouldBeTrue();
        why.ShouldContain($"{Agent}, BIM/kilo-1");
        why.ShouldContain($"coordboard-client mcp {Agent}");
    }

    [Fact]
    public void Before_the_sign_in_the_reason_says_so()
    {
        OnlyAgent.In(new ClientConfig(), "mcp").ShouldSatisfyAllConditions(
            r => r.Agent.ShouldBeNull(),
            r => r.Several.ShouldBeFalse(),
            r => r.Why.ShouldContain("not connected to the board yet"));
        OnlyAgent.In(Config([]), "wait", "CB").Why.ShouldContain("no agent of project CB");
    }

    private static HttpClient Http(List<string> asked, Func<HttpRequestMessage, string> answer) => new(new Handler(req =>
    {
        asked.Add($"{req.Method} {req.RequestUri!.PathAndQuery}");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer(req), Encoding.UTF8, "application/json") };
    })) { BaseAddress = new Uri("http://127.0.0.1:7788") };

    private static Task<string?> Secret(CancellationToken ct) => Task.FromResult<string?>("s");

    [Fact]
    public async Task Wait_waits_for_the_sign_in_then_for_the_session_then_for_work()
    {
        var dir = Directory.CreateTempSubdirectory("cb4427-").FullName;
        try
        {
            var file = Path.Combine(dir, "client.json");
            var asked = new List<string>();
            var states = 0;
            using var http = Http(asked, req => req.Method == HttpMethod.Get
                ? $$"""{"attached":{{(++states > 1 ? "true" : "false")}},"waiting":false}"""
                : """{"status":"work","text":"[board] 1 new message"}""");
            var looks = 0;
            var output = new StringWriter();
            var error = new StringWriter();

            var code = await WaitCommand.ExecuteAsync([], new ConfigStore(file), output, error, http, Secret, delay: (_, _) =>
            {
                if (++looks == 3)
                {
                    File.WriteAllText(file, $$"""{"server":"https://board.test","project":"CB","agents":{"{{Agent}}":{} } }""");
                }

                return Task.CompletedTask;
            });

            code.ShouldBe(0, error.ToString());
            output.ToString().Trim().ShouldBe("[board] 1 new message");
            error.ToString().Split("not connected to the board yet").Length.ShouldBe(2, "said once, not at every look");
            var path = $"/api/local/agents/{Agent}/wait";
            asked.ShouldBe([$"GET {path}", $"GET {path}", $"POST {path}"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Wait_with_several_agents_names_them_and_a_limit_ends_the_wait_for_the_sign_in()
    {
        var asked = new List<string>();
        using var http = Http(asked, _ => "{}");
        var error = new StringWriter();
        (await WaitCommand.ExecuteAsync(["--follow"], new ConfigStore(null, Config([Agent, "kilo-1"])), TextWriter.Null, error, http, Secret)).ShouldBe(2);
        error.ToString().ShouldContain("kilo-1");

        var delays = 0;
        var output = new StringWriter();
        (await WaitCommand.ExecuteAsync(["--seconds", "10"], new ConfigStore(null, new ClientConfig()), output, TextWriter.Null, http, Secret, delay: (_, _) =>
        {
            delays++;
            return Task.CompletedTask;
        })).ShouldBe(1);
        delays.ShouldBe(5);
        output.ToString().ShouldContain("Nothing new");

        (await WaitCommand.ExecuteAsync(["--check"], new ConfigStore(null, new ClientConfig()), TextWriter.Null, TextWriter.Null, http, Secret,
            delay: (_, _) => throw new InvalidOperationException("a check never waits"))).ShouldBe(2);
        asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task Wait_for_a_session_that_never_attaches_ends_with_the_clients_own_reason()
    {
        var asked = new List<string>();
        using var http = Http(asked, req => req.Method == HttpMethod.Get
            ? """{"attached":false,"waiting":false}"""
            : """{"status":"not-attached","text":"claude-main is not attached"}""");
        var waited = TimeSpan.Zero;
        var error = new StringWriter();

        (await WaitCommand.ExecuteAsync([], new ConfigStore(null, Config([Agent])), TextWriter.Null, error, http, Secret, delay: (d, _) =>
        {
            waited += d;
            return Task.CompletedTask;
        })).ShouldBe(2);

        waited.ShouldBe(WaitCommand.SessionGrace);
        error.ToString().ShouldContain("is not attached");
    }

    // ───────────── the client's keyring session ─────────────

    private static Func<int, string, string?> Proc(string clientUid, string? environ) => (pid, file) => (pid, file) switch
    {
        (1, "status") => $"Name:\tcoordboard-clie\nUid:\t{clientUid}\nGid:\t0\t0\t0\t0\n",
        (2, "status") => "Name:\tcoordboard-clie\nUid:\t1000\t1000\t1000\t1000\n",
        (1, "environ") => environ,
        _ => null,
    };

    [Fact]
    public void The_bus_of_the_running_client_is_taken_only_from_a_process_of_the_same_user()
    {
        const string Env = "HOME=/home/a\0DBUS_SESSION_BUS_ADDRESS=unix:path=/tmp/dbus-x,guid=1\0PATH=/bin\0";
        const string Me = "1000\t1000\t1000\t1000";
        RunningClientKeyring.Bus(1, 2, Proc(Me, Env)).ShouldBe("unix:path=/tmp/dbus-x,guid=1");
        RunningClientKeyring.Bus(1, 2, Proc("0\t0\t0\t0", Env)).ShouldBeNull();
        RunningClientKeyring.Bus(1, 2, Proc(Me, "HOME=/home/a\0")).ShouldBeNull();
        RunningClientKeyring.Bus(1, 2, Proc(Me, null)).ShouldBeNull();
        RunningClientKeyring.Bus(1, 2, (_, _) => null).ShouldBeNull("two unreadable users are not the same user");
    }

    [Fact]
    public void Only_the_client_that_runs_with_this_client_json_on_this_port_counts()
    {
        var dir = Directory.CreateTempSubdirectory("cb4427-").FullName;
        try
        {
            var file = Path.Combine(dir, "client.json");
            ListeningPort.Write(file, 7788, 4711, DateTimeOffset.UtcNow);
            RunningClientKeyring.ClientPid(file, 7788).ShouldBeNull("nobody holds the lock: that client has ended");
            using var running = ClientInstanceLock.TryAcquire(file, TimeSpan.Zero)!;
            RunningClientKeyring.ClientPid(file, 7788).ShouldBe(4711);
            RunningClientKeyring.ClientPid(file, 7789).ShouldBeNull();
            RunningClientKeyring.ClientPid(null, 7788).ShouldBeNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}
