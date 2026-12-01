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
public sealed record AttachedRunView(Guid RunId, string? Via, int? WrapperPid, string? WrapperCommand, DateTimeOffset AttachedAt, bool ViaMcp);

/// <summary>Mutable per-agent state. Guarded by <see cref="Gate"/>.</summary>
public sealed class AgentState(string handle)
{
    public Lock Gate { get; } = new();

    public string Handle { get; } = handle;

    public Guid ParticipantId { get; set; }

    public string? Name { get; set; }

    public string? App { get; set; }

    /// <summary>CB-342: the app whose machine run slot this agent holds (a client-started wake or run), null when none.</summary>
    public string? SlotApp { get; set; }

    public string? Model { get; set; }

    public IReadOnlyList<string> Roles { get; set; } = [];

    public bool ServerPaused { get; set; }

    public bool LocalPaused { get; set; }

    public bool Paused => ServerPaused || LocalPaused;

    public bool Retired { get; set; }

    public DateTimeOffset? LimitUntil { get; set; }

    // run
    public bool Waking { get; set; }

    public bool Running { get; set; }

    public bool PendingWake { get; set; }

    /// <summary>CB-330: since when an attached-only agent has had wakes waiting for a session (null while one is attached).</summary>
    public DateTimeOffset? WaitingForSessionSince { get; set; }

    public IAgentProcess? Process { get; set; }

    public Guid? RunId { get; set; }

    public string? StopResult { get; set; }

    public string? StopReason { get; set; }

    // session
    public Guid? SessionId { get; set; }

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
