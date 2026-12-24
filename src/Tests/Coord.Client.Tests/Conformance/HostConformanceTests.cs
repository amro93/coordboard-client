using System.Diagnostics;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Proxy;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests.Conformance;

/// <summary>
/// CB-408 (D21): the MCP channel's conformance and chaos suite, per host. Each host (Claude Code, Kilo Code and Antigravity
/// through the stdio shim, and a Claude Code linked before CB-905 over the daemon's local Streamable HTTP endpoint) runs the same scripted session against the
/// real client daemon and a scripted board: connect, list, call, piggyback, long-poll, role change, drop and reconnect,
/// takeover; then the chaos cases: kill the daemon, restart the API, drop the network, two launchers. A failure names the
/// host and the step ("[kilo-code] step 'role change': ..."). The live apps are not needed: the hosts are driven by their
/// transport and profile, so this runs anywhere `dotnet test` runs; the support matrix (docs/user/mcp-hosts.md) records
/// what each step means per host.
/// </summary>
public sealed class HostConformanceTests : IAsyncLifetime
{
    private const string Handle = "claude-bell";
    private const string Url = "http://127.0.0.1:7788/agents/" + Handle + "/mcp";
    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api = new();
    private readonly FakeMcpBoard _board = new();
    private readonly FakeTimeProvider _clock = new(HostHarness.Start);
    private readonly CredentialVault _store = CredentialVault.InMemory();
    private readonly DaemonLink _link = new();
    private readonly List<IHostSession> _sessions = [];
    private WebApplication? _app;
    private HttpClient _http = null!;
    private string _secret = null!;

    public static TheoryData<string> Hosts() => [.. McpHost.All.Select(h => h.Name)];

    /// <summary>The steps of the scripted session, in order; the support matrix has one column per step.</summary>
    public static readonly string[] SessionSteps = ["connect", "list", "call", "piggyback", "long-poll", "role change", "drop and reconnect", "takeover"];

    /// <summary>The chaos cases; the support matrix has one row per case.</summary>
    public static readonly string[] ChaosCases = ["kill daemon", "restart API", "drop network", "two launchers"];

