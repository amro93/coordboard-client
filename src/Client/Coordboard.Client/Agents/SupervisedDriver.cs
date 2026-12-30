using System.Collections.Concurrent;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>CB-494: a card the supervisor drives in this run: its key and the fence it holds.</summary>
public sealed record DrivenCard(string Key, long Fence);

/// <summary>
/// CB-496: what the supervisor saw of a turn that just ended: whether the loop detector stopped it, how many tool calls it
/// made (null when the app's output doesn't show them), the commit before and after it, and how it ended.
/// </summary>
public sealed record TurnFacts(bool Looped, int? ToolCalls, string? HeadBefore, string? HeadAfter, int? ExitCode, bool TimedOut, string? ErrorTail,
    bool Stalled = false, string? GateOutput = null, bool Interrupted = false);

/// <summary>CB-496 review: where the end of a turn left the card.</summary>
public enum AfterTurn
{
    /// <summary>The card is at <c>checking</c>: the check step runs now.</summary>
    Checking,

    /// <summary>The board refused the fence (the card left this supervisor during the run): the card is dropped.</summary>
    Fenced,

    /// <summary>The write failed for another reason: the card stays at running, and the next wake continues the turn.</summary>
    Failed,
}

/// <summary>CB-496: where the check step left the card.</summary>
public enum CheckOutcome
{
    /// <summary>The agent acked done (with the claim's fence): the card goes to verifying (CB-497 verifies it).</summary>
    Verifying,

    /// <summary>No ack yet: the card goes to nudging, and the next wake runs a nudge turn with <see cref="CheckResult.NudgePrompt"/>.</summary>
    Nudged,

    /// <summary>The card was blocked: the agent said so, it used its nudges, or a nudge made no progress.</summary>
    Blocked,

    /// <summary>The board refused the fence, or the card is no longer this agent's: the card is dropped.</summary>
    Fenced,

    /// <summary>
    /// CB-496 review: the check could not run (the board was unreachable, or answered with an error other than 409): the
    /// card stays at <c>checking</c>, and the next wake checks it again.
    /// </summary>
    Unchecked,
    /// <summary>CB-515: the turn was stopped to deliver an urgent card message; not a nudge (the card goes back to running).</summary>
    Interrupted,
}

/// <summary>CB-496: the check step's outcome, the block reason or the next nudge's prompt.</summary>
public sealed record CheckResult(CheckOutcome Outcome, string? Reason = null, string? NudgePrompt = null);

/// <summary>CB-3129: why a card's lease is no longer renewed.</summary>
public enum LeaseEnd
{
    /// <summary>What the lease was kept for has ended.</summary>
    Ended,

    /// <summary>The board refused the fence: the card is no longer this supervisor's.</summary>
    Fenced,

    /// <summary>Too many renewals failed in a row.</summary>
    SelfFenced,

    /// <summary>An urgent message stops the turn.</summary>
    Interrupted,
}

/// <summary>What the supervisor did before a turn of a supervised agent.</summary>
public enum TurnStart
{
    /// <summary>Not a card this supervisor drives (no card, a held review, or a claim that is not supervised): the run goes as before.</summary>
    NotDriven,

    /// <summary>The card's run step is <c>running</c> under this supervisor's fence: the turn goes.</summary>
    Driven,

    /// <summary>The board refused the fence (the card was reaped, reclaimed or released): the card is dropped, no turn.</summary>
    Fenced,

    /// <summary>
    /// CB-3067: the card has a command the owner of this computer did not allow (or its commands changed during the run):
    /// the card was blocked with the reason, no turn and no command.
    /// </summary>
    Blocked,

    /// <summary>CB-3340: the card still needs an approved plan, which a supervised run can't write: it was given back, no turn.</summary>
    NeedsPlan,
}

