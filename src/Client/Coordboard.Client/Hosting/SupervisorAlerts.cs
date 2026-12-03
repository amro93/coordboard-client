using System.Collections.Concurrent;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-681 (sop-v2/09 §4-5, 12 §4): the ten supervisor alerts R1-R10, evaluated from the client and board data the
/// supervisor already has. Each alert keeps today's severity, the runbook section that works it and the evidence the
/// operator needs. The events the counters need (fence rejections, lease expirations, claims, auth failures, a secret in
/// a diff, the board link dropping) are timestamped here, so a rate can be read for a window (`SupervisorMetrics` keeps
/// only running totals). The console reads the result from <c>GET /api/local/alerts</c>; the CLI's <c>alerts</c>
/// command and the Dashboards page read the same endpoint and the CB-680 meter snapshot.
/// </summary>
public static class SupervisorAlerts
{
    /// <summary>CB-683 added a URL per board doc; the runbooks live in this one (sop-v2/12 §4).</summary>
    public const string RunbookDoc = "sop-v2/12-sop-operations";

    public const string Info = "info";
    public const string Warning = "warning";
    public const string Critical = "critical";

    /// <summary>One supervised run as the alerts see it: how long it has been in its step without a sign of life.</summary>
    public sealed record RunSignal(string Card, string Cli, string Step, DateTimeOffset StartedAt, DateTimeOffset LastSeenAt);

    /// <summary>A provider breaker open on this machine (the local usage/auth pause).</summary>
    public sealed record PausedProvider(string Provider, DateTimeOffset Since, DateTimeOffset Until);

    /// <summary>
    /// Everything the ten rules read. <see cref="BlockedCards"/> and <see cref="QueuedCards"/> are what the supervisor
    /// sees for its own project (cards it drove or work waiting for its agents); the board's counters are not read here.
    /// </summary>
    public sealed record Signals(
        IReadOnlyList<RunSignal> Runs,
        int BlockedCards,
        int QueuedCards,
        int ClaimsLast15Min,
        IReadOnlyList<PausedProvider> PausedProviders,
        int AuthFailuresLastDay,
        DateTimeOffset? BoardUnreachableSince,
        double DiskUsedPercent,
        DateTimeOffset? SecretFoundAt,
        int FenceRejectionsLast15Min,
        int LeaseExpirationsLastHour,
        TimeSpan MaxRunTime);

    /// <summary>One rule's state: firing or clear, with its severity, runbook section and evidence.</summary>
    public sealed record Status(
        string Id, string Title, string Rule, string Severity, string Runbook, bool Firing, string Evidence,
        DateTimeOffset? Since);

