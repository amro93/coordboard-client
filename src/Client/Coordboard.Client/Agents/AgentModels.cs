using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

public enum WakeOutcome
{
    Started,
    Queued,
    Unknown,
    Retired,
    Paused,
    AtLimit,
    BackingOff,
    NothingNew,
    SameUnread,
    Stuck,
    Failed,

    /// <summary>CB-330: an attached-only agent with no session attached: nothing claimed, the wake waits for a session.</summary>
    WaitingForSession,

    /// <summary>CB-545: the push went to the agent's live Kilo session as a prompt (posted once that session is idle).</summary>
    Pushed,

    /// <summary>CB-342: the machine's run slots for the app are taken, or the app is paused here (a usage limit); retried later.</summary>
    SlotsBusy,

    /// <summary>CB-494: the supervisor's card was fenced out (reaped, reclaimed or released): dropped, no turn.</summary>
    Fenced,

    /// <summary>CB-1254: the agent has no work folder here and none could be made: nothing claimed, no run, a finding says why.</summary>
    NeedsFolder,

    /// <summary>CB-3067: the card has a command the owner of this computer did not allow: the card was blocked, no run.</summary>
    CommandsNotAllowed,

    /// <summary>CB-3340: the supervised card still needs an approved plan: given back to the board, no run.</summary>
    NeedsPlan,
}

/// <param name="Outcome">How the wake ended.</param>
/// <param name="Run">The run it started.</param>
/// <param name="TryAgain">CB-2973: it failed for a reason that passes (no connection, a board that restarts): the same wake can work a moment later.</param>
public sealed record WakeResult(WakeOutcome Outcome, Task<RunRecord>? Run = null, bool TryAgain = false);

/// <summary>One run of an agent app (shown in the local UI, reported to the board).</summary>
public sealed class RunRecord
{
    public required Guid RunId { get; init; }

    public required string Handle { get; init; }

    public required Guid SessionId { get; init; }

    /// <summary>CB-32: the agent app's process did not start.</summary>
    public bool StartFailed { get; set; }

    public required DateTimeOffset StartedAt { get; init; }

    public bool FreshSession { get; init; }

    public bool HandStarted { get; init; }

    /// <summary>The board accepted this run's report (a restart re-sends only unreported runs).</summary>
    public bool Reported { get; set; }

    public string? Card { get; init; }

    /// <summary>The messages this run's own claim gave it (what the board gets in the run report).</summary>
    public IReadOnlyList<long> MessageNumbers { get; init; } = [];

    /// <summary>CB-2973: the messages it took over from a start or a run that broke off; only this client knows them.</summary>
    public IReadOnlyList<long> TookOver { get; init; } = [];

    /// <summary>Every message the run was given.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<long> AllMessages => TookOver.Concat(MessageNumbers);

    public string? UnreadFingerprint { get; init; }

    public DateTimeOffset? EndedAt { get; set; }

    public string? Result { get; set; }

    public string? Summary { get; set; }

    public decimal? CostUsd { get; set; }

    /// <summary>CB-3760: <see cref="CostUsd"/> is money charged for use (true) or covered by a subscription (false); null: not known.</summary>
    public bool? PaidByUse { get; set; }

    public string? TranscriptPath { get; set; }

    public int? ExitCode { get; set; }

    public long? ContextTokens { get; set; }

    public long? TokensIn { get; set; }

    public long? TokensOut { get; set; }

    public bool LoopDetected { get; set; }

    public string? Error { get; set; }

    public double? DurationSeconds => EndedAt is { } e ? (e - StartedAt).TotalSeconds : null;
}

/// <summary>A message this client claimed for an agent (local view of its receipt).</summary>
public sealed record QueueItem(
    long Number,
    string Priority,
    string? From,
    string? Title,
    string? Card,
    bool StillOpen,
    DateTimeOffset ClaimedAt,
    Guid SessionId,
    string State);

/// <summary>What the local UI shows per agent.</summary>
public sealed record AgentView(
    string Handle,
    Guid ParticipantId,
    string? Name,
    string? App,
    string? Model,
    IReadOnlyList<string> Roles,
    string Status,
    string? StatusDetail,
    string? CurrentCard,
    Guid? SessionId,
    DateTimeOffset? SessionStartedAt,
    DateTimeOffset? LastWakeAt,
    int RestartsToday,
    long? LastContextTokens,
    DateTimeOffset? BackoffUntil,
    DateTimeOffset? LimitUntil,
    int SameUnreadRepeats,
    bool LocalPaused,
    bool ForceFresh,
    Guid? RunningRunId,
    // CB-3615: how a Claude Code agent starts next (checks or bypass); null for other apps.
    string? StartMode = null);

