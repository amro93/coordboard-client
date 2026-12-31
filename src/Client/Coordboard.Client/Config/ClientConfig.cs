using System.Text.Json;
using System.Text.Json.Serialization;

namespace Coordboard.Client.Config;

/// <summary>
/// The local <c>client.json</c>: where the server is, which project and device this client is,
/// and how each agent app is started. It never holds secrets (tokens and keys live in the OS
/// credential store) and never holds board switches (those are rows on the server).
/// </summary>
public sealed class ClientConfig
{
    public string? Server { get; set; }
    public string? Tenant { get; set; }
    public string? Project { get; set; }
    public Guid? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? Fingerprint { get; set; }

    /// <summary>
    /// CB-4139: a random id of this installation, made at its first sign-in and sent with each one, so the board tells a retry
    /// of this computer from another computer of the same name. Not there before, so the copies of an image on which the client
    /// was never connected get one each. Machine-level.
    /// </summary>
    public string? Installation { get; set; }

    public int Port { get; set; } = 7788;

    /// <summary>
    /// CB-681: the board's web app (the dashboard), where its docs and runbooks are read: <c>boardWebUrl</c> in
    /// client.json, <c>https://board.example.com</c>. The API server is not the web app (on this machine the server is
    /// http://localhost:8080 while the dashboard is http://localhost:8082), so the alerts' runbook links need this to
    /// open; when it is unset the console shows the runbook section's name instead of a link. Machine-level, like the
    /// other connection settings.
    /// </summary>
    public string? BoardWebUrl { get; set; }

    /// <summary>CB-3244: the values this file gets when nobody chose one; they bound no project's limit (<see cref="Agents.ProjectLimits"/>).</summary>
    public const int BuiltInContextLimitTokens = 150_000, BuiltInMaxRunMinutes = 60;

    /// <summary>
    /// A run whose context passed this many tokens makes the next wake start a fresh session. The project's own limit counts
    /// when it is lower, or when this one is the built-in value: read it through <see cref="Agents.ProjectLimits"/>.
    /// </summary>
    public int ContextLimitTokens { get; set; } = BuiltInContextLimitTokens;

    /// <summary>
    /// A run that worked longer than this is killed and reported as <c>timeout</c>. Time in which its turn has ended and only
    /// a background command runs does not count (CB-2351). Beside the project's limit it counts as <see cref="ContextLimitTokens"/> does.
    /// </summary>
    public int MaxRunMinutes { get; set; } = BuiltInMaxRunMinutes;

    /// <summary>
    /// CB-497 (sop-v2/15, chaos C1): a supervised run that prints nothing for this many seconds is *stalled*: it is
    /// stopped and the next nudge turn says so. The default (20 min) is above the longest silent tool call (a long build);
    /// the chaos test sets it low to make a hang visible.
    /// </summary>
    public int IdleTimeoutSeconds { get; set; } = 1200;

    /// <summary>
    /// CB-1974: the limits for the agents' console sessions on this computer (<see cref="AcpLimits"/>). Kept as it is written, so
    /// a wrong value in it does not make the whole file unreadable. Machine-level.
    /// </summary>
    public System.Text.Json.JsonElement? Acp { get; set; }

    /// <summary>Messages per claimed batch (SOP 12: at most 5).</summary>
    public int BatchSize { get; set; } = 5;