    public async ValueTask InitializeAsync()
    {
        _api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Handle, "Claude bell", "fake", null, ["builder"], false, false, null));
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(_store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        _secret = await LocalAdmin.LoadOrCreateAgentMcpSecretAsync(_store, Handle);
        await StartDaemonAsync();
        _http = new HttpClient(_link) { Timeout = TimeSpan.FromMinutes(10) };
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _sessions)
        {
            await s.DisposeAsync();
        }

        _http.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>Starts the client daemon (again after a kill: a new process with the same credential store and board).</summary>
    private async Task StartDaemonAsync()
    {
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = _store,
            ServerApi = _api,
            ServerHandler = _board,
            Clock = _clock,
            ProcessRunner = new FakeProcessRunner(),
            Admin = _admin,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        _app.Services.GetRequiredService<AgentHost>().SyncAgents(_api.AgentList);
        _link.Target = _app.GetTestServer().CreateHandler();
    }

    private async Task KillDaemonAsync()
    {
        _link.Target = null;
        if (_app is not null)
        {
            await _app.DisposeAsync();
            _app = null;
        }
    }

    private bool DaemonUp => _link.Target is not null;

    private async Task<IHostSession> ConnectAsync(McpHost host)
    {
        IHostSession session;
        if (host.Transport == "http")
        {
            var http = new HttpHostSession(_http, Url, _secret, host);
            await http.ConnectAsync();
            session = http;
        }
        else
        {
            var stdio = new StdioHostSession(_http, Url, _secret, host, () => DaemonUp);
            await stdio.ConnectAsync();
            session = stdio;
        }

        _sessions.Add(session);
        return session;
    }

    private static McpHost Host(string name) => McpHost.All.Single(h => h.Name == name);

    /// <summary>Runs one step; a failure says which host and step.</summary>
    private static async Task Step(McpHost host, string step, Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (Exception e)
        {
            throw new Xunit.Sdk.XunitException($"[{host.Name}] step '{step}' failed: {e.Message}");
        }
    }

    private static Task<JsonElement> Call(IHostSession s, string tool, TimeSpan? timeout = null) =>
        s.RequestAsync("tools/call", new { name = tool, arguments = new { } }, timeout);

    private static void Ok(JsonElement answer, string expect)
    {
        var text = Rpc.Text(answer);
        if (!text.Contains(expect, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"expected '{expect}', got: {answer}");
        }
    }

    private static List<string> ToolNames(JsonElement answer) =>
        [.. answer.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!)];

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task A_scripted_session_passes_every_step(string name)
    {
        var host = Host(name);
        IHostSession s = null!;

        await Step(host, "connect", async () =>
        {
            s = await ConnectAsync(host);
            _board.ClientNames.ShouldContain(host.ClientName, "the board records the host profile from clientInfo (CB-405)");
        });

        await Step(host, "list", async () =>
        {
            var tools = ToolNames(await s.RequestAsync("tools/list"));
            tools.ShouldContain("board_wait");
            tools.ShouldNotContain("merge_claim", "a builder's tool list is role-scoped");
        });

        await Step(host, "call", async () => Ok(await Call(s, "board_inbox"), "board_inbox: ok"));

        await Step(host, "piggyback", async () =>
        {
            _board.Post();
            var answer = await Call(s, "task_claim");
            Ok(answer, "task_claim: ok");
            var work = Rpc.Meta(answer, "coordboard/new_work") ?? throw new InvalidOperationException("no coordboard/new_work on the result: " + answer);
            work.GetProperty("messages").GetInt32().ShouldBe(1);
        });

        await Step(host, "long-poll", async () =>
        {
            var watch = Stopwatch.StartNew();
            var waiting = Call(s, "board_wait");
            await Task.Delay(300);
            _board.Post();
            var answer = await waiting;
            Ok(answer, "1 new message(s)");
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "message to a waiting agent within 5 s (SLO)");
            (_board.WaitCap.TotalSeconds < host.ToolTimeoutSeconds).ShouldBeTrue("board_wait returns before the host's tool timeout");
        });

        await Step(host, "role change", async () =>
        {
            _board.ChangeRole();
            Ok(await Call(s, "board_inbox"), "board_inbox: ok");
            var note = await s.NotificationAsync(TimeSpan.FromSeconds(5)) ?? throw new InvalidOperationException("no notification after the role change");
            note.ShouldContain("notifications/tools/list_changed");
            ToolNames(await s.RequestAsync("tools/list")).ShouldContain("merge_claim");
        });

        await Step(host, "drop and reconnect", async () =>
        {
            var before = _board.Calls.Count;
            if (s is HttpHostSession http)
            {
                // The host drops mid-answer, then resumes the stream with Last-Event-ID: the rest of the answer is replayed.
                await http.CloseStreamAsync();
                var eventId = await http.RequestAndDropAsync("tools/call", new { name = "long_report", arguments = new { } })
                              ?? throw new InvalidOperationException("the answer had no event id");
                http.OpenStream(eventId);
                var replayed = await http.StreamDataAsync(d => d.Contains("long_report: done", StringComparison.Ordinal), TimeSpan.FromSeconds(5));
                replayed.ShouldNotBeNull("the rest of the answer is replayed after the resume");
            }
            else
            {
                // The local connection drops before the call reaches the daemon: the shim sends it again.
                _link.FailNext(1);
                Ok(await Call(s, "long_report"), "long_report: done");
            }

            (_board.Calls.Count - before).ShouldBe(1, "the call reached the board exactly once");
            _board.IdempotencyKeys.Values.ShouldAllBe(n => n == 1, "no repeat reached the board twice");
        });

        await Step(host, "takeover", async () =>
        {
            var second = await ConnectAsync(host);
            Ok(await Call(second, "board_inbox"), "board_inbox: ok");
            var old = await Call(s, "board_inbox");
            old.TryGetProperty("error", out var error).ShouldBeTrue("the taken-over session is ended: " + old);
            error.GetProperty("message").GetString()!.ShouldContain("404", Case.Insensitive, "it says why (session ended)");
        });
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task Chaos_kill_the_daemon_then_it_comes_back(string name)
    {
        var host = Host(name);
        var s = await ConnectAsync(host);
        await Step(host, "kill daemon", async () =>
        {
            await KillDaemonAsync();
            var down = await Call(s, "board_inbox");
            down.TryGetProperty("error", out var error).ShouldBeTrue();
            var text = error.GetProperty("message").GetString()!;
            if (host.Transport == "stdio")
            {
                text.ShouldContain("not attached to the coordboard client yet (port 7788", Case.Sensitive, "the shim says why and on which port");
            }
            else
            {
                text.ShouldContain("not running", Case.Insensitive);
            }

            await StartDaemonAsync();
            // A new daemon has no session: the host gets an answer again after at most one new initialize (what a host does
            // on 404), and never a silent hang.
            var back = await Call(s, "board_inbox");
            if (back.TryGetProperty("error", out _))
            {
                s = await ConnectAsync(host);
                back = await Call(s, "board_inbox");
            }

            Ok(back, "board_inbox: ok");
        });
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task Chaos_restart_the_API(string name)
    {
        var host = Host(name);
        var s = await ConnectAsync(host);
        await Step(host, "restart API", async () =>
        {
            _board.Restart(2);
            // stdio: the shim retries 502/503 itself; HTTP: the host sees the 503 and calls again. Either way the same
            // session answers once the API is back, without a new initialize.
            var answer = await Call(s, "board_inbox");
            for (var i = 0; i < 3 && answer.TryGetProperty("error", out _); i++)
            {
                answer = await Call(s, "board_inbox");
            }

            Ok(answer, "board_inbox: ok");
        });
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task Chaos_drop_the_network(string name)
    {
        var host = Host(name);
        var s = await ConnectAsync(host);
        await Step(host, "drop network", async () =>
        {
            _board.DropNetwork(1);
            var answer = await Call(s, "board_inbox");
            if (answer.TryGetProperty("error", out var error))
            {
                error.GetProperty("message").GetString()!.ShouldContain("unreachable", Case.Insensitive, "the error says the board is unreachable");
                answer = await Call(s, "board_inbox");
            }

            Ok(answer, "board_inbox: ok");
        });
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task Chaos_two_launchers_leave_one_live_session(string name)
    {
        var host = Host(name);
        await Step(host, "two launchers", async () =>
        {
            var first = await ConnectAsync(host);
            var second = await ConnectAsync(host);
            var answers = await Task.WhenAll(Call(first, "board_inbox"), Call(second, "board_inbox"));
            answers.Count(a => !a.TryGetProperty("error", out _)).ShouldBe(1, "exactly one launcher keeps the agent: " + string.Join(" | ", answers));
            Ok(answers[1], "board_inbox: ok"); // the later one took it over
        });
    }

    /// <summary>
    /// The support matrix lists every host of the suite, every step and every chaos case (it is the suite's report).
    /// The matrix is the board's document (docs/user/mcp-hosts.md), so this runs where that repo is above the test
    /// folder and is skipped in the client's own repository.
    /// </summary>
    [Fact]
    public void The_support_matrix_lists_every_host_step_and_chaos_case()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "user", "mcp-hosts.md")))
        {
            dir = dir.Parent;
        }

        Assert.SkipWhen(dir is null, "docs/user/mcp-hosts.md (the board's support matrix) is not above the test folder");
        var text = File.ReadAllText(Path.Combine(dir.FullName, "docs", "user", "mcp-hosts.md"));
        foreach (var h in McpHost.All)
        {
            text.ShouldContain($"`{h.Name}`", Case.Sensitive, $"the matrix has a column for {h.Name}");
        }

        foreach (var step in SessionSteps.Concat(ChaosCases))
        {
            text.ShouldContain($"| {step} |", Case.Sensitive, $"the matrix has a row for '{step}'");
        }
    }
}