/// <summary>CB-357: which launcher attached a hand-started run.</summary>
public static class AttachVia
{
    /// <summary><c>coordboard-client run &lt;handle&gt; -- &lt;cmd&gt;</c>.</summary>
    public const string Run = "run";

    /// <summary><c>coordboard-client mcp &lt;handle&gt;</c>, started by the app from its MCP settings.</summary>
    public const string Mcp = "mcp";

    /// <summary>The client's own HTTP MCP endpoint (<c>/agents/{handle}/mcp</c>), set in the app's MCP settings by <c>link</c>.</summary>
    public const string Http = "http";
}

/// <summary>CB-357: a hand-started run attached right now (no token: its hash stays in the host).</summary>
public sealed record AttachedRunView(Guid RunId, string? Via, int? WrapperPid, string? WrapperCommand, DateTimeOffset AttachedAt, bool ViaMcp, string? RestartReason = null);

/// <summary>
/// CB-2087: the one predicate for an ACP bridge agent (e.g. Muse) whose board tools travel over the client's own
/// HTTP MCP: that permanently attached MCP session is the bridge's channel, not a hand-attached terminal. Shared by
/// the report (mode stays client-run) and the console queue (prompts never queue behind it as "attached") — the
/// 2026-12-19 live fail was the two disagreeing. Narrowed per #27118: only when an ACP command is configured, the
/// HTTP session is the agent's sole session (Via http, no wrapper) and the agent is not attached-only — an
/// ACP-configured agent a person attached by hand (run wrapper or stdio mcp shim, which keep their Via when HTTP
/// calls join the same run) still counts as hand-attached everywhere.
/// </summary>
public static class AcpBridge
{
    public static bool IsOwnHttpMcpSession(string? acp, AttachedRunView? attached, bool isAttachedOnly) =>
        !string.IsNullOrWhiteSpace(acp) && !string.Equals(acp.Trim(), "none", StringComparison.OrdinalIgnoreCase)
        && attached is { Via: AttachVia.Http, WrapperPid: null }
        && !isAttachedOnly;
}

/// <summary>CB-417: what a live session is: how the app reaches the client.</summary>
public static class SessionKinds
{
    /// <summary>A run the client started itself (headless).</summary>
    public const string ClientRun = "client-run";

    /// <summary><c>coordboard-client run &lt;handle&gt; -- cmd</c> (the wrapper).</summary>
    public const string RunWrapper = "run";

    /// <summary>The stdio shim an app started (<c>coordboard-client mcp &lt;handle&gt;</c>).</summary>
    public const string McpStdio = "mcp-stdio";

    /// <summary>The client's own HTTP MCP endpoint (<c>/agents/{handle}/mcp</c>).</summary>
    public const string McpHttp = "mcp-http";
}

/// <summary>
/// CB-417: one live session (a lease the client holds) for the console's Live sessions page. <paramref name="Stale"/> says
/// why it looks dead (its process is gone, or no heartbeat for a while); <paramref name="OutputTail"/> holds the last output
/// lines when the client started the run itself (the adapter's stream), else it is empty.
/// </summary>
public sealed record LiveSession(
    string Handle, string? App, string Kind, Guid RunId, Guid SessionId, string? Card, DateTimeOffset StartedAt,
    DateTimeOffset? LastHeartbeatAt, DateTimeOffset? LastCallAt, int? Pid, string? Command, string? Stale, IReadOnlyList<string> OutputTail,
    string? RestartReason = null);

/// <summary>CB-417: a session that ended lately, and why (lost, timed out, taken over, ended, an exit code).</summary>
public sealed record EndedSession(string Handle, string Kind, Guid RunId, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Reason);

/// <summary>CB-417: the last lines a client-started run wrote (bounded; thread-safe).</summary>
public sealed class OutputTail(int max = 20)
{
    private readonly Queue<string> _lines = new();

    public void Add(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        lock (_lines)
        {
            _lines.Enqueue(line.Length > 300 ? line[..300] : line);
            while (_lines.Count > max) _lines.Dequeue();
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_lines)
        {
            return [.. _lines];
        }
    }
}