    /// <summary>Command templates per agent app (<c>claude-code</c>, <c>codex</c>, …). Missing apps get the built-in defaults.</summary>
    public Dictionary<string, AdapterConfig> Adapters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-agent local settings (working folder, app override), keyed by handle.</summary>
    public Dictionary<string, AgentLocalConfig> Agents { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// CB-1463: the folders under which the board may set an agent's work folder on this machine
    /// (<c>agentWorkRoots</c>). Empty: the parent folders of this machine's agents' own work folders, so moving an agent
    /// between sibling worktrees works and a folder elsewhere (another user's profile) is refused.
    /// </summary>
    public List<string> AgentWorkRoots { get; set; } = [];

    /// <summary>
    /// CB-1463: run-recipe flags this machine accepts on top of the built-in ones (<c>allowedRunFlags</c>, e.g.
    /// <c>--model</c>). A recipe with any other flag is not started.
    /// </summary>
    public List<string> AllowedRunFlags { get; set; } = [];

    /// <summary>
    /// CB-655: a per-CLI path on this machine (<c>agentClis.claude-code.path</c>): tried before PATH. Machine-level, like
    /// the CLIs themselves (decision #69), so it belongs at the top level of client.json.
    /// </summary>
    public Dictionary<string, AgentCliPath> AgentClis { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// CB-2286: install the Claude ACP adapter (and a private Node.js when it needs one) by itself when a Claude Code agent
    /// here lacks it (<c>autoInstallClaudeAcp</c>, on by default). Off: the Install button and the PO's approval. Machine-level.
    /// </summary>
    public bool AutoInstallClaudeAcp { get; set; } = true;

    /// <summary>
    /// CB-3350: the old per-agent HTTP address (<c>httpAgentAddress</c>), being retired: true or false for the whole computer.
    /// Not set: it works only for an agent that already has its secret (linked before 2026-12-07). Machine-level.
    /// </summary>
    public bool? HttpAgentAddress { get; set; }

    /// <summary>
    /// CB-342: the machine's run slots per agent app (<c>claude-code</c>: 3), shared by every project this client serves.
    /// An app not listed has no cap. Belongs to the machine, so it is read from the top level of client.json.
    /// </summary>
    public Dictionary<string, int> RunSlots { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// CB-494: how many cards the supervisor drives at once on this machine, across every project and app (0 = no cap
    /// besides <see cref="RunSlots"/>). The supervisor claims only while fewer runs than this are going.
    /// </summary>
    public int MaxConcurrentTasks { get; set; }

    /// <summary>
    /// CB-506: machine-wide root for bare mirrors (<c>mirrors/</c>) and per-card supervised worktrees (<c>wt/&lt;project&gt;/&lt;repo&gt;/&lt;card&gt;-f&lt;fence&gt;</c>).
    /// Null uses <c>%LOCALAPPDATA%/coordboard/worktrees</c>.
    /// </summary>
    public string? WorktreesRoot { get; set; }

    public string EffectiveWorktreesRoot() =>
        !string.IsNullOrWhiteSpace(WorktreesRoot)
            ? WorktreesRoot
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "coordboard", "worktrees");

    /// <summary>
    /// CB-495: how often the supervisor renews the lease of a card a supervised agent drives (minutes, default 4), and how
    /// many renewals in a row may fail before the client self-fences (kills the agent) so its lease cannot run out under it
    /// (default 2). At startup <c>HeartbeatEveryMinutes x (MaxHeartbeatFailures + 1)</c> must be less than the 15-minute lease.
    /// </summary>
    public int HeartbeatEveryMinutes { get; set; } = 4;

    public int MaxHeartbeatFailures { get; set; } = 2;

    public const int DefaultVerifyMaxMinutes = 40;

    /// <summary>
    /// CB-3129: how many minutes a supervised card's build, test and acceptance commands may take together after the agent said
    /// done; 0 or less means the default. Each command has 10 minutes of its own. Machine-level.
    /// </summary>
    public int VerifyMaxMinutes { get; set; } = DefaultVerifyMaxMinutes;

    /// <summary>
    /// CB-720: auto-start a Kilo session when a Kilo agent has work waiting with no live session for this many minutes
    /// (0 = off, default until proven).
    /// </summary>
    public int KiloAutoStartMinutes { get; set; }

    /// <summary>
    /// CB-676: the client merge worker. Off by default on every machine; the PO turns it on for a client, and the board
    /// must also name this device as the project's merge worker. The push credential is kept in the OS store, never here.
    /// </summary>
    public MergeWorkerConfig MergeWorker { get; set; } = new();

    /// <summary>
    /// CB-2304: the device sponsor said yes once to the standard command rules for headless Claude agents. Until then no
    /// agent folder gets them (<see cref="Setup.HeadlessPermissions.Apply"/> refuses), so a new agent is shown as unable to
    /// run commands instead of having its runs refused.
    /// </summary>
    public bool HeadlessPermissionsApproved { get; set; }

    /// <summary>CB-2304 (review item 1): the list hash the sponsor approved (<see cref="Setup.HeadlessPermissions.ListHash"/>); an approval for another list is not in force.</summary>
    public string? HeadlessPermissionsListHash { get; set; }

    /// <summary>
    /// CB-2493: the fingerprint of the command list a person allowed for this project from the board
    /// (<see cref="Setup.WorkRules.Fingerprint"/>); null: no yes from the board. It is each project's own.
    /// </summary>
    public string? WorkRulesFingerprint { get; set; }

    /// <summary>CB-2493: the project's own commands in the list that was allowed.</summary>
    public List<string> WorkRulesCommands { get; set; } = [];

    /// <summary>
    /// CB-2493: every project command this client was ever allowed to write into an agent's folder. It outlives the yes, so a
    /// later, shorter list still finds the older ones in the files and removes them.
    /// </summary>
    public List<string> WorkRulesWritten { get; set; } = [];

    /// <summary>
    /// CB-3501: folders on this computer, beside an agent's own work copies, that its reading commands may read without asking
    /// (<c>coordboard-client headless-rules read-folder</c>, typed in a terminal). The agent's own work copies of a repository
    /// named here count too. For every project of this client.
    /// </summary>
    public List<string> WorkRulesReadFolders { get; set; } = [];

    /// <summary>
    /// CB-3067: the commands of this project's cards, and of its merge step, that the owner of this computer allowed to run
    /// here (<c>coordboard-client card-commands approve</c>, typed in a terminal on this computer). Each entry is the exact
    /// text of one command; a command that is not in the list is never started. It is each project's own.
    /// </summary>
    public List<string> CardCommandsAllowed { get; set; } = [];

    /// <summary>
    /// CB-342: the other projects this client serves. The top-level server, tenant, project and device are the first
    /// enrolment (an existing single-project client.json keeps working as it is); each entry here is one more, with its
    /// own device, keys, tokens, agents and state. Machine settings (port, adapters, run slots, limits) stay top level.
    /// </summary>
    public List<EnrolmentConfig> Projects { get; set; } = [];

    /// <summary>
    /// CB-342: null for the first (top-level) enrolment; for another enrolment its key ("server/tenant/project"), which
    /// keeps its credentials (sign-in, agent MCP secrets) apart from the other projects'. Never saved.
    /// </summary>
    [JsonIgnore]
    public string? EnrolmentKey { get; set; }

    /// <summary>
    /// CB-342: the path of this project on the local client: "" for the first project (its old addresses keep working),
    /// "/projects/{key}" for another one (its MCP endpoint, sign-in callback and local API live under it).
    /// </summary>
    [JsonIgnore]
    public string LocalPrefix => EnrolmentKey is null ? "" : "/projects/" + Uri.EscapeDataString(Project ?? "");

    [JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Server) && !string.IsNullOrWhiteSpace(Project);

    [JsonIgnore]
    public Uri? ServerUri => Uri.TryCreate(Server?.TrimEnd('/'), UriKind.Absolute, out var u) ? u : null;

    /// <summary>CB-681: the board web app's origin, with a trailing slash so a relative doc path resolves under it.</summary>
    [JsonIgnore]
    public Uri? BoardWebUri => Uri.TryCreate(
        BoardWebUrl is { Length: > 0 } url ? url.TrimEnd('/') + "/" : null, UriKind.Absolute, out var u) ? u : null;

    public ClientConfig Clone() =>
        JsonSerializer.Deserialize<ClientConfig>(JsonSerializer.Serialize(this, ConfigStore.Json), ConfigStore.Json)!;
}

/// <summary>
/// CB-676: one project's client merge worker. <see cref="Enabled"/> is off by default (the PO turns it on for a machine);
/// <see cref="CredentialHandle"/> is the name the project admin registered on the board, and the secret under it lives in
/// the OS credential store (<c>CredentialKeys.MergeCredential</c>), never in this file.
/// </summary>
public sealed class MergeWorkerConfig
{
    public bool Enabled { get; set; }

    /// <summary>The project checkout the merge runs in (on, or able to fetch, the target branch). Null: the first agent's folder.</summary>
    public string? WorkDir { get; set; }

    /// <summary>The handle the board's merge worker settings name for this project.</summary>
    public string? CredentialHandle { get; set; }

    /// <summary>How often the client looks for a merge turn while enabled (seconds; the board's event is the fast path).</summary>
    public int PollSeconds { get; set; } = 30;
}

/// <summary>CB-342: one more project this client serves (the first one is the top level of client.json).</summary>
public sealed class EnrolmentConfig
{
    public string? Server { get; set; }
    public string? Tenant { get; set; }
    public string? Project { get; set; }
    public Guid? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? Fingerprint { get; set; }

    /// <summary>CB-2493: the command list allowed for this project (see <see cref="ClientConfig.WorkRulesFingerprint"/>).</summary>
    public string? WorkRulesFingerprint { get; set; }

    public List<string> WorkRulesCommands { get; set; } = [];

    public List<string> WorkRulesWritten { get; set; } = [];

    /// <summary>CB-3067: the commands allowed to run here for this project (see <see cref="ClientConfig.CardCommandsAllowed"/>).</summary>
    public List<string> CardCommandsAllowed { get; set; } = [];

    /// <summary>This project's agents (handles repeat across projects).</summary>
    public Dictionary<string, AgentLocalConfig> Agents { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"server/tenant/project": names the enrolment's credentials.</summary>
    [JsonIgnore]
    public string Key => $"{Server?.TrimEnd('/').ToLowerInvariant()}/{Tenant?.ToLowerInvariant() ?? "-"}/{Project?.ToUpperInvariant()}";
}

/// <summary>How to start one agent app. Placeholders: {sessionId} {prompt} {model} {handle} {project} {mcpUrl} {workDir}.</summary>
public sealed class AdapterConfig
{
    [JsonIgnore]
    public string Command { get => GivenCommand ?? ""; set => GivenCommand = value; }

    /// <summary>Arguments for a fresh session.</summary>
    [JsonIgnore]
    public List<string> FreshArgs { get => GivenFreshArgs ?? []; set => GivenFreshArgs = value; }

    /// <summary>Arguments to continue a session; empty = same as <see cref="FreshArgs"/>.</summary>
    [JsonIgnore]
    public List<string> ResumeArgs { get => GivenResumeArgs ?? []; set => GivenResumeArgs = value; }

    /// <summary>Appended when the agent has a model set.</summary>
    [JsonIgnore]
    public List<string> ModelArgs { get => GivenModelArgs ?? []; set => GivenModelArgs = value; }

    /// <summary>
    /// CB-362: appended when the current card requires plan approval before editing code. Makes the run read-only
    /// (disallowing the editing tools) while leaving the board MCP tools callable, so the agent can write the plan
    /// and ask for its approval. Claude Code's own <c>--permission-mode plan</c> is not used: it blocks the board tools.
    /// </summary>
    [JsonIgnore]
    public List<string> ReadOnlyArgs { get => GivenReadOnlyArgs ?? []; set => GivenReadOnlyArgs = value; }

    /// <summary><c>stdin</c> (default) or <c>arg</c> (the prompt is only passed through a {prompt} placeholder).</summary>
    [JsonIgnore]
    public string PromptVia { get => GivenPromptVia ?? "stdin"; set => GivenPromptVia = value; }

    /// <summary>Output parser: <c>claude-stream-json</c>, <c>codex-json</c>, <c>kilo-json</c>, <c>antigravity-stream-json</c> or <c>text</c>.</summary>
    [JsonIgnore]
    public string Parser { get => GivenParser ?? "text"; set => GivenParser = value; }

    /// <summary>
    /// CB-498: true: a run the client stopped (graceful stop) is resumed in the same session at the next wake; false: the
    /// next wake starts a fresh session (the fallback for a CLI not verified to resume after a stop, CB-485). Unset: true
    /// only for the apps the check verified (<see cref="DefaultAdapters.ResumesAfterStop"/>).
    /// </summary>
    public bool? ResumeAfterStop { get; set; }

    /// <summary>
    /// CB-32: the app compacts its own context when it grows, so a long session continues instead of starting fresh.
    /// Unset: true only for Claude Code (<see cref="Agents.SessionContinuity.CanCompact"/>).
    /// </summary>
    public bool? CanCompact { get; set; }

    /// <summary>
    /// CB-32: past this many context tokens the next wake starts a fresh session with a hand-over note; 0 = never fresh
    /// because of size. Unset: 0 for an app that compacts itself, else the client's <see cref="ClientConfig.ContextLimitTokens"/>.
    /// </summary>
    public int? ContextLimitTokens { get; set; }

    /// <summary>
    /// CB-435: how a usage limit is read from this app's output. <c>auto</c> (default): the built-in phrases, on every
    /// line for the <c>text</c> parser and on error lines for JSON parsers. <c>off</c>: never from output (an app whose
    /// own text often talks about limits); limits then come only from the board.
    /// </summary>
    [JsonIgnore]
    public string LimitDetection { get => GivenLimitDetection ?? "auto"; set => GivenLimitDetection = value; }

    /// <summary>
    /// CB-435: regular expressions (case-insensitive) that replace the built-in limit phrases for this app, e.g. only
    /// its real error line (<c>^error:.*quota</c>), so prose in the agent's answer is never read as a limit.
    /// </summary>
    [JsonIgnore]
    public List<string> LimitPatterns { get => GivenLimitPatterns ?? []; set => GivenLimitPatterns = value; }

    /// <summary>
    /// CB-794: where an attached session of this app (a person's own window, or a hand-attached agent) writes its provider
    /// errors, so the client sees a usage limit it never ran itself. File patterns with <c>{home}</c>, <c>{appdata}</c>,
    /// <c>{localappdata}</c> and <c>{workdirSlug}</c> (the work folder as Claude Code names its project folder) and a
    /// <c>*</c> in the file name. Empty: the built-in places (<see cref="Agents.AttachedLimitWatcher.DefaultSessionLogs"/>).
    /// </summary>
    [JsonIgnore]
    public List<string> SessionLogs { get => GivenSessionLogs ?? []; set => GivenSessionLogs = value; }

    [JsonIgnore]
    public Dictionary<string, string> Env { get => GivenEnv ?? new(StringComparer.Ordinal); set => GivenEnv = value; }

    // CB-4177: what client.json really says; null = left out. Only these are read and written, so a file with one setting
    // keeps that one setting when the client saves it.
    [JsonInclude, JsonPropertyName("command")]
    internal string? GivenCommand { get; set; }

    [JsonInclude, JsonPropertyName("freshArgs")]
    internal List<string>? GivenFreshArgs { get; set; }

    [JsonInclude, JsonPropertyName("resumeArgs")]
    internal List<string>? GivenResumeArgs { get; set; }

    [JsonInclude, JsonPropertyName("modelArgs")]
    internal List<string>? GivenModelArgs { get; set; }

    [JsonInclude, JsonPropertyName("readOnlyArgs")]
    internal List<string>? GivenReadOnlyArgs { get; set; }

    [JsonInclude, JsonPropertyName("promptVia")]
    internal string? GivenPromptVia { get; set; }

    [JsonInclude, JsonPropertyName("parser")]
    internal string? GivenParser { get; set; }

    [JsonInclude, JsonPropertyName("limitDetection")]
    internal string? GivenLimitDetection { get; set; }

    [JsonInclude, JsonPropertyName("limitPatterns")]
    internal List<string>? GivenLimitPatterns { get; set; }

    [JsonInclude, JsonPropertyName("sessionLogs")]
    internal List<string>? GivenSessionLogs { get; set; }

    [JsonInclude, JsonPropertyName("env")]
    internal Dictionary<string, string>? GivenEnv { get; set; }

    /// <summary>
    /// CB-4177: these settings, with what they leave out taken from the app's built-in ones. A value that is given wins, also
    /// an empty list. An older client wrote every value it was not given into the file too, the command as "": an app can't
    /// start without a command, so in such an entry a value that is only the empty default counts as left out.
    /// </summary>
    internal AdapterConfig Over(AdapterConfig builtIn)
    {
        ArgumentNullException.ThrowIfNull(builtIn);
        var filledIn = GivenCommand is not null && string.IsNullOrWhiteSpace(GivenCommand);
        return new AdapterConfig
        {
            Command = string.IsNullOrWhiteSpace(GivenCommand) ? builtIn.Command : GivenCommand,
            FreshArgs = List(GivenFreshArgs) ?? builtIn.FreshArgs,
            ResumeArgs = List(GivenResumeArgs) ?? builtIn.ResumeArgs,
            ModelArgs = List(GivenModelArgs) ?? builtIn.ModelArgs,
            ReadOnlyArgs = List(GivenReadOnlyArgs) ?? builtIn.ReadOnlyArgs,
            PromptVia = Text(GivenPromptVia, "stdin") ?? builtIn.PromptVia,
            Parser = Text(GivenParser, "text") ?? builtIn.Parser,
            ResumeAfterStop = ResumeAfterStop ?? builtIn.ResumeAfterStop,
            CanCompact = CanCompact ?? builtIn.CanCompact,
            ContextLimitTokens = ContextLimitTokens ?? builtIn.ContextLimitTokens,
            LimitDetection = Text(GivenLimitDetection, "auto") ?? builtIn.LimitDetection,
            LimitPatterns = List(GivenLimitPatterns) ?? builtIn.LimitPatterns,
            SessionLogs = List(GivenSessionLogs) ?? builtIn.SessionLogs,
            Env = GivenEnv ?? builtIn.Env,
        };

        List<string>? List(List<string>? given) => filledIn && given is { Count: 0 } ? null : given;
        string? Text(string? given, string empty) => filledIn && given == empty ? null : given;
    }
}

public sealed class AgentCliPath
{
    /// <summary>The executable to run; null or empty means PATH/detection.</summary>
    public string? Path { get; set; }

    /// <summary>CB-2286 (Claude ACP adapter only): start it with the installed Claude Code CLI, because it has no Claude binary of its own.</summary>
    public bool? UseInstalledClaude { get; set; }
}

public sealed class AgentLocalConfig
{
    public string? WorkDir { get; set; }
    public string? App { get; set; }

    /// <summary>
    /// CB-2493: true from an agent's first work folder on this computer until its first check has ended: it gets no work
    /// before. An agent that had its folder when this came never gets the mark.
    /// </summary>
    public bool FirstCheckDue { get; set; }

    /// <summary>Records the work folder; an agent that had none is new here, so its first check is due (CB-2493).</summary>
    public void SetWorkDir(string folder)
    {
        if (string.IsNullOrWhiteSpace(WorkDir)) FirstCheckDue = true;
        WorkDir = folder;
    }

    /// <summary>
    /// CB-2364: set by a device sign-in until the agent has its app: the app the person named, or "any" for the first one
    /// found on this computer (<see cref="Setup.SignInAgentApp"/>). Null: nothing to wait for.
    /// </summary>
    public string? PendingApp { get; set; }

    /// <summary>CB-63 (SOP 12): true: a wake of a free agent also claims its next card. Off by default (CB-543, PO 2026-12-01): the agent claims for itself with task_claim.</summary>
    public bool AutoClaim { get; set; }

    /// <summary>
    /// CB-494 (sop-v2/04): true: the client supervisor drives this agent. It claims the agent's next card itself while the
    /// machine is under <see cref="ClientConfig.MaxConcurrentTasks"/> (a supervised claim: fence, lease, run step, reaped when
    /// the lease runs out), renews the lease while a run goes, moves the run step (running, then checking), and drops the
    /// card on a stale fence. A supervised agent is client-run only: it never claims through a hand-attached session.
    /// </summary>
    public bool Supervised { get; set; }

    /// <summary>
    /// CB-330: the agent only works in sessions a person starts and attaches (<c>run</c> or <c>mcp</c>); the client never
    /// starts it. A wake then never claims messages or a card for it (nobody would read them): the wake waits for a
    /// session, and the attached session reads its inbox itself. Also true for the app <see cref="AttachedSessionApp"/>.
    /// </summary>
    public bool AttachedOnly { get; set; }

    /// <summary>
    /// CB-370: the agent's policy lets <c>doctor restart</c> stop and restart its app (on the same conversation) without
    /// asking. Off by default: a restart then needs a person's yes.
    /// </summary>
    public bool AllowRestart { get; set; }

    /// <summary>
    /// CB-722: automatically remember and restart <c>coordboard-client run &lt;handle&gt; -- &lt;cmd&gt;</c>
    /// sessions after a client restart or unexpected exit. On by default; set to false to opt out per agent.
    /// </summary>
    public bool RestartHandAttached { get; set; } = true;

    /// <summary>The adapter name used for agents that only run in hand-attached sessions (a no-op command).</summary>
    public const string AttachedSessionApp = "attached-session";

    /// <summary>
    /// CB-545: the port of the agent's live Kilo session (<c>coordboard-client kilo-session</c>: <c>kilo serve</c> with the TUI
    /// attached). While set, a board push posts a prompt into that session instead of waiting for it to poll. Its password
    /// is in the credential store, never here.
    /// </summary>
    public int? KiloSessionPort { get; set; }

    /// <summary>
    /// CB-2176: a headless Kilo session gets auto-approve on at start (permission edit/bash/webfetch = allow in its
    /// kilo.json), so a tool call never stalls on a prompt nobody can answer. On by default; set false to opt this
    /// agent out and keep Kilo's prompts.
    /// </summary>
    public bool KiloAutoApprove { get; set; } = true;

    /// <summary>
    /// CB-1204: the agent's ACP command line (<c>agy acp</c>, <c>claude-agent-acp</c>, <c>kilo acp</c>). While set, a wake run
    /// sends its prompt to the agent over ACP (stdio, ACP v1) instead of starting the headless CLI; when the agent can't be
    /// started or opened over ACP, the board is told and the same wake runs the headless CLI (the MCP path). Unset: no ACP.
    /// CB-1202: ACP discovery checks this command (else the app's own, AcpRegistry); <c>none</c> makes the agent MCP-only.
    /// </summary>
    public string? Acp { get; set; }

    /// <summary>CB-1204: environment for the ACP command (e.g. <c>CLAUDE_CODE_EXECUTABLE</c>, CB-1661). No secrets here.</summary>
    public Dictionary<string, string>? AcpEnv { get; set; }

    /// <summary>
    /// The ACP session mode to set after session/new (e.g. Goose's <c>approve</c>, <c>auto</c> or <c>smart_approve</c>).
    /// Unset: the app's default (<see cref="DefaultAdapters.DefaultAcpMode"/>), which routes Goose tool calls through the
    /// board's approval_request.
    /// </summary>
    public string? AcpMode { get; set; }

    /// <summary>
    /// CB-3616: Claude Code's start options a person chose for this agent on this computer: option name (no dashes) to a text, a
    /// number, true/false or a list. Checked again at every start (<see cref="Agents.Claude.ClaudeOptions"/>), so a value written
    /// here by hand gets no further than one from the local page.
    /// </summary>
    public Dictionary<string, System.Text.Json.JsonElement>? ClaudeOptions { get; set; }

    /// <summary>CB-3616: options this client does not know, each confirmed by a person for one version of Claude Code.</summary>
    public Dictionary<string, Agents.Claude.ClaudeExtraOption>? ClaudeExtraOptions { get; set; }

    /// <summary>CB-3616: the board's old free text of arguments (its hash) that a person has taken over or thrown away here.</summary>
    public string? ClaudeOldArgsSettled { get; set; }

    /// <summary>True when the client must never start or claim for this agent itself.</summary>
    public bool IsAttachedOnly => AttachedOnly || KiloSessionPort is not null // CB-545: while its Kilo session is registered
        || string.Equals(App, AttachedSessionApp, StringComparison.OrdinalIgnoreCase);
}

public static class DefaultAdapters
{
    /// <summary>CB-435: a Kilo error line (provider or gateway) that says the usage limit, quota or credits ran out.</summary>
    public const string KiloLimitPattern =
        @"^\s*(\[?error\]?:?|✗)\s.*(usage limit|rate limit|quota|insufficient (credits|balance)|out of credits|limit reached)";

    public static IReadOnlyDictionary<string, AdapterConfig> All { get; } = new Dictionary<string, AdapterConfig>(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-code"] = new()
        {
            Command = "claude",
            FreshArgs = ["-p", "--output-format", "stream-json", "--verbose", "--session-id", "{sessionId}",
                // A permission the run lacks becomes a board approval the PO decides (SOP 05, CB-358).
                "--permission-prompt-tool", "mcp__coordboard__approval_request",
                // CB-588: headless Claude Code never auto-allows an MCP tool and approval_request refuses board tools,
                // so the board server is allowed here; the board's own permissions (SOP 33) decide every call.
                "--allowedTools", "mcp__coordboard"],
            ResumeArgs = ["-p", "--output-format", "stream-json", "--verbose", "--resume", "{sessionId}",
                // A permission the run lacks becomes a board approval the PO decides (SOP 05, CB-358).
                "--permission-prompt-tool", "mcp__coordboard__approval_request",
                // CB-588: headless Claude Code never auto-allows an MCP tool and approval_request refuses board tools,
                // so the board server is allowed here; the board's own permissions (SOP 33) decide every call.
                "--allowedTools", "mcp__coordboard"],
            ModelArgs = ["--model", "{model}"],
            // CB-362: plan-first runs stay in normal headless mode but lose the editing tools. Plan mode
            // (--permission-mode plan) is not used: it refuses the board MCP tools, so the agent could neither
            // write plan-<KEY> nor call approval_request. The board MCP server is already allowed by every run's
            // args (CB-588); disallow wins over a folder's own allow (spiked on 2.1.331). The board's hand-over gate
            // is the real enforcement.
            ReadOnlyArgs = ["--disallowedTools", "Edit Write MultiEdit NotebookEdit Bash PowerShell"],
            PromptVia = "stdin",
            Parser = "claude-stream-json",
        },
        ["kilo-code"] = new()
        {
            // Kilo CLI (kilo.exe, e.g. bundled with Kilo Desktop): `kilo run --auto --format json <message>` runs one turn headless.
            Command = "kilo",
            FreshArgs = ["run", "--auto", "--format", "json", "{prompt}"],
            ResumeArgs = ["run", "--auto", "--format", "json", "--session", "{cliSessionId}", "{prompt}"],
            ModelArgs = ["-m", "{model}"],
            PromptVia = "arg",
            Parser = "kilo-json",
            // CB-435: Kilo prints its events as JSON, so only its own error lines (and stderr) count as a limit.
            LimitPatterns = [KiloLimitPattern],
        },
        ["opencode"] = new()
        {
            // OpenCode 2.6 (sst/opencode v2, npm @opencode/cli): `opencode run --format json --auto <message>`. ACP
            // (`opencode acp`) is the default path; this is the headless fallback and the resume id comes from sessionID.
            Command = "opencode",
            FreshArgs = ["run", "--format", "json", "--auto", "{prompt}"],
            ResumeArgs = ["run", "--format", "json", "--auto", "--session", "{cliSessionId}", "{prompt}"],
            ModelArgs = ["--model", "{model}"],
            PromptVia = "arg",
            Parser = "opencode-json",
        },
        ["codex"] = new()
        {
            Command = "codex",
            FreshArgs = ["exec", "--json", "-"],
            // Verified `codex exec resume --help` (0.179.0): SESSION_ID then --json, "-" reads the prompt from stdin.
            // The thread id comes from the first `thread.started` event (thread_id).
            ResumeArgs = ["exec", "resume", "{cliSessionId}", "--json", "-"],
            ModelArgs = ["--model", "{model}"],
            PromptVia = "stdin",
            Parser = "codex-json",
        },
        ["gemini-cli"] = new()
        {
            Command = "gemini",
            FreshArgs = ["--yolo"],
            ModelArgs = ["--model", "{model}"],
            PromptVia = "stdin",
            Parser = "text",
        },
        ["antigravity"] = new()
        {
            // CB-504: Antigravity CLI (agy 1.5.22) headless. Tool permissions come from its own settings file
            // (permissions.allow in ~/.gemini/antigravity-cli/settings.json); --dangerously-skip-permissions is never
            // passed. A tool the settings do not allow is soft-denied (exit 0), which the parser reports as a failure.
            Command = "agy",
            FreshArgs = ["-p", "{prompt}", "--output-format", "stream-json"],
            ResumeArgs = ["-p", "{prompt}", "--output-format", "stream-json", "--conversation", "{cliSessionId}"],
            ModelArgs = ["--model", "{model}"],
            PromptVia = "arg",
            Parser = "antigravity-stream-json",
        },
        ["goose"] = new()
        {
            // Goose CLI (block/goose 1.64+): `goose run` is the headless fallback when ACP (`goose acp`) cannot open.
            // ACP is the default path for Goose (see DefaultAdapters.DefaultAcp): session/load resumes, session updates
            // feed usage/tool metrics, and the board's HTTP MCP is passed in session/new.
            Command = "goose",
            FreshArgs = ["run", "--output-format", "stream-json", "--text", "{prompt}"],
            ResumeArgs = ["run", "--output-format", "stream-json", "--resume", "--session-id", "{cliSessionId}", "--text", "{prompt}"],
            ModelArgs = ["--model", "{model}"],
            PromptVia = "arg",
            Parser = "goose-stream-json",
            // Goose compacts its own conversation (and reports its context window through ACP usage_update).
            CanCompact = true,
            // Goose `run --resume --session-id` keeps the same session after a polite stop or kill.
            ResumeAfterStop = true,
        },
        // Anything else: the command must be set in client.json.
        ["generic"] = new() { Command = "", FreshArgs = ["{prompt}"], PromptVia = "arg", Parser = "text" },
    };

    /// <summary>
    /// The settings an app runs with: client.json's entry, joined with the built-in one for what it leaves out (CB-4177). An
    /// app that is not built in has only its entry.
    /// </summary>
    public static AdapterConfig Resolve(ClientConfig config, string app)
    {
        var key = NormalizeApp(app);
        var builtIn = All.GetValueOrDefault(key);
        if (config.Adapters.TryGetValue(app, out var configured) || config.Adapters.TryGetValue(key, out configured))
        {
            return builtIn is null || key == Generic ? configured : configured.Over(builtIn);
        }

        return builtIn ?? All[Generic];
    }

    private const string Generic = "generic";

    /// <summary>
    /// CB-498: the apps verified to resume their session after a polite stop or a kill (CB-485,
    /// docs/reference/agent-cli-resume.md): Claude Code. The others start fresh after a stop unless their adapter says
    /// <c>resumeAfterStop</c>.
    /// </summary>
    public static bool ResumesAfterStop(ClientConfig config, string app) =>
        Resolve(config, app).ResumeAfterStop ?? NormalizeApp(app) == "claude-code";

    /// <summary>
    /// The ACP command an app uses when the agent has no explicit <see cref="AgentLocalConfig.Acp"/>:
    /// Goose speaks ACP v1 natively (`goose acp`); every other app stays opt-in through client.json.
    /// </summary>
    public static string? DefaultAcp(string? app) =>
        Agents.AgentAppCatalog.Default.Find(app)?.DefaultAcpCommand;

    /// <summary>
    /// CB-4193: the ACP command line the agent's wakes use: its own <see cref="AgentLocalConfig.Acp"/> ("none" turns ACP off),
    /// else the app's default; null when its wakes run the app's CLI.
    /// </summary>
    public static string? AcpOf(AgentLocalConfig? local, string? app) =>
        string.IsNullOrWhiteSpace(local?.Acp) ? DefaultAcp(app) : local.Acp;

    /// <summary>
    /// The ACP mode an app starts in when no <see cref="AgentLocalConfig.AcpMode"/> is configured. Goose defaults to
    /// <c>approve</c> so every tool call becomes a board approval_request instead of running unattended.
    /// </summary>
    public static string? DefaultAcpMode(string? app) =>
        Agents.AgentAppCatalog.Default.Find(app)?.DefaultAcpMode;

    /// <summary>Maps the server's app names ("Claude Code", "claude", "kilo", "Goose") to adapter keys.</summary>
    public static string NormalizeApp(string app)
    {
        var a = app.Trim().ToLowerInvariant().Replace(' ', '-').Replace('_', '-');
        return a switch
        {
            "claude" or "claude-code" or "claudecode" => "claude-code",
            "kilo" or "kilo-code" or "kilocode" => "kilo-code",
            "codex" or "codex-cli" or "openai-codex" => "codex",
            "gemini" or "gemini-cli" => "gemini-cli",
            "antigravity" or "anti-gravity" or "agy" => "antigravity",
            "goose" or "goose-ai" or "block-goose" or "blockgoose" => "goose",
            "opencode" or "open-code" or "opencode-ai" or "opencode-cli" or "open-code-cli" => "opencode",
            _ => a,
        };
    }
}

