using System.Text.Json;

namespace Coordboard.Client.Server;

// DTOs of docs/dev/CLIENT-API.md. JSON is camelCase (System.Text.Json web defaults).

public sealed record OidcDiscovery(Uri AuthorizationEndpoint, Uri TokenEndpoint, Uri? EndSessionEndpoint,
    Uri? DeviceAuthorizationEndpoint = null);

/// <summary>CB-2168 / CB-2137: the device authorization answer (RFC 8628).</summary>
public sealed record DeviceAuthorizationResponse(string DeviceCode, string UserCode, string VerificationUri,
    string? VerificationUriComplete, int ExpiresIn, int Interval);

public sealed record OidcTokenResponse(string AccessToken, int ExpiresIn, string? RefreshToken, string? IdToken);

/// <summary>An access token and its lifetime in seconds.</summary>
public record IssuedToken(string AccessToken, int ExpiresIn);

/// <summary>CB-491: a short-lived per-task agent token carrying the card key and its claim fence.</summary>
public sealed record TaskToken(string AccessToken, int ExpiresIn, string CardKey, long Fence) : IssuedToken(AccessToken, ExpiresIn);

public sealed record EnrollRequest(string Name, string PublicKey);

public sealed record EnrollResponse(Guid DeviceId, string Status, string Fingerprint);

/// <summary>CB-1568: one project the signed-in person can open (GET /projects), for the enrolment failure page.</summary>
public sealed record AccessibleProject(string Key, string? Name = null);

public sealed record DeviceInfo(string Status, string? Name, string? Fingerprint, DateTimeOffset? LastSeenAt);

public sealed record AgentHomeInfo(string Handle, bool Exists, string? Kind, Guid? HomeDeviceId, string? HomeDeviceName, bool Attached = false);

public sealed record AgentInfo(
    Guid ParticipantId,
    string Handle,
    string? Name,
    string? App,
    string? Model,
    IReadOnlyList<string>? Roles,
    bool Paused,
    bool Retired,
    DateTimeOffset? LimitUntil,
    string? WorkDir = null, // CB-727: the board's run settings (folder and run recipe) and their version
    string? RunCommand = null,
    string? RunArgs = null,
    int SettingsVersion = 0,
    int AppliedSettingsVersion = 0,
    string? Conversation = null, // CB-754: compact (default) or fresh: how a Kilo agent's conversation is kept
    bool? AutoCompact = null, // CB-2018: false: never compact or replace a conversation because of its size (null: an older board, on)
    string? StartMode = null, // CB-3615: how a Claude Code agent starts next: checks or bypass (null: another app or an older board: checks)
    IReadOnlyList<string>? HandoverStatuses = null, // CB-2933: every status name that hands a card over in this project (null: an older board)
    int? ContextTokenLimit = null, // CB-3244: the project's run limits (null: an older board)
    int? MaxRunMinutes = null,
    int? UnreadRepeatLimit = null);

/// <summary>
/// CB-3898: whether a Claude Code agent can use bypass mode on this computer, as the client tells the board. Only the reason's name
/// goes there, no path and no value.
/// </summary>
public static class BypassUse
{
    public const string Usable = "usable";

    /// <summary>The client runs as root: Claude Code refuses bypass mode for it.</summary>
    public const string Root = "runs_as_root";

    /// <summary>The agent's own start options on this computer name another permission mode.</summary>
    public const string OwnOption = "own_option";

    /// <summary>The git hooks that refuse a push to main could not be written.</summary>
    public const string GitHooks = "git_hooks";

    public static string Say(string reason) => reason switch
    {
        Root => "the client runs as root here, and Claude Code refuses bypass mode for root",
        OwnOption => "this agent's own start options name another permission mode",
        _ => "the git hooks that refuse a push to main could not be written",
    };
}

/// <summary>
/// CB-4402: whether a Claude Code agent can start in Auto mode on this computer, as the client tells the board. Only this name goes
/// there. The board offers the mode for <see cref="Open"/> only, and says then that shell commands can leave the agent's folder.
/// </summary>
public static class AutoUse
{
    /// <summary>It can start in Auto mode; shell commands can leave its folder.</summary>
    public const string Open = "open";