/// <summary>
/// CB-494 (sop-v2/04 §3-4): the client supervisor's per-card driver. The board is the state: the card's fence, lease and run
/// step say where the card is, so a restarted client continues from the run step it reads. Every change is one fenced write:
/// before a turn the run step goes to <c>running</c> (from <c>checking</c>, <c>nudging</c> or <c>verifying</c>); while the
/// turn runs the lease is renewed every <see cref="HeartbeatEvery"/> with the checkpoint, and after
/// <see cref="ClientConfig.MaxHeartbeatFailures"/> failed renewals the client self-fences (kills the run) before the
/// lease can run out; after it the run step goes to <c>checking</c>. A 409
/// (a stale fence: the card was reaped and reclaimed, or someone else holds it) drops the card: the run is stopped and
/// nothing else is written for it. The check, nudge and verify steps come with CB-496.
/// </summary>
public sealed class SupervisedDriver(IServerApi api, ConfigStore config, ActivityLog log, TimeProvider clock,
    SupervisorMetrics? metrics = null, SupervisorAlertEvents? alertEvents = null, CardCommandLedger? commands = null)
{
    /// <summary>CB-3067: the commands each run started with, and what was refused here.</summary>
    public CardCommandLedger Commands { get; } = commands ?? new CardCommandLedger();

    private readonly SupervisorAlertEvents _alertEvents = alertEvents ?? new SupervisorAlertEvents(clock);
    private SupervisorMetrics? _metrics = metrics;
    private SupervisorMetrics Metrics => _metrics ??= new SupervisorMetrics(_alertEvents);
    /// <summary>Lease renewal (decisions doc: heartbeat 4 min, TTL 15 min, so two missed beats still hold the lease).</summary>
    public static readonly TimeSpan DefaultHeartbeatEvery = TimeSpan.FromMinutes(4);

    /// <summary>The board's claim lease (ClaimFence.LeaseTtl, sop-v2/15): the client mirrors it for the startup timing check.</summary>
    public static readonly TimeSpan LeaseTtl = TimeSpan.FromMinutes(15);

    public const string Running = "running";
    public const string Checking = "checking";
    public const string Nudging = "nudging";
    public const string Verifying = "verifying";

    /// <summary>CB-496: the block reasons the check step gives (sop-v2/07 §4), first in the board's "blocked: ..." note.</summary>
    public const string MaxNudges = "max_nudges";
    public const string NoProgress = "no_progress";

    /// <summary>CB-3340: the kind and the reason of a card given back because its plan is not approved yet.</summary>
    public const string NeedsPlan = "needs_plan";
    public const string NeedsPlanReason =
        "it needs an approved plan before any code, and a supervised run can't write one. A person or an agent in assist mode can take it";

    /// <summary>How long an older board keeps such a card from the next claim, so it is not handed over at every wake.</summary>
    public static readonly TimeSpan NeedsPlanPause = TimeSpan.FromHours(4);

    private int _leaseLoopsStarted;
    // CB-515: a run interrupted for a still-pending urgent message twice; the third time it continues instead of looping.
    // CB-1969: per agent, for the card it is on, so it grows with the agents and not with the cards. It must outlive the run:
    // the interrupt ends the run, and only the count over the runs stops the third one.
    private readonly ConcurrentDictionary<string, (string Card, int Times)> _urgentInterrupts = new(StringComparer.Ordinal);

    internal int InterruptsKept => _urgentInterrupts.Count;

    /// <summary>
    /// CB-594: how many heartbeat loops have registered their first delay. A test must wait for it before advancing the
    /// fake clock, or the delay can be registered after the advance and the beat never fires at the expected time.
    /// </summary>
    public int LeaseLoopsStarted => Volatile.Read(ref _leaseLoopsStarted);

    /// <summary>
    /// CB-513: test-only, the chaos suite's heartbeat in seconds (the config is whole minutes). Never set in production;
    /// the suite keeps heartbeat x (failures + 1) under the lease, as <see cref="EnsureHeartbeatTiming"/> does.
    /// </summary>
    internal static TimeSpan? HeartbeatEveryForTests { get; set; }

    /// <summary>CB-495: the configured heartbeat, defaulting to <see cref="DefaultHeartbeatEvery"/> when the config is unset.</summary>
    public TimeSpan HeartbeatEvery => HeartbeatEveryForTests ??
        TimeSpan.FromMinutes(config.Current.HeartbeatEveryMinutes > 0 ? config.Current.HeartbeatEveryMinutes : DefaultHeartbeatEvery.TotalMinutes);

    /// <summary>
    /// CB-495 (sop-v2/15 §5): the self-fence must fire before the lease can run out. Every beat extends the lease to
    /// now + TTL; after <see cref="ClientConfig.MaxHeartbeatFailures"/> failed beats the client kills the agent, so the
    /// window it needs is <c>HeartbeatEvery x (MaxHeartbeatFailures + 1)</c> (the last good beat's TTL plus one more beat).
    /// Refuses a config that leaves no margin instead of running a card into a double-claim.
    /// </summary>
    public static void EnsureHeartbeatTiming(ClientConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (cfg.HeartbeatEveryMinutes <= 0)
            throw new InvalidOperationException($"heartbeatEveryMinutes must be positive (got {cfg.HeartbeatEveryMinutes})");
        if (cfg.MaxHeartbeatFailures <= 0)
            throw new InvalidOperationException($"maxHeartbeatFailures must be at least 1 (got {cfg.MaxHeartbeatFailures})");
        var every = TimeSpan.FromMinutes(cfg.HeartbeatEveryMinutes);
        var window = every * (cfg.MaxHeartbeatFailures + 1);
        if (window >= LeaseTtl)
            throw new InvalidOperationException(
                $"heartbeatEveryMinutes x (maxHeartbeatFailures + 1) must be less than the lease: " +
                $"{cfg.HeartbeatEveryMinutes} min x ({cfg.MaxHeartbeatFailures} + 1) = {window.TotalMinutes:0} min, lease {LeaseTtl.TotalMinutes:0} min");
    }

    /// <summary>Whether the client supervisor drives this agent (agents.&lt;handle&gt;.supervised).</summary>
    public bool IsSupervised(string handle) =>
        config.Current.Agents.TryGetValue(handle, out var local) && local.Supervised && !local.IsAttachedOnly;

    /// <summary>Whether the card is a supervised claim of this device (the supervisor id is the device id).</summary>
    public bool IsMine(CurrentCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return card is { Supervised: true, Fence: not null, RunStep: not null }
               && config.Current.DeviceId is { } device
               && Guid.TryParse(card.SupervisorId, out var sup) && sup == device;
    }

    /// <summary>
    /// A card this supervisor still holds at <c>running</c> while no run of the agent goes: the run was cut off (the client
    /// was killed or restarted), so the supervisor continues it (crash recovery, sop-v2/04 §8).
    /// </summary>
    public bool IsInterrupted(CurrentCard? card) => card is not null && IsMine(card) && card.RunStep == Running;

    /// <summary>CB-496: a card this supervisor drives that its check step put at <c>nudging</c>: the next wake runs the nudge turn.</summary>
    public bool IsNudging(CurrentCard? card) => card is not null && IsMine(card) && card.RunStep == Nudging;

    /// <summary>
    /// CB-496 (sop-v2/04 §6.2-6.3): the check step after a turn. Reads the card fresh from its board and trusts only an ack
    /// carrying the claim's fence: done goes to verifying, blocked blocks the card with the agent's reason. With no ack, a
    /// card nudged <c>MaxNudges</c> times is blocked (max_nudges); a turn that was itself a nudge and made no progress (the
    /// loop detector stopped it, or it made no tool calls and no commit) is blocked (no_progress); otherwise the card goes
    /// to nudging with the prompt for the next turn. A 409, a moved claim or a card no longer this agent's drops the card.
    /// </summary>
    public async Task<CheckResult> CheckAsync(string project, string handle, DrivenCard card, TurnFacts facts, CancellationToken ct, string? workDir = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(facts);
        try
        {
            var run = await api.GetCardRunAsync(BoardBearer.Device, project, handle, card.Key, ct).ConfigureAwait(false);
            if (run is null || run.Fence != card.Fence || run.RunStep != Checking)
            {
                log.Write(LogKinds.Wake, handle, $"fenced: {card.Key} (fence {card.Fence}) moved on before its check ({run?.RunStep ?? "gone"}); dropped");
                return new CheckResult(CheckOutcome.Fenced);
            }

            var report = run.AgentReport is { } r && r.Fence == run.Fence ? r : null;
            if (report?.Status == "done")
            {
                // CB-510 (sop-v2/08 §1): verify in the agent's worktree before the claim can reach verifying.
                // CB-3067: the settings are read now, so a yes taken back during the turn counts.
                var (failure, lease) = await RunGatesAsync(project, handle, card, run.Spec, workDir, ct).ConfigureAwait(false);
                if (lease == LeaseEnd.Fenced) return new CheckResult(CheckOutcome.Fenced);
                if (lease == LeaseEnd.SelfFenced)
                    return new CheckResult(CheckOutcome.Unchecked, "the lease could not be renewed during the check");
                if (failure is { Fatal: true })
                {
                    if (failure.Refusal is not null) NoteRefused(project, handle, card.Key, run.Spec, failure.Refusal);
                    // CB-681: the secrets gate is the security alert R9; the fatal block itself is unchanged.
                    if (failure.Gate == "secrets") _alertEvents.SecretFound();
                    return await BlockAsync(project, handle, card, $"verify {failure.Gate}: {failure.Output}", ct).ConfigureAwait(false);
                }
                if (failure is not null)
                {
                    await AdvanceAsync(project, handle, card, Checking, Nudging, ct).ConfigureAwait(false);
                    return new CheckResult(CheckOutcome.Nudged, NudgePrompt: NudgePromptFor(card.Key, facts with { GateOutput = $"{failure.Gate}\n{failure.Output}" }));
                }
                await AdvanceAsync(project, handle, card, Checking, Verifying, ct).ConfigureAwait(false);
                return new CheckResult(CheckOutcome.Verifying, report.Summary);
            }

            if (report?.Status == "blocked")
            {
                var why = string.IsNullOrWhiteSpace(report.Summary) ? "the agent reported it is blocked" : $"the agent reported: {report.Summary}";
                return await BlockAsync(project, handle, card, why, ct).ConfigureAwait(false);
            }

            if (facts.Interrupted)
            {
                // CB-515: the supervisor stopped this turn to deliver an urgent card message. It is not a nudge: no
                // count, no nudge prompt; the card goes back to running so the next wake is a normal turn whose claim
                // carries the message (and starts with it, not with a crash nudge).
                await AdvanceAsync(project, handle, card, Checking, Running, ct).ConfigureAwait(false);
                return new CheckResult(CheckOutcome.Interrupted);
            }

            if (run.Nudges >= run.MaxNudges)
            {
                return await BlockAsync(project, handle, card, $"{MaxNudges}: no ack after {run.Nudges} nudges", ct).ConfigureAwait(false);
            }

            if (run.Nudges > 0 && NoProgressIn(facts) is { } stall)
            {
                return await BlockAsync(project, handle, card, $"{NoProgress}: {stall}", ct).ConfigureAwait(false);
            }

            await AdvanceAsync(project, handle, card, Checking, Nudging, ct).ConfigureAwait(false);
            return new CheckResult(CheckOutcome.Nudged, NudgePrompt: NudgePromptFor(card.Key, facts));
        }
        catch (ServerApiException e) when (e.Status == 409)
        {
            Metrics.FenceRejected(project, "check");
            log.Write(LogKinds.Wake, handle, $"fenced: {card.Key} (fence {card.Fence}) left this supervisor at its check; dropped ({e.Message})");
            return new CheckResult(CheckOutcome.Fenced);
        }
        catch (Exception e) when (!Cancelled(e, ct))
        {
            // CB-496 review: never let the check end the run early; the card stays at checking and the next wake checks it again.
            log.Write(LogKinds.Error, handle, $"could not check {card.Key} (fence {card.Fence}): {e.Message}; it stays at checking for the next wake");
            return new CheckResult(CheckOutcome.Unchecked, e.Message);
        }
    }

    /// <summary>
    /// CB-3129: the gates, with the card's lease renewed at once and at every beat until they have ended, so the board does
    /// not take a finished card back while its commands run. When the lease is lost, the command that runs is stopped and
    /// what the gates said does not count. The renewing has ended when this returns: nothing renews during the write after it.
    /// </summary>
    private async Task<(GateFailure? Failure, LeaseEnd Lease)> RunGatesAsync(string project, string handle, DrivenCard card, string? spec, string? workDir, CancellationToken ct)
    {
        using var gates = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lease = KeepLeaseAsync(project, handle, card, checkpoint: null, _ => gates.Cancel(), interrupt: null, ended.Token, "the check", renewNow: true);
        GateFailure? failure;
        LeaseEnd end;
        try
        {
            failure = await VerifyGates.RunAsync(spec, workDir,
                new CommandCheck(config.Current, card.Key, Commands.StartOf(project, card.Key, card.Fence)), gates.Token, clock).ConfigureAwait(false);
        }
        finally
        {
            await ended.CancelAsync().ConfigureAwait(false);
            end = await lease.ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested(); // the client stops: commands cut off by it say nothing about the card
        return (failure, end);
    }

    /// <summary>
    /// CB-496 review: a card this supervisor drives left at <c>checking</c> (its check could not run, or the client stopped
    /// between the turn and the check): the next wake checks it again instead of starting a turn.
    /// </summary>
    public bool IsUnchecked(CurrentCard? card) => card is not null && IsMine(card) && card.RunStep == Checking;

    /// <summary>CB-496 (sop-v2/04 §6.3): why a nudge turn made no progress, or null when it did.</summary>
    public static string? NoProgressIn(TurnFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Stalled) return "the nudge turn stalled too (no output for the idle timeout)";
        if (facts.Looped) return "the loop detector stopped the nudge turn (the same call over and over)";
        return facts.ToolCalls == 0 && facts.HeadBefore == facts.HeadAfter
            ? "the nudge turn made no tool calls and no commit"
            : null;
    }

    /// <summary>CB-496/CB-497 (sop-v2/04 §6.3): the nudge turn's prompt, by how the last turn ended.</summary>
    public static string NudgePromptFor(string cardKey, TurnFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var ack = "When it is done, call board_ack with outcome \"done\" and a one-line summary; if you can't finish, call board_ack with " +
                  "outcome \"blocked\" and the exact reason (no MCP: coordboard-client board-ack --outcome done|blocked --summary \"...\").";
        // CB-497: each cause names itself; stalled before the time box (a hung CLI is stopped by the idle watchdog first).
        if (facts.Stalled)
            return $"## Nudge: {cardKey}\nYour last turn on {cardKey} stalled: it printed nothing for the idle timeout and was stopped. " +
                   $"Take a smaller step (one command at a time) and say if you are stuck. {ack}";
        if (facts.TimedOut) return $"## Nudge: {cardKey}\nYour last turn on {cardKey} hit the time box. Commit what works, then continue. {ack}";
        if (facts.GateOutput is { Length: > 0 } gate)
            return $"## Nudge: {cardKey}\nThe verify step failed on {cardKey}:\n{GateExcerpt(gate)}\nFix what the gate reports, then continue. {ack}";
        if (facts.Looped) return $"## Nudge: {cardKey}\nYour last turn on {cardKey} repeated the same call and was stopped. Take a different approach. {ack}";
        if (facts.ExitCode is { } code && code != 0)
        {
            var tail = string.IsNullOrWhiteSpace(facts.ErrorTail) ? "" : $"\n{facts.ErrorTail}\n";
            return $"## Nudge: {cardKey}\nYour last turn on {cardKey} crashed (exit code {code}).{tail}Check git status and continue. {ack}";
        }

        return $"## Nudge: {cardKey}\n{cardKey} is not acknowledged yet. Finish it. {ack}";
    }

    /// <summary>CB-497: the gate's output, capped so a huge failure log cannot flood the prompt.</summary>
    private static string GateExcerpt(string gate) => gate.Length <= 2000 ? gate : gate[..2000].TrimEnd() + "\n…";

    private async Task<CheckResult> BlockAsync(string project, string handle, DrivenCard card, string reason, CancellationToken ct)
    {
        await api.BlockCardAsync(BoardBearer.Device, project, handle, card.Key, card.Fence, reason, ct).ConfigureAwait(false);
        _alertEvents.CardBlocked(card.Key); // CB-681: the blocked pile-up alert
        log.Write(LogKinds.Wake, handle, $"{card.Key}: blocked ({reason})");
        return new CheckResult(CheckOutcome.Blocked, reason);
    }

    /// <summary>Moves the card to <c>running</c> for the turn (a fenced write), or says why the turn must not go.</summary>
    public async Task<(TurnStart Outcome, DrivenCard? Card)> BeforeTurnAsync(string project, string handle, CurrentCard card, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (!IsMine(card))
        {
            return (TurnStart.NotDriven, null);
        }

        var driven = new DrivenCard(card.Key, card.Fence!.Value);
        // CB-3340: today's board gives a supervised agent no such card; an older one does, or the card got the label during the run.
        if (card.PlanRequired)
        {
            await ReleaseForErrorAsync(project, handle, driven, NeedsPlan, clock.GetUtcNow() + NeedsPlanPause, NeedsPlanReason, ct).ConfigureAwait(false);
            return (TurnStart.NeedsPlan, null);
        }

        try
        {
            // CB-3067: before the agent starts. A card that can't finish here costs no agent run.
            if (await RefuseCommandsAsync(project, handle, driven, ct).ConfigureAwait(false)) return (TurnStart.Blocked, null);
            if (card.RunStep == Running)
            {
                return (TurnStart.Driven, driven);
            }

            await AdvanceAsync(project, handle, driven, card.RunStep!, Running, ct).ConfigureAwait(false);
            return (TurnStart.Driven, driven);
        }
        catch (ServerApiException e) when (e.Status == 409)
        {
            Metrics.FenceRejected(project, "turn");
            log.Write(LogKinds.Wake, handle, $"fenced: {card.Key} (fence {driven.Fence}) is no longer this supervisor's; dropped, no turn ({e.Message})");
            return (TurnStart.Fenced, null);
        }
    }

    /// <summary>
    /// CB-3067: reads the card's commands from the board and compares them with the list the owner of this computer allowed.
    /// The first turn under a fence remembers them; a later turn, also after a restart, must find the same ones. True: the card
    /// was blocked, with the command, the computer and what its owner types to allow it.
    /// </summary>
    private async Task<bool> RefuseCommandsAsync(string project, string handle, DrivenCard card, CancellationToken ct)
    {
        CardRunDto? run;
        try
        {
            run = await api.GetCardRunAsync(BoardBearer.Device, project, handle, card.Key, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (!Cancelled(e, ct) && e is not ServerApiException { Status: 409 })
        {
            // The board can't be read now. The turn goes on: this early look only saves an agent run. The check that counts
            // is made before any command starts, and without a start held here the allowed list alone decides there.
            log.Write(LogKinds.Error, handle, $"{card.Key}: its commands could not be read before the turn ({e.Message}); they are checked before any of them runs");
            return false;
        }

        if (run is null || run.Fence != card.Fence) return false; // not this claim's any more: the fenced write below says so
        var list = CardCommands.OfSpec(run.Spec);
        var refusal = CardCommands.Check(config.Current, card.Key, list, Commands.StartOf(project, card.Key, card.Fence));
        if (refusal is null)
        {
            if (list.Count > 0) Commands.Start(project, card.Key, card.Fence, CardCommands.Fingerprint(list));
            return false;
        }

        NoteRefused(project, handle, card.Key, run.Spec, refusal);
        await BlockAsync(project, handle, card, $"verify {refusal.Gate}: {refusal.Reason}", ct).ConfigureAwait(false);
        return true;
    }

    private void NoteRefused(string project, string handle, string card, string? spec, CommandRefusal refusal)
    {
        // A changed list waits for no yes: it runs again from To do, with the commands it has then.
        if (refusal.Command is not null) Commands.Refused(project, card, CardCommands.OfSpec(spec), clock.GetUtcNow());
        log.Write(LogKinds.Error, handle, $"{card}: no command was started ({refusal.Gate}: {refusal.Reason})");
    }

    /// <summary>
    /// CB-494/CB-495: renews the card's lease every <see cref="HeartbeatEvery"/> and stores <paramref name="checkpoint"/>
    /// until <paramref name="ct"/> ends the turn. A 409 calls <paramref name="fenced"/> at once (the card is not this
    /// supervisor's). Any other failure is retried at the next beat; after <see cref="ClientConfig.MaxHeartbeatFailures"/>
    /// failures in a row the client self-fences: it calls <paramref name="fenced"/> and stops, so the agent is killed
    /// before its lease can run out and another supervisor can claim the card. <paramref name="during"/> names in the log what
    /// the lease is kept for; <paramref name="renewNow"/> makes the first renewal at once instead of after the first interval.
    /// </summary>
    public async Task<LeaseEnd> KeepLeaseAsync(string project, string handle, DrivenCard card, Func<SupervisedCheckpoint?>? checkpoint,
        Action<string> fenced, Action<string>? interrupt, CancellationToken ct, string during = "the turn", bool renewNow = false)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(fenced);
        var maxFailures = Math.Max(1, config.Current.MaxHeartbeatFailures);
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!renewNow)
                {
                    // CB-594: create the beat first, then signal that it is registered, then wait for it: a test that advances the
                    // fake clock after seeing LeaseLoopsStarted cannot miss the timer.
                    var beat = Task.Delay(HeartbeatEvery, clock, ct);
                    Interlocked.Increment(ref _leaseLoopsStarted);
                    await beat.ConfigureAwait(false);
                }

                renewNow = false;
                try
                {
                    // CB-1958: AuthHandler sends the token and renews it after a 401, so an expired token is not a failed beat.
                    var lease = await api.RenewCardLeaseAsync(BoardBearer.Device, project, handle, card.Key, card.Fence, checkpoint?.Invoke(), ct).ConfigureAwait(false);
                    failures = 0;
                    // CB-515: an urgent message (redirect/stop) is delivered now: end the turn gracefully, keep the card,
                    // and the next turn's claim carries the message. A delivery is not a nudge.
                    if (lease.Urgent && interrupt is not null)
                    {
                        var times = _urgentInterrupts.AddOrUpdate(handle, (card.Key, 1),
                            (_, last) => string.Equals(last.Card, card.Key, StringComparison.Ordinal) ? (card.Key, last.Times + 1) : (card.Key, 1)).Times;
                        if (times > 2)
                        {
                            // CB-515 review: a deliverable message the claim still has not delivered must not interrupt
                            // every turn forever; after two, let the turn go on (the message waits in the inbox).
                            log.Write(LogKinds.Error, handle,
                                $"urgent message for {card.Key} is still pending after 2 interrupts; not interrupting again (it stays in the card's inbox)");
                            continue;
                        }

                        log.Write(LogKinds.Wake, handle, $"urgent message for {card.Key}: stopping the turn to deliver it");
                        interrupt($"urgent message for {card.Key}: stopping the turn so the next one carries it");
                        return LeaseEnd.Interrupted;
                    }

                    if (!lease.Urgent) _urgentInterrupts.TryRemove(handle, out _);
                }
                catch (ServerApiException e) when (e.Status == 409)
                {
                    Metrics.FenceRejected(project, "lease");
                    log.Write(LogKinds.Error, handle, $"fenced: lost {card.Key} (fence {card.Fence}) during {during}; stopping it ({e.Message})");
                    fenced($"fenced: {card.Key} is no longer this supervisor's (fence {card.Fence})");
                    return LeaseEnd.Fenced;
                }
                catch (Exception e) when (!Cancelled(e, ct))
                {
                    failures++;
                    if (failures >= maxFailures)
                    {
                        log.Write(LogKinds.Error, handle,
                            $"self-fenced: {card.Key} (fence {card.Fence}): {failures} heartbeats failed in a row ({e.Message}); stopping {during} before its lease runs out");
                        fenced($"self-fenced: {card.Key}: {failures} heartbeats failed in a row; stopped before its lease could run out");
                        return LeaseEnd.SelfFenced;
                    }

                    log.Write(LogKinds.Error, handle,
                        $"lease renewal of {card.Key} failed ({failures} of {maxFailures}); retried in {HeartbeatEvery.TotalMinutes:0} min: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the turn or the check ended
        }

        // CB-3128: the other ends have a line of their own, so a card whose lease is no longer renewed always says why.
        log.Write(LogKinds.Info, handle, $"{card.Key}: {during} ended, so its lease is no longer renewed (fence {card.Fence})");
        return LeaseEnd.Ended;
    }

    /// <summary>
    /// The turn ended: the card goes to <c>checking</c> (a fenced write). <see cref="AfterTurn.Fenced"/> when the card was
    /// fenced out; <see cref="AfterTurn.Failed"/> when the write failed otherwise (the card stays at running and the next wake
    /// continues the turn as an interrupted one, so no check runs on a card that never reached checking).
    /// </summary>
    public async Task<AfterTurn> AfterTurnAsync(string project, string handle, DrivenCard card, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        try
        {
            await AdvanceAsync(project, handle, card, Running, Checking, ct).ConfigureAwait(false);
            return AfterTurn.Checking;
        }
        catch (ServerApiException e) when (e.Status == 409)
        {
            Metrics.FenceRejected(project, "after_turn");
            log.Write(LogKinds.Wake, handle, $"fenced: {card.Key} (fence {card.Fence}) left this supervisor during the run; dropped ({e.Message})");
            return AfterTurn.Fenced;
        }
        catch (Exception e) when (!Cancelled(e, ct))
        {
            // The step stays running: the next wake sees an interrupted turn and continues it, or the lease runs out.
            log.Write(LogKinds.Error, handle, $"could not move {card.Key} to checking: {e.Message}");
            return AfterTurn.Failed;
        }
    }

    /// <summary>
    /// CB-512 (sop-v2/07 §5): releases a supervised card back to To do without consuming an attempt or nudges
    /// after a rate limit, usage cap, or auth failure.
    /// </summary>
    public async Task<bool> ReleaseForErrorAsync(string project, string handle, DrivenCard card, string kind, DateTimeOffset? notBefore, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        try
        {
            var text = await api.ReleaseCardAsync(BoardBearer.Device, project, handle, card.Key, card.Fence, kind, notBefore, reason, ct).ConfigureAwait(false);
            log.Write(LogKinds.Wake, handle, text);
            return true;
        }
        catch (ServerApiException e) when (e.Status == 409)
        {
            Metrics.FenceRejected(project, "release");
            log.Write(LogKinds.Wake, handle, $"fenced: {card.Key} (fence {card.Fence}) left this supervisor before release ({e.Message})");
            return false;
        }
        catch (Exception e) when (!Cancelled(e, ct))
        {
            log.Write(LogKinds.Error, handle, $"could not release {card.Key} ({kind}): {e.Message}");
            return false;
        }
    }

    /// <summary>CB-512 (sop-v2/07 §6): trips the fleet-wide provider breaker on the board.</summary>
    public async Task TripBreakerAsync(string project, string handle, string provider, string kind, DateTimeOffset pausedUntil, string reason, CancellationToken ct)
    {
        try
        {
            await api.TripProviderBreakerAsync(BoardBearer.Device, project, handle, provider, kind, pausedUntil, reason, ct).ConfigureAwait(false);
            log.Write(LogKinds.Wake, handle, $"provider breaker tripped: {provider} ({kind}) until {pausedUntil:u}");
        }
        catch (Exception e) when (!Cancelled(e, ct))
        {
            log.Write(LogKinds.Error, handle, $"could not trip provider breaker for {provider}: {e.Message}");
        }
    }

    /// <summary>CB-2892: the app is signed in again here: the board's pause for the failed sign-in ends too.</summary>
    public async Task EndSignInPauseAsync(string project, string handle, string provider, CancellationToken ct)
    {
        try
        {
            if (await api.EndSignInPauseAsync(BoardBearer.Device, project, handle, provider, ct).ConfigureAwait(false))
                log.Write(LogKinds.Wake, handle, $"the board's pause of {provider} ended: it is signed in again");
        }
        catch (Exception e) when (!Cancelled(e, ct))
        {
            log.Write(LogKinds.Error, handle, $"could not end the board's pause of {provider}, an admin can clear it on the Team page: {e.Message}");
        }
    }

    /// <summary>CB-3068: the caller cancelled. A board call that gets no answer in time also ends as cancelled, but it is a failed call.</summary>
    private static bool Cancelled(Exception e, CancellationToken ct) => e is OperationCanceledException && ct.IsCancellationRequested;

    private async Task AdvanceAsync(string project, string handle, DrivenCard card, string from, string to, CancellationToken ct)
    {
        await api.AdvanceRunStepAsync(BoardBearer.Device, project, handle, card.Key, card.Fence, from, to, ct).ConfigureAwait(false);
        log.Write(LogKinds.Info, handle, $"{card.Key}: run step {from} → {to} (fence {card.Fence})");
    }
}

