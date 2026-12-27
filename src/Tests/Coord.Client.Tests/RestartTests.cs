using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>SOP 25 "Restarts and updates": a restart, a crash or a stop loses nothing.</summary>
public sealed class RestartTests : IDisposable
{
    private const string Agent = "claude-web-1";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "coord-restart-" + Guid.NewGuid().ToString("N"));

    private AgentStateStore NewStore() => new(Path.Combine(_dir, AgentStateStore.FileName));

    [Fact]
    public async Task Each_project_keeps_its_own_agents_even_with_the_same_handle()
    {
        using var store = NewStore();
        using var h = new HostHarness(store: store);
        h.AddAgent();
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1))).Result.ShouldBe(RunResults.Ok);
        var bimSession = h.Host.Find(Agent)!.SessionId;

        // Pointed at another project whose agent has the same handle: it starts clean.
        h.Config.Update(c => c.Project = "OTHER");
        h.AddAgent();
        h.Host.Find(Agent)!.SessionId.ShouldBeNull();
        h.Host.Runs(Agent).ShouldBeEmpty();

        // Back to BIM: its agent continues its own session.
        h.Config.Update(c => c.Project = "BIM");
        h.AddAgent();
        h.Host.Find(Agent)!.SessionId.ShouldBe(bimSession);
    }

    [Fact]
    public async Task An_agent_homed_away_and_back_keeps_its_session_and_its_run_is_reported_once()
    {
        using (var store = NewStore())
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            var (_, process) = await before.StartRunAsync();
            var session = before.Host.Find(Agent)!.SessionId;

            before.Host.SyncAgents([]); // moved off this device: the run is stopped, the state kept
            await HostHarness.Eventually(() => before.Api.Runs.Count == 1);
            process.Killed.ShouldBeTrue();

            before.AddAgent();
            before.Host.Find(Agent)!.SessionId.ShouldBe(session);
        }

        // After a restart the stopped run is not reported again.
        using var store2 = NewStore();
        using var after = new HostHarness(store: store2);
        after.AddAgent();
        await Task.Delay(100);
        after.Api.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_wake_still_claiming_when_the_client_stops_starts_no_run_and_is_resumed_later()
    {
        using var store = NewStore();
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            using var claiming = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            before.Api.ClaimFactory = _ =>
            {
                claiming.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return FakeServerApi.Batch("fp-1", "BIM-1", 7);
            };
            var wake = Task.Run(() => before.Host.WakeAsync(Agent, "push"));
            claiming.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();

            var stop = before.Host.ShutdownAsync(TimeSpan.FromSeconds(5));
            release.Set();
            await stop;
            (await wake).Outcome.ShouldBe(WakeOutcome.Unknown);
            before.Runner.Started.ShouldBeEmpty();
        }

        using var store2 = NewStore();
        using var after = new HostHarness(store: store2);
        after.AddAgent();
        after.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1");
        (await after.Host.WakeAsync(Agent, "client start")).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => after.Runner.Started.Count == 1);
        after.Runner.Last.Spec.StdIn!.ShouldContain("#7");
    }

    [Fact]
    public async Task A_restart_continues_the_same_session_with_the_runs_and_guards()
    {
        Guid session;
        using (var store = NewStore())
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            before.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1", 7);
            (await before.RunOnceAsync(0, TimeSpan.FromMinutes(2))).Result.ShouldBe(RunResults.Ok);
            before.Host.Pause(Agent).ShouldBeTrue();
            session = before.Host.Find(Agent)!.SessionId!.Value;
        }

        using var store2 = NewStore();
        using var after = new HostHarness(store: store2);
        after.AddAgent();
        var a = after.Host.Find(Agent)!;
        a.SessionId.ShouldBe(session);
        a.LocalPaused.ShouldBeTrue();
        after.Host.Runs(Agent).Count.ShouldBe(1);
        after.Host.Queue(Agent).ShouldContain(q => q.Number == 7);

        // Same unread as before the restart: still guarded.
        after.Host.Resume(Agent);
        after.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1", 7);
        (await after.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.SameUnread);

        // New work: the run continues the saved session (resume, not fresh).
        after.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-2", "BIM-1", 7, 9);
        await HostHarness.Eventually(() => after.Host.Find(Agent)!.Running == false);
        var wake = await after.Host.WakeAsync(Agent, "push");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => after.Runner.Started.Count >= 1);
        after.Runner.Last.Spec.Args.ShouldContain("--resume");
        after.Runner.Last.Spec.Args.ShouldContain(session.ToString());
        after.Api.Sessions.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_run_cut_off_by_a_crash_is_reported_and_resumed_in_the_same_session()
    {
        Guid session;
        using (var store = NewStore())
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            before.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1", 7);
            await before.StartRunAsync();
            session = before.Host.Find(Agent)!.SessionId!.Value;
            // the client dies here: no stop, no run end
        }

        using var store2 = NewStore();
        using var after = new HostHarness(store: store2);
        after.AddAgent();
        await HostHarness.Eventually(() => after.Api.Runs.Any(r => r.Report.Result == RunResults.Killed));
        after.Api.Runs.Single().Report.Error.ShouldBe(AgentHost.InterruptedReason);

        // Nothing new on the board, yet the first wake resumes the cut-off run, in the same session.
        after.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1");
        var wake = await after.Host.WakeAsync(Agent, "client start");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => after.Runner.Started.Count == 1);
        var spec = after.Runner.Last.Spec;
        spec.Args.ShouldContain(session.ToString());
        spec.StdIn.ShouldNotBeNull();
        spec.StdIn.ShouldContain("Your last run was interrupted");
        spec.StdIn.ShouldContain("#7");

        // Resumed once: the next automatic wake with nothing new does nothing.
        after.Runner.Last.ExitWith(0);
        await wake.Run!;
        (await after.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.NothingNew);
    }

    [Fact]
    public async Task A_clean_stop_ends_the_runs_as_interrupted_and_refuses_new_wakes()
    {
        using (var store = NewStore())
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            before.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1", 7);
            var (_, process) = await before.StartRunAsync();
            await before.Host.ShutdownAsync(TimeSpan.FromSeconds(5));
            process.Killed.ShouldBeTrue();
            before.Api.Runs.Single().Report.Error.ShouldBe(AgentHost.InterruptedReason);
            (await before.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Unknown);
        }

        using var store2 = NewStore();
        using var after = new HostHarness(store: store2);
        after.AddAgent();
        after.Host.Find(Agent)!.ResumeInterrupted.ShouldBeTrue();
        after.Api.Runs.ShouldBeEmpty(); // reported once, at the stop
    }

    [Fact]
    public async Task A_clean_stop_waits_for_the_report_of_a_run_that_has_just_ended()
    {
        // CB-1354: the run no longer counts as running while its report is on the way; the stop left before the board had it.
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1", 7);
        h.Api.OnRunReport = _ =>
        {
            sending.TrySetResult();
            return answer.Task;
        };
        var (_, process) = await h.StartRunAsync();
        process.ExitWith(0);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var stop = h.Host.ShutdownAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        stop.IsCompleted.ShouldBeFalse("the report is not at the board yet");
        answer.SetResult();
        await stop;
        h.Api.Runs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_board_that_never_answers_the_report_does_not_hold_the_stop()
    {
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new HostHarness();
        h.Host.ReportWait = TimeSpan.FromMilliseconds(200);
        h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1", 7);
        h.Api.OnRunReport = _ =>
        {
            sending.TrySetResult();
            return never.Task;
        };
        var (_, process) = await h.StartRunAsync();
        process.ExitWith(0);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Far below the stop's own limit: only the report's short wait may end it.
        await h.Host.ShutdownAsync(TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        h.Log.Snapshot().ShouldContain(e => e.Message.Contains("sent again after the start", StringComparison.Ordinal));
        never.SetResult();
    }

    [Fact]
    public void A_hand_edit_of_client_json_is_picked_up_and_never_overwritten()
    {
        var path = Path.Combine(_dir, "client.json");
        Directory.CreateDirectory(_dir);
        using var store = new ConfigStore(path);
        store.Update(c => c.Server = "https://board.test");
        var changed = 0;
        store.Changed += _ => changed++;

        File.WriteAllText(path, File.ReadAllText(path).Replace("https://board.test", "https://other.test", StringComparison.Ordinal));
        store.Reload().ShouldBeTrue();
        store.Current.Server.ShouldBe("https://other.test");
        changed.ShouldBe(1);
        store.Reload().ShouldBeFalse(); // unchanged

        // An edit not seen yet survives the client's next save.
        File.WriteAllText(path, File.ReadAllText(path).Replace("https://other.test", "https://third.test", StringComparison.Ordinal));
        store.Update(c => c.Project = "BIM");
        var saved = new ConfigStore(path).Current;
        saved.Server.ShouldBe("https://third.test");
        saved.Project.ShouldBe("BIM");

        // A broken edit keeps the live copy.
        File.WriteAllText(path, "{ not json");
        store.Reload().ShouldBeFalse();
        store.Current.Project.ShouldBe("BIM");
    }

    [Fact]
    public void The_bundled_claude_code_is_found_newest_version_first()
    {
        var root = Path.Combine(_dir, "Claude-Data");
        var exe = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        foreach (var v in new[] { "2.1.9", "2.1.330", "2.1.40" })
        {
            var d = Path.Combine(root, "claude_abc", "claude-code", v, "build1");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, exe), "");
        }

        CommandResolver.BundledClaude(root).ShouldBe(Path.Combine(root, "claude_abc", "claude-code", "2.1.330", "build1", exe));
        CommandResolver.BundledClaude(Path.Combine(_dir, "none")).ShouldBeNull();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}
