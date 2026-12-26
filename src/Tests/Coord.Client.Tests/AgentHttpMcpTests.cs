using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>CB-334: daemon-hosted HTTP MCP endpoint (/agents/{handle}/mcp) with per-agent secret and MCP session + heartbeat lifetime.</summary>
public sealed class AgentHttpMcpTests : IAsyncLifetime
{
    private sealed class FakeBoardHandler : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

        public string NextSessionId { get; set; } = "mcp-s-1";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request, body));
            var r = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""", Encoding.UTF8, "application/json"),
            };
            if (body.Contains("\"initialize\"", StringComparison.Ordinal))
            {
                r.Headers.Add("Mcp-Session-Id", NextSessionId);
            }

            return r;
        }
    }

    private const string Handle = "claude-bell";
    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api = new();
    private readonly FakeBoardHandler _board = new();
    private readonly FakeTimeProvider _clock = new(HostHarness.Start);
    private readonly CredentialVault _store = CredentialVault.InMemory();
    private readonly FakeProcessRunner _runner = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private AgentHost _host = null!;
    private string _secret = null!;

    public async ValueTask InitializeAsync()
    {
        _api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Handle, "Claude bell", "fake", null, ["builder"], false, false, null));
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(_store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        _secret = await LocalAdmin.LoadOrCreateAgentMcpSecretAsync(_store, Handle);
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = _store,
            ServerApi = _api,
            ServerHandler = _board,
            Clock = _clock,
            ProcessRunner = _runner,
            Admin = _admin,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("http://127.0.0.1:7788");
        _host = _app.Services.GetRequiredService<AgentHost>();
        _host.SyncAgents(_api.AgentList);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private HttpRequestMessage PostMcp(string handle, string json, string? secret = null, string? sessionId = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/agents/{handle}/mcp")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (secret is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }

        if (sessionId is not null)
        {
            req.Headers.Add("Mcp-Session-Id", sessionId);
        }

        return req;
    }

    [Fact]
    public async Task Requires_the_per_agent_local_secret()
    {
        (await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", secret: "wrong")))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var ok = await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", secret: _secret));
        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        var forwarded = _board.Calls.Single().Request;
        forwarded.Headers.Authorization!.Parameter.ShouldNotBe(_secret);
        forwarded.RequestUri!.ToString().ShouldBe("https://board.test/mcp?project=BIM");
    }

    [Fact]
    public async Task Attaches_without_a_wrapper_reuses_the_mcp_session_and_detaches_on_delete()
    {
        var init = await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", secret: _secret));
        init.StatusCode.ShouldBe(HttpStatusCode.OK);
        init.Headers.GetValues("Mcp-Session-Id").Single().ShouldBe("mcp-s-1");

        var firstRunId = _host.Find(Handle)!.RunId!.Value;
        _host.AttachedRuns().Single().OwnerPid.ShouldBeNull();

        _clock.Advance(TimeSpan.FromMinutes(10));
        var call = await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", secret: _secret, sessionId: "mcp-s-1"));
        call.StatusCode.ShouldBe(HttpStatusCode.OK);
        _host.Find(Handle)!.RunId.ShouldBe(firstRunId);

        // Heartbeat was refreshed at +10m, so advancing another 10m (total 20m, only 10m since last call) keeps it alive.
        _clock.Advance(TimeSpan.FromMinutes(10));
        (await _host.ReleaseLostRunsAsync()).ShouldBe(0);
        _host.Find(Handle)!.Running.ShouldBeTrue();

        var del = new HttpRequestMessage(HttpMethod.Delete, $"/agents/{Handle}/mcp");
        del.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        del.Headers.Add("Mcp-Session-Id", "mcp-s-1");
        (await _client.SendAsync(del)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        _host.Find(Handle)!.Running.ShouldBeFalse();
        _host.Runs(Handle).Single(r => r.RunId == firstRunId).ExitCode.ShouldBe(0);
    }

    [Fact]
    public async Task New_initialize_takes_over_the_previous_session_and_idle_session_expires()
    {
        await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", secret: _secret));
        var firstRunId = _host.Find(Handle)!.RunId!.Value;

        _board.NextSessionId = "mcp-s-2";
        await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{}}""", secret: _secret));
        var secondRunId = _host.Find(Handle)!.RunId!.Value;

        secondRunId.ShouldNotBe(firstRunId);
        _host.Runs(Handle).Single(r => r.RunId == firstRunId).ExitCode.ShouldBe(AgentHost.TakenOverExitCode);

        _clock.Advance(AgentHost.McpSessionTimeout + TimeSpan.FromSeconds(1));
        (await _host.ReleaseLostRunsAsync()).ShouldBe(1);
        _host.Find(Handle)!.Running.ShouldBeFalse();
        _host.Runs(Handle).Single(r => r.RunId == secondRunId).ExitCode.ShouldBe(AgentHost.LostExitCode);
    }

    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""";
    private const string ToolsList = """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""";

    private async Task<HttpStatusCode> EndOrStreamAsync(HttpMethod method, string sessionId)
    {
        using var req = new HttpRequestMessage(method, $"/agents/{Handle}/mcp");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        req.Headers.Add("Mcp-Session-Id", sessionId);
        using var res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        return res.StatusCode;
    }

    /// <summary>CB-1969: a call and a stream with this id are refused, the board sees nothing, and the agent stays free.</summary>
    private async Task ShouldBeForgottenAsync(string sessionId)
    {
        _host.Find(Handle)!.Running.ShouldBeFalse();
        var (seen, runs) = (_board.Calls.Count, _host.Runs(Handle).Count);

        (await _client.SendAsync(PostMcp(Handle, ToolsList, secret: _secret, sessionId: sessionId))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await EndOrStreamAsync(HttpMethod.Get, sessionId)).ShouldBe(HttpStatusCode.NotFound);

        _board.Calls.Count.ShouldBe(seen);
        _host.Runs(Handle).Count.ShouldBe(runs);
        _host.Find(Handle)!.Running.ShouldBeFalse("a late call must not keep the agent attached");
    }

    [Fact]
    public async Task A_late_call_after_the_delete_is_refused_and_a_new_initialize_works()
    {
        await _client.SendAsync(PostMcp(Handle, Initialize, secret: _secret));
        (await EndOrStreamAsync(HttpMethod.Delete, "mcp-s-1")).ShouldBe(HttpStatusCode.NoContent);

        await ShouldBeForgottenAsync("mcp-s-1");

        // The app starts again, even when the board hands out the same id once more.
        (await _client.SendAsync(PostMcp(Handle, Initialize, secret: _secret, sessionId: "mcp-s-1"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _client.SendAsync(PostMcp(Handle, ToolsList, secret: _secret, sessionId: "mcp-s-1"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        _host.Find(Handle)!.Running.ShouldBeTrue();
    }

    [Fact]
    public async Task A_late_call_after_a_takeover_or_after_15_quiet_minutes_is_refused()
    {
        await _client.SendAsync(PostMcp(Handle, Initialize, secret: _secret));
        _board.NextSessionId = "mcp-s-2";
        await _client.SendAsync(PostMcp(Handle, Initialize, secret: _secret)); // takes the agent over from mcp-s-1
        _clock.Advance(AgentHost.McpSessionTimeout + TimeSpan.FromSeconds(1));
        (await _host.ReleaseLostRunsAsync()).ShouldBe(1);

        await ShouldBeForgottenAsync("mcp-s-1");
        await ShouldBeForgottenAsync("mcp-s-2");
    }

    [Fact]
    public async Task A_session_id_that_is_only_unknown_as_after_a_client_restart_goes_on()
    {
        (await _client.SendAsync(PostMcp(Handle, ToolsList, secret: _secret, sessionId: "from-before"))).StatusCode.ShouldBe(HttpStatusCode.OK);

        _host.Find(Handle)!.Running.ShouldBeTrue();
        _board.Calls.Count.ShouldBe(1);
    }

    // CB-1084 (muse-builder, 2026-12-09: 12 runs killed "stopped by takeover" in 4 min): two MCP sessions for one agent
    // took it over from each other in a loop. One takeover stays allowed (an app reload); taking it back at once is refused.
    [Fact]
    public async Task Two_mcp_sessions_back_to_back_take_the_agent_over_once_and_the_second_takeover_is_refused_naming_the_live_session()
    {
        // Session A, then session B takes the agent over (allowed: an app that reloads starts a new session).
        await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", secret: _secret));
        var firstRunId = _host.Find(Handle)!.RunId!.Value;
        _clock.Advance(TimeSpan.FromSeconds(5));
        _board.NextSessionId = "mcp-s-2";
        (await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", secret: _secret)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var secondRunId = _host.Find(Handle)!.RunId!.Value;
        secondRunId.ShouldNotBe(firstRunId);

        // A's next call gets 404 (its session ended); its re-initialize would take the agent back: refused, naming B.
        _clock.Advance(TimeSpan.FromSeconds(20));
        (await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", secret: _secret, sessionId: "mcp-s-1")))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        _board.NextSessionId = "mcp-s-3";
        var again = await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", secret: _secret));
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var text = await again.Content.ReadAsStringAsync();
        text.ShouldContain("in use by MCP session mcp-s-2");
        text.ShouldContain("last call 20 s ago");

        // B keeps its run and goes on working: one takeover in all, no loop.
        _host.Find(Handle)!.RunId.ShouldBe(secondRunId);
        (await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", secret: _secret, sessionId: "mcp-s-2")))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        _host.Runs(Handle).Count(r => r.ExitCode == AgentHost.TakenOverExitCode).ShouldBe(1);

        // B re-initializing with its own id joins its run.
        (await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":3,"method":"initialize","params":{}}""", secret: _secret, sessionId: "mcp-s-2")))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        _host.Find(Handle)!.RunId.ShouldBe(secondRunId);

        // Once B has been quiet for the live window, a new session may take over again.
        _clock.Advance(AgentHost.McpLiveWindow + TimeSpan.FromSeconds(1));
        _board.NextSessionId = "mcp-s-4";
        (await _client.SendAsync(PostMcp(Handle, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", secret: _secret)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        _host.Find(Handle)!.RunId.ShouldNotBe(secondRunId);
    }

    [Fact]
    public async Task Refuses_when_agent_is_not_homed_or_already_started_by_client()
    {
        var unknownSecret = await LocalAdmin.LoadOrCreateAgentMcpSecretAsync(_store, "other-agent");
        (await _client.SendAsync(PostMcp("other-agent", """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", secret: unknownSecret)))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var h = new HostHarness();
        h.AddAgent(Handle);
        await h.StartRunAsync(Handle);
        var refused = await Should.ThrowAsync<InvalidOperationException>(() => h.Host.EnsureMcpSessionAsync(Handle, null, isInitialize: true));
        refused.Message.ShouldContain("client started it itself");
    }
}
