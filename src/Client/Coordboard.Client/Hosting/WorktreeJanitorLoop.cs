using Coordboard.Client.Agents;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-506 (sop-v2/06 §3, CB-342): machine-wide hourly janitor for bare-mirror worktrees.
/// Removes orphan worktrees older than 6 h, blocked worktrees older than 72 h, failed/cancelled branches
/// older than 14 days, runs <c>git worktree prune</c>, and alerts if disk usage exceeds 80 %.
/// </summary>
public sealed class WorktreeJanitorLoop(
    WorktreeManager worktrees,
    AgentHost firstProject,
    Enrolments others,
    TimeProvider clock,
    ActivityLog log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested) // CB-3069: a call that got no answer is "cancelled" too
            {
                log.Write(LogKinds.Error, null, $"worktree janitor failed: {e.Message}");
            }

            try
            {
                await Task.Delay(Interval, clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public Task<JanitorReport> RunOnceAsync(CancellationToken ct = default)
    {
        var live = new List<ActiveLeaseKey>();
        live.AddRange(firstProject.ActiveWorktreeLeases());
        foreach (var e in others.All)
        {
            if (e.Services.GetService(typeof(AgentHost)) is AgentHost host)
            {
                live.AddRange(host.ActiveWorktreeLeases());
            }
        }
        return worktrees.RunJanitorAsync(live, ct);
    }
}