    /// <summary>The client does not run in a Claude cloud session.</summary>
    public const string NotCloud = "not_cloud";

    /// <summary>The agent's own start options, or this computer's own arguments, name a permission mode or settings.</summary>
    public const string OwnOption = "own_option";

    /// <summary>The git hooks that refuse a push to main could not be written.</summary>
    public const string GitHooks = "git_hooks";

    /// <summary>The installed Claude Code is too old, or could not say its version.</summary>
    public const string OldClaude = "old_claude";

    public static string Say(string reason) => reason switch
    {
        NotCloud => "the client does not run in a Claude cloud session",
        OwnOption => "this agent's own start options name another permission mode or settings",
        OldClaude => $"it needs Claude Code {Agents.Claude.AutoMode.Needs} or later",
        _ => "the git hooks that refuse a push to main could not be written",
    };
}

/// <summary>CB-3615: the board's answer before a start: <c>checks</c>, <c>bypass</c> or <c>auto</c> (CB-4402), why, and who chose it when.</summary>
public sealed record StartModeAnswer(string Mode, string Reason, string? By = null, DateTimeOffset? At = null)
{
    public const string Checks = "checks";
    public const string Bypass = "bypass";
    public const string Auto = "auto";
}

/// <summary>
/// ClaimCard (CB-63): the board also claims the next card for a free agent with the task_claim rules. Supervised (CB-494):
/// the claim is this client supervisor's: the board starts the card's run step, counts an attempt and reaps it when the lease
/// runs out.
/// </summary>
/// <remarks>
/// CommandCheck (CB-3067): this client starts a card's commands only after the owner of its computer allowed them. A board
/// that knows the check gives a supervised card to no client that does not say so.
/// </remarks>
public sealed record ClaimRequest(Guid SessionId, int Max, string Mode = "prompt", bool ClaimCard = false, bool Supervised = false,
    bool CommandCheck = true);

/// <summary>CB-494: a card's claim after a fenced write (heartbeat or run-step change): its fence, lease and run step.</summary>
public sealed record CardLease(long Fence, DateTimeOffset? LeaseUntil, string? RunStep, bool Urgent = false);

/// <summary>
/// CB-495 (sop-v2/02 §2): the supervisor's checkpoint for a card it drives, stored by the board on every heartbeat and
/// kept through a reap so the next claim can resume (session, worktree, last commit, progress, next prompt, last run).
/// </summary>
public sealed record SupervisedCheckpoint(string Cli, string? SessionId, string? Branch, string? Worktree,
    string? LastCommit, int ToolCalls, string? NextPrompt = null, SupervisedLastRun? LastRun = null);

/// <summary>CB-495: how the last turn ended, as the checkpoint carries it.</summary>
public sealed record SupervisedLastRun(string Result, int? ExitCode, DateTimeOffset At);

/// <summary>CB-496: the agent's ack as the board keeps it on the card (board_ack with the run's task token).</summary>
public sealed record AgentReportDto(string Status, string Summary, long Fence, DateTimeOffset At);

/// <summary>CB-496: GET /agents/{handle}/cards/{card}/run: the card's run read fresh for the supervisor's check step.</summary>
public sealed record CardRunDto(string Card, string Status, string StatusCategory, long Fence, string? RunStep, string? SupervisorId,
    int Nudges, int MaxNudges, AgentReportDto? AgentReport, string? Spec = null);

public sealed record ClaimedMessage(
    long Number,
    Guid Id,
    string Priority,
    string? From,
    string? Title,
    string? Body,
    string? Card,
    bool StillOpen,
    string? Kind = null,
    string? CardTitle = null);

/// <summary>
/// CB-613: one open item in a peek, for the wake prompt. Board-made fields only (kind, priority, sender handle, card key,
/// the card's own title): never a message body or a message title, so no sender's free text can steer a session.
/// </summary>
public sealed record PeekItem(string Kind, string Priority, string? From, string? Card, string? CardTitle);