/// <summary>Mutable per-agent state. Guarded by <see cref="Gate"/>.</summary>
public sealed class AgentState(string handle)
{
    public Lock Gate { get; } = new();

    public string Handle { get; } = handle;

    public Guid ParticipantId { get; set; }

    public string? Name { get; set; }

    public string? App { get; set; }

    /// <summary>CB-417: the running client-started run's last output lines (null when none runs).</summary>
    public OutputTail? Tail { get; set; }

    /// <summary>CB-342: the app whose machine run slot this agent holds (a client-started wake or run), null when none.</summary>
    public string? SlotApp { get; set; }

    public string? Model { get; set; }

    /// <summary>CB-727: the board's run recipe for the agent (the fallback launcher, CB-721, uses it).</summary>
    public string? RunCommand { get; set; }

    public string? RunArgs { get; set; }

    /// <summary>CB-721: when the client last asked a connected agent how to run this agent (one ask per hour).</summary>
    public DateTimeOffset? FallbackAskedAt { get; set; }

    /// <summary>CB-721: the ask's board message number (null when the post's answer carried none).</summary>
    public long? FallbackAskMessage { get; set; }

    /// <summary>
    /// CB-721 rework round 2: the role the run-recipe ask was posted to ("scrum_master" or "project_manager").
    /// A reply is only trusted from a holder of this role, a project manager, or a person. Null for asks posted
    /// before this was recorded.
    /// </summary>
    public string? FallbackAskRecipient { get; set; }

    /// <summary>
    /// CB-721: a working run recipe learned from an answer, kept until the client restarts. The board stays the
    /// source of truth for <see cref="RunCommand"/> / <see cref="RunArgs"/> (SyncAgents overwrites those); this is
    /// only consulted when the board has no usable recipe, so the next failure needs no one.
    /// </summary>
    public string? FallbackRecipeCommand { get; set; }

    public string? FallbackRecipeArgs { get; set; }

    /// <summary>
    /// CB-721 slice 3: when the client gave up starting this agent (an hour with no usable answer to the ask, or
    /// the answer's recipe failed to start serve). The doctor raises one incident naming what was tried; cleared
    /// when the agent starts.
    /// </summary>
    public DateTimeOffset? FallbackFailedAt { get; set; }

    /// <summary>CB-721 slice 3: what the fallback tried before giving up (for the doctor incident).</summary>
    public string? FallbackFailureDetail { get; set; }

    /// <summary>CB-727: the board's run-settings version this client applied (reported back, so the board shows it).</summary>
    public int AppliedSettingsVersion { get; set; }

    /// <summary>CB-3615: the board's last word on how this Claude Code agent starts: bypass, or (anything else) with checks. Asked again before every start.</summary>
    public string? StartMode { get; set; }

    /// <summary>CB-2933: the status names that hand a card over in the agent's project, as the board lists them; null from an older board.</summary>
    public IReadOnlyList<string>? HandoverStatuses { get; set; }

    /// <summary>CB-2018: the board's auto compact setting: off never starts a fresh session because the context got long.</summary>
    public bool AutoCompact { get; set; } = true;

    public IReadOnlyList<string> Roles { get; set; } = [];

    public bool ServerPaused { get; set; }

    public bool LocalPaused { get; set; }

    public bool Paused => ServerPaused || LocalPaused;

    public bool Retired { get; set; }

    public DateTimeOffset? LimitUntil { get; set; }

    /// <summary>CB-3822: the limit the board had for the agent at the last sync, to see that it was cleared or shortened there.</summary>
    public DateTimeOffset? LimitOnBoard { get; set; }

    /// <summary>
    /// CB-3925: a limit this client found, until a list of the agents the board made after it took the report. A list asked for
    /// before that (<see cref="LimitTakenAt"/>; null: not taken yet) knows nothing of the limit, so it can't say that it was cleared.
    /// </summary>
    public DateTimeOffset? LimitFound { get; set; }

    /// <summary>CB-3925: when the board took the report of <see cref="LimitFound"/>.</summary>
    public DateTimeOffset? LimitTakenAt { get; set; }

    /// <summary>The app hit a usage limit; the board is told next.</summary>
    public void FoundLimit(DateTimeOffset? until)
    {
        LimitUntil = until;
        LimitFound = until;
        LimitTakenAt = null;
    }

