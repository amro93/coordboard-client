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
    PushListener push,
    SupervisorAlertEvents alertEvents)
{
    /// <summary>The alert list with the runbook URL for the configured board, and how old the evaluation is.</summary>
    public Snapshot Take()
    {
        var now = clock.GetUtcNow();
        var maxRun = TimeSpan.FromMinutes(host.Limits.RunMinutesOn(config.Current) is > 0 and var m ? m : ClientConfig.BuiltInMaxRunMinutes);
        var runs = host.LiveSessions()
            .Select(r => new SupervisorAlerts.RunSignal(
                r.Card ?? r.Handle,
                r.App ?? r.Kind,
                r.Kind,
                r.StartedAt,
                // CB-2351: a run that waits for its background command is alive, however long it is silent.
                host.Find(r.Handle)?.Activity.Waits == true ? now : Latest(r.LastHeartbeatAt, r.LastCallAt, r.StartedAt) ?? r.StartedAt))
            .ToList();
        var queued = host.Agents
            .SelectMany(a => host.Queue(a.Handle))
            .Where(q => q.StillOpen)
            .Select(q => q.Card ?? $"#{q.Number}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var signals = new SupervisorAlerts.Signals(
            runs,
            alertEvents.BlockedCardsSince(now.AddDays(-1)),
            queued,
            alertEvents.ClaimsSince(now.AddMinutes(-15)),
            slots.Paused(),
            alertEvents.AuthSince(now.AddDays(-1)),
            push.UnreachableSince,
            worktrees.DiskUsedPercent,
            alertEvents.SecretFoundAt,
            alertEvents.FencesSince(now.AddMinutes(-15)),
            alertEvents.LeasesSince(now.AddHours(-1)),
            maxRun,
            alertEvents.LastFenceRejection,
            alertEvents.LastLeaseExpiration,
            alertEvents.LastAuthFailure);
        // CB-681 review fix: the links open the board's web app (boardWebUrl), never the API server, and there is no link
        // at all on a machine that has not set it: the label still names the runbook section to work the rule by.
        var boardWeb = config.Current.BoardWebUri;
        var alerts = SupervisorAlerts.Evaluate(signals, clock)
            .Select(a => new AlertView(
                a.Id, a.Title, a.Rule, a.Severity, a.Runbook, a.Firing, a.Evidence, a.Since,
                SupervisorAlerts.RunbookUrl(boardWeb),
                SupervisorAlerts.RunbookLabel(a.Runbook),
                a.Since is { } since ? Math.Max(0, (long)(now - since).TotalSeconds) : null))
            .ToList();
        // CB-342/CB-681: the event windows are process-wide, so what is reported is this machine's view; a client that
        // serves several projects shares these counters (see docs/user/console.md).
        return new Snapshot(now, config.Current.Project, config.Current.DeviceId, "machine", alerts);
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

/// <summary>One alert as the console shows it: its runbook link (null without a boardWebUrl), the section label, and the age of its condition.</summary>
public sealed record AlertView(
    string Id, string Title, string Rule, string Severity, string Runbook, bool Firing, string Evidence,
    DateTimeOffset? Since, string? RunbookUrl, string RunbookLabel, long? AgeSeconds);

/// <summary>The whole alert read: when it was evaluated, the project/device, the scope, and R1-R10.</summary>
public sealed record Snapshot(
    DateTimeOffset EvaluatedAt, string? Project, Guid? DeviceId, string Scope, IReadOnlyList<AlertView> Alerts);