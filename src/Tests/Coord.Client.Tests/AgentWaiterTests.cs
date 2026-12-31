using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Coord.Client.Tests;

/// <summary>
/// CB-428: an attached interactive session's waiter (<c>coordboard-client wait &lt;agent&gt;</c>) blocks through the
/// agent's own attach until the board has new work, then the command prints the [board] line and exits 0, so the app
/// (which started it in the background) wakes the session.
/// </summary>
public sealed class AgentWaiterTests
{
    private const string Agent = "claude-main";

    private static (HostHarness H, AgentWaiter Waiter) Rig()
    {
        var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;
        return (h, new AgentWaiter(h.Host, h.Api, h.Log, h.Clock));
    }

    [Fact]
    public async Task It_waits_through_the_agents_own_attach_until_there_is_new_work()
    {
        var (h, waiter) = Rig();
        using var _ = h;
        await h.Host.AttachAsync(Agent, 100);
        var calls = 0;
        h.Api.ToolAnswer = (tool, _) =>
        {
            tool.ShouldBe("board_wait");
            return ++calls < 3 ? "No new work in 50 s. If the board can wake your app, end your turn; otherwise call board_wait again." : "[board] 1 new message: run board_inbox";
        };
        var runBefore = h.Host.Find(Agent)!.RunId;

        var result = await waiter.WaitAsync(Agent, null);

        result.ShouldBe(new WaitResult(WaitStatus.Work, "[board] 1 new message: run board_inbox"));
        calls.ShouldBe(3, "it keeps waiting while the board says no new work");
        h.Host.Find(Agent)!.RunId.ShouldBe(runBefore, "the waiter never attaches or takes over");
    }

    [Fact]
    public async Task Pause_not_attached_and_a_lost_board_end_the_wait_with_the_reason()
    {
        var (h, waiter) = Rig();
        using var _ = h;
        (await waiter.WaitAsync(Agent, null)).Status.ShouldBe(WaitStatus.NotAttached);

        await h.Host.AttachAsync(Agent, 100);
        h.Api.ToolAnswer = (_, _) => "The board is PAUSED by the PO: stop working and end your turn.";
        var paused = await waiter.WaitAsync(Agent, null);
        paused.Status.ShouldBe(WaitStatus.Stopped);
        paused.Text.ShouldContain("PAUSED");

        h.Api.ToolAnswer = (_, _) => throw new HttpRequestException("connection refused");
        (await waiter.WaitAsync(Agent, null)).Status.ShouldBe(WaitStatus.Lost);
    }

    [Fact]
    public async Task The_asked_seconds_end_a_quiet_wait_and_a_newer_wait_replaces_the_earlier_one()
    {
        var (h, waiter) = Rig();
        using var _ = h;
        await h.Host.AttachAsync(Agent, 100);
        h.Api.ToolAnswer = (_, _) =>
        {
            h.Clock.Advance(TimeSpan.FromSeconds(50));
            return "No new work in 50 s.";
        };
        var quiet = await waiter.WaitAsync(Agent, 120);
        quiet.Status.ShouldBe(WaitStatus.Timeout);

        var quietCalls = h.Api.ToolCalls.Count;
        h.Api.ToolAnswer = (_, _) =>
        {
            Thread.Sleep(20);
            return "No new work in 50 s.";
        };
        var first = Task.Run(() => waiter.WaitAsync(Agent, null));
        await HostHarness.Eventually(() => h.Api.ToolCalls.Count >= quietCalls + 2);
        var second = Task.Run(() => waiter.WaitAsync(Agent, 1));
        (await first.WaitAsync(TimeSpan.FromSeconds(10))).Status.ShouldBe(WaitStatus.Replaced);
        h.Api.ToolAnswer = (_, _) => "[board] card CB-12 changed: see task_get CB-12";
        (await second.WaitAsync(TimeSpan.FromSeconds(10))).Status.ShouldBe(WaitStatus.Work);
    }