    /// <summary>
    /// CB-3822, CB-3925: takes the limit of a list asked for at <paramref name="askedAt"/>; true when the board cleared or
    /// shortened the one it had.
    /// </summary>
    public bool TakeBoardLimit(DateTimeOffset? limit, DateTimeOffset askedAt, DateTimeOffset now)
    {
        LimitUntil = limit;
        if (LimitFound is { } found)
        {
            if (limit != found && !(LimitTakenAt <= askedAt)) return false;
            LimitOnBoard = found;
            LimitFound = LimitTakenAt = null;
        }

        // The board keeps a little less of the time than this clock gives, so its copy of a limit can be a tick earlier.
        var eased = LimitOnBoard is { } had && had > now && (limit is null || limit < had.AddSeconds(-1));
        LimitOnBoard = limit;
        return eased;
    }

    // run
    public bool Waking { get; set; }

    /// <summary>CB-582: the messages the operator sent from the console, oldest first; the next turn starts with all of them, then they clear.</summary>
    public IReadOnlyList<string> OperatorNotes { get; set; } = [];

    public bool Running { get; set; }

    public bool PendingWake { get; set; }

    /// <summary>CB-2351: what the current client-started run is doing, as its output says.</summary>
    public RunActivity Activity { get; set; } = RunActivity.None;

    /// <summary>CB-2351: background commands ended with the last run, until the next prompt has named them.</summary>
    public LostBackground? LostBackground { get; set; }

    /// <summary>CB-2351: the open messages the current run has been told of, so it is told of them once.</summary>
    public string? ToldFingerprint { get; set; }

    /// <summary>CB-2351: messages are being handed to the waiting run; <see cref="TellAgain"/>: more came meanwhile.</summary>
    public bool Telling { get; set; }

    public bool TellAgain { get; set; }

    /// <summary>CB-2351: false for a supervised card run, whose messages come with its next turn.</summary>
    public bool TellsMessages { get; set; }

    /// <summary>CB-1084: when a new MCP session last took this agent over (an initialize while a session was live).</summary>
    public DateTimeOffset? LastMcpTakeoverAt { get; set; }

    /// <summary>CB-496: the prompt of the nudge turn the check step asked for (null: none, or lost in a restart).</summary>
    public string? NudgePrompt { get; set; }

    /// <summary>CB-506: active per-card worktree spec for the current supervised run, if any.</summary>
    public WorktreeSpec? ActiveWorktree { get; set; }

    /// <summary>CB-330: since when an attached-only agent has had wakes waiting for a session (null while one is attached).</summary>
    public DateTimeOffset? WaitingForSessionSince { get; set; }

    public IAgentProcess? Process { get; set; }

    public Guid? RunId { get; set; }

    public string? StopResult { get; set; }

    public string? StopReason { get; set; }

    // session
    public Guid? SessionId { get; set; }
    public string? CliSessionId { get; set; }

    /// <summary>
    /// CB-1145: the folder <see cref="CliSessionId"/> was made in (the card's worktree or the work folder): Claude Code resumes
    /// a conversation only from its own folder, so Open window starts there. CB-3635: a new work folder takes the place of the
    /// old one here, as the runs go on with the conversation there.
    /// </summary>
    public string? CliSessionDir { get; set; }

    /// <summary>CB-3635: the work folder the agent was moved out of while a run was going in it; that run's end reads it.</summary>
    public string? MovedFrom { get; set; }

    /// <summary>CB-1145: the folder the current or last headless run works in.</summary>
    public string? RunDir { get; set; }

    public DateTimeOffset? SessionStartedAt { get; set; }

    public string? SessionCard { get; set; }

    public long? LastContextTokens { get; set; }

    /// <summary>CB-2624: the session's cost so far, for apps that report it; the next run's cost is the increase.</summary>
    public SessionCostMark? SessionCost { get; set; }

    public bool ForceFresh { get; set; }

    /// <summary>
    /// CB-3424: the session was new and its run ended before any program started (no app yet, or its program can't be
    /// started): there is no conversation to resume, so the next run or window starts a new session. Unlike
    /// <see cref="ForceFresh"/> it does not make a wake run when nothing is new.
    /// </summary>
    public bool SessionNeverBegan { get; set; }

