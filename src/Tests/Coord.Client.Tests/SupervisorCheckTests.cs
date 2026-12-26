using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-496 (sop-v2/04 §6.2-6.3, 07 §4; chaos C2, C4, C7): the supervisor's check step after each turn. It trusts only an ack
/// carrying the claim's fence; done goes to verifying, blocked blocks the card; no ack is a nudge (the next wake runs a nudge
/// turn) up to the card's max nudges, then blocked max_nudges; a nudge turn that loops, or makes no tool call and no commit,
/// is blocked no_progress.
/// </summary>
public sealed class SupervisorCheckTests
{
    private const string Handle = "claude-web-1";
    private const string Card = "BIM-1";
    private const long Fence = 4;

    private const string ToolCall = """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Read","input":{"file_path":"a.cs"}}]}}""";
    private const string ResultOnly = """{"type":"result","subtype":"success"}""";

    /// <summary>The card as the board keeps it: its run step and nudges move with every fenced run-step write the client makes.</summary>
    private sealed class BoardCard
    {
        public string Step { get; set; } = "running";
        public int Nudges { get; set; }
        public int MaxNudges { get; set; } = 3;
        public long Fence { get; set; } = SupervisorCheckTests.Fence;
        public AgentReportDto? Report { get; set; }
        public string? Checkpoint { get; set; }
        public bool Claimed { get; set; } = true;
    }

