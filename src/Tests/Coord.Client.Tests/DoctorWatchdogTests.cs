using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-371: the doctor runs every minute and on triggers; each finding and fix goes to the board as agent.health. A burst
/// of identical findings sends one event a minute (the board folds the repeats into one live item, CB-726), a burst of
/// triggers makes one run, a problem the client owns is fixed by the watchdog itself (CB-726), and a confirm fix waits for
/// a yes in the local console. No event loop (D13).
/// </summary>
public sealed class DoctorWatchdogTests
{
    private static DoctorFinding Finding(string id = "not-homed:claude-qa-ux", string fixKind = FixKinds.Manual) =>
        new(id, "not-homed", "claude-qa-ux", Severities.High, "claude-qa-ux is not homed on this device", "attach 409", "Move its home here.", fixKind);

    private static DoctorReport Report(DateTimeOffset at, params DoctorFinding[] findings) => new(at, 0, findings);

    private static (DoctorReporter Reporter, HostHarness H) Reporter()
    {
        var h = new HostHarness();
        return (new DoctorReporter(h.Api, h.DeviceTokens, h.Config, h.Clock, h.Log), h);
    }

    private static List<HealthEvent> Sent(HostHarness h)
    {
        lock (h.Api.HealthReports)
        {
            return [.. h.Api.HealthReports.SelectMany(r => r.Events)];
        }
    }

