using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-722: hand-attached <c>coordboard-client run &lt;handle&gt; -- &lt;cmd&gt;</c> sessions are remembered in the state
/// db (no secrets), restarted on client start or unexpected exit with backoff, and forgotten on clean stop, pause,
/// retire, or per-agent opt-out.
/// </summary>
public sealed class HandAttachedRestartTests : IDisposable
{
    private const string Handle = "claude-ba";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "coord-hand-restart-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, AgentStateStore.FileName);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private sealed class FakeLauncher : IHandAttachedLauncher
    {
        public List<(RememberedRunRow Run, string Token, string McpUrl, Guid SessionId, FakeProcess Proc)> Started { get; } = [];
        public Func<int, int?>? AutoExit { get; set; }

        public IHandAttachedProcess Start(RememberedRunRow run, string token, string mcpUrl, Guid sessionId)
        {
            var proc = new FakeProcess(10_000 + Started.Count + 1);
            Started.Add((run, token, mcpUrl, sessionId, proc));
            if (AutoExit?.Invoke(Started.Count) is { } code)
            {
                proc.Exit(code);
            }
            return proc;
        }
    }

    private sealed class FakeProcess(int pid) : IHandAttachedProcess
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Pid { get; } = pid;
        public bool Killed { get; private set; }
        public Task<int> WaitForExitAsync(CancellationToken ct = default) => _exit.Task.WaitAsync(ct);
        public void Exit(int code) => _exit.TrySetResult(code);
        public void Kill() { Killed = true; _exit.TrySetResult(-1); }
        public void Dispose() { }
    }

    [Fact]
    public void Remembers_run_without_secrets_and_forgets_on_clean_stop_paused_or_retired()
    {
        using var store = new AgentStateStore(DbPath);
        using var h = new HostHarness(store: store);
        h.AddAgent(Handle);
        var restarter = new HandAttachedRestarter(h.Host, store, h.Config, h.Clock, h.Log);

        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
        var rows = store.LoadRememberedRuns("BIM");
        rows.Count.ShouldBe(1);
        rows[0].Handle.ShouldBe(Handle);
        rows[0].FileName.ShouldBe("python");
        rows[0].Args.ShouldBe(["bridge.py", "7805"]);
        rows[0].WorkDir.ShouldBe(@"D:\work\cb");

        // Clean stop (exit 0) forgets it.
        restarter.OnRunEnded(Handle, 0);
        store.LoadRememberedRuns("BIM").ShouldBeEmpty();

        // Remember again, then pause on the board -> SyncAgents forgets it.
        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
        store.LoadRememberedRuns("BIM").Count.ShouldBe(1);
        h.Host.SyncAgents([new AgentInfo(Guid.NewGuid(), Handle, Handle, "attached-session", null, ["ba"], Paused: true, Retired: false, LimitUntil: null)]);
        store.LoadRememberedRuns("BIM").ShouldBeEmpty();

        // Remember again, then retire on the board -> SyncAgents forgets it.
        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
        store.LoadRememberedRuns("BIM").Count.ShouldBe(1);
        h.Host.SyncAgents([new AgentInfo(Guid.NewGuid(), Handle, Handle, "attached-session", null, ["ba"], Paused: false, Retired: true, LimitUntil: null)]);
        store.LoadRememberedRuns("BIM").ShouldBeEmpty();
    }

    [Fact]
    public async Task Restarts_remembered_run_on_client_start_with_takeover_and_live_session_reason()
    {
        using (var store = new AgentStateStore(DbPath))
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent(Handle);
            var r1 = new HandAttachedRestarter(before.Host, store, before.Config, before.Clock, before.Log);
            r1.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
            // Simulate a stale attach left behind before the crash/restart.
            before.Host.IsOwnerAlive = (_, _) => false;
            await before.Host.AttachAsync(Handle, ownerPid: 9999, via: AttachVia.Run, command: "python bridge.py 7805");
        }

        using var store2 = new AgentStateStore(DbPath);
        using var after = new HostHarness(store: store2);
        after.AddAgent(Handle);
        var launcher = new FakeLauncher();
        await using var r2 = new HandAttachedRestarter(after.Host, store2, after.Config, after.Clock, after.Log, launcher);

        await r2.ReconcileAsync();

        launcher.Started.Count.ShouldBe(1);
        launcher.Started[0].Run.FileName.ShouldBe("python");
        launcher.Started[0].Run.Args.ShouldBe(["bridge.py", "7805"]);
        launcher.Started[0].Token.ShouldNotBeNullOrWhiteSpace();
        after.Host.Find(Handle)!.Running.ShouldBeTrue();

        var sessions = new LiveSessions(after.Host, after.Config, after.Clock);
        var snap = await sessions.SnapshotAsync();
        var row = snap.Live.Single(x => x.Session.Handle == Handle);
        row.Server.ShouldContain("restarted by the client");
        row.Server.ShouldContain("client restart");
    }

    [Fact]
    public async Task Unexpected_exit_restarts_with_backoff_and_gives_up_with_agent_health_finding()
    {
        using var store = new AgentStateStore(DbPath);
        using var h = new HostHarness(store: store);
        h.AddAgent(Handle);
        var clock = h.Clock;
        var launcher = new FakeLauncher();
        await using var restarter = new HandAttachedRestarter(h.Host, store, h.Config, clock, h.Log, launcher)
        {
            MaxFailures = 3,
        };

        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");

        // Crash 1 (unexpected exit 1) -> backoff 5s.
        restarter.OnRunEnded(Handle, 1);
        await restarter.ReconcileAsync();
        launcher.Started.Count.ShouldBe(0);

        clock.Advance(TimeSpan.FromSeconds(5));
        await restarter.ReconcileAsync();
        launcher.Started.Count.ShouldBe(1);

        // Started child crashes too -> backoff 30s (failure 2).
        launcher.Started[0].Proc.Exit(2);
        await Task.Delay(50);
        await restarter.ReconcileAsync();
        launcher.Started.Count.ShouldBe(1);

        clock.Advance(TimeSpan.FromSeconds(29));
        await restarter.ReconcileAsync();
        launcher.Started.Count.ShouldBe(1);

        clock.Advance(TimeSpan.FromSeconds(1));
        await restarter.ReconcileAsync();
        launcher.Started.Count.ShouldBe(2);

        // Failure 3 -> hits MaxFailures=3, gives up and raises agent.health finding.
        launcher.Started[1].Proc.Exit(3);
        await Task.Delay(50);

        var findings = restarter.HealthFindings();
        findings.Count.ShouldBe(1);
        findings[0].Agent.ShouldBe(Handle);
        findings[0].Check.ShouldBe("hand-attached run");
        findings[0].Severity.ShouldBe(Severities.High);

        // Even after long backoff, no more restarts occur.
        clock.Advance(TimeSpan.FromMinutes(30));
        await restarter.ReconcileAsync();
        launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Setting_RestartHandAttached_false_opts_agent_out()
    {
        using var store = new AgentStateStore(DbPath);
        using var h = new HostHarness(c => c.Agents[Handle] = new AgentLocalConfig { RestartHandAttached = false }, store: store);
        h.AddAgent(Handle);
        var launcher = new FakeLauncher();
        await using var restarter = new HandAttachedRestarter(h.Host, store, h.Config, h.Clock, h.Log, launcher);

        restarter.IsEnabled(Handle).ShouldBeFalse();
        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
        store.LoadRememberedRuns("BIM").ShouldBeEmpty();

        await restarter.ReconcileAsync();
        launcher.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task Fast_failing_child_restarts_with_backoff_and_gives_up_with_agent_health_finding()
    {
        using var store = new AgentStateStore(DbPath);
        using var h = new HostHarness(store: store);
        h.AddAgent(Handle);
        var alerts = new List<string>();
        var launcher = new FakeLauncher { AutoExit = _ => 1 };
        await using var restarter = new HandAttachedRestarter(h.Host, store, h.Config, h.Clock, h.Log, launcher)
        {
            MaxFailures = 3,
        };
        restarter.HealthAlert += alerts.Add;

        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");

        // Attempt 1 exits immediately -> failure 1 (5s backoff).
        await restarter.ReconcileAsync();
        await HostHarness.Eventually(() => launcher.Started.Count == 1);
        await Task.Delay(50);

        // Attempt 2 after 5s -> exits immediately -> failure 2 (30s backoff).
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await restarter.ReconcileAsync();
        await HostHarness.Eventually(() => launcher.Started.Count == 2);
        await Task.Delay(50);

        // Attempt 3 after 30s -> exits immediately -> failure 3 -> gives up + HealthAlert + finding.
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        await restarter.ReconcileAsync();
        await HostHarness.Eventually(() => restarter.HealthFindings().Count == 1);

        launcher.Started.Count.ShouldBe(3);
        alerts.Count.ShouldBe(1);
    }

    [Fact]
    public void Deliberate_user_stop_forgets_run_and_secrets_in_args_are_not_remembered()
    {
        using var store = new AgentStateStore(DbPath);
        using var h = new HostHarness(store: store);
        h.AddAgent(Handle);
        var restarter = new HandAttachedRestarter(h.Host, store, h.Config, h.Clock, h.Log);

        // Secret-bearing commands are refused (both inline and split flag/value).
        restarter.Remember(Handle, "python", ["bridge.py", "--api-key=sk-supersecret12345"], @"D:\work\cb").ShouldBeFalse();
        restarter.Remember(Handle, "python", ["bridge.py", "--api-key", "hunter2-value"], @"D:\work\cb").ShouldBeFalse();
        store.LoadRememberedRuns("BIM").ShouldBeEmpty();

        // Clean command is remembered, then forgotten on deliberate stop even if exit code != 0 (e.g. Ctrl+C).
        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb").ShouldBeTrue();
        store.LoadRememberedRuns("BIM").Count.ShouldBe(1);
        restarter.OnRunEnded(Handle, 130, stoppedByUser: true);
        store.LoadRememberedRuns("BIM").ShouldBeEmpty();
    }

    [Fact]
    public void Windows_close_signal_sets_user_stop_and_posts_end_synchronously_while_logoff_does_not()
    {
        var stoppedByUser = false;
        var killed = false;
        bool? postedUserStop = null;

        Coordboard.Client.RunCommand.HandleSignal(
            System.Runtime.InteropServices.PosixSignal.SIGHUP,
            isWindows: true,
            () => stoppedByUser = true,
            () => killed = true,
            s => postedUserStop = s);

        stoppedByUser.ShouldBeTrue();
        killed.ShouldBeTrue();
        postedUserStop.ShouldBe(true);

        stoppedByUser = false;
        killed = false;
        postedUserStop = null;

        Coordboard.Client.RunCommand.HandleSignal(
            System.Runtime.InteropServices.PosixSignal.SIGTERM,
            isWindows: true,
            () => stoppedByUser = true,
            () => killed = true,
            s => postedUserStop = s);

        stoppedByUser.ShouldBeFalse();
        killed.ShouldBeFalse();
        postedUserStop.ShouldBeNull();
    }
}