/// <summary>
/// The agent's current card. Fence, RunStep, Supervised and SupervisorId (CB-494) describe the claim, so the supervisor
/// drives a card it claimed (or recovers one it still holds after a restart) with fenced writes. PlanRequired (CB-362)
/// is set when the card needs an approved plan first, so the next run starts read-only.
/// </summary>
public sealed record CurrentCard(string Key, string? Title, string? Status, string? Prompt,
    long? Fence = null, string? RunStep = null, bool Supervised = false, string? SupervisorId = null, bool PlanRequired = false,
    string? Checkpoint = null);

public sealed record ClaimResponse(
    IReadOnlyList<ClaimedMessage> Messages,
    string? Notices,
    string? UnreadFingerprint,
    CurrentCard? CurrentCard,
    bool Paused,
    bool CardClaimed = false,
    bool WorkWaiting = false,
    TaskToken? TaskToken = null, // CB-543, CB-491
    IReadOnlyList<PeekItem>? PeekItems = null, int PeekCount = 0, bool Stop = false, // CB-613
    string? LeftOut = null); // CB-3340: cards the claim left out and why, also when it gave no card; an older board does not say

public sealed record SessionStart(Guid SessionId, string? CardKey, string? HandoverNote);

/// <summary>CB-418: one of an agent's message receipts on the board, for the console's Inboxes page.</summary>
public sealed record ReceiptStateDto(
    int Number, string Title, string From, string Priority, string? Card, DateTimeOffset CreatedAt, DateTimeOffset? DeliveredAt,
    DateTimeOffset? ReadAt, DateTimeOffset? DoneAt, string? Outcome, string? Note, string? WaitsOn, bool Blocked, bool Held, bool StillOpen, bool Escalated);

/// <summary>An agent's workspace as the client found it (CB-97).</summary>
public sealed record WorkspaceReport(bool Repo, string? Remote, string? Head);

/// <summary>CB-1202: whether the agent speaks ACP v1, as a live handshake found (POST /agents/{handle}/acp).</summary>
public sealed record AcpReport(bool Supported, int? Protocol, string? Agent, List<string> AuthMethods, string? Reason,
    bool? TakesImages = null, bool? TakesFiles = null);

/// <summary>CB-1713: one numbered console session event uploaded by the device.</summary>
public sealed record ConsoleEventUpload(long Sequence, string Kind, JsonElement Data);

/// <summary>CB-1713: a batch of console session events (POST /agents/{handle}/console/{sessionId}/events).</summary>
public sealed record ConsoleUploadRequest(List<ConsoleEventUpload> Events);

/// <summary>CB-1713: the board's answer to an event upload.</summary>
public sealed record ConsoleUploadAnswer(int Accepted, int Duplicates, int Watchers);

/// <summary>CB-1713: how many pages are watching the agent's console now.</summary>
public sealed record ConsoleWatchersAnswer(int Count);

/// <summary>CB-512 (sop-v2/07 §6): an active fleet-wide provider circuit breaker.</summary>
public sealed record ProviderBreakerDto(string Provider, string Kind, string Reason, DateTimeOffset PausedUntil, DateTimeOffset TrippedAt, string? TrippedBy);

/// <summary>CB-2892: whether the board had a pause of a failed sign-in to end.</summary>
public sealed record EndedPauseDto(bool Ended);

/// <summary>The commits a merge of the card needs (CB-97 merge preflight).</summary>
public sealed record MergeCommits(string? Card, IReadOnlyList<string> Commits);

/// <summary>CB-3029: the project's setting for the hand-over's line about removed and skipped tests; no list: the usual marks.</summary>
public sealed record TestChangeSetting(bool Enabled, IReadOnlyList<string>? SkipPatterns);

/// <summary>A card the board wants checked against the trunk, with its commits (CB-99).</summary>
public sealed record TrunkCandidate(string Card, IReadOnlyList<string> Commits);

