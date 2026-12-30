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
        await Ended(h);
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
        await Ended(h);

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

    /// <summary>CB-1927: the agent comes free after the end of its run is recorded, however long a busy machine takes for it.</summary>
    private static Task Ended(HostHarness h) => HostHarness.Eventually(() => !h.Host.Find(Handle)!.Running, timeoutMs: 60_000);

    [Fact]
    public async Task A_reconcile_while_the_board_is_slow_to_take_the_report_keeps_the_backoff()
    {
        using var store = new AgentStateStore(DbPath);
        using var h = new HostHarness(store: store);
        h.AddAgent(Handle);
        var launcher = new FakeLauncher();
        await using var restarter = new HandAttachedRestarter(h.Host, store, h.Config, h.Clock, h.Log, launcher);
        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
        await restarter.ReconcileAsync();
        launcher.Started.Count.ShouldBe(1);

        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.OnRunReport = _ =>
        {
            asked.TrySetResult();
            return answer.Task;
        };
        launcher.Started[0].Proc.Exit(2);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        try
        {
            await restarter.ReconcileAsync();
            launcher.Started.Count.ShouldBe(1, "restarted at once, without the backoff");

            h.Clock.Advance(TimeSpan.FromSeconds(5));
            await restarter.ReconcileAsync();
            launcher.Started.Count.ShouldBe(2);
        }
        finally
        {
            answer.SetResult(); // the restarter's own end waits for the report
        }
    }

    [Fact]
    public async Task CB2837_a_run_closed_while_the_check_waits_for_an_earlier_agent_is_not_started_again()
    {
        const string Second = "claude-qa";
        const string Lost = "claude-ux";
        using var store = new AgentStateStore(DbPath);
        using var h = new HostHarness(store: store);
        h.AddAgent(Handle);
        h.AddAgent(Second);
        h.AddAgent(Lost);
        var launcher = new FakeLauncher();
        await using var restarter = new HandAttachedRestarter(h.Host, store, h.Config, h.Clock, h.Log, launcher);
        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
        restarter.Remember(Second, "python", ["bridge.py", "7806"], @"D:\work\qa");

        // Attaching the first agent releases this lost run, and waits until the board has taken its report.
        h.Host.IsOwnerAlive = (_, _) => false;
        await h.Host.AttachAsync(Lost, ownerPid: 9999, via: AttachVia.Run, command: "python bridge.py 7807");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.OnRunReport = _ =>
        {
            asked.TrySetResult();
            return answer.Task;
        };

        var check = restarter.ReconcileAsync(TestContext.Current.CancellationToken);
        try
        {
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            launcher.Started.ShouldBeEmpty("the check still waits for the first agent");
            restarter.OnRunEnded(Second, 130, stoppedByUser: true);
        }
        finally
        {
            answer.SetResult();
        }

        await check.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        launcher.Started.Select(s => s.Run.Handle).ShouldBe([Handle], "the run a person closed stays closed");
    }

    [Fact]
    public async Task A_board_that_never_answers_does_not_hold_the_stop_of_two_windows_and_gets_their_runs_after_the_next_start()
    {
        // CB-3862: each window's end waited for its report, a minute per window.
        const string Second = "claude-qa";
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var store = new AgentStateStore(DbPath))
        using (var h = new HostHarness(store: store))
        {
            h.Host.ReportWait = TimeSpan.FromMilliseconds(200);
            h.AddAgent(Handle);
            h.AddAgent(Second);
            h.Api.OnRunReport = _ => never.Task;
            var launcher = new FakeLauncher();
            await using var restarter = new HandAttachedRestarter(h.Host, store, h.Config, h.Clock, h.Log, launcher);
            restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
            restarter.Remember(Second, "python", ["bridge.py", "7806"], @"D:\work\qa");
            await restarter.ReconcileAsync(TestContext.Current.CancellationToken);
            launcher.Started.Count.ShouldBe(2);

            h.Host.BeginStop();
            await restarter.StopChildrenAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await h.Host.ShutdownAsync(TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            launcher.Started.ShouldAllBe(s => s.Proc.Killed);
            h.Api.Runs.ShouldBeEmpty("the board has answered nothing");
            await restarter.ReconcileAsync(TestContext.Current.CancellationToken);
            launcher.Started.Count.ShouldBe(2, "no window is opened once the client stops");
            store.LoadRememberedRuns("BIM").Count.ShouldBe(2, "both are opened again at the next start");
        }

        using var store2 = new AgentStateStore(DbPath);
        using var after = new HostHarness(store: store2);
        after.AddAgent(Handle);
        after.AddAgent(Second);
        await HostHarness.Eventually(() =>
        {
            lock (after.Api.Runs) return after.Api.Runs.Select(r => r.Handle).Distinct().Count() == 2;
        }, timeoutMs: 60_000);
        never.SetResult();
    }

    [Fact]
    public async Task A_window_that_ended_is_opened_again_after_its_wait_while_the_board_is_silent()
    {
        // CB-3862: the main loop comes to the windows only after the board's answers, so a silent board held them back.
        using var store = new AgentStateStore(DbPath);
        using var h = new HostHarness(store: store);
        h.AddAgent(Handle);
        var launcher = new FakeLauncher();
        await using var restarter = new HandAttachedRestarter(h.Host, store, h.Config, h.Clock, h.Log, launcher);
        restarter.Remember(Handle, "python", ["bridge.py", "7805"], @"D:\work\cb");
        await restarter.RestartDueAsync(TestContext.Current.CancellationToken);
        launcher.Started.ShouldBeEmpty("the first start waits until the board has said which agents are here");
        await restarter.ReconcileAsync(TestContext.Current.CancellationToken);

        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.OnRunReport = _ => never.Task;
        launcher.Started[0].Proc.Exit(2);
        await Ended(h);

        h.Clock.Advance(TimeSpan.FromSeconds(4));
        await restarter.RestartDueAsync(TestContext.Current.CancellationToken);
        launcher.Started.Count.ShouldBe(1);

        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await restarter.RestartDueAsync(TestContext.Current.CancellationToken);
        launcher.Started.Count.ShouldBe(2);
        never.SetResult();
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
        launcher.Started.Count.ShouldBe(1);
        await Ended(h);

        // Attempt 2 after 5s -> exits immediately -> failure 2 (30s backoff).
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await restarter.ReconcileAsync();
        launcher.Started.Count.ShouldBe(2);
        await Ended(h);

        // Attempt 3 after 30s -> exits immediately -> failure 3 -> gives up + HealthAlert + finding.
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        await restarter.ReconcileAsync();
        await Ended(h);

        restarter.HealthFindings().Count.ShouldBe(1);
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
            byUser => stoppedByUser = byUser,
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
            byUser => stoppedByUser = byUser,
            () => killed = true,
            s => postedUserStop = s);

        stoppedByUser.ShouldBeFalse();
        killed.ShouldBeFalse();
        postedUserStop.ShouldBeNull();
    }

    [Theory]
    [InlineData(System.Runtime.InteropServices.PosixSignal.SIGTERM, false)] // a shutdown: the run comes back with the computer
    [InlineData(System.Runtime.InteropServices.PosixSignal.SIGHUP, true)]
    [InlineData(System.Runtime.InteropServices.PosixSignal.SIGINT, true)]
    public void CB4208_a_stop_signal_waits_for_the_end_of_the_run_unless_the_child_does_not_go(System.Runtime.InteropServices.PosixSignal signal, bool aPersonsStop)
    {
        List<bool> stops = [], posted = [];

        Coordboard.Client.RunCommand.HandleSignal(signal, isWindows: false, stops.Add, () => true, posted.Add)
            .ShouldBeTrue("the wrapper posts the end itself and then exits");
        stops.ShouldBe([aPersonsStop]);
        posted.ShouldBeEmpty();

        Coordboard.Client.RunCommand.HandleSignal(signal, isWindows: false, stops.Add, () => false, posted.Add).ShouldBeFalse();
        posted.ShouldBe([aPersonsStop], "the end is posted before the signal ends the wrapper");
    }

    [Fact]
    public async Task CB4208_ending_a_child_that_has_ended_is_no_error()
    {
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true })!;
        await child.WaitForExitAsync();

        Coordboard.Client.RunCommand.KillTree(child).ShouldBeTrue();
    }
}
