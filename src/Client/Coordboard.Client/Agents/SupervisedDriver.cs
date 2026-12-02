using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>CB-494: a card the supervisor drives in this run: its key and the fence it holds.</summary>
public sealed record DrivenCard(string Key, long Fence);

/// <summary>What the supervisor did before a turn of a supervised agent.</summary>
public enum TurnStart
{
    /// <summary>Not a card this supervisor drives (no card, a held review, or a claim that is not supervised): the run goes as before.</summary>
    NotDriven,

    /// <summary>The card's run step is <c>running</c> under this supervisor's fence: the turn goes.</summary>
    Driven,

    /// <summary>The board refused the fence (the card was reaped, reclaimed or released): the card is dropped, no turn.</summary>
    Fenced,
}

/// <summary>
/// CB-494 (sop-v2/04 §3-4): the client supervisor's per-card driver. The board is the state: the card's fence, lease and run
/// step say where the card is, so a restarted client continues from the run step it reads. Every change is one fenced write:
/// before a turn the run step goes to <c>running</c> (from <c>checking</c>, <c>nudging</c> or <c>verifying</c>); while the
/// turn runs the lease is renewed every <see cref="HeartbeatEvery"/>; after it the run step goes to <c>checking</c>. A 409
/// (a stale fence: the card was reaped and reclaimed, or someone else holds it) drops the card: the run is stopped and
/// nothing else is written for it. The check, nudge and verify steps, the checkpoint and the self-fence after failed
/// heartbeats come with CB-495 and CB-496.
/// </summary>
public sealed class SupervisedDriver(IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, ActivityLog log, TimeProvider clock)
{
    /// <summary>Lease renewal (decisions doc: heartbeat 4 min, TTL 15 min, so two missed beats still hold the lease).</summary>
    public static readonly TimeSpan HeartbeatEvery = TimeSpan.FromMinutes(4);

    public const string Running = "running";
    public const string Checking = "checking";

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

    /// <summary>Moves the card to <c>running</c> for the turn (a fenced write), or says why the turn must not go.</summary>
    public async Task<(TurnStart Outcome, DrivenCard? Card)> BeforeTurnAsync(string project, string handle, CurrentCard card, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (!IsMine(card))
        {
            return (TurnStart.NotDriven, null);
        }

        var driven = new DrivenCard(card.Key, card.Fence!.Value);
        if (card.RunStep == Running)
        {
            return (TurnStart.Driven, driven);
        }

        try
        {
            await AdvanceAsync(project, handle, driven, card.RunStep!, Running, ct).ConfigureAwait(false);
            return (TurnStart.Driven, driven);
        }
        catch (ServerApiException e) when (e.Status == 409)
        {
            log.Write(LogKinds.Wake, handle, $"fenced: {card.Key} (fence {driven.Fence}) is no longer this supervisor's; dropped, no turn ({e.Message})");
            return (TurnStart.Fenced, null);
        }
    }

    /// <summary>
    /// Renews the card's lease every <see cref="HeartbeatEvery"/> until <paramref name="ct"/> ends the turn. A 409 calls
    /// <paramref name="fenced"/> (the caller stops the run) and ends the loop; any other failure is retried at the next beat.
    /// </summary>
    public async Task KeepLeaseAsync(string project, string handle, DrivenCard card, Action<string> fenced, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(fenced);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(HeartbeatEvery, clock, ct).ConfigureAwait(false);
                try
                {
                    var token = await deviceTokens.GetAsync(ct).ConfigureAwait(false);
                    await api.RenewCardLeaseAsync(token, project, handle, card.Key, card.Fence, ct).ConfigureAwait(false);
                }
                catch (ServerApiException e) when (e.Status == 409)
                {
                    log.Write(LogKinds.Error, handle, $"fenced: lost {card.Key} (fence {card.Fence}) during the run; stopping it ({e.Message})");
                    fenced($"fenced: {card.Key} is no longer this supervisor's (fence {card.Fence})");
                    return;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.Write(LogKinds.Error, handle, $"lease renewal of {card.Key} failed, retried in {HeartbeatEvery.TotalMinutes:0} min: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the turn ended
        }
    }

    /// <summary>The turn ended: the card goes to <c>checking</c> (a fenced write). Answers false when the card was fenced out.</summary>
    public async Task<bool> AfterTurnAsync(string project, string handle, DrivenCard card, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        try
        {
            await AdvanceAsync(project, handle, card, Running, Checking, ct).ConfigureAwait(false);
            return true;
        }
        catch (ServerApiException e) when (e.Status == 409)
        {
            log.Write(LogKinds.Wake, handle, $"fenced: {card.Key} (fence {card.Fence}) left this supervisor during the run; dropped ({e.Message})");
            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The step stays running: the next wake sees an interrupted turn and continues it, or the lease runs out.
            log.Write(LogKinds.Error, handle, $"could not move {card.Key} to checking: {e.Message}");
            return true;
        }
    }

    private async Task AdvanceAsync(string project, string handle, DrivenCard card, string from, string to, CancellationToken ct)
    {
        var token = await deviceTokens.GetAsync(ct).ConfigureAwait(false);
        await api.AdvanceRunStepAsync(token, project, handle, card.Key, card.Fence, from, to, ct).ConfigureAwait(false);
        log.Write(LogKinds.Info, handle, $"{card.Key}: run step {from} → {to} (fence {card.Fence})");
    }
}