/// <summary>Every commit of the card is on the trunk in the agent's workspace (CB-99).</summary>
public sealed record OnTrunkReport(string Card, string Trunk, string? Head, string? Repo, IReadOnlyList<string> Commits);

/// <summary>One ended run. CB-3760: <c>PaidByUse</c> says whether the run is charged by use; left out when it is not known. Never how the app is signed in.</summary>
public sealed record RunReport(
    Guid SessionId,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string Result,
    int? ExitCode,
    bool FreshSession,
    long? ContextTokens,
    long? TokensIn,
    long? TokensOut,
    IReadOnlyList<long> MessageNumbers,
    string? UnreadFingerprint,
    string? Error,
    bool LoopDetected,
    string? CardKey = null,
    string? Summary = null,
    decimal? CostUsd = null,
    string? TranscriptPath = null,
    bool HandStarted = false,
    bool? PaidByUse = null);

/// <summary>
/// CB-357: what the client reports about itself and each agent homed on it, on every sync (replaced on the board each
/// time). Paths and command lines only: never a token, a secret, an environment variable or a file's contents.
/// </summary>
/// <summary>CB-371: one doctor event (kind finding, fixed, fix-failed or resolved) for the board's agent.health.</summary>
public sealed record HealthEvent(
    string Kind, string FindingId, string? Check, string? Agent, string? Severity, string? Title, string? Evidence,
    string? Fix, string? FixKind, string? Detail = null);

public sealed record HealthReport(IReadOnlyList<HealthEvent> Events);

/// <summary>CB-583: one console action reported to the board, matching the local action log (no secret).</summary>
public sealed record ClientActionReport(
    string? Agent, string Action, string Result, bool Ok, string? Who, string? Reason, DateTimeOffset? At);

/// <summary>
/// CB-728: the board's client build feed for this OS: the build's version (<c>10.0.0+&lt;sha&gt;</c>), its zip's file name,
/// size and SHA-256 (hex). <c>Url</c> is informational; the zip is read through the device's own connection.
/// </summary>
/// <summary>CB-725: the board's answer to a command step: go on (<c>Run</c>), or stop because it is expired or finished.</summary>
public sealed record DeviceCommandProgressAnswer(bool Run, string Status, string? Reason);

public sealed record ClientBuildManifest(string Version, string File, long Size, string Sha256, string? Os = null, string? Url = null)
{
    /// <summary>CB-4201: the address of the version's notes, for the page's "What is new"; null without notes or from an older board.</summary>
    public string? Notes { get; init; }

    /// <summary>CB-4201: what a person should read before the update, from the notes; null when they name nothing.</summary>
    public string? Warning { get; init; }
}

/// <summary>CB-583: the board's row for one action, as the Audit page reads it.</summary>
public sealed record ClientActionDto(
    Guid Id, Guid DeviceId, string Handle, DateTimeOffset At, string Action, string Result, bool Ok, string? Who, string? Reason);

public sealed record ClientReport(string? ClientVersion, int Port, string? WorkRoot, IReadOnlyList<AgentReport> Agents, IReadOnlyList<Agents.CliStatus>? Clis = null,
    WorkRulesReport? WorkRules = null, // CB-2493
    bool StartModes = true, // CB-3615: this client asks the board before every Claude Code start, so the board may offer bypass mode
    HttpAddressState? HttpAddress = null, // CB-3350
    Agents.TestQueueReport? TestQueue = null, // CB-3356
    bool RunsAsRoot = false); // CB-4349: the board greys bypass mode out beforehand; Claude Code refuses it for root

/// <summary>CB-2493: the command list of the Claude agents here, for the page that asks for the yes. The fingerprint names the exact list.</summary>
public sealed record WorkRulesReport(int Version, string Fingerprint, IReadOnlyList<WorkRuleGroup> Groups, IReadOnlyList<string> Agents,
    bool Approved, string? ApprovedFingerprint, IReadOnlyList<string> RemainingFiles);

