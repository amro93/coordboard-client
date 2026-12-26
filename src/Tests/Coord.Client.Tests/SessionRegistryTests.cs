using System.Text.Json;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1969: one list of what runs, one way for a run to end. After 100 runs the client keeps as much as after one, and a
/// request that comes too late brings nothing back.
/// </summary>
public sealed class SessionRegistryTests
{
    private const string Agent = "claude-web-1";

    private readonly FakeTimeProvider _clock = new(HostHarness.Start);

    private static SessionEntry Entry(Guid runId, SessionKind kind = SessionKind.Run, string project = "BIM", DateTimeOffset? until = null) =>
        new(runId, kind, project, Agent, HostHarness.Start, until);

    [Fact]
    public async Task Ending_a_run_runs_every_end_action_once_and_the_run_stays_ended()
    {
        var log = new ActivityLog(_clock);
        var sessions = new SessionRegistry(_clock, log);
        var run = Guid.NewGuid();
        var dropped = new List<string>();
        sessions.Register(Entry(run), _ => { dropped.Add("token"); throw new IOException("busy"); });
        sessions.Register(Entry(run, SessionKind.McpProxy), _ => { dropped.Add("mcp " + sessions.HasEnded(run)); return ValueTask.CompletedTask; });
        sessions.TryGet(run, out var entry).ShouldBeTrue();
        entry!.Handle.ShouldBe(Agent);

        await sessions.EndAsync(run, "test"); // the failure is the log's, never the caller's
        log.Snapshot(_ => true, 100).Single().Message.ShouldBe($"run {run} ended (test), but something of it could not be dropped: busy");
        await sessions.EndAsync(run, "again");

        dropped.ShouldBe(["token", "mcp True"], "one that fails keeps no other from running, and the run counts as ended before them");
        sessions.Active().ShouldBeEmpty();
        sessions.TryGet(run, out _).ShouldBeFalse();
        Should.Throw<SessionEndedException>(() => sessions.Register(Entry(run)));
    }

    [Fact]
    public async Task Only_the_last_thousand_ended_ids_are_remembered()
    {
        var sessions = new SessionRegistry(_clock);
        var runs = Enumerable.Range(0, SessionRegistry.EndedKept + 1).Select(_ => Guid.NewGuid()).ToList();
        foreach (var run in runs) await sessions.EndAsync(run, "test");

        sessions.HasEnded(runs[0]).ShouldBeFalse();
        sessions.HasEnded(runs[1]).ShouldBeTrue();
        sessions.HasEnded(runs[^1]).ShouldBeTrue();
    }

    [Fact]
    public async Task Prune_ends_what_is_past_its_time_and_a_new_time_keeps_it()
    {
        var sessions = new SessionRegistry(_clock);
        var (old, renewed, open) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var until = HostHarness.Start.AddMinutes(1);
        sessions.Register(Entry(old, until: until));
        sessions.Register(Entry(renewed, until: until));
        sessions.Register(Entry(open));
        sessions.Register(Entry(renewed, until: until.AddMinutes(1)));

        _clock.Advance(TimeSpan.FromMinutes(1));

        (await sessions.PruneAsync()).ShouldBe(1);
        sessions.Active().Select(e => e.RunId).ShouldBe([renewed, open], ignoreOrder: true);
    }

    [Fact]
    public async Task The_supervisor_can_register_again_with_its_own_id_after_it_lost_the_device()
    {
        var sessions = new SessionRegistry(_clock);
        var id = Guid.NewGuid();
        sessions.Register(Entry(id, SessionKind.Supervisor));
        await sessions.EndAsync(id, "taken over");
        sessions.Active("BIM").ShouldBeEmpty();

        sessions.Register(Entry(id, SessionKind.Supervisor));

        sessions.Active("bim").Single().Kind.ShouldBe(SessionKind.Supervisor);
        sessions.Active("CB").ShouldBeEmpty();
    }

    [Fact]
    public async Task After_100_runs_of_the_client_every_list_is_as_long_as_after_one()
    {
        using var h = new HostHarness();
        h.AddAgent();

        async Task RunAsync()
        {
            var (wake, process) = await h.StartRunAsync();
            var run = h.Host.Find(Agent)!.RunId!.Value;
            h.Sessions.Active().Single().ShouldSatisfyAllConditions(e => e.RunId.ShouldBe(run), e => e.Kind.ShouldBe(SessionKind.Run));
            h.Loops.Observe(run, "task_get", null);
            h.McpSessions.GetOrCreate(run, Agent, null);
            h.Clock.Advance(TimeSpan.FromMinutes(20));
            process.ExitWith(0);
            await wake.Run!;
        }

        (int, int, int, int) Kept() => (h.Sessions.Active().Count, h.LocalTokens.Count, h.Loops.RunsKept, h.McpSessions.Count);

        await RunAsync();
        Kept().ShouldBe((0, 0, 0, 0));
        for (var i = 1; i < 100; i++) await RunAsync();
        Kept().ShouldBe((0, 0, 0, 0));
    }

