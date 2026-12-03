using Coordboard.Client.Config;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-676: the project's merge loop. Off unless <c>mergeWorker.enabled</c> is set on this machine and the project names
/// this device; it looks for a merge turn (a poll while enabled; the board's queue read is cheap) and runs exactly one
/// deterministic merge per pass. Nothing merges while the setting is off, even when the board names the device.
/// </summary>
public sealed class MergeLoop(MergeCoordinator coordinator, MergeBoardApi board, ConfigStore config, ILogger<MergeLoop> logger)
    : BackgroundService
{
    /// <summary>One pass: returns the outcome, or null when the worker is off or the queue has nothing for this device.</summary>
    public async Task<MergeOutcome?> RunOnceAsync(CancellationToken ct)
    {
        var merge = config.Current.MergeWorker;
        if (!merge.Enabled || !config.Current.IsConfigured) return null;
        return await coordinator.RunOnceAsync(board, ct).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (config.Current.MergeWorker.Enabled)
                {
                    _ = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // the merge loop never takes the client down: the next poll tries again
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogWarning(ex, "merge worker pass failed; the next poll tries again");
            }

            var seconds = Math.Max(5, config.Current.MergeWorker.PollSeconds);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}