/// <summary>CB-2493: one group of the list: what is allowed, or what stays refused.</summary>
public sealed record WorkRuleGroup(string Key, bool Refused, IReadOnlyList<string> Commands);

/// <summary>CB-2493: what an agent can do here, one line per thing (<see cref="Agents.ReadinessKeys"/>).</summary>
public sealed record ReadinessReport(int Version, string Fingerprint, DateTimeOffset? CheckedAt, IReadOnlyList<ReadinessItem> Items);

/// <summary>CB-2493: one line: its state (ok, failed, missing, waiting, untried), a plain reason, and what the board may offer.</summary>
public sealed record ReadinessItem(string Key, string State, string? Reason = null, string? Action = null);

/// <summary>CB-357: how one agent runs on this client and where to open it (see <see cref="ClientReport"/>).</summary>
public sealed record AgentReport(
    string Handle,
    string Mode,
    string? App,
    string? Command,
    string? ResumeRunCommand,
    string? CliFoundAt,
    string? CliFoundVia,
    string? WorkDir,
    string? Branch,
    Guid? SessionId,
    DateTimeOffset? SessionStartedAt,
    string? TranscriptPath,
    string? ResumeCommand,
    int? WrapperPid,
    string? WrapperCommand,
    DateTimeOffset? AttachedAt,
    string? McpSettingsFile,
    string Status,
    string? StatusReason,
    DateTimeOffset? StatusSince,
    DateTimeOffset? NextWakeAt,
    string? Model = null,
    IReadOnlyList<string>? Models = null, // CB-727: the models this device can run for the agent
    int? SettingsVersion = null, // CB-727: the board's run-settings version this client applied
    string? Gate = null, // CB-1310: a test gate running in the agent's work folder ("coord tests since 03:12 UTC"): activity
    string? AutoApprove = null, // CB-2176: Kilo auto-approve for a headless session ("on" / "off"); null for other apps
    bool? CanWork = null, // CB-2497: may a client-run Claude Code agent change files? null: not known (another app or mode)
    string? CannotWorkReason = null, // the end of "It can't work yet: ..."
    ReadinessReport? Readiness = null, // CB-2493
    RulesNotice? RulesNotice = null, // CB-2919: only for a client-run Claude Code agent with something to say
    bool StartModeByHand = false, // CB-3615: somebody set bypass mode for a Claude Code agent in a file on this computer
    StartOptionsReport? StartOptions = null, // CB-3617: only for a Claude Code agent
    HttpAddressUse? HttpAddress = null, // CB-3350: null when it never called the old address
    string? QueuedGate = null, // CB-2816: its test that waits for its turn ("CB-12 review (#2, eta ~12 min)"), whatever the status reason says
    OwnRunReport? Run = null, // CB-4263: null when no run of the client's own goes
    string? Bypass = null, // CB-3898: BypassUse, for a Claude Code agent
    string? Auto = null); // CB-4402: AutoUse, for a Claude Code agent; null: not known yet

/// <summary>
/// CB-4263: the run this client started for the agent and that still goes, whatever the status says (one that waits in the gate
/// queue is reported as waiting). For how many seconds, not since when: the computer's clock may be wrong.
/// </summary>
public sealed record OwnRunReport(double Seconds, string? Card)
{
    /// <summary>For the client itself: which run this is. The board gets only the seconds.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset StartedAt { get; init; }
}

/// <summary>CB-3350: how often an agent called its old HTTP address, and when first and last.</summary>
public sealed record HttpAddressUse(DateTimeOffset FirstSeen, DateTimeOffset LastSeen, long Calls);

/// <summary>CB-3350: whether the old HTTP address works on this computer, and whether a person set it (else it is the default).</summary>
public sealed record HttpAddressState(bool On, bool Set);

/// <summary>
/// CB-3617: the start options a person chose for the agent on this computer, for the board to show. The board can't change them.
/// <c>RunsWithOld</c>: the session that goes on now began before the last change.
/// </summary>
public sealed record StartOptionsReport(IReadOnlyList<StartOptionItem> Options, bool RunsWithOld);