    [Fact]
    public async Task After_100_attached_and_100_MCP_sessions_every_list_is_empty_again()
    {
        using var h = new HostHarness();
        h.AddAgent();
        for (var i = 0; i < 100; i++)
        {
            var (_, _, run) = await h.Host.AttachAsync(Agent, 100);
            h.Sessions.Active().Single().Kind.ShouldBe(SessionKind.Attach);
            h.Loops.Observe(run, "task_get", null);
            (await h.Host.DetachAsync(run, 0)).ShouldBeTrue();

            var mcp = await h.Host.EnsureMcpSessionAsync(Agent, $"mcp-{i}", isInitialize: true);
            h.Sessions.Active().Single().Kind.ShouldBe(SessionKind.McpProxy);
            h.McpSessions.StartNew(mcp.RunId, Agent);
            (await h.Host.EndMcpSessionAsync(Agent, null)).ShouldBeTrue();
        }

        (h.Sessions.Active().Count, h.LocalTokens.Count, h.Loops.RunsKept, h.McpSessions.Count).ShouldBe((0, 0, 0, 0));
    }

    [Fact]
    public async Task A_request_after_the_end_brings_nothing_back()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (token, _, run) = await h.Host.AttachAsync(Agent, 100);
        await h.Host.DetachAsync(run, 0);

        h.LocalTokens.TryResolve(token, out _).ShouldBeFalse();
        for (var i = 0; i < 20; i++) h.Loops.Observe(run, "commit_add", JsonSerializer.SerializeToElement(new { a = 1 })).ShouldBeFalse("a call under way when the run ended is no loop");
        Should.Throw<SessionEndedException>(() => h.McpSessions.GetOrCreate(run, Agent, null));
        Should.Throw<SessionEndedException>(() => h.McpSessions.StartNew(run, Agent));