    [Fact]
    public async Task A_burst_of_50_identical_findings_sends_one_event_a_minute()
    {
        var (reporter, h) = Reporter();
        using var _ = h;
        for (var i = 0; i < 50; i++)
        {
            await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), Finding(), Finding()));
            h.Clock.Advance(TimeSpan.FromSeconds(1)); // 50 runs in 50 s
        }

        Sent(h).Count.ShouldBe(1);
        var e = Sent(h)[0];
        (e.Kind, e.FindingId, e.Agent, e.Severity, e.FixKind).ShouldBe(("finding", "not-homed:claude-qa-ux", "claude-qa-ux", "high", "manual"));

        h.Clock.Advance(TimeSpan.FromSeconds(10)); // a minute after the first
        await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), Finding()));
        Sent(h).Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_finding_that_is_gone_is_sent_once_as_resolved()
    {
        var (reporter, h) = Reporter();
        using var _ = h;
        await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), Finding(), Finding("lost-run:kilo-dev")));
        await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), Finding()));
        await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), Finding()));

        Sent(h).Select(e => (e.Kind, e.FindingId)).ShouldBe(
            [("finding", "not-homed:claude-qa-ux"), ("finding", "lost-run:kilo-dev"), ("resolved", "lost-run:kilo-dev")]);
    }

    [Fact]
    public async Task A_fix_that_needs_a_yes_waits_in_the_console_until_it_is_fixed_or_gone()
    {
        var (reporter, h) = Reporter();
        using var _ = h;
        var confirm = Finding("app-without-board-tools:kilo-dev", FixKinds.Confirm);
        await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), confirm, Finding()));
        reporter.PendingConfirms.ShouldHaveSingleItem().Id.ShouldBe(confirm.Id);
        h.Log.Snapshot().Count(l => l.Message.Contains("needs your yes")).ShouldBe(1);

        await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), confirm, Finding()));
        h.Log.Snapshot().Count(l => l.Message.Contains("needs your yes")).ShouldBe(1); // prompted once

        (await reporter.ReportFixAsync(confirm, held: true, "restarted kilo-dev resuming its session")).ShouldBe(1);
        reporter.PendingConfirms.ShouldBeEmpty();
        Sent(h).Last().ShouldBe(new HealthEvent("fixed", confirm.Id, confirm.Check, confirm.Agent, confirm.Severity, confirm.Title,
            confirm.Evidence, confirm.Fix, confirm.FixKind, "restarted kilo-dev resuming its session"));

        await reporter.ReportFixAsync(Finding(), held: false, "still refused");
        Sent(h).Last().Kind.ShouldBe("fix-failed");
    }

    [Fact]
    public async Task Doctor_fix_outcomes_go_to_the_board_and_findings_left_alone_send_nothing()
    {
        var (reporter, h) = Reporter();
        using var _ = h;
        var fixes = new DoctorFixReport(h.Clock.GetUtcNow(),
        [
            new DoctorFixResult("lost-run:1", "lost-run", "kilo-dev", FixOutcomes.Fixed, "released the run"),
            new DoctorFixResult("loop-stopped:2", "loop-stopped", "cb-monitor", FixOutcomes.GivenUp, "still stopped"),
            new DoctorFixResult("not-homed:qa", "not-homed", "claude-qa-ux", FixOutcomes.NotAuto, "manual"),
            new DoctorFixResult("lost-run:3", "lost-run", "kilo-dev", FixOutcomes.Waiting, "a fix ran 20 s ago"),
        ], Report(h.Clock.GetUtcNow()));

        (await reporter.ReportFixesAsync(fixes)).ShouldBe(2);
        Sent(h).Select(e => (e.Kind, e.FindingId, e.Detail)).ShouldBe(
            [("fixed", "lost-run:1", "released the run"), ("fix-failed", "loop-stopped:2", "given up: still stopped")]);
    }

    [Fact]
    public async Task A_failed_report_is_logged_not_retried_and_the_finding_goes_out_again_next_minute()
    {
        var (reporter, h) = Reporter();
        using var _ = h;
        h.Api.HealthFailure = new HttpRequestException("board down");
        (await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), Finding()))).ShouldBe(0);
        h.Log.Snapshot().ShouldContain(l => l.Message.Contains("doctor report failed: board down"));
        Sent(h).ShouldBeEmpty();

        h.Api.HealthFailure = null;
        await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), Finding()));
        Sent(h).ShouldBeEmpty(); // within the minute: not again
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await reporter.ReportAsync(Report(h.Clock.GetUtcNow(), Finding()));
        Sent(h).ShouldHaveSingleItem().Kind.ShouldBe("finding");
    }

    [Fact]
    public async Task The_watchdog_runs_every_minute_and_a_burst_of_triggers_makes_one_run()
    {
        using var h = new HostHarness();
        var store = CredentialVault.InMemory();
        var keys = new DeviceKeys(store);
        var tokens = new DeviceTokenSource(h.Api, h.Config, keys, h.Clock);
        var signIn = new SignInService(h.Api, h.Config, store, h.Clock);
        var device = new DeviceService(h.Api, h.Config, signIn, keys, tokens, h.Clock, h.Log);
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
        var doctor = new DoctorService(h.Config, h.Host, device, push, new EmptyProbe(), h.Clock);
        var watchdog = new DoctorWatchdog(doctor, new DoctorReporter(h.Api, h.DeviceTokens, h.Config, h.Clock, h.Log), push, h.Clock, h.Log);
        using var cts = new CancellationTokenSource();
        var loop = watchdog.RunAsync(cts.Token);

        await HostHarness.Eventually(() => watchdog.Runs == 1); // at start
        for (var i = 0; i < 50; i++)
        {
            watchdog.Trigger("attach refused: claude-qa-ux");
        }

        await Task.Delay(50);
        watchdog.Runs.ShouldBe(1); // debouncing
        // CB-1178: on a loaded machine the loop may not have started its debounce wait yet when the clock moves, and a
        // fake-clock delay started after the move never ends. Move the clock again until the run happens: each step is
        // one debounce, far below the minute, so it can't count as the minute's run.
        await AdvanceUntilAsync(h, watchdog.Debounce, () => watchdog.Runs >= 2, "the burst's run");
        await Task.Delay(50);
        watchdog.Runs.ShouldBe(2, "one run for the burst"); // one run for the burst
        h.Log.Snapshot().ShouldContain(l => l.Message == "doctor run: attach refused: claude-qa-ux");

        await AdvanceUntilAsync(h, watchdog.Interval, () => watchdog.Runs >= 3, "the minute's run"); // the minute
        watchdog.Runs.ShouldBe(3, "one run for the minute");

        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_refused_work_folder_is_reported_at_once_not_with_the_next_run_a_minute_later()
    {
        // CB-3386: in that minute the project's setup showed the agent as online and closed the connect step.
        var own = Path.Combine(Path.GetTempPath(), "cb3386-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(own);
        await File.WriteAllTextAsync(Path.Combine(own, "notes.txt"), "mine");
        try
        {
            using var h = new HostHarness();
            h.AddAgent("coord-client-1", app: "opencode");
            h.Config.Update(c => c.Agents["coord-client-1"] = new AgentLocalConfig { WorkDir = own, App = "opencode" });
            var folders = new AgentFolders(h.Config, new FakeGit(), "coordboard-client", null, h.Log, h.Clock);
            h.Host.Folders = folders;
            var store = CredentialVault.InMemory();
            var keys = new DeviceKeys(store);
            var device = new DeviceService(h.Api, h.Config, new SignInService(h.Api, h.Config, store, h.Clock), keys, new DeviceTokenSource(h.Api, h.Config, keys, h.Clock), h.Clock, h.Log);
            var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
            var doctor = new DoctorService(h.Config, h.Host, device, push, new EmptyProbe(), h.Clock, folders: folders);
            var watchdog = new DoctorWatchdog(doctor, new DoctorReporter(h.Api, h.DeviceTokens, h.Config, h.Clock, h.Log), push, h.Clock, h.Log, folders: folders);
            using var cts = new CancellationTokenSource();
            var loop = watchdog.RunAsync(cts.Token);
            await HostHarness.Eventually(() => watchdog.Runs == 1); // at start, before anything was refused

            (await h.Host.WakeAsync("coord-client-1", "client start")).Outcome.ShouldBe(WakeOutcome.NeedsFolder);
            await AdvanceUntilAsync(h, watchdog.Debounce, () => watchdog.Runs >= 2, "the run after the refusal");

            h.Log.Snapshot().ShouldContain(l => l.Message == "doctor run: work folder refused: coord-client-1");
            // CB-4271: Runs counts a run when it starts, Last is its report when it ends. The clock stands still from here, so
            // the finding can't come from the minute's run.
            await HostHarness.Eventually(() => doctor.Last?.Findings.Any(f => f.Id == "agent-needs-work-folder:coord-client-1") == true);
            await cts.CancelAsync();
            await loop;
        }
        finally
        {
            Directory.Delete(own, true);
        }
    }

    [Fact]
    public async Task CB3633_a_deleted_work_folder_is_there_again_after_the_next_doctor_run()
    {
        var root = Path.Combine(Path.GetTempPath(), "cb3633-" + Guid.NewGuid().ToString("N"));
        var own = Path.Combine(root, "own");
        try
        {
            using var h = new HostHarness();
            h.AddAgent("coord-client-1", app: "opencode");
            h.Config.Update(c => c.Agents["coord-client-1"] = new AgentLocalConfig { WorkDir = own, App = "opencode" });
            var folders = new AgentFolders(h.Config, new FakeGit { Missing = true }, "coordboard-client", null, h.Log, h.Clock);
            h.Host.Folders = folders;
            var store = CredentialVault.InMemory();
            var keys = new DeviceKeys(store);
            var device = new DeviceService(h.Api, h.Config, new SignInService(h.Api, h.Config, store, h.Clock), keys, new DeviceTokenSource(h.Api, h.Config, keys, h.Clock), h.Clock, h.Log);
            var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
            var doctor = new DoctorService(h.Config, h.Host, device, push, new EmptyProbe(), h.Clock, folders: folders);
            var watchdog = new DoctorWatchdog(doctor, new DoctorReporter(h.Api, h.DeviceTokens, h.Config, h.Clock, h.Log), push, h.Clock, h.Log, folders: folders, host: h.Host);

            await watchdog.RunOnceAsync();

            Directory.Exists(own).ShouldBeTrue("nobody woke the agent and no message came");
            doctor.Last.ShouldNotBeNull().Findings.ShouldNotContain(f => f.Id == "agent-needs-work-folder:coord-client-1");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task A_lost_session_heals_by_itself_and_the_board_gets_the_finding_and_what_was_tried()
    {
        // CB-726: self-heal first. The agent's session is gone on the machine; the watchdog's run releases it by itself
        // and reports the finding and the fix, so the board shows "fixed itself" instead of asking the owner.
        using var h = new HostHarness();
        h.AddAgent("kilo-dev");
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync("kilo-dev", 4242);
        h.Host.IsOwnerAlive = (_, _) => false; // the session's process was killed
        var store = CredentialVault.InMemory();
        var keys = new DeviceKeys(store);
        var tokens = new DeviceTokenSource(h.Api, h.Config, keys, h.Clock);
        var signIn = new SignInService(h.Api, h.Config, store, h.Clock);
        var device = new DeviceService(h.Api, h.Config, signIn, keys, tokens, h.Clock, h.Log);
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
        var doctor = new DoctorService(h.Config, h.Host, device, push, new SystemOnlyProbe(), h.Clock);
        var fixer = new DoctorFixer(doctor.RunAsync, [new LostRunFix(h.Host)], h.Clock) { VerifyDelay = TimeSpan.Zero };
        var watchdog = new DoctorWatchdog(doctor, new DoctorReporter(h.Api, h.DeviceTokens, h.Config, h.Clock, h.Log), push, h.Clock, h.Log, fixer);

        await watchdog.RunOnceAsync();

        h.Host.AttachedRuns().ShouldBeEmpty();
        var lost = Sent(h).Where(e => e.Check == "lost-run").ToList();
        lost.Select(e => e.Kind).ShouldBe(["finding", "fixed"]);
        lost[1].Detail.ShouldBe("fixed and verified: the check no longer reports it");
        h.Log.Snapshot().ShouldContain(l => l.Message.StartsWith("doctor self-heal (lost-run): fixed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_problem_the_client_owns_the_watchdog_runs_no_fix()
    {
        using var h = new HostHarness();
        var store = CredentialVault.InMemory();
        var keys = new DeviceKeys(store);
        var tokens = new DeviceTokenSource(h.Api, h.Config, keys, h.Clock);
        var signIn = new SignInService(h.Api, h.Config, store, h.Clock);
        var device = new DeviceService(h.Api, h.Config, signIn, keys, tokens, h.Clock, h.Log);
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
        var doctor = new DoctorService(h.Config, h.Host, device, push, new EmptyProbe(), h.Clock);
        var runs = 0;
        var fixer = new DoctorFixer(ct => { runs++; return doctor.RunAsync(ct); }, [new LostRunFix(h.Host)], h.Clock);
        var watchdog = new DoctorWatchdog(doctor, new DoctorReporter(h.Api, h.DeviceTokens, h.Config, h.Clock, h.Log), push, h.Clock, h.Log, fixer);

        await watchdog.RunOnceAsync();

        runs.ShouldBe(0);
        Sent(h).ShouldNotContain(e => e.Kind == "fixed" || e.Kind == "fix-failed");
    }

    /// <summary>A process list without the session's process (4242): the lost-run check can tell it is gone.</summary>
    private sealed class SystemOnlyProbe : ISystemProbe
    {
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemSnapshot([new ProcessInfo(1, 0, "System", null)], new Dictionary<int, IReadOnlyList<int>>()));
    }

    private sealed class EmptyProbe : ISystemProbe
    {
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(SystemSnapshot.Empty);
    }

    /// <summary>
    /// CB-1178: moves the fake clock by <paramref name="step"/> until <paramref name="done"/> holds (at most 20 steps,
    /// 5 s in all), so a timer the code under test starts a moment after the first move still fires. A timeout says what
    /// it waited for and how far the clock moved.
    /// </summary>
    private static async Task AdvanceUntilAsync(HostHarness h, TimeSpan step, Func<bool> done, string what)
    {
        for (var i = 1; i <= 20; i++)
        {
            h.Clock.Advance(step);
            try
            {
                await HostHarness.Eventually(done, 250);
                return;
            }
            catch (TimeoutException)
            {
                // the loop was not waiting on the clock yet: move it again
            }
        }

        throw new TimeoutException($"{what} did not happen after moving the clock 20 x {step}");
    }
}