/// <summary>One option: its name without dashes, its value with secrets hidden, and what it does (null: this client doesn't know it).</summary>
public sealed record StartOptionItem(string Name, string? Value, string? What);

/// <summary>
/// CB-2919: an agent that works, but with older or wider rules than the list. <c>WaitsForYes</c>: nobody has said yes to this
/// client's list, so the rules it had stay. <c>Wider</c>: what lets it change files outside its work folder.
/// </summary>
public sealed record RulesNotice(bool WaitsForYes, string? Wider = null);

/// <summary>CB-357: how an agent runs on its client.</summary>
public static class AgentModes
{
    /// <summary>The client starts the app's CLI itself, headless (no window).</summary>
    public const string ClientRun = "client-run";

    /// <summary>An interactive session a person started under <c>coordboard-client run &lt;handle&gt; -- &lt;cmd&gt;</c>.</summary>
    public const string RunAttached = "run-attached";

    /// <summary>An interactive app that starts <c>coordboard-client mcp &lt;handle&gt;</c> (or the client's HTTP MCP) from its MCP settings.</summary>
    public const string McpAttached = "mcp-attached";

    /// <summary>CB-545: an interactive Kilo session (<c>coordboard-client kilo-session</c>) the client wakes with a prompt on a board push.</summary>
    public const string KiloSession = "kilo-session";

    /// <summary>CB-558: the report status of a Kilo session whose last push could not be delivered (the reason says why).</summary>
    public const string KiloPushFailed = "push-failed";
}

/// <summary>CB-357: where an app's CLI was found.</summary>
public static class CliFoundVia
{
    public const string Configured = "configured";
    public const string Path = "path";
    public const string ClaudeDesktop = "claude-desktop";
}

/// <summary>A usage limit: until when, its window (5h, weekly, quota) and, CB-767, the hand-over note (the work in progress).</summary>
public sealed record LimitReport(DateTimeOffset Until, string Window, string? Note = null);

/// <summary>CB-363: a stopped run's leftovers kept as a WIP commit (the board notes it on the card).</summary>
public sealed record WipReport(string? Card, string Commit, string Branch, IReadOnlyList<string> Files, string? Reason);

/// <summary>§5 register an agent (user token, project admin).</summary>
public sealed record RegisterAgentRequest(string Handle, string? Name, string? App, string? Model, IReadOnlyList<string> Roles, Guid? HomeDeviceId);

public sealed record RegisteredAgent(Guid ParticipantId, string Handle, string? Name, string? App, string? Model, Guid? HomeDeviceId);

/// <summary>
/// CB-3067: what this computer did with commands from the board. Action: <c>allowed</c> (its owner said yes in a terminal),
/// <c>refused</c> (a card or the merge step was not run: Card names it) or <c>revoked</c> (the owner took the yes back).
/// </summary>
public sealed record CardCommandsReport(string Action, string? Card, IReadOnlyList<string> Commands);

/// <summary>CB-676: the merge queue as the client worker sees it (no secret).</summary>
/// <remarks>CB-3067: <see cref="VerifyCommands"/> are the commands a turn would run here (null: an older board does not say).</remarks>
public sealed record MergeWorkerQueue(string? Card, string? Title, bool CanClaim, string? Reason, string? Repo, string? TargetBranch,
    IReadOnlyList<string>? VerifyCommands = null);

/// <summary>CB-676: one claimed merge turn. <see cref="CredentialHandle"/> names a secret in the OS store, not the secret.</summary>
public sealed record MergeWorkerTurn(
    string TurnId,
    string Card,
    string Title,
    string Repo,
    string TargetBranch,
    string SourceBranch,
    IReadOnlyList<string> ApprovedRange,
    IReadOnlyList<string> VerifyCommands,
    string CredentialHandle,
    DateTimeOffset CredentialExpiresAt);

