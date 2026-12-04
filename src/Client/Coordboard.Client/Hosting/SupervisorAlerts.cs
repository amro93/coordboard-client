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
    /// The <c>Last*</c> times are the newest matching event in the window (CB-710: carried in the signals so the rules
    /// stay pure and the counters can be a per-machine service).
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
        TimeSpan MaxRunTime,
        DateTimeOffset? LastFenceRejection = null,
        DateTimeOffset? LastLeaseExpiration = null,
        DateTimeOffset? LastAuthFailure = null);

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
                s.FenceRejectionsLast15Min == 0 ? null : s.LastFenceRejection),

            // R2 lease churn -> runbook R5.
            new("lease-churn", "Lease churn", "R2", Warning, "R5", s.LeaseExpirationsLastHour > 3,
                $"{s.LeaseExpirationsLastHour} lease expiration(s) in the last hour (threshold: more than 3)",
                s.LeaseExpirationsLastHour == 0 ? null : s.LastLeaseExpiration),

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
                s.AuthFailuresLastDay == 0 ? null : s.LastAuthFailure),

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
/// <para>
/// CB-710: a per-machine singleton injected from DI with the client's <see cref="TimeProvider"/>, not process-wide static
/// state, so a test can own one instance (with a fake clock) and two hosts in one process do not mix their windows.
/// </para>
/// </summary>
public sealed class SupervisorAlertEvents(TimeProvider clock)
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(1);
    private readonly Lock _gate = new();
    private readonly List<DateTimeOffset> _fences = [];
    private readonly List<DateTimeOffset> _leases = [];
    private readonly List<DateTimeOffset> _claims = [];
    private readonly List<DateTimeOffset> _auths = [];
    private readonly List<(string Card, DateTimeOffset At)> _blocks = [];
    private DateTimeOffset? _secretFoundAt;
    private DateTimeOffset? _boardDownSince;

    public DateTimeOffset? LastFenceRejection { get; private set; }

    public DateTimeOffset? LastLeaseExpiration { get; private set; }

    public DateTimeOffset? LastAuthFailure { get; private set; }

    public DateTimeOffset? SecretFoundAt { get { lock (_gate) return _secretFoundAt; } }

    public DateTimeOffset? BoardUnreachableSince { get { lock (_gate) return _boardDownSince; } }

    public void FenceRejected() { var at = clock.GetUtcNow(); lock (_gate) { _fences.Add(at); LastFenceRejection = at; Prune(at); } }

    public void LeaseExpired() { var at = clock.GetUtcNow(); lock (_gate) { _leases.Add(at); LastLeaseExpiration = at; Prune(at); } }

    public void Claimed() { var at = clock.GetUtcNow(); lock (_gate) { _claims.Add(at); Prune(at); } }

    public void AuthFailed() { var at = clock.GetUtcNow(); lock (_gate) { _auths.Add(at); LastAuthFailure = at; Prune(at); } }

    public void CardBlocked(string card) { var at = clock.GetUtcNow(); lock (_gate) { _blocks.Add((card, at)); Prune(at); } }

    public int BlockedCardsSince(DateTimeOffset from) { lock (_gate) { Prune(clock.GetUtcNow()); return _blocks.Where(b => b.At >= from).Select(b => b.Card).Distinct(StringComparer.OrdinalIgnoreCase).Count(); } }

    public void SecretFound() { var at = clock.GetUtcNow(); lock (_gate) { _secretFoundAt = at; Prune(at); } }

    public void BoardLost() { var at = clock.GetUtcNow(); lock (_gate) { _boardDownSince ??= at; } }

    public void BoardUp() { lock (_gate) { _boardDownSince = null; } }

    public int FencesSince(DateTimeOffset from) { lock (_gate) { Prune(clock.GetUtcNow()); return _fences.Count(at => at >= from); } }

    public int LeasesSince(DateTimeOffset from) { lock (_gate) { Prune(clock.GetUtcNow()); return _leases.Count(at => at >= from); } }

    public int ClaimsSince(DateTimeOffset from) { lock (_gate) { Prune(clock.GetUtcNow()); return _claims.Count(at => at >= from); } }

    public int AuthSince(DateTimeOffset from) { lock (_gate) { Prune(clock.GetUtcNow()); return _auths.Count(at => at >= from); } }

    private void Prune(DateTimeOffset now)
    {
        var from = now - Keep;
        _fences.RemoveAll(at => at < from);
        _leases.RemoveAll(at => at < from);
        _claims.RemoveAll(at => at < from);
        _auths.RemoveAll(at => at < from);
        _blocks.RemoveAll(b => b.At < from);
        if (_secretFoundAt is { } secret && secret < from) _secretFoundAt = null;
    }
}