        (h.Sessions.Active().Count, h.Loops.RunsKept, h.McpSessions.Count).ShouldBe((0, 0, 0));
    }

    [Fact]
    public async Task An_ended_MCP_session_neither_attaches_the_agent_nor_takes_it_over()
    {
        // The call that passed the address's own check just before the end: the host refuses it too.
        using var h = new HostHarness();
        h.AddAgent();
        var first = await h.Host.EnsureMcpSessionAsync(Agent, "old", isInitialize: true);
        h.McpSessions.GetOrCreate(first.RunId, Agent, "old");
        (await h.Host.EndMcpSessionAsync(Agent, "old")).ShouldBeTrue();

        await Should.ThrowAsync<SessionEndedException>(() => h.Host.EnsureMcpSessionAsync(Agent, "old", isInitialize: false));
        h.Host.Find(Agent)!.Running.ShouldBeFalse();

        var second = await h.Host.EnsureMcpSessionAsync(Agent, "new", isInitialize: true);
        await Should.ThrowAsync<SessionEndedException>(() => h.Host.EnsureMcpSessionAsync(Agent, "old", isInitialize: false));
        h.Host.Find(Agent)!.RunId.ShouldBe(second.RunId);
    }

    [Fact]
    public void The_last_1000_ended_session_ids_are_remembered_and_no_more()
    {
        var store = new McpSessionStore();
        for (var i = 0; i <= SessionRegistry.EndedKept; i++)
        {
            var run = Guid.NewGuid();
            store.GetOrCreate(run, Agent, $"s-{i}");
            store.End(run);
        }

        store.HasEnded(Agent, "s-0").ShouldBeFalse("the oldest is forgotten first");
        store.HasEnded(Agent, "s-1").ShouldBeTrue();
        store.HasEnded(Agent, $"s-{SessionRegistry.EndedKept}").ShouldBeTrue();
        store.HasEnded("another-agent", "s-1").ShouldBeFalse();
        store.Count.ShouldBe(0);
    }

    [Fact]
    public async Task The_clients_own_stop_ends_every_entry_and_keeps_the_saved_session()
    {
        var dir = Directory.CreateTempSubdirectory("cb1969").FullName;
        try
        {
            using var store = new Coordboard.Client.Agents.AgentStateStore(Path.Combine(dir, Coordboard.Client.Agents.AgentStateStore.FileName));
            await StopAsync(store);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task StopAsync(Coordboard.Client.Agents.AgentStateStore store)
    {
        using var h = new HostHarness(store: store);
        h.AddAgent();
        h.AddAgent("claude-web-2");
        var (_, _, run) = await h.Host.AttachAsync(Agent, 100);
        await h.StartRunAsync("claude-web-2");
        h.Sessions.Register(Entry(Guid.NewGuid(), SessionKind.Supervisor));
        h.Sessions.Active().Count.ShouldBe(3);

        await h.Sessions.DisposeAsync();

        (h.Sessions.Active().Count, h.LocalTokens.Count, h.Loops.RunsKept).ShouldBe((0, 0, 0));
        store.LoadAttached("BIM").Select(r => r.RunId).ShouldBe([run], "a hand-attached session comes back after the client's restart");
    }

    [Fact]
    public async Task An_end_action_that_fails_does_not_leave_a_client_run_or_its_agent_running()
    {
        // Review round 1 (claude-cloud-1), and the next: the agent took no work again until the client restarted.
        using var h = new HostHarness();
        h.AddAgent();
        var (wake, process) = await h.StartRunAsync();
        var run = h.Host.Find(Agent)!.RunId!.Value;
        h.Sessions.Register(Entry(run, SessionKind.McpProxy), _ => throw new IOException("busy"));

        process.ExitWith(0);
        await wake.Run!.WaitAsync(TimeSpan.FromSeconds(10));

        h.Host.Find(Agent)!.Running.ShouldBeFalse("the agent never takes work again");
        h.LocalTokens.Count.ShouldBe(0);
    }

    [Fact]
    public async Task An_end_action_that_fails_does_not_leave_an_attached_agent_running()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (_, _, run) = await h.Host.AttachAsync(Agent, 100);
        h.Sessions.Register(Entry(run, SessionKind.McpProxy), _ => throw new IOException("busy"));

        (await h.Host.DetachAsync(run, 0)).ShouldBeTrue();

        h.Host.Find(Agent)!.Running.ShouldBeFalse("the agent never takes work again");
        h.LocalTokens.Count.ShouldBe(0);
    }

    [Fact]
    public async Task A_request_at_the_very_moment_of_the_end_leaves_no_session_and_no_counters()
    {
        // Review round 1 (claude-cloud-1): 752 sessions and 17 counters stayed. With a session id the board sends late.
        var sessions = new SessionRegistry(_clock);
        var store = new McpSessionStore(sessions);
        var loops = new LoopDetector(null, sessions);
        for (var i = 0; i < 30_000; i++)
        {
            var run = Guid.NewGuid();
            var reg = loops.Register(run, _ => { });
            sessions.Register(Entry(run), _ => { reg.Dispose(); store.End(run); return ValueTask.CompletedTask; });
            using var go = new Barrier(2);
            var late = Task.Run(() =>
            {
                go.SignalAndWait();
                try
                {
                    var session = store.GetOrCreate(run, Agent, null);
                    loops.Observe(run, "task_get", null);
                    store.UpdateSessionId(session, "from-the-board-" + run);
                }
                catch (SessionEndedException)
                {
                    // refused, as it should be
                }
            });
            go.SignalAndWait();
            await sessions.EndAsync(run, "test");
            await late;
        }

        (store.Count, loops.RunsKept).ShouldBe((0, 0));
    }

    [Fact]
    public void A_session_id_that_comes_after_the_session_was_replaced_is_not_kept()
    {
        var store = new McpSessionStore();
        var run = Guid.NewGuid();
        var old = store.StartNew(run, Agent);
        var now = store.StartNew(run, Agent);

        store.UpdateSessionId(old, "late");

        store.FindBySessionId(Agent, "late").ShouldBeNull();
        store.FindBySessionId(Agent, now.SessionId).ShouldBe(now);
        store.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_command_runner_remembers_the_last_thousand_ids_and_no_lane_that_is_not_in_use()
    {
        var device = Guid.NewGuid();
        var config = new Coordboard.Client.Config.ConfigStore(null, new Coordboard.Client.Config.ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = device });
        var runner = new BoardCommandRunner(new FakeServerApi(), config, new ConsoleSessionTests.NoopBoardActions(), new ActivityLog(_clock));
        PushEvent Stop(Guid id, int agent) =>
            new("control", JsonSerializer.SerializeToElement(new { kind = "command", id, deviceId = device, command = "agent.stop", agent = $"a-{agent}", force = true }));
        var last = Guid.Empty;
        for (var i = 0; i < BoardCommandRunner.SeenKept + 50; i++)
        {
            await runner.Handle(Stop(last = Guid.NewGuid(), i))!;
        }

        runner.Kept.ShouldBe((BoardCommandRunner.SeenKept, 0));
        runner.Handle(Stop(last, 1)).ShouldBeNull("the same command pushed again runs once");
    }
}
