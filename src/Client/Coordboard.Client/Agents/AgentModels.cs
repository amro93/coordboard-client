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
}

public sealed record WakeResult(WakeOutcome Outcome, Task<RunRecord>? Run = null);

/// <summary>One run of an agent app (shown in the local UI, reported to the board).</summary>
public sealed class RunRecord
{
    public required Guid RunId { get; init; }

    public required string Handle { get; init; }

    public required Guid SessionId { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public bool FreshSession { get; init; }

    public bool HandStarted { get; init; }

    /// <summary>The board accepted this run's report (a restart re-sends only unreported runs).</summary>
    public bool Reported { get; set; }

    public string? Card { get; init; }

    public IReadOnlyList<long> MessageNumbers { get; init; } = [];

    public string? UnreadFingerprint { get; init; }

    public DateTimeOffset? EndedAt { get; set; }

    public string? Result { get; set; }

    public string? Summary { get; set; }

    public decimal? CostUsd { get; set; }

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
    Guid? RunningRunId);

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

    /// <summary>CB-727: the board's run-settings version this client applied (reported back, so the board shows it).</summary>
    public int AppliedSettingsVersion { get; set; }

    public IReadOnlyList<string> Roles { get; set; } = [];

    public bool ServerPaused { get; set; }

    public bool LocalPaused { get; set; }

    public bool Paused => ServerPaused || LocalPaused;

    public bool Retired { get; set; }

    public DateTimeOffset? LimitUntil { get; set; }

    // run
    public bool Waking { get; set; }

    /// <summary>CB-582: a message the operator sent from the console; the next turn starts with it, then it clears.</summary>
    public string? OperatorNote { get; set; }

    public bool Running { get; set; }

    public bool PendingWake { get; set; }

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

    public DateTimeOffset? SessionStartedAt { get; set; }

    public string? SessionCard { get; set; }

    public long? LastContextTokens { get; set; }

    public bool ForceFresh { get; set; }

    public bool LastStartFailed { get; set; }

    public string? LastProgressNote { get; set; }

    /// <summary>The last run was cut off by a client stop or restart: the next wake resumes it in the same session.</summary>
    public bool ResumeInterrupted { get; set; }

    public string? InterruptedCard { get; set; }

    public List<long> InterruptedMessages { get; set; } = [];

    public Task<RunRecord>? RunTask { get; set; }

    // guards
    public string? LastRunFingerprint { get; set; }

    /// <summary>Set by a wake a person asked for (local page): the next wake runs even if the unread set is unchanged.</summary>
    public bool ForceRun { get; set; }

    public int SameUnreadRepeats { get; set; }

    public bool StuckReported { get; set; }

    public string? StuckReason { get; set; }

    public int BackoffLevel { get; set; }

    public DateTimeOffset? BackoffUntil { get; set; }

    public ITimer? WakeTimer { get; set; }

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