    /// <summary>The ten alerts in R1-R10 order (a clear rule is listed too, so on-call can see the whole set).</summary>
    public static IReadOnlyList<Status> Evaluate(Signals s, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var stuck = s.Runs
            .Where(r => now - r.LastSeenAt > s.MaxRunTime + s.MaxRunTime)
            .OrderBy(r => r.LastSeenAt)
            .ToList();
        var paused = s.PausedProviders.OrderBy(p => p.Since).ToList();
        var pausedSince = paused.Count == 0 ? (DateTimeOffset?)null : paused[0].Since;
        var pausedLongEnough = pausedSince is { } ps && now - ps > TimeSpan.FromMinutes(30);

        return
        [
            // R1 zombie activity -> runbook R6 (the zombie rule points at the fence-rejection runbook).
            new("zombie", "Zombie activity", "R1", Warning, "R6", s.FenceRejectionsLast15Min > 0,
                s.FenceRejectionsLast15Min == 0 ? "no fence rejection in the last 15 min" : $"{s.FenceRejectionsLast15Min} fence rejection(s) in the last 15 min",
                s.FenceRejectionsLast15Min == 0 ? null : SupervisorAlertEvents.LastFenceRejection),

            // R2 lease churn -> runbook R5.
            new("lease-churn", "Lease churn", "R2", Warning, "R5", s.LeaseExpirationsLastHour > 3,
                $"{s.LeaseExpirationsLastHour} lease expiration(s) in the last hour (threshold: more than 3)",
                s.LeaseExpirationsLastHour == 0 ? null : SupervisorAlertEvents.LastLeaseExpiration),

            // R3 stuck task -> runbook R1.
            new("stuck-task", "Stuck task", "R3", Critical, "R1", stuck.Count > 0,
                stuck.Count == 0
                    ? $"no run older than {Describe(2 * s.MaxRunTime)} without a sign of life"
                    : string.Join("; ", stuck.Select(r => $"{r.Card}: {r.Step} for {Describe(now - r.LastSeenAt)}")),
                stuck.Count == 0 ? null : stuck[0].LastSeenAt + s.MaxRunTime + s.MaxRunTime),

            // R4 blocked pile-up -> runbook R2.
            new("blocked-pile-up", "Blocked pile-up", "R4", Warning, "R2", s.BlockedCards > 10,
                $"{s.BlockedCards} blocked card(s) (threshold: more than 10)", null),

            // R5 provider paused -> runbook R3. Information until the breaker has been open 30 min, warning after.
            new("provider-paused", "Provider paused", "R5", pausedLongEnough ? Warning : Info, "R3", paused.Count > 0,
                paused.Count == 0
                    ? "no provider breaker is open on this machine"
                    : string.Join("; ", paused.Select(p => $"{p.Provider} paused until {p.Until:u}")),
                pausedSince),

            // R6 auth failure -> runbook R4.
            new("auth-failure", "Auth failure", "R6", Critical, "R4", s.AuthFailuresLastDay > 0,
                s.AuthFailuresLastDay == 0 ? "no auth failure in the last day" : $"{s.AuthFailuresLastDay} auth failure(s) in the last day",
                s.AuthFailuresLastDay == 0 ? null : SupervisorAlertEvents.LastAuthFailure),

            // R7 board unreachable -> runbook R7. The push link is the supervisor's own view of the board.
            new("board-unreachable", "Board unreachable", "R7", Critical, "R7",
                s.BoardUnreachableSince is { } down && now - down > TimeSpan.FromMinutes(5),
                s.BoardUnreachableSince is { } d ? $"the board link has been down since {d:u}" : "the board link is live",
                s.BoardUnreachableSince),

            // R8 disk -> runbook R8.
            new("disk", "Disk pressure", "R8", Warning, "R8", s.DiskUsedPercent > 80,
                $"worktree volume {s.DiskUsedPercent:0.0}% used (threshold: more than 80%)", null),

            // R9 secret found -> runbook R9.
            new("secret-found", "Secret found", "R9", Critical, "R9", s.SecretFoundAt is { } secret && now - secret < TimeSpan.FromDays(1),
                s.SecretFoundAt is { } at ? $"a verification gate found a secret in a diff at {at:u}" : "no secret found in a diff",
                s.SecretFoundAt),

            // R10 queue starvation -> runbook R10.
            new("queue-starvation", "Queue starvation", "R10", Critical, "R10", s.QueuedCards > 0 && s.ClaimsLast15Min == 0,
                s.QueuedCards == 0
                    ? "no queued work for this client"
                    : $"{s.QueuedCards} queued card(s) and no claim in the last 15 min",
                null),
        ];
    }

    /// <summary>
    /// CB-681 review fix: the runbook URL for a rule, on the board's <em>web app</em> (CB-683's doc page), or null when
    /// the machine has no <c>boardWebUrl</c>: the API server does not serve that page (it answers 401 for a doc), so a
    /// link built from it would not open. No fragment: the Markdown renderer gives headings no ids, so the console
    /// shows the section name beside the link instead of pretending <c>#r6</c> lands.
    /// </summary>
    public static string? RunbookUrl(Uri? boardWeb)
    {
        if (boardWeb is null) return null;
        var path = $"knowledge/docs/{Uri.EscapeDataString(RunbookDoc)}";
        return new Uri(boardWeb, path).ToString();
    }

    /// <summary>The section to work a rule by, shown when there is no board web address to link to (or beside the link).</summary>
    public static string RunbookLabel(string runbook) => $"{RunbookDoc} §4 · {runbook}";