    [Theory]
    [InlineData(WaitStatus.Work, 0)]
    [InlineData(WaitStatus.Timeout, 1)]
    [InlineData(WaitStatus.Stopped, 2)]
    [InlineData(WaitStatus.Replaced, 2)]
    public async Task The_command_prints_the_line_and_exits_by_status(string status, int exit)
    {
        string? asked = null;
        string? secret = null;
        var handler = new StubHandler(req =>
        {
            asked = req.RequestUri!.PathAndQuery;
            secret = req.Headers.GetValues("X-Coordboard-Cli").Single();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status, text = "[board] 1 new message: run board_inbox" }), Encoding.UTF8, "application/json"),
            };
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:7788") };
        var output = new StringWriter();
        var error = new StringWriter();

        var code = await WaitCommand.ExecuteAsync([Agent, "--seconds", "300"], new ConfigStore(null, new ClientConfig()), output, error, http, _ => Task.FromResult<string?>("cli-secret"));

        code.ShouldBe(exit);
        asked.ShouldBe($"/api/local/agents/{Agent}/wait?seconds=300");
        secret.ShouldBe("cli-secret");
        (exit < 2 ? output.ToString() : error.ToString()).ShouldContain("[board] 1 new message");
    }

    [Fact]
    public async Task A_fresh_wait_asks_the_board_only_for_work_since_the_last_wake()
    {
        // CB-861: the follow waiter's fresh flag reaches board_wait; a plain wait sends no new argument to an older board.
        var (h, waiter) = Rig();
        using var _ = h;
        await h.Host.AttachAsync(Agent, 100);
        var sent = new List<string>();
        h.Api.ToolAnswer = (_, args) =>
        {
            sent.Add(JsonSerializer.Serialize(args));
            return "[board] 1 new message: run board_inbox";
        };

        (await waiter.WaitAsync(Agent, null, fresh: true)).Status.ShouldBe(WaitStatus.Work);
        (await waiter.WaitAsync(Agent, null)).Status.ShouldBe(WaitStatus.Work);

        sent.Count.ShouldBe(2);
        sent[0].ShouldContain("\"fresh\":true");
        sent[1].ShouldNotContain("fresh");
    }

    [Fact]
    public async Task Follow_prints_every_wake_waits_again_fresh_and_rides_out_a_lost_board()
    {
        // CB-861: --follow keeps the agent's waiter attached the whole session: one flushed line per wake, the next wait
        // at once (fresh), a lost board or a reloading session retried, and it ends only when replaced or told to stop.
        var answers = new Queue<(string Status, string Text)>(
        [
            (WaitStatus.Work, "[board] 1 new message: run board_inbox"),
            (WaitStatus.Timeout, "No new work in 50 s."),
            (WaitStatus.Lost, "The board can't be reached for claude-main: 502"),
            (WaitStatus.Lost, "The board can't be reached for claude-main: 502"),
            (WaitStatus.NotAttached, "claude-main is not attached on this device"),
            (WaitStatus.Work, "[board] card CB-12 changed: see task_get CB-12"),
            (WaitStatus.Replaced, "claude-main: a newer wait for this agent took over."),
        ]);
        var asked = new List<string>();
        using var http = new HttpClient(new StubHandler(req =>
        {
            asked.Add(req.RequestUri!.PathAndQuery);
            var (status, text) = answers.Dequeue();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status, text }), Encoding.UTF8, "application/json"),
            };
        })) { BaseAddress = new Uri("http://127.0.0.1:7788") };
        var output = new StringWriter();
        var error = new StringWriter();
        var delays = new List<TimeSpan>();

        var code = await WaitCommand.ExecuteAsync([Agent, "--follow"], new ConfigStore(null, new ClientConfig()), output, error, http,
            _ => Task.FromResult<string?>("s"), delay: (d, _) =>
            {
                delays.Add(d);
                return Task.CompletedTask;
            });

        code.ShouldBe(2, "it ends only when a newer wait replaces it");
        output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())
            .ShouldBe(["[board] 1 new message: run board_inbox", "[board] card CB-12 changed: see task_get CB-12"]);
        asked[0].ShouldBe($"/api/local/agents/{Agent}/wait", "the first wait also reports mail already unread");
        asked.Skip(1).ShouldAllBe(p => p == $"/api/local/agents/{Agent}/wait?fresh=true");
        delays.ShouldBe([WaitCommand.FollowRetry, WaitCommand.FollowRetry, WaitCommand.FollowRetry]);
        Regex.Matches(error.ToString(), "trying again").Count.ShouldBe(1, "the outage is reported once, not on every retry");
        error.ToString().ShouldContain("newer wait");
    }

    [Fact]
    public async Task Follow_puts_a_stop_on_the_monitored_output_and_refuses_seconds_or_check()
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { status = WaitStatus.Stopped, text = "The board is PAUSED by the PO: stop working and end your turn." }),
                Encoding.UTF8, "application/json"),
        })) { BaseAddress = new Uri("http://127.0.0.1:7788") };
        var output = new StringWriter();

        (await WaitCommand.ExecuteAsync([Agent, "--follow"], new ConfigStore(null, new ClientConfig()), output, TextWriter.Null, http, _ => Task.FromResult<string?>("s"))).ShouldBe(2);
        output.ToString().ShouldContain("PAUSED", Case.Sensitive, "a stop wakes the monitored session too");

        var error = new StringWriter();
        (await WaitCommand.ExecuteAsync([Agent, "--follow", "--seconds", "5"], new ConfigStore(null, new ClientConfig()), TextWriter.Null, error, http)).ShouldBe(2);
        (await WaitCommand.ExecuteAsync([Agent, "--follow", "--check"], new ConfigStore(null, new ClientConfig()), TextWriter.Null, error, http)).ShouldBe(2);
        error.ToString().ShouldContain("--follow");
    }

    [Fact]
    public async Task Another_project_is_reached_through_its_projects_path()
    {
        string? asked = null;
        using var http = new HttpClient(new StubHandler(req =>
        {
            asked = req.RequestUri!.PathAndQuery;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"work","text":"[board] x"}""", Encoding.UTF8, "application/json") };
        })) { BaseAddress = new Uri("http://127.0.0.1:7788") };
        var config = new ConfigStore(null, new ClientConfig { Project = "CB" });

        (await WaitCommand.ExecuteAsync([Agent, "--project", "BIM"], config, TextWriter.Null, TextWriter.Null, http, _ => Task.FromResult<string?>("s"))).ShouldBe(0);
        asked.ShouldBe($"/projects/BIM/api/local/agents/{Agent}/wait");
        (await WaitCommand.ExecuteAsync([Agent, "--project", "cb"], config, TextWriter.Null, TextWriter.Null, http, _ => Task.FromResult<string?>("s"))).ShouldBe(0);
        asked.ShouldBe($"/api/local/agents/{Agent}/wait", "the first project answers at the old paths");
    }

    [Fact]
    public async Task The_command_says_when_the_client_is_not_running()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new HttpRequestException("refused"))) { BaseAddress = new Uri("http://127.0.0.1:7788") };
        var error = new StringWriter();
        (await WaitCommand.ExecuteAsync([Agent], new ConfigStore(null, new ClientConfig()), TextWriter.Null, error, http, _ => Task.FromResult<string?>("s"))).ShouldBe(2);
        error.ToString().ShouldContain("not running");
        (await WaitCommand.ExecuteAsync(["--folow"], new ConfigStore(null, new ClientConfig()), TextWriter.Null, error, http)).ShouldBe(2, "CB-4427: only a command line without anything unknown means the one agent here");
        (await WaitCommand.ExecuteAsync(["--seconds", "5", Agent], new ConfigStore(null, new ClientConfig()), TextWriter.Null, error, http)).ShouldBe(2);

        // CB-2931: a question that failed is no "not attached" (2).
        var check = new StringWriter();
        (await WaitCommand.ExecuteAsync([Agent, "--check"], new ConfigStore(null, new ClientConfig()), TextWriter.Null, check, http, _ => Task.FromResult<string?>("s"))).ShouldBe(WaitCommand.CheckFailed);
        check.ToString().ShouldContain("not running");
        check.ToString().ShouldContain("does not mean");
    }

    [Theory]
    [InlineData("<html>another program</html>")]
    [InlineData("null")]
    public async Task A_check_whose_answer_cannot_be_read_says_so(string answer)
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") })) { BaseAddress = new Uri("http://127.0.0.1:7788") };
        var error = new StringWriter();
        (await WaitCommand.ExecuteAsync([Agent, "--check"], new ConfigStore(null, new ClientConfig()), TextWriter.Null, error, http, _ => Task.FromResult<string?>("s"))).ShouldBe(WaitCommand.CheckFailed);
        error.ToString().ShouldContain("could not find out");
    }

    [Fact]
    public async Task The_daemon_opens_the_wait_route_to_the_CLI_secret_only()
    {
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Agent, "Claude main", "fake", null, ["builder"], false, false, null));
        var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = Coordboard.Client.Security.CredentialVault.InMemory(),
            ServerApi = api,
            Clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new Coordboard.Client.Local.LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.UseTestServer(w),
        });
        await app.StartAsync();
        try
        {
            app.Services.GetRequiredService<AgentHost>().SyncAgents(api.AgentList);
            using var http = Microsoft.AspNetCore.TestHost.HostBuilderTestServerExtensions.GetTestClient(app);
            http.BaseAddress = new Uri("http://127.0.0.1:7788");

            var output = new StringWriter();
            var error = new StringWriter();
            (await WaitCommand.ExecuteAsync([Agent], new ConfigStore(null, new ClientConfig()), output, error, http, _ => Task.FromResult<string?>("cli-secret"))).ShouldBe(2);
            error.ToString().ShouldContain("(not-attached)", Case.Sensitive, "the route answered, through the CLI secret: " + error);

            (await WaitCommand.ExecuteAsync([Agent], new ConfigStore(null, new ClientConfig()), TextWriter.Null, error, http, _ => Task.FromResult<string?>("wrong"))).ShouldBe(2);
            error.ToString().ShouldContain("answered 40", Case.Sensitive, "a wrong secret is refused");

            // CB-2931: the text was once taken from the first call, whose reason reads the same: each question has its own output.
            async Task<(int Exit, string Said)> Check(string secret, params string[] more)
            {
                var said = new StringWriter();
                var exit = await WaitCommand.ExecuteAsync([Agent, "--check", .. more], new ConfigStore(null, new ClientConfig { Project = "BIM" }), said, said, http, _ => Task.FromResult<string?>(secret));
                return (exit, said.ToString());
            }

            var none = await Check("cli-secret");
            none.Exit.ShouldBe(2, none.Said);
            none.Said.ShouldContain("is not attached on this device", Case.Sensitive, "the check route answered (CB-826)");

            var host = app.Services.GetRequiredService<AgentHost>();
            host.IsOwnerAlive = (_, _) => true;
            await host.AttachAsync(Agent, 100);
            (await Check("cli-secret")).ShouldBe((1, $"{Agent}: attached, but no waiter is running{Environment.NewLine}"));
            api.ToolCalls.ShouldNotContain(c => c.Tool == "board_wait", "a check starts no waiter");

            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var work = new ManualResetEventSlim();
            api.ToolAnswer = (_, _) =>
            {
                asked.TrySetResult();
                work.Wait(TimeSpan.FromSeconds(30));
                return "[board] 1 new message: run board_inbox";
            };
            var live = Task.Run(() => app.Services.GetRequiredService<AgentWaiter>().WaitAsync(Agent, null));
            try
            {
                await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
                (await Check("cli-secret")).ShouldBe((0, $"{Agent}: a waiter is running{Environment.NewLine}"));
                (await Check("cli-secret", "--project", "BIM")).Exit.ShouldBe(0);
                var refused = await Check("wrong");
                refused.Exit.ShouldBe(WaitCommand.CheckFailed);
                refused.Said.ShouldContain("answered 401");
                refused.Said.ShouldContain("does not mean");
                live.IsCompleted.ShouldBeFalse("the checks left the live waiter running");
            }
            finally
            {
                work.Set();
            }

            (await live.WaitAsync(TimeSpan.FromSeconds(30))).Status.ShouldBe(WaitStatus.Work);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_waiter_state_says_whether_a_waiter_runs_without_replacing_it()
    {
        // CB-826: the turn-end hook asked by starting a wait of its own, which cancelled the real waiter (one per agent).
        var (h, waiter) = Rig();
        using var _ = h;
        waiter.State(Agent).ShouldBe(new WaiterState(false, false));

        await h.Host.AttachAsync(Agent, 100);
        waiter.State(Agent).ShouldBe(new WaiterState(true, false));

        h.Api.ToolAnswer = (_, _) =>
        {
            Thread.Sleep(20);
            return "No new work in 50 s.";
        };
        var live = Task.Run(() => waiter.WaitAsync(Agent, null));
        await HostHarness.Eventually(() => h.Api.ToolCalls.Count >= 2);
        waiter.State(Agent).ShouldBe(new WaiterState(true, true));

        var calls = h.Api.ToolCalls.Count;
        await HostHarness.Eventually(() => h.Api.ToolCalls.Count >= calls + 2);
        live.IsCompleted.ShouldBeFalse("reading the state left the live waiter running");
        h.Api.ToolAnswer = (_, _) => "[board] 1 new message: run board_inbox";
        (await live.WaitAsync(TimeSpan.FromSeconds(10))).Status.ShouldBe(WaitStatus.Work);
        waiter.State(Agent).ShouldBe(new WaiterState(true, false), "the waiter ended");
    }

    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 2)]
    public async Task The_check_reads_the_state_and_starts_no_wait(bool attached, bool waiting, int exit)
    {
        HttpMethod? method = null;
        string? asked = null;
        using var http = new HttpClient(new StubHandler(req =>
        {
            method = req.Method;
            asked = req.RequestUri!.PathAndQuery;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { attached, waiting }), Encoding.UTF8, "application/json"),
            };
        })) { BaseAddress = new Uri("http://127.0.0.1:7788") };

        (await WaitCommand.ExecuteAsync([Agent, "--check"], new ConfigStore(null, new ClientConfig()), TextWriter.Null, TextWriter.Null, http,
            _ => Task.FromResult<string?>("s"))).ShouldBe(exit);
        method.ShouldBe(HttpMethod.Get, "a check never posts a wait");
        asked.ShouldBe($"/api/local/agents/{Agent}/wait");
    }

    [Fact]
    public async Task After_a_host_restart_with_a_saved_attached_run_wait_blocks_as_attached_with_no_new_run_started()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coord-wait-restart-" + Guid.NewGuid().ToString("N"));
        var dbPath = Path.Combine(dir, AgentStateStore.FileName);
        try
        {
            Guid runId;
            using (var store1 = new AgentStateStore(dbPath))
            using (var before = new HostHarness(store: store1))
            {
                before.AddAgent(Agent);
                before.Host.IsOwnerAlive = (_, _) => true;
                var attached = await before.Host.AttachAsync(Agent, 4242);
                runId = attached.RunId;
                await before.Host.ShutdownAsync(TimeSpan.FromSeconds(1));
            }

            // Simulate host restart before SyncAgents has populated _agents: AttachedBinding still sees the
            // live saved run and wait blocks as attached without starting a new run.
            using var store2 = new AgentStateStore(dbPath);
            using var after = new HostHarness(store: store2);
            after.Host.IsOwnerAlive = (pid, _) => pid == 4242;
            var waiter = new AgentWaiter(after.Host, after.Api, after.Log, after.Clock);

            waiter.State(Agent).Attached.ShouldBeTrue();
            var calls = 0;
            after.Api.ToolAnswer = (tool, _) =>
            {
                tool.ShouldBe("board_wait");
                return ++calls == 1 ? "No new work in 50 s." : "[board] 1 new message: run board_inbox";
            };

            var res = await waiter.WaitAsync(Agent, null);
            res.ShouldBe(new WaitResult(WaitStatus.Work, "[board] 1 new message: run board_inbox"));
            calls.ShouldBe(2);
            store2.LoadAttached("BIM").Single().RunId.ShouldBe(runId);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
