using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Coord.Client.Tests;

/// <summary>
/// CB-494 (sop-v2/04 §3-4): the client supervisor. A supervised agent's wake claims as the supervisor; its card's run step
/// goes running for the turn and checking after it, each a fenced write; the lease is renewed while the run goes; a stale
/// fence drops the card (no turn, or the run is stopped); a card cut off at running is continued after a restart; the loop
/// claims only while the machine has room.
/// </summary>
public sealed class SupervisorLoopTests
{
    private const string Handle = "claude-web-1";

    private static HostHarness Supervised(Action<ClientConfig>? more = null) => new(c =>
    {
        c.Agents[Handle] = new AgentLocalConfig { Supervised = true };
        more?.Invoke(c);
    });

    private static ClaimResponse Claim(HostHarness h, string step, long fence = 3, bool claimed = true, string? supervisor = null, params long[] messages) =>
        FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), "BIM-1", messages) with
        {
            CurrentCard = new CurrentCard("BIM-1", "Card BIM-1", "In progress", null, fence, step, true,
                supervisor ?? h.Config.Current.DeviceId!.Value.ToString()),
            CardClaimed = claimed,
        };

    private static ServerApiException Fenced() => new(409, "fenced: stale fence");

    [Fact]
    public async Task A_supervised_wake_claims_as_the_supervisor_and_the_turn_goes_running_then_checking()
    {
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "running");

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        var request = h.Api.ClaimCalls.Single().Request;
        (request.ClaimCard, request.Supervised).ShouldBe((true, true));
        h.Api.RunStepCalls.ShouldBe([(Handle, "BIM-1", 3L, "running", "checking")]);
    }

    [Fact]
    public async Task The_next_turn_moves_a_checked_card_back_to_running_first()
    {
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "checking", fence: 5, claimed: false, messages: 7);

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        h.Api.RunStepCalls.ShouldBe([(Handle, "BIM-1", 5L, "checking", "running"), (Handle, "BIM-1", 5L, "running", "checking")]);
    }

    [Fact]
    public async Task A_stale_fence_before_the_turn_drops_the_card_and_starts_nothing()
    {
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "checking"); // the card alone; with messages: CardThatCannotStartTests (CB-4282)
        h.Api.RunStepFailure = _ => Fenced();

        var wake = await h.Host.WakeAsync(Handle, "test");

        wake.Outcome.ShouldBe(WakeOutcome.Fenced);
        h.Runner.Started.ShouldBeEmpty();
        h.Host.Agents.Single().Card.ShouldBeNull();
        h.Log.Snapshot(_ => true, 50).ShouldContain(e => e.Message.Contains("fenced: BIM-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_lease_is_renewed_while_the_run_goes_and_a_stale_fence_stops_the_run()
    {
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "running", fence: 4);
        var (wake, process) = await h.StartRunAsync();
        await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted >= 1); // CB-594: the 4-min timer is registered

        h.Clock.Advance(SupervisedDriver.DefaultHeartbeatEvery);
        await HostHarness.Eventually(() => h.Api.LeaseRenewals.Count == 1);
        h.Api.LeaseRenewals.Single().ShouldBe((Handle, "BIM-1", 4L));

        // CB-495: the beat carries the checkpoint (cli, session, worktree, tool calls).
        var checkpoint = h.Api.LeaseCheckpoints.Single().ShouldNotBeNull();
        checkpoint.Cli.ShouldBe("fake");
        checkpoint.SessionId.ShouldNotBeNullOrWhiteSpace();
        checkpoint.Worktree.ShouldBeNull();
        checkpoint.ToolCalls.ShouldBe(0);

        // The card was reaped and reclaimed elsewhere: the next beat is refused, the run stops (no zombie), and the card is dropped.
        h.Api.LeaseFailure = Fenced;
        h.Api.RunStepFailure = to => to == "checking" ? Fenced() : null;
        await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted >= 2); // CB-1333: the next beat is registered first
        h.Clock.Advance(SupervisedDriver.DefaultHeartbeatEvery);
        await HostHarness.Eventually(() => process.Killed);
        var run = await wake.Run!;

        run.Result.ShouldBe(RunResults.Killed);
        h.Api.RunStepCalls.ShouldBeEmpty();
        h.Host.Agents.Single().Card.ShouldBeNull();
    }

    [Fact]
    public async Task A_card_cut_off_at_running_is_continued_after_a_restart_but_only_by_a_supervised_agent_that_holds_it()
    {
        // The client was killed during the run: the card is still this supervisor's, at running, with nothing new.
        using (var h = Supervised())
        {
            h.AddAgent();
            h.Api.ClaimFactory = _ => Claim(h, "running", claimed: false);
            await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
            h.Api.RunStepCalls.ShouldBe([(Handle, "BIM-1", 3L, "running", "checking")]);
        }

        // Another device holds the claim: not this supervisor's card, nothing to continue.
        using (var h = Supervised())
        {
            h.AddAgent();
            h.Api.ClaimFactory = _ => Claim(h, "running", claimed: false, supervisor: Guid.NewGuid().ToString());
            (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.NothingNew);
        }

        // An agent the supervisor doesn't drive is not restarted for it either.
        using (var h = new HostHarness())
        {
            h.AddAgent();
            h.Api.ClaimFactory = _ => Claim(h, "running", claimed: false);
            (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.NothingNew);
            h.Api.ClaimCalls.Single().Request.Supervised.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task A_claim_that_is_not_this_supervisors_runs_as_before_with_no_step_writes()
    {
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "running", supervisor: Guid.NewGuid().ToString());

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        h.Api.RunStepCalls.ShouldBeEmpty();
        h.Api.LeaseRenewals.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_supervised_run_is_in_the_list_and_drops_its_task_token_at_its_end()
    {
        // CB-1969
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "running", fence: 4);
        h.Api.CardRuns = _ => new CardRunDto("BIM-1", "doing", "active", 4, "checking", h.Config.Current.DeviceId!.Value.ToString(), 0, 3, null);
        var (wake, process) = await h.StartRunAsync();
        h.Sessions.Active().Single().Kind.ShouldBe(Coordboard.Client.Connection.SessionKind.SupervisedClaim);

        process.ExitWith(0);
        await wake.Run!;

        h.Sessions.Active().ShouldBeEmpty();
        h.AgentTokens.EndedTasks.ShouldContain((Handle, "BIM-1"));
    }

    [Fact]
    public async Task Interrupts_are_counted_over_the_runs_of_a_card_and_kept_once_per_agent()
    {
        // CB-1969: before, one count per card stayed for good. The count must not end with the run: each interrupt ends one,
        // and only the count over the runs stops the third (CB-515).
        using var h = Supervised();
        h.Api.LeaseUrgent = true;
        var driver = h.Host.Driver;
        async Task<bool> InterruptedAsync(string card)
        {
            var interrupted = false;
            using var stop = new CancellationTokenSource();
            var beats = driver.LeaseLoopsStarted;
            var lease = driver.KeepLeaseAsync("BIM", Handle, new DrivenCard(card, 4), null, _ => { }, _ => interrupted = true, stop.Token);
            await HostHarness.Eventually(() => driver.LeaseLoopsStarted > beats);
            h.Clock.Advance(SupervisedDriver.DefaultHeartbeatEvery);
            await HostHarness.Eventually(() => lease.IsCompleted || driver.LeaseLoopsStarted > beats + 1); // ended, or waits for its next beat
            await stop.CancelAsync();
            await lease;
            return interrupted;
        }

        (await InterruptedAsync("BIM-1")).ShouldBeTrue();
        (await InterruptedAsync("BIM-1")).ShouldBeTrue();
        (await InterruptedAsync("BIM-1")).ShouldBeFalse("the third time the turn goes on");
        for (var card = 2; card < 30; card++) (await InterruptedAsync($"BIM-{card}")).ShouldBeTrue();
        driver.InterruptsKept.ShouldBe(1);
    }

    [Fact]
    public async Task An_urgent_message_stops_the_turn_gracefully_so_the_next_one_carries_it()
    {
        // CB-515: the heartbeat says an urgent message waits for the card; the client stops this turn (not a nudge) and
        // the next turn's claim delivers the message.
        using var h = Supervised();
        h.AddAgent();
        var claims = 0;
        h.Api.ClaimFactory = _ => Interlocked.Increment(ref claims) == 1
            ? Claim(h, "running", fence: 4)
            : Claim(h, "running", fence: 4, messages: 7);
        h.Api.CardRuns = _ => new CardRunDto("BIM-1", "doing", "active", 4, "checking", h.Config.Current.DeviceId!.Value.ToString(), 0, 3, null);
        var (wake, process) = await h.StartRunAsync();
        h.Api.LeaseUrgent = true;

        // CB-1333 (the CB-594 race): under full-suite load the lease loop may not have registered its beat yet, and an
        // advance before it moves time past nothing, so the beat never fires. Wait for the timer first.
        await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted >= 1);
        h.Clock.Advance(SupervisedDriver.DefaultHeartbeatEvery);
        await HostHarness.Eventually(() => process.Killed);

        var run = await wake.Run!;
        run.Result.ShouldBe(RunResults.Interrupted);
        h.Log.Snapshot(_ => true, 100).ShouldContain(e => e.Message.Contains("urgent message", StringComparison.Ordinal));
        // Not a nudge: the card is kept and goes back to running, not to nudging.
        h.Api.RunStepCalls.ShouldNotContain(c => c.To == "dropped");
        h.Api.RunStepCalls.ShouldContain(c => c.From == "checking" && c.To == "running");
        h.Api.RunStepCalls.ShouldNotContain(c => c.To == "nudging");

        // The next turn is forced by the interrupted card and starts with the message, not with a crash nudge.
        var (_, next) = await h.StartRunAsync();
        next.Spec.StdIn!.ShouldContain("Body 7");
        next.Spec.StdIn!.ShouldNotContain("## Nudge");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // CB-3068: a board that doesn't answer in time ends the call as cancelled; the lease loop goes on
    public async Task Two_failed_heartbeats_self_fence_the_client_and_stop_the_run(bool noAnswer)
    {
        // C8 (sop-v2/13): the board is down longer than two beats. The supervisor kills the agent before the lease can
        // run out, so no second supervisor can claim a card this run still works on.
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "running", fence: 4);
        var (wake, process) = await h.StartRunAsync();

        h.Api.LeaseFailure = () => noAnswer ? new TaskCanceledException("no answer in 60 s") : new HttpRequestException("board unreachable");
        await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted >= 1); // CB-594: the timer is registered first
        h.Clock.Advance(SupervisedDriver.DefaultHeartbeatEvery);
        await HostHarness.Eventually(() => h.Log.Snapshot(_ => true, 100).Any(e => e.Message.Contains("failed (1 of 2)", StringComparison.Ordinal)));
        process.Killed.ShouldBeFalse("one failed beat is not a self-fence");

        // The failure is logged before the loop registers its next delay: wait for that timer too (CB-594 review).
        await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted >= 2);
        h.Clock.Advance(SupervisedDriver.DefaultHeartbeatEvery);
        await HostHarness.Eventually(() => process.Killed);

        var run = await wake.Run!;
        run.Result.ShouldBe(RunResults.Killed);
        h.Log.Snapshot(_ => true, 100).ShouldContain(e => e.Message.Contains("self-fenced: BIM-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_short_board_outage_does_not_self_fence_and_the_lease_is_renewed_after_it()
    {
        // C9 (sop-v2/13): a 3-minute outage is shorter than one heartbeat, so nothing self-fences and the run goes on.
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "running", fence: 4);
        var (wake, process) = await h.StartRunAsync();

        h.Api.LeaseFailure = () => new HttpRequestException("board unreachable");
        await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted >= 1); // CB-594: do not advance before the timer is registered
        h.Clock.Advance(TimeSpan.FromMinutes(3));
        process.Killed.ShouldBeFalse();

        h.Api.LeaseFailure = null;
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await HostHarness.Eventually(() => h.Api.LeaseRenewals.Count == 1);
        process.Killed.ShouldBeFalse();
        h.Log.Snapshot(_ => true, 100).ShouldNotContain(e => e.Message.Contains("self-fenced", StringComparison.Ordinal));

        process.ExitWith(0);
        (await wake.Run!).Result.ShouldBe(RunResults.Ok);
    }

    [Fact]
    public async Task One_renewal_without_an_answer_does_not_end_the_renewing_and_a_good_one_starts_the_count_again()
    {
        // CB-3128: a time-out ends as cancelled although the turn goes on.
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => Claim(h, "running", fence: 4);
        var (wake, process) = await h.StartRunAsync();
        var noAnswer = new TaskCanceledException("no answer in 60 s");
        async Task BeatAsync(int nth, Exception? failure)
        {
            await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted >= nth); // CB-594: the timer is registered first
            h.Api.LeaseFailure = () => failure;
            h.Clock.Advance(SupervisedDriver.DefaultHeartbeatEvery);
            await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted > nth); // the beat is over, the next one waits
        }

        await BeatAsync(1, noAnswer);
        h.Api.LeaseRenewals.ShouldBeEmpty();
        await BeatAsync(2, null);
        h.Api.LeaseRenewals.Count.ShouldBe(1);
        await BeatAsync(3, noAnswer); // the first in a row again, not the second
        await BeatAsync(4, null);

        h.Api.LeaseRenewals.Count.ShouldBe(2);
        process.Killed.ShouldBeFalse();
        bool SaysEnded() => h.Log.Snapshot(_ => true, 100).Any(e => e.Message.Contains("its lease is no longer renewed", StringComparison.Ordinal));
        SaysEnded().ShouldBeFalse("the turn still goes on");

        process.ExitWith(0);
        (await wake.Run!).Result.ShouldBe(RunResults.Ok);
        await HostHarness.Eventually(SaysEnded);
    }

    [Fact]
    public void The_heartbeat_interval_times_the_failure_window_must_fit_inside_the_lease()
    {
        Should.NotThrow(() => SupervisedDriver.EnsureHeartbeatTiming(new ClientConfig()));
        Should.NotThrow(() => SupervisedDriver.EnsureHeartbeatTiming(new ClientConfig { HeartbeatEveryMinutes = 5, MaxHeartbeatFailures = 1 }));

        // 6 min x (2 + 1) = 18 min, past the 15-minute lease: refuse to start rather than lose a card.
        Should.Throw<InvalidOperationException>(() => SupervisedDriver.EnsureHeartbeatTiming(new ClientConfig { HeartbeatEveryMinutes = 6 }))
            .Message.ShouldContain("must be less than the lease");
        Should.Throw<InvalidOperationException>(() => SupervisedDriver.EnsureHeartbeatTiming(new ClientConfig { MaxHeartbeatFailures = 0 }));
    }

    [Fact]
    public void Max_concurrent_tasks_caps_the_machine_across_apps()
    {
        var config = new ConfigStore(null, new ClientConfig { MaxConcurrentTasks = 2 });
        var slots = new MachineSlots(config, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(HostHarness.Start));

        slots.TryAcquire("claude-code", out _, out _).ShouldBeTrue();
        slots.HasRoom().ShouldBeTrue();
        slots.TryAcquire("kilo-code", out _, out _).ShouldBeTrue();
        slots.HasRoom().ShouldBeFalse();
        slots.TryAcquire("codex", out _, out var why).ShouldBeFalse();
        why.ShouldContain("maxConcurrentTasks");

        slots.Release("claude-code");
        slots.HasRoom().ShouldBeTrue();
    }

    [Fact]
    public async Task A_pass_wakes_idle_supervised_agents_only_while_the_machine_has_room_and_skips_a_drained_project()
    {
        using var h = new HostHarness(c =>
        {
            c.MaxConcurrentTasks = 1;
            c.Agents["claude-web-1"] = new AgentLocalConfig { Supervised = true };
            c.Agents["claude-web-2"] = new AgentLocalConfig { Supervised = true };
        });
        h.AddAgent("claude-web-1");
        h.AddAgent("claude-web-2");
        h.AddAgent("claude-manual"); // not supervised: the loop never wakes it
        h.Api.ClaimFactory = _ => Claim(h, "running");
        var supervisor = new SupervisorState();
        await using var none = new ServiceCollection().BuildServiceProvider();
        var others = new Enrolments(none, h.Config, new ClientOverrides { RunWorker = false });
        var loop = new SupervisorLoop(h.Host, others, h.Slots, supervisor, h.Config, h.Clock, h.Log);

        supervisor.LocalDraining = true;
        (await loop.PassAsync()).ShouldBe(0);
        h.Api.ClaimCalls.ShouldBeEmpty();

        supervisor.LocalDraining = false;
        (await loop.PassAsync()).ShouldBe(1); // one slot: the first agent runs, the second waits for room
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Api.ClaimCalls.Select(c => c.Handle).ShouldBe(["claude-web-1"]);
        h.Host.IdleSupervised().ShouldBe(["claude-web-2"]);

        (await loop.PassAsync()).ShouldBe(0); // still no room
        h.Runner.Last.ExitWith(0);
        await HostHarness.Eventually(() => h.Host.IdleSupervised().Count == 2);
        (await loop.PassAsync()).ShouldBe(1);
        h.Api.ClaimCalls.Select(c => c.Handle).Distinct().ShouldBe(["claude-web-1", "claude-web-2"], ignoreOrder: true);
    }

    [Fact]
    public async Task CB3069_a_claim_that_got_no_answer_does_not_end_the_loop_and_a_real_stop_does()
    {
        using var h = Supervised();
        h.AddAgent();
        h.Api.ClaimFactory = _ => throw new TaskCanceledException("the board did not answer");
        await using var none = new ServiceCollection().BuildServiceProvider();
        using var loop = new SupervisorLoop(h.Host, new Enrolments(none, h.Config, new ClientOverrides { RunWorker = false }), h.Slots,
            new SupervisorState(), h.Config, h.Clock, h.Log);

        await loop.StartAsync(CancellationToken.None);
        for (var i = 0; i < 200 && h.Api.ClaimCalls.Count < 2; i++)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(20);
        }

        h.Api.ClaimCalls.Count.ShouldBeGreaterThanOrEqualTo(2, "the next pass asks again");
        loop.ExecuteTask!.IsCompleted.ShouldBeFalse("an ended loop stops the whole client");
        h.Log.Snapshot(_ => true, 50).ShouldContain(e => e.Message.Contains("the board did not answer", StringComparison.Ordinal));

        await loop.StopAsync(CancellationToken.None);
        loop.ExecuteTask.IsCompleted.ShouldBeTrue();
    }
}
