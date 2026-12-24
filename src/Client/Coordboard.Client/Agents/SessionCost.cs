namespace Coordboard.Client.Agents;

/// <summary>CB-2624: the session's cost so far, as its app last reported it. Kept across client restarts.</summary>
/// <param name="SessionId">The client's session the total belongs to; a fresh session has another id.</param>
/// <param name="Total">The app's own figure (API prices, USD), not money paid.</param>
public sealed record SessionCostMark(Guid SessionId, decimal Total);

/// <summary>
/// CB-2624: what one run cost, when its app reports the cost of the whole session so far.
/// <para>Which apps report what (<see cref="RunUsage.CostIsSessionTotal"/> is set by the reader of the output):</para>
/// <list type="bullet">
/// <item>Claude Code, stream-json <c>total_cost_usd</c>: the SESSION's total. A resumed session goes on counting (seen in
/// 147 runs of three agents on 2026-12-24: it never fell from one run to the next, also not after a timeout).</item>
/// <item>Every app over ACP, <c>usage_update.cost</c>: the SESSION's total ("Total cumulative cost for session" in the ACP
/// schema); the Claude adapter passes on Claude Code's own <c>total_cost_usd</c>.</item>
/// <item>Kilo and OpenCode JSON, <c>step_finish.cost</c>: one step; the reader adds the run's steps up, so it is the RUN's cost.</item>
/// <item>Goose stream-json, <c>cost</c> in a usage line: added up by the reader as well, the RUN's cost.</item>
/// <item>Codex, Antigravity, Hermes: no cost.</item>
/// </list>
/// </summary>
public static class SessionCost
{
    /// <summary>
    /// The cost of <paramref name="run"/>, and the total to keep for the session's next run. A run that ended without a
    /// figure leaves the kept total as it is, so its cost is counted with the next run that reports one, never lost or
    /// counted twice.
    /// </summary>
    /// <param name="usage">What the app's output said.</param>
    /// <param name="run">The run that ended.</param>
    /// <param name="mark">The kept total, or null when this client never kept one.</param>
    /// <param name="earlier">The agent's runs as recorded; the run itself may be among them.</param>
    public static (decimal? Cost, SessionCostMark? Keep) OfRun(RunUsage usage, RunRecord run, SessionCostMark? mark, IReadOnlyList<RunRecord> earlier)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(earlier);
        if (!usage.CostIsSessionTotal || usage.CostUsd is not { } total) return (usage.CostUsd, mark);

        var keep = new SessionCostMark(run.SessionId, total);
        if (run.FreshSession) return (total, keep);

        var before = mark?.SessionId == run.SessionId ? mark.Total : BeforeFirstMark(run, earlier);
        // Not known (the session is older than what this client kept): no figure is better than the whole session's.
        if (before is not { } last) return (null, keep);
        // A lower total: the app counts from zero again, so the new total is what was spent since.
        return (total < last ? total : total - last, keep);
    }

    /// <summary>
    /// No total is kept for the session yet: the first run after an update from a client without it. That client stored the
    /// session's total as each run's cost, so its last figure is the total. A session whose first run is known here and that
    /// never reported a figure starts at zero. Otherwise null.
    /// </summary>
    private static decimal? BeforeFirstMark(RunRecord run, IReadOnlyList<RunRecord> earlier)
    {
        var known = earlier.Where(r => r.SessionId == run.SessionId && r.RunId != run.RunId).ToList();
        return known.LastOrDefault(r => r.CostUsd is not null)?.CostUsd ?? (known.Exists(r => r.FreshSession) ? 0m : null);
    }
}
