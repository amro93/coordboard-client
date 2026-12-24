using Coordboard.Client.Agents;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>SOP 12 waking guards, with a fake clock, a fake server and a fake agent process.</summary>
public sealed class WakingGuardTests
{
    private const string Agent = "claude-web-1";

    [Fact]
    public async Task One_run_at_a_time_and_a_push_during_a_run_is_handled_when_it_ends()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (wake, process) = await h.StartRunAsync();

        var second = await h.Host.WakeAsync(Agent, "push");
        second.Outcome.ShouldBe(WakeOutcome.Queued);
        h.Runner.Started.Count.ShouldBe(1);
        h.Api.ClaimCalls.Count.ShouldBe(1);

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        process.ExitWith(0);
        await wake.Run!;

        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
        h.Api.ClaimCalls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_wake_by_hand_or_a_fresh_session_runs_even_when_the_unread_set_is_unchanged()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-same", "BIM-1", 7);
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1))).Result.ShouldBe(RunResults.Ok);
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.SameUnread);

        // The person fixed something (for example the agent's permissions) and presses Wake: it runs.
        var byHand = await h.Host.WakeByHandAsync(Agent);
        byHand.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
        h.Runner.Last.ExitWith(0);
        await byHand.Run!;

        // The next automatic wake is guarded again; a requested fresh session is not.
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.SameUnread);
        h.Host.RequestFreshSession(Agent).ShouldBeTrue();
        (await h.Host.WakeAsync(Agent, "fresh")).Outcome.ShouldBe(WakeOutcome.Started);
    }

    [Fact]
    public async Task A_wake_by_hand_runs_even_with_no_new_messages()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-empty", "BIM-1");
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.NothingNew);
        (await h.Host.WakeByHandAsync(Agent)).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
    }

    [Fact]
    public async Task Same_unread_set_is_not_restarted_and_three_repeats_report_stuck_once()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-same", "BIM-1", 7, 8);
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(3))).Result.ShouldBe(RunResults.Ok);

        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.SameUnread);
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.SameUnread);
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Stuck);
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.SameUnread);

        h.Runner.Started.Count.ShouldBe(1);
        var stuck = h.Api.Runs.Where(r => r.Report.Result == RunResults.Stuck).ToList();
        stuck.Count.ShouldBe(1);
        stuck[0].Report.UnreadFingerprint.ShouldBe("fp-same");
        stuck[0].Report.MessageNumbers.ShouldBe([7L, 8L]);
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("stuck");

        // New work (different unread set) runs again and clears the stuck state.
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-new", "BIM-1", 7, 8, 9);
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("idle");
    }

    [Fact]
    public async Task Nothing_new_does_not_start_a_run()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.Claims.Enqueue(new ClaimResponse([], null, "fp-0", null, false));

        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.NothingNew);
        h.Runner.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task Fast_failures_back_off_1_2_4_minutes_and_success_resets()
    {
        using var h = new HostHarness();
        h.AddAgent();

        foreach (var expectedMinutes in new[] { 1, 2, 4 })
        {
            var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(10));
            run.Result.ShouldBe(RunResults.Error);
            var agent = h.Host.Find(Agent)!;
            agent.BackoffUntil.ShouldBe(h.Clock.GetUtcNow().AddMinutes(expectedMinutes));
            h.Host.View(agent).Status.ShouldBe("waiting");

            var started = h.Runner.Started.Count;
            (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.BackingOff);
            h.Clock.Advance(TimeSpan.FromMinutes(expectedMinutes) - TimeSpan.FromSeconds(1));
            await Task.Delay(50);
            h.Runner.Started.Count.ShouldBe(started);

            // The back-off timer wakes the agent itself once the wait is over.
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await HostHarness.Eventually(() => h.Runner.Started.Count == started + 1);
            var p = h.Runner.Last;
            h.Clock.Advance(TimeSpan.FromMinutes(2)); // slow failure: does not count
            p.ExitWith(1);
            await HostHarness.Eventually(() => !h.Host.Find(Agent)!.Running);
            h.Host.Find(Agent)!.BackoffUntil = null; // keep the level, clear the wait for the next fast failure
        }

        var ok = await h.RunOnceAsync(0, TimeSpan.FromSeconds(10));
        ok.Result.ShouldBe(RunResults.Ok);
        h.Host.Find(Agent)!.BackoffLevel.ShouldBe(0);
        h.Host.Find(Agent)!.BackoffUntil.ShouldBeNull();

        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5));
        h.Host.Find(Agent)!.BackoffUntil.ShouldBe(h.Clock.GetUtcNow().AddMinutes(1));
    }

    [Fact]
    public async Task Back_off_is_capped_at_30_minutes()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var waits = new List<double>();
        for (var i = 0; i < 7; i++)
        {
            await h.RunOnceAsync(1, TimeSpan.FromSeconds(1));
            var a = h.Host.Find(Agent)!;
            waits.Add((a.BackoffUntil!.Value - h.Clock.GetUtcNow()).TotalMinutes);
            a.BackoffUntil = null;
        }

        waits.ShouldBe([1, 2, 4, 8, 16, 30, 30]);
    }

    [Fact]
    public async Task A_process_that_cannot_start_is_a_fast_failure_retried_once_in_the_same_session_then_fresh()
    {
        using var h = new HostHarness();
        h.AddAgent();
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        h.Runner.FailStart = true;

        var wake = await h.Host.WakeAsync(Agent, "push");
        var run = await wake.Run!;
        run.Result.ShouldBe(RunResults.Error);
        run.Error!.ShouldContain("failed to start");
        h.Host.Find(Agent)!.BackoffUntil.ShouldNotBeNull();
        h.Host.Find(Agent)!.LastStartFailed.ShouldBeTrue();

        h.Host.Find(Agent)!.StartFailures.ShouldBe(1);

        // CB-32: the first failure is retried in the same session; a second one in a row starts fresh.
        h.Host.Find(Agent)!.BackoffUntil = null;
        var sessionsBefore = h.Api.Sessions.Count;
        var retry = await (await h.Host.WakeAsync(Agent, "push")).Run!;
        retry.FreshSession.ShouldBeFalse();
        retry.SessionId.ShouldBe(run.SessionId);
        h.Api.Sessions.Count.ShouldBe(sessionsBefore);
        h.Host.Find(Agent)!.StartFailures.ShouldBe(2);

        h.Runner.FailStart = false;
        h.Host.Find(Agent)!.BackoffUntil = null;
        var fresh = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        fresh.FreshSession.ShouldBeTrue();
        h.Api.Sessions.Count.ShouldBe(sessionsBefore + 1);
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain("failed to start 2 times in a row");
        h.Host.Find(Agent)!.StartFailures.ShouldBe(0);
    }

    [Fact]
    public async Task Same_card_continues_the_session_and_a_new_card_continues_it_too_with_the_change_named_first()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.Claims.Enqueue(FakeServerApi.Batch("a", "BIM-1", 1));
        h.Api.Claims.Enqueue(FakeServerApi.Batch("b", "BIM-1", 2));
        h.Api.Claims.Enqueue(FakeServerApi.Batch("c", "BIM-2", 3));

        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(2), Agent,
            """{"type":"assistant","message":{"usage":{"input_tokens":10,"output_tokens":5},"content":[{"type":"text","text":"Implemented the login form; tests pass."}]}}""");
        first.FreshSession.ShouldBeTrue();
        h.Runner.Last.Spec.Args.ShouldBe(["--session-id", first.SessionId.ToString()]);
        h.Runner.Last.Spec.StdIn!.ShouldContain("ROLE BRIEF");

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(2));
        second.FreshSession.ShouldBeFalse();
        second.SessionId.ShouldBe(first.SessionId);
        h.Runner.Last.Spec.Args.ShouldBe(["--resume", first.SessionId.ToString()]);
        h.Runner.Last.Spec.StdIn!.ShouldNotContain("ROLE BRIEF");

        // CB-32: a new card continues the same session; the prompt's first lines name the change.
        var sessions = h.Api.Sessions.Count;
        var third = await h.RunOnceAsync(0, TimeSpan.FromMinutes(2));
        third.FreshSession.ShouldBeFalse();
        third.SessionId.ShouldBe(first.SessionId);
        third.Card.ShouldBe("BIM-2");
        h.Api.Sessions.Count.ShouldBe(sessions);
        h.Runner.Last.Spec.Args.ShouldBe(["--resume", first.SessionId.ToString()]);
        var prompt = h.Runner.Last.Spec.StdIn!;
        prompt.Split('\n').SkipWhile(l => !l.StartsWith("You are ", StringComparison.Ordinal)).Skip(1).First().ShouldStartWith("You finished or left BIM-1; you are now on BIM-2");
        prompt.ShouldContain("## Current card");
        prompt.ShouldNotContain("Hand-over from your previous session");
        h.Host.Find(Agent)!.SessionCard.ShouldBe("BIM-2");
        h.Log.Snapshot(e => e.Message.Contains("card changed BIM-1 → BIM-2", StringComparison.Ordinal)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Context_over_the_project_limit_starts_a_fresh_session_with_a_short_handover()
    {
        using var h = new HostHarness(c => c.ContextLimitTokens = 150_000);
        h.AddAgent();
        var longNote = new string('x', 5000);
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), Agent,
            """{"type":"assistant","message":{"usage":{"input_tokens":2000,"cache_read_input_tokens":150000,"cache_creation_input_tokens":3000,"output_tokens":800}}}""",
            $$$"""{"type":"result","subtype":"success","result":"{{{longNote}}}","usage":{"input_tokens":5000,"cache_read_input_tokens":900000,"output_tokens":4000}}""");
        first.ContextTokens.ShouldBe(155_800);
        first.TokensIn.ShouldBe(905_000);
        first.TokensOut.ShouldBe(4000);

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        second.FreshSession.ShouldBeTrue();
        var note = h.Api.Sessions[^1].Session.HandoverNote!;
        note.Length.ShouldBeLessThanOrEqualTo(2000);
        note.ShouldContain("context 155800 > 150000 tokens");
    }

    [Fact]
    public async Task Fresh_session_button_makes_the_next_wake_fresh()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        h.Host.RequestFreshSession(Agent).ShouldBeTrue();
        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        second.FreshSession.ShouldBeTrue();
        second.SessionId.ShouldNotBe(first.SessionId);
    }

    [Fact]
    public async Task A_run_over_the_maximum_time_is_killed_and_reported_as_timeout()
    {
        using var h = new HostHarness(c => c.MaxRunMinutes = 60);
        h.AddAgent();
        var (wake, process) = await h.StartRunAsync();

        for (var i = 0; i < 200 && !wake.Run!.IsCompleted; i++)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(5);
        }

        var run = await wake.Run!;
        process.Killed.ShouldBeTrue();
        run.Result.ShouldBe(RunResults.Timeout);
        h.Api.Runs[^1].Report.Result.ShouldBe(RunResults.Timeout);
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("stuck");
    }

    [Fact]
    public async Task A_loop_seen_by_the_proxy_stops_the_run_and_is_reported()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (wake, process) = await h.StartRunAsync();
        var runId = h.Host.Find(Agent)!.RunId!.Value;

        for (var i = 0; i < Coordboard.Client.Proxy.LoopDetector.Threshold; i++)
        {
            // A write tool (CB-365: read-only tools have the higher threshold).
            h.Loops.Observe(runId, "task_update", Json.Parse("""{"key":"BIM-1","note":"x"}"""));
        }

        var run = await wake.Run!;
        process.Killed.ShouldBeTrue();
        run.Result.ShouldBe(RunResults.Loop);
        run.LoopDetected.ShouldBeTrue();
        h.Api.Runs[^1].Report.LoopDetected.ShouldBeTrue();
        h.Log.Snapshot(e => e.Kind == "loop").ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Pause_and_resume_from_push_controls()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        h.Host.HandleControl(new PushEvent("control", Json.Parse($$"""{"kind":"pause","participantId":"{{pid}}"}""")));

        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Paused);
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("paused");
        h.Api.ClaimCalls.ShouldBeEmpty();

        h.Host.HandleControl(new PushEvent("control", Json.Parse($$"""{"kind":"resume","participantId":"{{pid}}"}""")));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
    }

    [Fact]
    public async Task Local_pause_blocks_wakes_until_resumed()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Host.Pause(Agent).ShouldBeTrue();
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Paused);
        h.Host.Resume(Agent).ShouldBeTrue();
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
    }

    [Fact]
    public async Task Revoking_the_agent_token_cuts_the_run_off_and_its_local_token_stops_working()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        h.Api.ClaimFactory = _ => new ClaimResponse(
            [new ClaimedMessage(101, Guid.NewGuid(), "normal", "po", "Ping", "Check", null, false)],
            null, "fp-msg", null, false);
        var (wake, process) = await h.StartRunAsync();
        var localToken = process.Spec.Env["COORDBOARD_AGENT_TOKEN"];
        h.LocalTokens.TryResolve(localToken, out _).ShouldBeTrue();

        h.Host.HandleControl(new PushEvent("control", Json.Parse($$"""{"kind":"revoke-agent","participantId":"{{pid}}"}""")));
        var run = await wake.Run!;

        run.Result.ShouldBe(RunResults.Killed);
        process.Killed.ShouldBeTrue();
        h.LocalTokens.TryResolve(localToken, out _).ShouldBeFalse();
        h.AgentTokens.Revoked.ShouldContain(Agent);
        h.Host.Find(Agent)!.ForceFresh.ShouldBeTrue();
    }

    [Fact]
    public async Task Usage_limit_in_the_output_reports_limit_and_holds_wakes_until_the_reset()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var reset = HostHarness.Start.AddHours(3);
        var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(20), Agent,
            $$"""{"type":"result","subtype":"error","is_error":true,"result":"Claude AI usage limit reached|{{reset.ToUnixTimeSeconds()}}"}""");

        run.Result.ShouldBe(RunResults.Error);
        h.Api.Limits.Count.ShouldBe(1);
        h.Api.Limits[0].Limit.Until.ShouldBe(reset);
        h.Api.Limits[0].Limit.Window.ShouldBe("5h");
        h.Host.Find(Agent)!.BackoffUntil.ShouldBeNull(); // a limit is not a fast failure
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("at limit");
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.AtLimit);

        h.Clock.Advance(TimeSpan.FromHours(3));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
    }

    [Fact]
    public async Task An_attached_session_agent_is_not_run_on_a_wake()
    {
        using var h = new HostHarness();
        // The client's Agents map has no entry: the app comes from the server, as for claude-bell (CB-349).
        h.AddAgent("claude-bell", app: "attached-session");
        h.Host.IsAttachedOnly("claude-bell").ShouldBeTrue();

        var wake = await h.Host.WakeAsync("claude-bell", "unread messages");
        wake.Outcome.ShouldBe(WakeOutcome.WaitingForSession);
    }

    [Fact]
    public async Task Supervised_run_gets_its_task_token_and_board_mcp_url_through_the_environment_only()
    {
        using var h = new HostHarness(c => c.Agents[Agent] = new Coordboard.Client.Config.AgentLocalConfig { Supervised = true });
        h.AddAgent();
        var device = h.Config.Current.DeviceId!.Value;
        h.Api.ClaimFactory = _ => new ClaimResponse(
            [], null, "fp-supervised",
            new CurrentCard("BIM-1", "Card BIM-1", "In progress", "Status prompt for BIM-1",
                Fence: 7, RunStep: SupervisedDriver.Running, Supervised: true, SupervisorId: device.ToString()),
            false);
        var (wake, process) = await h.StartRunAsync();
        var spec = process.Spec;

        spec.Env["COORDBOARD_MCP_URL"].ShouldBe("https://board.test/mcp?project=BIM");
        var token = spec.Env["COORDBOARD_AGENT_TOKEN"];
        token.ShouldStartWith("task-jwt-");
        h.LocalTokens.TryResolve(token, out _).ShouldBeFalse();
        spec.Args.ShouldNotContain(a => a.Contains(token, StringComparison.Ordinal));
        spec.StdIn!.ShouldNotContain(token);
        spec.StdIn!.ShouldContain("Status prompt for BIM-1");

        process.ExitWith(0);
        await wake.Run!;
        h.LocalTokens.TryResolve(token, out _).ShouldBeFalse(); // dies with the run
    }

    [Fact]
    public async Task Unsupervised_card_run_keeps_the_local_token_and_mcp_url_even_when_the_claim_carries_a_task_token()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.ClaimFactory = _ => new ClaimResponse(
            [], null, "fp-card",
            new CurrentCard("BIM-1", "Card BIM-1", "In progress", "Status prompt for BIM-1"),
            false, CardClaimed: true,
            TaskToken: new TaskToken("task-jwt-seeded", 4200, "BIM-1", 1));
        var (wake, process) = await h.StartRunAsync();
        var spec = process.Spec;

        // Not a supervised agent: the run keeps the local proxy, even though the claim carried a task token.
        spec.Env["COORDBOARD_MCP_URL"].ShouldBe("http://127.0.0.1:7788/mcp?project=BIM");
        var token = spec.Env["COORDBOARD_AGENT_TOKEN"];
        h.LocalTokens.TryResolve(token, out _).ShouldBeTrue();
        h.AgentTokens.CurrentTaskToken("BIM", Agent, "BIM-1").ShouldBeNull();

        process.ExitWith(0);
        await wake.Run!;
        h.LocalTokens.TryResolve(token, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Unsupervised_message_run_gets_local_token_and_local_mcp_url_through_environment_only()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.ClaimFactory = _ => new ClaimResponse(
            [new ClaimedMessage(101, Guid.NewGuid(), "normal", "po", "Ping", "Check", null, false)],
            null, "fp-msg", null, false);
        var (wake, process) = await h.StartRunAsync();
        var spec = process.Spec;

        spec.Env["COORDBOARD_MCP_URL"].ShouldBe("http://127.0.0.1:7788/mcp?project=BIM");
        var token = spec.Env["COORDBOARD_AGENT_TOKEN"];
        h.LocalTokens.TryResolve(token, out var binding).ShouldBeTrue();
        binding.Handle.ShouldBe(Agent);
        binding.Project.ShouldBe("BIM");
        spec.Args.ShouldNotContain(a => a.Contains(token, StringComparison.Ordinal));
        spec.StdIn!.ShouldNotContain(token);

        process.ExitWith(0);
        await wake.Run!;
        h.LocalTokens.TryResolve(token, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Run_report_carries_the_run_summary()
    {
        using var h = new HostHarness();
        h.AddAgent();
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(4), Agent,
            """{"type":"assistant","message":{"usage":{"input_tokens":1000,"output_tokens":50}}}""",
            """{"type":"result","subtype":"success","result":"done","usage":{"input_tokens":3000,"output_tokens":200}}""");

        var r = h.Api.Runs.Single().Report;
        r.Result.ShouldBe(RunResults.Ok);
        r.ExitCode.ShouldBe(0);
        r.FreshSession.ShouldBeTrue();
        (r.EndedAt - r.StartedAt).ShouldBe(TimeSpan.FromMinutes(4));
        r.ContextTokens.ShouldBe(1050);
        r.TokensIn.ShouldBe(3000);
        r.TokensOut.ShouldBe(200);
        r.MessageNumbers.ShouldBe([101L]);
        r.UnreadFingerprint.ShouldBe("fp-1");
    }

    [Fact]
    public async Task Failed_run_does_not_save_fingerprint_and_schedules_backoff_retry()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-fail", "BIM-1", 7);

        var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(10));
        run.Result.ShouldBe(RunResults.Error);
        h.Host.Find(Agent)!.LastRunFingerprint.ShouldBeNull();

        // When the 1-minute back-off timer fires, the agent retries with the same unread set (not SameUnread/Stuck).
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
        h.Runner.Last.ExitWith(0);
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.LastRunFingerprint == "fp-fail");
    }

    [Fact]
    public async Task Wake_failing_after_claim_resumes_claimed_card_on_next_wake()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var calls = 0;
        h.Api.ClaimFactory = _ => ++calls == 1
            ? new ClaimResponse([], null, "fp-claimed", new CurrentCard("BIM-35", "Card BIM-35", "doing", "Build it"), false, CardClaimed: true)
            : new ClaimResponse([], null, "fp-claimed", new CurrentCard("BIM-35", "Card BIM-35", "doing", "Build it"), false, CardClaimed: false);
        h.Api.StartSessionFailure = _ => new HttpRequestException("502 Bad Gateway");

        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Failed);
        h.Runner.Started.ShouldBeEmpty();

        h.Api.StartSessionFailure = null;
        var second = await h.Host.WakeAsync(Agent, "retry");
        second.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.Spec.StdIn!.ShouldContain("BIM-35");
    }

    [Fact]
    public async Task PendingWake_runs_after_failed_wake_or_detached_attached_run()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var claimGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failNextClaim = true;
        h.Api.AsyncClaimFactory = async _ =>
        {
            if (failNextClaim)
            {
                claimStarted.TrySetResult();
                await claimGate.Task.ConfigureAwait(false);
                throw new HttpRequestException("502");
            }
            return FakeServerApi.Batch("fp-ok", "BIM-1", 9);
        };

        var first = Task.Run(() => h.Host.WakeAsync(Agent, "push-1"));
        // CB-359: the first claim must be inside the factory (awaiting the gate) before the test flips
        // failNextClaim; waiting on Waking alone lets the claim run later and start instead of fail.
        await claimStarted.Task;
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking);
        (await h.Host.WakeAsync(Agent, "push-2")).Outcome.ShouldBe(WakeOutcome.Queued);

        failNextClaim = false;
        claimGate.SetResult();
        (await first).Outcome.ShouldBe(WakeOutcome.Failed);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.ExitWith(0);
        // CB-359: wait for the wake to settle (not just the run), so the attached wake is not queued behind a
        // still-Waking guard when DetachAsync fires it.
        await HostHarness.Eventually(() => !h.Host.Find(Agent)!.Running && !h.Host.Find(Agent)!.Waking);

        // Attached run: a queued wake during it fires when DetachAsync runs.
        var (_, _, runId) = await h.Host.AttachAsync(Agent);
        (await h.Host.WakeAsync(Agent, "push-during-attach")).Outcome.ShouldBe(WakeOutcome.Queued);
        h.Api.AsyncClaimFactory = null;
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-after-detach", "BIM-1", 10);
        await h.Host.DetachAsync(runId, 0);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
    }

    [Fact]
    public async Task Messages_that_arrive_during_the_start_are_one_run_with_all_three_in_its_prompt()
    {
        // CB-2642: wakes that come in while a wake is starting are queued in that wake, not started one by one.
        using var h = new HostHarness();
        h.AddAgent();
        var claimGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = async _ =>
        {
            claimStarted.TrySetResult();
            await claimGate.Task.ConfigureAwait(false);
            // Messages 21 to 23 reached the board while the wake was starting: this claim takes all three.
            return FakeServerApi.Batch("fp-start", "BIM-1", 21, 22, 23);
        };

        var first = Task.Run(() => h.Host.WakeAsync(Agent, "push-1"));
        await claimStarted.Task;
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking);
        (await h.Host.WakeAsync(Agent, "push-2")).Outcome.ShouldBe(WakeOutcome.Queued);
        (await h.Host.WakeAsync(Agent, "push-3")).Outcome.ShouldBe(WakeOutcome.Queued);
        (await h.Host.WakeAsync(Agent, "push-4")).Outcome.ShouldBe(WakeOutcome.Queued);
        h.Api.ClaimCalls.Count.ShouldBe(1, "the queued wakes do not claim while the start is going on");

        claimGate.SetResult();
        (await first).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        var prompt = h.Runner.Last.Spec.StdIn!;
        prompt.ShouldContain("Body 21");
        prompt.ShouldContain("Body 22");
        prompt.ShouldContain("Body 23");

        // The three queued wakes were one pending wake: it claims once more, after the run, and starts one run.
        // The next claim is set before the run ends, so the pending wake sees the message that came after the start.
        h.Api.AsyncClaimFactory = null;
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-after", "BIM-1", 41);
        h.Clock.Advance(TimeSpan.FromMinutes(2)); // a run under a minute is a fast failure and backs off
        h.Runner.Last.ExitWith(0);
        await HostHarness.Eventually(() => h.Api.Runs.Count == 1);
        h.Api.Runs[0].Report.MessageNumbers.ShouldBe([21L, 22L, 23L]);

        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
        h.Api.ClaimCalls.Count.ShouldBe(2);
        h.Runner.Last.Spec.StdIn!.ShouldContain("Body 41");

        // Nothing else was queued: when that run ends, no third claim and no third run.
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        h.Runner.Last.ExitWith(0);
        await HostHarness.Eventually(() => h.Api.Runs.Count == 2);
        await Task.Delay(50);
        h.Api.ClaimCalls.Count.ShouldBe(2);
        h.Runner.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Pause_during_the_start_stops_the_start_at_once_and_no_run_begins()
    {
        // CB-2642: STOP and pause act at once, also while a wake is starting (before its run exists).
        using var h = new HostHarness();
        h.AddAgent();
        var claimGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = async _ =>
        {
            claimStarted.TrySetResult();
            await claimGate.Task.ConfigureAwait(false);
            return FakeServerApi.Batch("fp-pause", "BIM-1", 51);
        };

        var first = Task.Run(() => h.Host.WakeAsync(Agent, "push"));
        await claimStarted.Task;
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking);
        h.Host.Pause(Agent).ShouldBeTrue();
        claimGate.SetResult();

        await first;
        await HostHarness.Eventually(() => !h.Host.Find(Agent)!.Waking);
        h.Runner.Started.ShouldBeEmpty("a pause during the start must not start a run");

        // The message claimed before the pause is kept: the resume runs it.
        h.Host.Find(Agent)!.ResumeInterrupted.ShouldBeTrue();
        h.Host.Resume(Agent).ShouldBeTrue();
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
    }

    [Fact]
    public async Task Stop_during_the_start_kills_the_start_at_once_and_no_run_begins()
    {
        // CB-2642: the console's STOP reaches a wake that is still starting, not only a run that exists.
        using var h = new HostHarness();
        h.AddAgent();
        var claimGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = async _ =>
        {
            claimStarted.TrySetResult();
            await claimGate.Task.ConfigureAwait(false);
            return FakeServerApi.Batch("fp-stop", "BIM-1", 61);
        };

        var first = Task.Run(() => h.Host.WakeAsync(Agent, "push"));
        await claimStarted.Task;
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking);
        h.Host.StopAgent(Agent, kill: true).ShouldBeTrue();
        claimGate.SetResult();

        await first;
        await HostHarness.Eventually(() => !h.Host.Find(Agent)!.Waking);
        h.Runner.Started.ShouldBeEmpty("a STOP during the start must not start a run");
        h.Host.Find(Agent)!.ResumeInterrupted.ShouldBeTrue();
    }

    [Fact]
    public async Task Interrupt_with_a_message_during_the_start_lets_that_start_run_with_the_message()
    {
        // CB-2642 review: an interrupt is not a STOP. Nothing runs yet, so the start goes on and the operator's message is in it.
        using var h = new HostHarness();
        h.AddAgent();
        var claimGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = async _ =>
        {
            claimStarted.TrySetResult();
            await claimGate.Task.ConfigureAwait(false);
            return FakeServerApi.Batch("fp-interrupt", "BIM-1", 81);
        };

        var first = Task.Run(() => h.Host.WakeAsync(Agent, "push"));
        await claimStarted.Task;
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking);
        h.Host.Interrupt(Agent, "Check the cache before the login form").ShouldBeTrue();
        claimGate.SetResult();

        (await first).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.Spec.StdIn!.ShouldContain("Check the cache before the login form");
        h.Host.Find(Agent)!.OperatorNote.ShouldBeNull();
    }

    [Fact]
    public async Task A_pause_from_the_board_during_the_start_starts_no_run_and_the_resume_runs_the_claimed_message()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var claimGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = async _ =>
        {
            claimStarted.TrySetResult();
            await claimGate.Task.ConfigureAwait(false);
            return FakeServerApi.Batch("fp-board-pause", "BIM-1", 91);
        };

        var first = Task.Run(() => h.Host.WakeAsync(Agent, "push"));
        await claimStarted.Task;
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking);
        h.Host.HandleControl(new PushEvent("control", Json.Parse($$"""{"kind":"pause","participantId":"{{pid}}"}""")));
        claimGate.SetResult();

        (await first).Outcome.ShouldBe(WakeOutcome.Paused);
        await HostHarness.Eventually(() => !h.Host.Find(Agent)!.Waking);
        h.Runner.Started.ShouldBeEmpty("a pause from the board during the start must not start a run");

        h.Host.HandleControl(new PushEvent("control", Json.Parse($$"""{"kind":"resume","participantId":"{{pid}}"}""")));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.Spec.StdIn!.ShouldContain("Body 91");
    }

    [Fact]
    public async Task An_operator_note_sent_during_a_start_survives_a_pause_and_reaches_the_next_run()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var claimGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = async _ =>
        {
            claimStarted.TrySetResult();
            await claimGate.Task.ConfigureAwait(false);
            return FakeServerApi.Batch("fp-note", "BIM-1", 92);
        };

        var first = Task.Run(() => h.Host.WakeAsync(Agent, "push"));
        await claimStarted.Task;
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking);
        (await h.Host.SendMessageAsync(Agent, "Check the cache first")).ShouldBeTrue();
        h.Host.Pause(Agent).ShouldBeTrue();
        claimGate.SetResult();

        (await first).Outcome.ShouldBe(WakeOutcome.Paused);
        h.Runner.Started.ShouldBeEmpty();
        h.Host.Find(Agent)!.OperatorNote.ShouldBe("Check the cache first");

        h.Host.Resume(Agent).ShouldBeTrue();
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.Spec.StdIn!.ShouldContain("Check the cache first");
        h.Host.Find(Agent)!.OperatorNote.ShouldBeNull();
    }
}