/// <summary>
/// One server-sent event from the device push stream (§8). <paramref name="Seq"/> is the project's push sequence (the
/// SSE id, CB-352): the client keeps it per project, resumes from it on reconnect, and ignores an event it already applied.
/// </summary>
public sealed record PushEvent(string Event, JsonElement Data, long? Seq = null)
{
    public Guid? ParticipantId =>
        Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty("participantId", out var p)
        && p.ValueKind == JsonValueKind.String && p.TryGetGuid(out var g) ? g : null; // CB-1880: a null id must not throw

    public string? Kind =>
        Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;

    /// <summary>CB-2179: a self-flagged message push is for an external bridge listener, never a wake for this client.</summary>
    public bool IsSelf =>
        Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty("self", out var s) && s.ValueKind == JsonValueKind.True;
}

/// <summary>
/// CB-30: one long-poll answer (GET /projects/{key}/events): the project's head, whether the client must reload its state
/// (<c>resync</c>), the digest when a long gap was coalesced, and the events (oldest first).
/// </summary>
public sealed record PushPollResult(long Head, bool Resync, JsonElement? Digest, IReadOnlyList<PushEvent> Events);

public static class RunResults
{
    public const string Ok = "ok";
    public const string Error = "error";
    public const string Killed = "killed";
    public const string Cancelled = "cancelled";
    /// <summary>
    /// CB-1100: another session took the agent over (not a failure, not a restart). The board reads this name, not the
    /// error text; Coord.Client.Tests (ClientServerWireTests) checks the board accepts every name here.
    /// </summary>
    public const string TakenOver = "taken_over";
    public const string Loop = "loop";
    public const string Timeout = "timeout";
    /// <summary>CB-497: the run printed nothing for the idle timeout (a hung agent).</summary>
    public const string Stalled = "stalled";
    /// <summary>CB-515: the supervisor stopped the turn to deliver an urgent card message (not a failure, not a nudge).</summary>
    public const string Interrupted = "interrupted";
    public const string Stuck = "stuck";
}

/// <summary>The server refused the call (status code + problem text).</summary>
public sealed class ServerApiException(int status, string message, string? errorCode = null) : Exception(message)
{
    public int Status { get; } = status;

    /// <summary>CB-2168: the OAuth/OIDC <c>error</c> code from the JSON answer (e.g. authorization_pending, slow_down).</summary>
    public string? ErrorCode { get; } = errorCode;

    /// <summary>
    /// CB-3489: the board's own words, for a person to read: the message without the request line that
    /// <see cref="HttpServerApi"/> puts in front of it (<c>POST /path → 400: </c>).
    /// </summary>
    public string Words
    {
        get
        {
            var line = $" → {Status}: ";
            var at = Message.IndexOf(line, StringComparison.Ordinal);
            return at < 0 ? Message : Message[(at + line.Length)..];
        }
    }

    public bool IsUnauthorized => Status is 401;

    public bool IsForbidden => Status is 403;

    /// <summary>
    /// CB-2012: what the client says when the board refuses its sign-in for something only a person does in the browser
    /// (the client's sign-in is a limited pass: list projects, enrol this computer, set up agents).
    /// </summary>
    public const string BrowserOnlyMessage =
        "Do this in the board in your browser, signed in: the coordboard client's sign-in can't (it only lists projects, connects this computer and sets up agents).";

    /// <summary>CB-2012: the board's refusal of the client's limited pass (a 403 naming the coordboard client).</summary>
    public static bool IsBrowserOnly(int status, string? detail) =>
        status == 403 && detail is not null && detail.Contains("the coordboard client cannot do this", StringComparison.OrdinalIgnoreCase);

    public bool IsConflict => Status is 409;
}

/// <summary>CB-493: supervisor register / heartbeat body and response.</summary>
public sealed record SupervisorInstanceBody(Guid Instance);

public sealed record SupervisorStateDto(Guid? Instance, bool Draining, DateTimeOffset? LastSeenAt,
    bool? HttpAgentAddressAllowed = null); // CB-3350: the workspace's switch; null from an older board