    /// <summary>
    /// CB-3497: why the next run starts a new conversation (plain words, for the agent's page), or null: the app no longer has
    /// the last one, the session began in a window, whose conversation has an id of its own, or a wake without work ended it on
    /// the board (CB-4177). Like
    /// <see cref="SessionNeverBegan"/> it does not make a wake run when nothing is new.
    /// </summary>
    public string? NewConversationBecause { get; set; }

    /// <summary>CB-3497: the run to go on with never reached the agent: it has not seen <see cref="InterruptedMessages"/>.</summary>
    public bool InterruptedUnseen { get; set; }

    /// <summary>
    /// CB-2973: when a claim went out whose answer never came, or null. The board may have booked messages for it, which no
    /// later claim gives out again: the next wake looks for them.
    /// </summary>
    public DateTimeOffset? ClaimUnansweredSince { get; set; }

    /// <summary>CB-2973: messages a wake has claimed and no run has yet. A client that ends here hands them to the next run.</summary>
    public List<long> ClaimedMessages { get; set; } = [];

    /// <summary>CB-2973: the card of <see cref="ClaimedMessages"/>, or the one that was claimed with them.</summary>
    public string? ClaimedCard { get; set; }

    /// <summary>CB-2973: the last wake failed for a reason that passes; the agent is woken once when the board is back.</summary>
    public bool MissedWake { get; set; }

    /// <summary>CB-2973: how many tries the host has planned itself since a wake last got through; there is a limit.</summary>
    public int WakeRetries { get; set; }

    public bool LastStartFailed { get; set; }

    /// <summary>CB-32: failed starts in a row of the current session (the first is retried in it, the second starts fresh).</summary>
    public int StartFailures { get; set; }

    public string? LastProgressNote { get; set; }

    /// <summary>The last run was cut off by a client stop or restart: the next wake resumes it in the same session.</summary>
    public bool ResumeInterrupted { get; set; }

    /// <summary>CB-2642: a STOP that came while a wake was starting (no run yet): that start is cancelled before its run begins.</summary>
    public string? StopBeforeStart { get; set; }

    /// <summary>CB-2493: ends the check that holds the agent; null when none does.</summary>
    public CancellationTokenSource? CheckStop { get; set; }

    public string? InterruptedCard { get; set; }

    public List<long> InterruptedMessages { get; set; } = [];

    /// <summary>CB-3801: the messages of the current run: those it claimed and those it took over from a run that was cut off.</summary>
    public List<long> RunMessages { get; set; } = [];

    /// <summary>
    /// CB-3801: runs in a row whose program ended by itself with an error. Above 0 the next wake resumes such a run; the
    /// board is told after <see cref="AgentHost.MaxDiedRetries"/> retries. A run that ends well sets it back.
    /// </summary>
    public int DiedRuns { get; set; }

    public Task<RunRecord>? RunTask { get; set; }

    // guards
    public string? LastRunFingerprint { get; set; }

    /// <summary>Set by a wake a person asked for (local page): the next wake runs even if the unread set is unchanged.</summary>
    public bool ForceRun { get; set; }

    public int SameUnreadRepeats { get; set; }

    public bool StuckReported { get; set; }

    /// <summary>CB-1261: the board was told this agent's runs start without the board's tools; cleared by a run that ends well.</summary>
    public bool BoardToolsReported { get; set; }

    public string? StuckReason { get; set; }

    /// <summary>CB-2483: the last run failed because its app is not signed in here: what to do, for the report. The next run decides again.</summary>
    public string? SignedOutReason { get; set; }

    public int BackoffLevel { get; set; }

    public DateTimeOffset? BackoffUntil { get; set; }

    public ITimer? WakeTimer { get; set; }

    /// <summary>
    /// CB-4101: why the last wake got no run slot (the app is paused here, or its slots are taken), so its work waits for the
    /// wake timer. Null once a wake got further.
    /// </summary>
    public string? TurnedAway { get; set; }

    /// <summary>CB-357: when the scheduled wake timer fires (null when none is set).</summary>
    public DateTimeOffset? NextWakeAt { get; set; }

    /// <summary>CB-357: the launcher of the agent's last hand-attached session (<see cref="AttachVia"/>), null if never.</summary>
    public string? LastAttachVia { get; set; }

    public DateTimeOffset? LastWakeAt { get; set; }

    public List<DateTimeOffset> RunStarts { get; } = [];

    public List<RunRecord> Runs { get; } = [];

    public List<QueueItem> Queue { get; } = [];

    public CurrentCard? Card { get; set; }
}