    private static string Describe(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{span.TotalHours:0.#} h" : $"{span.TotalMinutes:0} min";
}

/// <summary>
/// CB-681: timestamps of the events the alert windows read. Bounded (the last day), thread-safe, kept in memory: the
/// supervisor's alerts are about what this process sees now, and a restart starts the windows again. The running totals
/// stay in <see cref="SupervisorMetrics"/> for a collector.
/// </summary>
public static class SupervisorAlertEvents
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(1);
    private static readonly Lock Gate = new();
    private static readonly List<DateTimeOffset> Fences = [];
    private static readonly List<DateTimeOffset> Leases = [];
    private static readonly List<DateTimeOffset> Claims = [];
    private static readonly List<DateTimeOffset> Auths = [];
    private static readonly List<(string Card, DateTimeOffset At)> Blocks = [];
    private static DateTimeOffset? _secretFoundAt;
    private static DateTimeOffset? _boardDownSince;

    public static DateTimeOffset? LastFenceRejection { get; private set; }

    public static DateTimeOffset? LastLeaseExpiration { get; private set; }

    public static DateTimeOffset? LastAuthFailure { get; private set; }

    public static DateTimeOffset? SecretFoundAt { get { lock (Gate) return _secretFoundAt; } }

    public static DateTimeOffset? BoardUnreachableSince { get { lock (Gate) return _boardDownSince; } }

    public static void FenceRejected(DateTimeOffset at) { lock (Gate) { Fences.Add(at); LastFenceRejection = at; Prune(at); } }

    public static void LeaseExpired(DateTimeOffset at) { lock (Gate) { Leases.Add(at); LastLeaseExpiration = at; Prune(at); } }

    public static void Claimed(DateTimeOffset at) { lock (Gate) { Claims.Add(at); Prune(at); } }

    public static void AuthFailed(DateTimeOffset at) { lock (Gate) { Auths.Add(at); LastAuthFailure = at; Prune(at); } }

    public static void CardBlocked(string card, DateTimeOffset at) { lock (Gate) { Blocks.Add((card, at)); Prune(at); } }

    public static int BlockedCardsSince(DateTimeOffset from) { lock (Gate) { Prune(DateTimeOffset.UtcNow); return Blocks.Where(b => b.At >= from).Select(b => b.Card).Distinct(StringComparer.OrdinalIgnoreCase).Count(); } }

    public static void SecretFound(DateTimeOffset at) { lock (Gate) { _secretFoundAt = at; Prune(at); } }

    public static void BoardLost(DateTimeOffset at) { lock (Gate) { _boardDownSince ??= at; } }

    public static void BoardUp() { lock (Gate) { _boardDownSince = null; } }

    public static int FencesSince(DateTimeOffset from) { lock (Gate) { Prune(DateTimeOffset.UtcNow); return Fences.Count(at => at >= from); } }

    public static int LeasesSince(DateTimeOffset from) { lock (Gate) { Prune(DateTimeOffset.UtcNow); return Leases.Count(at => at >= from); } }

    public static int ClaimsSince(DateTimeOffset from) { lock (Gate) { Prune(DateTimeOffset.UtcNow); return Claims.Count(at => at >= from); } }

    public static int AuthSince(DateTimeOffset from) { lock (Gate) { Prune(DateTimeOffset.UtcNow); return Auths.Count(at => at >= from); } }

    /// <summary>Tests start from a clean slate (the counters are process-wide).</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            Fences.Clear();
            Leases.Clear();
            Claims.Clear();
            Auths.Clear();
            // CB-681 review fix: a block from an earlier test used to leak into the next (and BlockedCardsSince counted it).
            Blocks.Clear();
            _secretFoundAt = null;
            _boardDownSince = null;
            LastFenceRejection = null;
            LastLeaseExpiration = null;
            LastAuthFailure = null;
        }
    }

    private static void Prune(DateTimeOffset now)
    {
        var from = now - Keep;
        Fences.RemoveAll(at => at < from);
        Leases.RemoveAll(at => at < from);
        Claims.RemoveAll(at => at < from);
        Auths.RemoveAll(at => at < from);
        Blocks.RemoveAll(b => b.At < from);
        if (_secretFoundAt is { } secret && secret < from) _secretFoundAt = null;
    }
}