using Coordboard.Client.Agents;
using Coordboard.Client.Config;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-681: builds the alert signals from what the client already holds (its live runs, its agents' open work, the
/// machine's provider pauses and disk, the push link) plus the timestamped events in <see cref="SupervisorAlertEvents"/>,
/// and evaluates R1-R10 for the console, the CLI and the board's Connected client page.
/// </summary>
public sealed class SupervisorAlertService(
    ConfigStore config,
    TimeProvider clock,
    MachineSlots slots,
    AgentHost host,
    WorktreeManager worktrees,
    PushListener push)
{
    /// <summary>The alert list with the runbook URL for the configured board, and how old the evaluation is.</summary>
    public Snapshot Take()
    {
        var now = clock.GetUtcNow();
        var maxRun = TimeSpan.FromMinutes(config.Current.MaxRunMinutes is > 0 and var m ? m : 60);
        var runs = host.LiveSessions()
            .Select(r => new SupervisorAlerts.RunSignal(
                r.Card ?? r.Handle,
                r.App ?? r.Kind,
                r.Kind,
                r.StartedAt,
                Latest(r.LastHeartbeatAt, r.LastCallAt, r.StartedAt) ?? r.StartedAt))
            .ToList();
        var queued = host.Agents
            .SelectMany(a => host.Queue(a.Handle))
            .Where(q => q.StillOpen)
            .Select(q => q.Card ?? $"#{q.Number}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var signals = new SupervisorAlerts.Signals(
            runs,
            SupervisorAlertEvents.BlockedCardsSince(now.AddDays(-1)),
            queued,
            SupervisorAlertEvents.ClaimsSince(now.AddMinutes(-15)),
            slots.Paused(),
            SupervisorAlertEvents.AuthSince(now.AddDays(-1)),
            push.UnreachableSince,
            worktrees.DiskUsedPercent,
            SupervisorAlertEvents.SecretFoundAt,
            SupervisorAlertEvents.FencesSince(now.AddMinutes(-15)),
            SupervisorAlertEvents.LeasesSince(now.AddHours(-1)),
            maxRun);
        var server = config.Current.ServerUri;
        var alerts = SupervisorAlerts.Evaluate(signals, clock)
            .Select(a => new AlertView(
                a.Id, a.Title, a.Rule, a.Severity, a.Runbook, a.Firing, a.Evidence, a.Since,
                SupervisorAlerts.RunbookUrl(server, a.Runbook),
                a.Since is { } since ? Math.Max(0, (long)(now - since).TotalSeconds) : null))
            .ToList();
        return new Snapshot(now, config.Current.Project, config.Current.DeviceId, alerts);
    }

    private static DateTimeOffset? Latest(params DateTimeOffset?[] values)
    {
        DateTimeOffset? latest = null;
        foreach (var value in values)
        {
            if (value is { } at && (latest is null || at > latest)) latest = at;
        }

        return latest;
    }
}

/// <summary>One alert as the console shows it: its runbook URL, and the age of its condition.</summary>
public sealed record AlertView(
    string Id, string Title, string Rule, string Severity, string Runbook, bool Firing, string Evidence,
    DateTimeOffset? Since, string RunbookUrl, long? AgeSeconds);

/// <summary>The whole alert read: when it was evaluated, the project/device, and R1-R10.</summary>
public sealed record Snapshot(DateTimeOffset EvaluatedAt, string? Project, Guid? DeviceId, IReadOnlyList<AlertView> Alerts);