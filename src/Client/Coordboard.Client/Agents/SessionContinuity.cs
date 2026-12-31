using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-32 (SOP 12 "Fresh session or continue"): a wake continues the agent's working session by default; it starts fresh
/// only when continuing is impossible or the PO asks. A new card is not a reason (the prompt names the change).
/// </summary>
public static class SessionContinuity
{
    /// <summary>The first failed start is retried in the same session; this many in a row start a fresh one.</summary>
    public const int StartFailuresBeforeFresh = 2;

    /// <summary>CB-3497: Claude Code answered that it has no conversation with the session's id.</summary>
    public const string ConversationGone = "Claude Code no longer has the last conversation for this folder on this computer";

    /// <summary>CB-3497: a window makes a conversation with an id of its own, which the client is not told.</summary>
    public const string BegunInWindow = "the last session began in a window, and its conversation can't be continued from here";

    /// <summary>
    /// CB-4177: a wake that was to start fresh claims with a new session id, and the board then ends the old session. When no
    /// run began, the client still has the old id: it must not go on with it, the board refuses its token.
    /// </summary>
    public const string EndedOnBoard = "an earlier wake, which had no work, ended the last session on the board";

    /// <summary>CB-3497: whether the app resumes by the client's own session id, so only a conversation the client began itself.</summary>
    public static bool ResumesBySessionId(ClientConfig config, string app) =>
        DefaultAdapters.Resolve(config, app).ResumeArgs.Any(a => a.Contains("{sessionId}", StringComparison.Ordinal));

    /// <summary>Whether the app compacts its own context (set per adapter; unset: Claude Code only).</summary>
    public static bool CanCompact(ClientConfig config, string app) =>
        DefaultAdapters.Resolve(config, app).CanCompact ?? AgentAppCatalog.Default.For(app).DefaultCanCompact;

    /// <summary>The context size past which the next wake starts fresh; 0 = never because of size.</summary>
    public static int ContextLimit(ClientConfig config, string app, ProjectLimits? limits = null) =>
        DefaultAdapters.Resolve(config, app).ContextLimitTokens is { } limit
            ? Math.Max(0, limit)
            : CanCompact(config, app) ? 0 : (limits ?? ProjectLimits.None).ContextTokensOn(config);

    /// <summary>
    /// CB-2293: the size past which an app that compacts itself is started fresh anyway. Only for an app whose adapter sets
    /// no limit and which compacts (the limit is then 0): its own compaction is trusted up to twice the project limit. Past
    /// that it starts fresh instead of waiting for the app to compact. 0 = no backstop.
    /// </summary>
    public static int CompactingBackstop(ClientConfig config, string app, ProjectLimits? limits = null) =>
        DefaultAdapters.Resolve(config, app).ContextLimitTokens is null && CanCompact(config, app) ? 2 * (limits ?? ProjectLimits.None).ContextTokensOn(config) : 0;

    /// <summary>Why the session cannot be resumed, or null when it can.</summary>
    public static string? CannotResume(ClientConfig config, string app, string? cliSessionId)
    {
        var template = DefaultAdapters.Resolve(config, app);
        if (template.ResumeArgs.Count == 0)
        {
            return "the agent app cannot resume a session";
        }

        var needsCliSession = template.ResumeArgs.Any(a => a.Contains("{cliSessionId}", StringComparison.Ordinal));
        return needsCliSession && string.IsNullOrWhiteSpace(cliSessionId) ? "no resumable conversation was recorded" : null;
    }

    /// <summary>Fresh or continue, from what the client knows before the claim. <paramref name="limits"/>: the project's (null: none known).</summary>
    public static (bool Fresh, string? Reason) Decide(ClientConfig config, string app, AgentState a, ProjectLimits? limits = null)
    {
        if (a.SessionId is null)
        {
            return (true, "first session");
        }

        if (a.ForceFresh)
        {
            return (true, "fresh session requested");
        }

        if (a.SessionNeverBegan)
        {
            return (true, "the last session never began"); // CB-3424: Claude Code refuses to resume a conversation it never had
        }

        if (a.NewConversationBecause is { } because and not EndedOnBoard)
        {
            return (true, because); // CB-3497: a resume can only fail
        }

        if (a.StartFailures >= StartFailuresBeforeFresh)
        {
            return (true, $"the session failed to start {a.StartFailures} times in a row");
        }

        if (CannotResume(config, app, a.CliSessionId) is { } why)
        {
            return (true, why);
        }

        var limit = a.AutoCompact ? ContextLimit(config, app, limits) : 0; // CB-2018: off: the app deals with its own context
        if (limit > 0 && a.LastContextTokens > limit)
        {
            return (true, $"context {a.LastContextTokens} > {limit} tokens");
        }

        var backstop = a.AutoCompact ? CompactingBackstop(config, app, limits) : 0; // CB-2293
        if (backstop > 0 && a.LastContextTokens > backstop)
        {
            return (true, $"context {a.LastContextTokens} > {backstop} tokens: fresh instead of waiting for the app to compact");
        }

        // CB-4177: last, so a reason that still holds is the one that is told.
        return a.NewConversationBecause is EndedOnBoard ? (true, EndedOnBoard) : (false, null);
    }
}