    private static (HostHarness H, BoardCard Board) Supervised(Action<ClientConfig>? more = null)
    {
        var h = new HostHarness(c =>
        {
            c.Agents[Handle] = new AgentLocalConfig { Supervised = true };
            more?.Invoke(c);
        });
        h.AddAgent();
        var board = new BoardCard();
        var device = h.Config.Current.DeviceId!.Value.ToString();
        h.Api.ClaimFactory = _ =>
        {
            var claimed = board.Claimed;
            board.Claimed = false;
            return FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), Card) with
            {
                CurrentCard = new CurrentCard(Card, "Card", "In progress", null, board.Fence, board.Step, true, device, Checkpoint: board.Checkpoint),
                CardClaimed = claimed,
            };
        };
        // Every fenced run-step write moves the board's card (sop-v2/02 §3.2): nudging -> running is a nudge, and each new
        // turn clears the agent's report.
        h.Api.RunStepFailure = to =>
        {
            if (board.Step == "nudging" && to == "running") board.Nudges++;
            if (to == "running") board.Report = null;
            board.Step = to;
            return null;
        };
        h.Api.CardRuns = key => key == Card
            ? new CardRunDto(Card, "doing", "active", board.Fence, board.Step, device, board.Nudges, board.MaxNudges, board.Report)
            : null;
        return (h, board);
    }

    private static Task<RunRecord> TurnAsync(HostHarness h, params string[] output) => h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Handle, output);

    [Fact]
    public async Task C2_no_ack_is_nudged_up_to_the_limit_then_blocked_max_nudges()
    {
        var (h, board) = Supervised();
        using var _ = h;

        await TurnAsync(h, ToolCall);                      // the claimed turn: no ack
        board.Step.ShouldBe("nudging");
        for (var nudge = 1; nudge <= 3; nudge++)
        {
            await TurnAsync(h, ToolCall);                  // a nudge turn that works but never acks
            board.Nudges.ShouldBe(nudge);
        }

        h.Runner.Started.Count.ShouldBe(4);                // 1 turn + 3 nudges
        h.Runner.Started[1].Spec.StdIn!.ShouldStartWith($"## Nudge: {Card}");
        h.Runner.Started[1].Spec.StdIn!.ShouldContain("not acknowledged yet");
        h.Api.Blocks.Single().Reason.ShouldStartWith(SupervisedDriver.MaxNudges);
        h.Api.Blocks.Single().Fence.ShouldBe(Fence);
        h.Host.Find(Handle)!.Card.ShouldBeNull();
    }

    [Fact]
    public async Task C4_a_loop_gets_exactly_one_nudge_then_is_blocked_no_progress()
    {
        var (h, board) = Supervised();
        using var _ = h;
        using var args = System.Text.Json.JsonDocument.Parse("""{"key":"BIM-1"}""");

        async Task LoopingTurnAsync()
        {
            var (wake, _) = await h.StartRunAsync(Handle);
            var runId = h.Host.Find(Handle)!.RunId!.Value;
            for (var i = 0; i < Coordboard.Client.Proxy.LoopDetector.Threshold; i++) h.Loops.Observe(runId, "task_update", args.RootElement);
            await wake.Run!;
        }

        await LoopingTurnAsync();
        board.Step.ShouldBe("nudging");                    // the first loop is a nudge (no ack, not yet a nudge turn)
        h.Runner.Started[^1].Spec.StdIn.ShouldNotBeNull();

        // A loop stopped within seconds counts as a fast failure: the agent backs off, and the wake scheduled for the end of
        // the back-off runs the nudge turn (a card at nudging is due).
        h.Clock.Advance(TimeSpan.FromHours(1));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
        var nudgeRun = h.Host.Find(Handle)!.RunId!.Value;
        for (var i = 0; i < Coordboard.Client.Proxy.LoopDetector.Threshold; i++) h.Loops.Observe(nudgeRun, "task_update", args.RootElement);
        await HostHarness.Eventually(() => h.Api.Blocks.Count == 1);  // the nudge turn looped again
        h.Runner.Started.Count.ShouldBe(2);
        board.Nudges.ShouldBe(1);
        h.Runner.Started[1].Spec.StdIn!.ShouldContain("repeated the same call");
        h.Api.Blocks.Single().Reason.ShouldStartWith(SupervisedDriver.NoProgress);
    }

    [Fact]
    public async Task A_nudge_turn_with_no_tool_call_and_no_commit_is_blocked_no_progress()
    {
        var (h, board) = Supervised();
        using var _ = h;

        await TurnAsync(h, ToolCall);
        board.Step.ShouldBe("nudging");
        await TurnAsync(h, ResultOnly);                    // the nudge turn does nothing

        h.Api.Blocks.Single().Reason.ShouldStartWith(SupervisedDriver.NoProgress);
    }

    [Fact]
    public async Task A_silent_nudge_turn_that_prints_nothing_at_all_is_blocked_no_progress_not_nudged_to_max_nudges()
    {
        // CB-1298: an app that exits at once printing nothing (chaos C4's fake agent, mode loop) left ToolCalls null, which
        // the no-progress rule read as "the app can't tell", so the card was nudged up to max_nudges instead.
        var (h, board) = Supervised();
        using var _ = h;

        await TurnAsync(h);                                // the claimed turn: no output, no ack
        board.Step.ShouldBe("nudging");
        await TurnAsync(h);                                // the nudge turn: no output again

        board.Nudges.ShouldBe(1);
        h.Runner.Started.Count.ShouldBe(2);
        var block = h.Api.Blocks.Single();
        block.Reason.ShouldStartWith(SupervisedDriver.NoProgress);
        block.Reason.ShouldContain("no tool calls and no commit");
    }

    [Theory]
    [InlineData("claude-stream-json", true)]
    [InlineData("kilo-json", true)]
    [InlineData("antigravity-stream-json", true)]
    [InlineData("codex-json", true)]
    [InlineData("text", false)]
    public void Only_apps_whose_output_shows_every_tool_call_start_a_run_at_zero_tool_calls(string parser, bool counts)
    {
        // CB-1298: for these a run that printed no tool call made none; for the others the count stays unknown (null) and the
        // no-progress guard relies on the loop detector and the commits.
        new TemplateAdapter("x", new AdapterConfig { Command = "x", Parser = parser }).CountsToolCalls.ShouldBe(counts);
        SupervisedDriver.NoProgressIn(new TurnFacts(false, counts ? 0 : null, "a", "a", 0, false, null)).ShouldBe(
            counts ? "the nudge turn made no tool calls and no commit" : null);
    }

    [Fact]
    public async Task An_ack_done_with_the_claims_fence_goes_to_verifying_and_an_ack_blocked_blocks_with_the_agents_reason()
    {
        var (h, board) = Supervised();
        using var _ = h;
        h.Api.RunStepFailure = to =>
        {
            board.Step = to;
            if (to == "checking") board.Report = new AgentReportDto("done", "built and tested", board.Fence, DateTimeOffset.UtcNow);
            return null;
        };

        await TurnAsync(h, ToolCall);
        board.Step.ShouldBe("verifying");
        h.Api.Blocks.ShouldBeEmpty();

        var (h2, board2) = Supervised();
        using var __ = h2;
        h2.Api.RunStepFailure = to =>
        {
            board2.Step = to;
            if (to == "checking") board2.Report = new AgentReportDto("blocked", "the API key is missing", board2.Fence, DateTimeOffset.UtcNow);
            return null;
        };

        await TurnAsync(h2, ToolCall);
        h2.Api.Blocks.Single().Reason.ShouldContain("the API key is missing");
        h2.Host.Find(Handle)!.Card.ShouldBeNull();
    }

    [Fact]
    public async Task C7_an_ack_from_an_older_fence_is_not_trusted()
    {
        var (h, board) = Supervised();
        using var _ = h;
        h.Api.RunStepFailure = to =>
        {
            board.Step = to;
            if (to == "checking") board.Report = new AgentReportDto("done", "from the earlier claim", board.Fence - 1, DateTimeOffset.UtcNow);
            return null;
        };

        await TurnAsync(h, ToolCall);
        board.Step.ShouldBe("nudging");                    // not verifying: the stale ack is ignored, the card is nudged
        h.Api.Blocks.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_card_that_moved_on_before_its_check_is_dropped_without_a_write()
    {
        var (h, board) = Supervised();
        using var _ = h;
        h.Api.CardRuns = key => new CardRunDto(Card, "doing", "active", board.Fence + 1, "running", "other", 0, 3, null);

        await TurnAsync(h, ToolCall);

        h.Api.RunStepCalls.ShouldBe([(Handle, Card, Fence, "running", "checking")]);
        h.Api.Blocks.ShouldBeEmpty();
        h.Host.Find(Handle)!.Card.ShouldBeNull();
    }

    [Fact]
    public async Task A_check_that_fails_keeps_the_card_at_checking_the_run_still_finishes_and_the_next_wake_checks_again()
    {
        // CB-496 review: a board error at the check (here a 503 reading the run) must not skip the run's end, and nothing
        // else wakes a card left at checking: the next wake checks it again, without a turn.
        var (h, board) = Supervised();
        using var _ = h;
        var reads = 0;
        var healthy = h.Api.CardRuns!;
        h.Api.CardRuns = key =>
        {
            reads++;
            if (reads == 2) throw new ServerApiException(503, "board busy"); // the first read is the look at the commands before the turn (CB-3067)
            return healthy(key);
        };

        var run = await TurnAsync(h, ToolCall);

        run.EndedAt.ShouldNotBeNull();                     // FinishRunAsync ran
        run.Result.ShouldBe(RunResults.Ok);
        h.Host.Find(Handle)!.Running.ShouldBeFalse();
        h.Host.Find(Handle)!.Card.ShouldNotBeNull();       // kept for the next wake
        board.Step.ShouldBe("checking");

        var wake = await h.Host.WakeAsync(Handle, "supervisor: looking for work");

        wake.Outcome.ShouldBe(WakeOutcome.NothingNew);     // a check, not a turn
        h.Runner.Started.Count.ShouldBe(1);
        reads.ShouldBe(3);
        board.Step.ShouldBe("nudging");                    // the re-check nudged it; the next wake runs the nudge turn
    }

    [Fact]
    public async Task A_block_the_board_refuses_keeps_the_card_and_the_run_still_finishes()
    {
        var (h, board) = Supervised();
        using var _ = h;
        h.Api.RunStepFailure = to =>
        {
            board.Step = to;
            if (to == "checking") board.Report = new AgentReportDto("blocked", "needs a key", board.Fence, DateTimeOffset.UtcNow);
            return null;
        };
        h.Api.BlockFailure = () => new ServerApiException(400, "BIM-1's type has no Blocked status");

        var run = await TurnAsync(h, ToolCall);

        run.EndedAt.ShouldNotBeNull();
        h.Host.Find(Handle)!.Card.ShouldNotBeNull();
        h.Log.Snapshot(e => e.Message.Contains("could not check BIM-1", StringComparison.Ordinal), 10).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task When_the_turn_cannot_reach_checking_no_check_runs_and_the_next_wake_continues_the_turn()
    {
        // CB-496 review: a non-409 failure moving to checking used to run the check anyway, which found the card still at
        // running and dropped it as "fenced". Now the card stays at running and the next wake continues the turn.
        var (h, board) = Supervised();
        using var _ = h;
        var reads = 0;
        var healthy = h.Api.CardRuns!;
        h.Api.CardRuns = key => { reads++; return healthy(key); };
        h.Api.RunStepFailure = to => to == "checking" ? new ServerApiException(503, "board busy") : null;

        await TurnAsync(h, ToolCall);

        reads.ShouldBe(1);                                 // only the look at the commands before the turn (CB-3067): no check ran
        board.Step.ShouldBe("running");
        h.Host.Find(Handle)!.Card.ShouldNotBeNull();
        h.Log.Snapshot(e => e.Message.StartsWith("fenced:", StringComparison.Ordinal), 10).ShouldBeEmpty();

        h.Api.RunStepFailure = to => { board.Step = to; return null; };
        await TurnAsync(h, ToolCall);                      // the interrupted turn is continued
        h.Runner.Started.Count.ShouldBe(2);
        board.Step.ShouldBe("nudging");
    }

    [Fact]
    public async Task C1_a_hung_run_is_stopped_as_stalled_at_the_idle_timeout_and_nudged_as_stalled()
    {
        // sop-v2/13 C1: FAKE_MODE=hang, IdleTimeout=30s -> killed at ~30s, nudged "stalled", then blocked no_progress.
        var (h, board) = Supervised(c => c.IdleTimeoutSeconds = 30);
        using var _ = h;
        var (wake, process) = await h.StartRunAsync(Handle);
        // A stall whose tail looks like a rate limit must still be a stall, not a provider release (CB-512 vs CB-497).
        process.Emit("429 rate limit reached");
        await Task.Delay(50);
        await AdvanceUntilAsync(h, wake.Run!, TimeSpan.FromSeconds(60));

        var run = await wake.Run!;
        process.Killed.ShouldBeTrue();
        run.Result.ShouldBe(RunResults.Stalled);
        board.Step.ShouldBe("nudging");
        h.Api.Releases.ShouldBeEmpty();
        h.Api.BreakerTrips.ShouldBeEmpty();

        // The nudge turn hangs too: the check blocks it no_progress (the idle watchdog stopped it again).
        var (nudged, hung) = await h.StartRunAsync(Handle);
        hung.Spec.StdIn!.ShouldContain("stalled");
        await AdvanceUntilAsync(h, nudged.Run!, TimeSpan.FromSeconds(60));
        h.Api.Blocks.Single().Reason.ShouldStartWith(SupervisedDriver.NoProgress);
    }

    [Fact]
    public async Task A_silent_run_that_waits_for_its_background_command_is_not_stalled()
    {
        var (h, _) = Supervised(c => c.IdleTimeoutSeconds = 30);
        using var harness = h;
        var (wake, process) = await h.StartRunAsync(Handle);
        process.Emit("""{"type":"system","subtype":"background_tasks_changed","tasks":[{"task_id":"b1","description":"Queued gate run"}]}""");
        process.Emit("""{"type":"result","subtype":"success","result":"waiting"}""");
        await HostHarness.Eventually(() => h.Host.Find(Handle)!.Activity.Waits);

        await AdvanceUntilAsync(h, wake.Run!, TimeSpan.FromSeconds(120));
        process.Killed.ShouldBeFalse("it has only waited (CB-2351)");

        process.Emit("""{"type":"assistant","message":{"content":[]}}""");
        await HostHarness.Eventually(() => !h.Host.Find(Handle)!.Activity.Waits);
        await AdvanceUntilAsync(h, wake.Run!, TimeSpan.FromSeconds(90));
        (await wake.Run!).Result.ShouldBe(RunResults.Stalled, "a silent turn still is");
    }

    /// <summary>CB-497: advance the fake clock a second at a time so the idle watchdog's delay is registered and fires.</summary>
    private static async Task AdvanceUntilAsync(HostHarness h, Task run, TimeSpan total)
    {
        for (var i = 0; i < total.TotalSeconds + 2 && !run.IsCompleted; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task C3_a_crashed_run_is_nudged_with_the_stderr_tail()
    {
        // sop-v2/13 C3: FAKE_MODE=crash -> the nudge names the crash and carries the tail the CLI printed.
        var (h, board) = Supervised();
        using var _ = h;
        var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(10), Handle, ToolCall);
        run.Result.ShouldBe(RunResults.Error);
        board.Step.ShouldBe("nudging");

        // A crash is a fast failure: the agent backs off, and the wake it schedules runs the nudge turn.
        h.Clock.Advance(TimeSpan.FromHours(1));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
        var nudge = h.Runner.Started[1].Spec.StdIn!;
        nudge.ShouldContain("crashed (exit code 1)");
        nudge.ShouldContain("tool_use"); // the tail the CLI printed
    }

    [Fact]
    public async Task A_nudge_resumes_the_same_session_unless_the_agent_app_changed()
    {
        // CB-497: the same CLI resumes the session; a different CLI starts fresh with the hand-over notes.
        var (h, board) = Supervised();
        using var _ = h;
        await TurnAsync(h, ToolCall);                          // no ack: the card is at nudging

        board.Checkpoint = """{"cli":"fake"}""";
        // CB-1298: each nudge turn makes a tool call, or a silent one is blocked no_progress before the next turn.
        var same = await h.RunOnceAsync(0, TimeSpan.FromSeconds(10), Handle, ToolCall);
        same.FreshSession.ShouldBeFalse();

        board.Checkpoint = """{"cli":"kilo"}""";
        var changed = await h.RunOnceAsync(0, TimeSpan.FromSeconds(10), Handle, ToolCall);
        changed.FreshSession.ShouldBeTrue();
        h.Api.Sessions[^1].Session.HandoverNote.ShouldNotBeNull().ShouldContain("agent app changed");
    }

    [Fact]
    public void The_nudge_prompt_says_why_the_last_turn_did_not_ack()
    {
        SupervisedDriver.NudgePromptFor("X-1", new TurnFacts(false, 3, "a", "b", 0, true, null)).ShouldContain("time box");
        SupervisedDriver.NudgePromptFor("X-1", new TurnFacts(false, 3, "a", "b", 2, false, "boom")).ShouldContain("crashed (exit code 2)");
        SupervisedDriver.NudgePromptFor("X-1", new TurnFacts(false, 3, "a", "b", 0, false, null)).ShouldContain("board_ack");
        SupervisedDriver.NoProgressIn(new TurnFacts(false, null, "a", "a", 0, false, null)).ShouldBeNull();      // app shows no tool calls
        SupervisedDriver.NoProgressIn(new TurnFacts(false, 0, "a", "b", 0, false, null)).ShouldBeNull();         // a new commit
        SupervisedDriver.NoProgressIn(new TurnFacts(false, 0, "a", "a", 0, false, null)).ShouldNotBeNull();
        SupervisedDriver.NoProgressIn(new TurnFacts(true, 9, "a", "b", 0, false, null)).ShouldNotBeNull();
    }

    [Fact]
    public void Each_nudge_cause_gets_its_own_prompt()
    {
        // CB-497: stalled, time box, crash with the stderr tail, verify failed with the gate output, and no ack.
        var stalled = SupervisedDriver.NudgePromptFor("X-1", new TurnFacts(false, 3, "a", "b", 0, false, null, Stalled: true));
        stalled.ShouldContain("stalled");
        stalled.ShouldContain("idle timeout");
        SupervisedDriver.NoProgressIn(new TurnFacts(false, 3, "a", "b", 0, false, null, Stalled: true))
            .ShouldNotBeNull().ShouldContain("stalled");

        SupervisedDriver.NudgePromptFor("X-1", new TurnFacts(false, 3, "a", "b", 0, true, null)).ShouldContain("time box");

        var crashed = SupervisedDriver.NudgePromptFor("X-1", new TurnFacts(false, 3, "a", "b", 2, false, "panicked: no such file"));
        crashed.ShouldContain("crashed (exit code 2)");
        crashed.ShouldContain("panicked: no such file");

        var gate = SupervisedDriver.NudgePromptFor("X-1", new TurnFacts(false, 3, "a", "b", 0, false, null, GateOutput: "test Foo failed: expected 1, got 2"));
        gate.ShouldContain("verify step failed");
        gate.ShouldContain("test Foo failed: expected 1, got 2");

        var noAck = SupervisedDriver.NudgePromptFor("X-1", new TurnFacts(false, 3, "a", "b", 0, false, null));
        noAck.ShouldContain("not acknowledged");
        noAck.ShouldContain("board_ack");
    }
}


