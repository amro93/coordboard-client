using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>CB-794: runs <see cref="AttachedLimitWatcher"/> every <see cref="Interval"/>.</summary>
public sealed class AttachedLimitWatch(AgentHost host, ConfigStore config, TimeProvider clock, ActivityLog log, IAgentAppCatalog? apps = null) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var watcher = new AttachedLimitWatcher(host, config, clock, log, apps: apps);
        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await watcher.TickAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.Write(LogKinds.Error, null, $"attached limit watch failed: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }
}
