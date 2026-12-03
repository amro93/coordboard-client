using Microsoft.Extensions.Logging;

namespace Coordboard.Client.Agents;

/// <summary>CB-662: one claimed merge turn from the board (the approved range, repository, target and spec).</summary>
public sealed record MergeTurn(MergeSpec Spec);

/// <summary>
/// CB-662: the board side of a merge. The client claims one turn, runs MergeWorker, and reports the outcome back; the
/// credential travels with the turn and is used only for the push process (MergeWorker.PushEnv), never stored.
/// </summary>
public interface IMergeBoard
{
    Task<MergeTurn?> ClaimAsync(CancellationToken ct);
    Task MergedAsync(string card, string mergeCommit, string cardSpec, CancellationToken ct);
    Task AlreadyMergedAsync(string card, string? mergeCommit, string cardSpec, CancellationToken ct);
    Task ConflictAsync(string card, string detail, CancellationToken ct);
    Task VerifyFailedAsync(string card, string detail, CancellationToken ct);
    Task ReleaseAsync(string card, string reason, CancellationToken ct);
}

/// <summary>CB-662: runs one claimed merge turn and maps every MergeWorker outcome to the board.</summary>
public sealed class MergeCoordinator(MergeWorker worker, ILogger<MergeCoordinator>? logger = null)
{
    public async Task<MergeOutcome?> RunOnceAsync(IMergeBoard board, CancellationToken ct = default)
    {
        var turn = await board.ClaimAsync(ct).ConfigureAwait(false);
        if (turn is null) return null;
        if (turn.Spec.VerifyCommands.Count > 0)
        {
            logger?.LogInformation("{Card}: the board's verify commands will run in a shell on this machine: {Commands}",
                turn.Spec.Card, string.Join(" | ", turn.Spec.VerifyCommands));
        }
        var result = await worker.MergeAsync(turn.Spec, ct).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case MergeOutcome.Merged:
                await board.MergedAsync(turn.Spec.Card, result.MergeCommit!, result.Detail, ct).ConfigureAwait(false);
                break;
            case MergeOutcome.AlreadyMerged:
                await board.AlreadyMergedAsync(turn.Spec.Card, result.MergeCommit, turn.Spec.Card, ct).ConfigureAwait(false);
                break;
            case MergeOutcome.Conflict:
                await board.ConflictAsync(turn.Spec.Card, result.Detail, ct).ConfigureAwait(false);
                break;
            case MergeOutcome.VerifyFailed:
                await board.VerifyFailedAsync(turn.Spec.Card, result.Detail, ct).ConfigureAwait(false);
                break;
            default:
                await board.ReleaseAsync(turn.Spec.Card, result.Detail, ct).ConfigureAwait(false);
                break;
        }
        return result.Outcome;
    }
}