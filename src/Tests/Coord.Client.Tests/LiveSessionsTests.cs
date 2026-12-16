using System.Net;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-417 (D22): the console's Live sessions page. One row per live session (a run the client started, a run wrapper, a
/// stdio shim, an HTTP MCP session) with its heartbeat, process tree and output tail; a session whose app was killed is
/// marked at once and gone within one lost-run sweep (30 s), listed with the reason.
/// </summary>
public sealed class LiveSessionsTests
{
    private const string Agent = "claude-web-1";

    private sealed class FakeProbe(params ProcessInfo[] processes) : ISystemProbe
    {
        public int Scans { get; private set; }

        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default)
        {
            Scans++;
            return Task.FromResult(new SystemSnapshot(processes, new Dictionary<int, IReadOnlyList<int>>()));
        }
    }

    [Fact]
    public async Task A_killed_app_is_marked_at_once_and_gone_within_one_sweep_with_the_reason()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        var alive = true;
        h.Host.IsOwnerAlive = (_, _) => alive;
        await h.Host.AttachAsync(Agent, 4242, via: AttachVia.Run, command: "coordboard-client run claude-web-1 -- claude");
        var probe = new FakeProbe(new ProcessInfo(4242, 1, "coordboard-client.exe", null), new ProcessInfo(4300, 4242, "claude.exe", null),
            new ProcessInfo(4400, 4300, "node.exe", null), new ProcessInfo(5000, 1, "other.exe", null));
        var sessions = new LiveSessions(h.Host, h.Config, h.Clock, probe);

        var live = (await sessions.SnapshotAsync()).Live.ShouldHaveSingleItem();
        live.Session.Kind.ShouldBe(SessionKinds.RunWrapper);
        live.Session.Pid.ShouldBe(4242);
        live.Session.Stale.ShouldBeNull();
        live.Server.ShouldBe("run wrapper (pid 4242)");
        live.Processes.Select(p => p.Name).ShouldBe(["coordboard-client.exe", "claude.exe", "node.exe"], "the wrapper and what it started, not other processes");

        alive = false; // the app is killed
        (await sessions.SnapshotAsync()).Live.Single().Session.Stale.ShouldBe("process 4242 is gone: the session is released within 30 s");

        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(1); // the client worker's sweep, every 30 s
        var after = await sessions.SnapshotAsync();
        after.Live.ShouldBeEmpty();
        var ended = after.Ended.ShouldHaveSingleItem();
        ended.Handle.ShouldBe(Agent);
        ended.Kind.ShouldBe(SessionKinds.RunWrapper);
        ended.Reason.ShouldBe("lost: process 4242 is gone (the app was killed or crashed)");
    }

    [Fact]
    public async Task An_http_session_turns_stale_without_heartbeats_and_ended_sessions_age_out()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        await h.Host.EnsureMcpSessionAsync(Agent, "sid-1", isInitialize: true);
        var sessions = new LiveSessions(h.Host, h.Config, h.Clock);

        var row = (await sessions.SnapshotAsync()).Live.ShouldHaveSingleItem();
        row.Session.Kind.ShouldBe(SessionKinds.McpHttp);
        row.HeartbeatAgeSeconds.ShouldBe(0);
        row.Server.ShouldEndWith($"/agents/{Agent}/mcp");
        row.Processes.ShouldBeEmpty("no pid is known for an HTTP session");

        h.Clock.Advance(TimeSpan.FromSeconds(30));
        (await sessions.SnapshotAsync()).Live.Single().Session.Stale.ShouldBeNull("two missed 15 s heartbeats are not dead yet");
        h.Clock.Advance(TimeSpan.FromSeconds(16));
        var stale = (await sessions.SnapshotAsync()).Live.Single();
        stale.Session.Stale.ShouldBe("no heartbeat for 46 s: the app's stream is closed");
        stale.HeartbeatAgeSeconds.ShouldBe(46);

        h.Clock.Advance(AgentHost.McpSessionTimeout);
        await h.Host.ReleaseLostRunsAsync();
        var gone = await sessions.SnapshotAsync();
        gone.Live.ShouldBeEmpty();
        gone.Ended.Single().Reason.ShouldBe("lost: no MCP request or heartbeat for 15 min");
        h.Clock.Advance(LiveSessions.EndedShown + TimeSpan.FromMinutes(1));
        (await sessions.SnapshotAsync()).Ended.ShouldBeEmpty("ended sessions are shown for 30 minutes");
    }

    [Fact]
    public async Task A_run_the_client_started_shows_its_output_tail()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        var (_, process) = await h.StartRunAsync(Agent);
        for (var i = 1; i <= 25; i++) process.Emit($"line {i}");
        var sessions = new LiveSessions(h.Host, h.Config, h.Clock);

        await HostHarness.Eventually(() => h.Host.LiveSessions().SingleOrDefault()?.OutputTail.LastOrDefault() == "line 25");
        var row = (await sessions.SnapshotAsync()).Live.ShouldHaveSingleItem();
        row.Session.Kind.ShouldBe(SessionKinds.ClientRun);
        row.Server.ShouldBe("started by this client");
        row.Session.OutputTail.Count.ShouldBe(20, "the last 20 lines");
        row.Session.OutputTail[0].ShouldBe("line 6");

        process.ExitWith(0);
        await HostHarness.Eventually(() => h.Host.LiveSessions().Count == 0);
    }

    [Fact]
    public async Task The_process_scan_is_taken_at_most_every_ten_seconds()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(Agent, 4242, via: AttachVia.Mcp);
        var probe = new FakeProbe(new ProcessInfo(4242, 1, "coordboard-client.exe", null));
        var sessions = new LiveSessions(h.Host, h.Config, h.Clock, probe);

        (await sessions.SnapshotAsync()).Live.Single().Server.ShouldBe($"stdio shim: coordboard-client mcp {Agent} (pid 4242)");
        await sessions.SnapshotAsync();
        probe.Scans.ShouldBe(1);
        h.Clock.Advance(LiveSessions.ScanEvery);
        await sessions.SnapshotAsync();
        probe.Scans.ShouldBe(2);
    }

    [Fact]
    public async Task The_page_reads_and_streams_the_sessions_behind_the_local_admin()
    {
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Agent, "Claude web", "fake", null, ["builder"], false, false, null));
        var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = new InMemoryCredentialStore(),
            ServerApi = api,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        try
        {
            var host = app.Services.GetRequiredService<AgentHost>();
            host.SyncAgents(api.AgentList);
            await host.EnsureMcpSessionAsync(Agent, "sid-1", isInitialize: true);
            using var http = app.GetTestClient();
            http.BaseAddress = new Uri("http://127.0.0.1:7788");

            (await http.GetAsync("/api/local/sessions")).StatusCode.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);

            using var read = new HttpRequestMessage(HttpMethod.Get, "/api/local/sessions");
            read.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
            using var res = await http.SendAsync(read);
            res.StatusCode.ShouldBe(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var row = doc.RootElement.GetProperty("live").EnumerateArray().Single();
            row.GetProperty("session").GetProperty("handle").GetString().ShouldBe(Agent);
            row.GetProperty("session").GetProperty("kind").GetString().ShouldBe("mcp-http");

            using var stream = new HttpRequestMessage(HttpMethod.Get, "/api/local/sessions/stream");
            stream.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var sres = await http.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            sres.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");
            using var reader = new StreamReader(await sres.Content.ReadAsStreamAsync(cts.Token));
            var first = await reader.ReadLineAsync(cts.Token);
            first.ShouldNotBeNull();
            first.ShouldStartWith("data: ");
            first.ShouldContain(Agent);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
