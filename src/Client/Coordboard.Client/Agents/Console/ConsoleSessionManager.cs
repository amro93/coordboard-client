using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>CB-1713: what the console session manager asks of the agent _host (busy state, wake hand-off, MCP URL).</summary>
public interface IConsoleHost
{
    string McpUrl { get; }

    bool IsWakeRunning(string handle);

    bool HasPendingWake(string handle);

    /// <summary>
    /// CB-2309: stops the run the client started for the agent, recorded as taken over with <paramref name="reason"/>, and
    /// waits a while for its end. Never touches a session a person attached by hand.
    /// </summary>
    Task<RunTakeover> TakeOverRunAsync(string handle, string reason, CancellationToken ct = default);

    /// <summary>CB-3616: the agent's own start options for Claude Code; a wrong one throws <see cref="InvalidOperationException"/>.</summary>
    Task<Claude.ClaudeStartArgs> ClaudeStartAsync(string handle, Claude.ClaudeStartKind start, string? program) =>
        Task.FromResult(Claude.ClaudeStartArgs.None);

    /// <summary>CB-3615: the mode (ACP's name) a console session that is open already works in from its next turn on; peek: only asked.</summary>
    Task<string> ConsoleModeAsync(string handle, bool peek, CancellationToken ct = default) => Task.FromResult("default");

    void NotifyConsoleTurnEnded(string handle);

    string? AppOf(string handle);

    void AttachConsole(ConsoleSessionManager console);

    /// <summary>CB-1943: the hand-started interactive session attached to the agent right now, if any.</summary>
    AttachedRunView? AttachedFor(string handle);

    /// <summary>CB-2087: attached-only agents are driven by a person; their HTTP MCP session is never an ACP bridge's own.</summary>
    bool IsAttachedOnly(string handle);

    /// <summary>CB-2080: the agent's live Kilo session (<c>kilo serve</c>) registered on this client, or null when none runs.</summary>
    KiloSessionTarget? KiloSession(string handle);

    /// <summary>CB-3244: the project's run limits, for the time a console turn may take.</summary>
    ProjectLimits Limits => ProjectLimits.None;
}

/// <summary>CB-2309: what became of the agent's own run when a person took over.</summary>
public enum RunTakeover
{
    /// <summary>The client has no run of the agent going.</summary>
    NoRun,

    /// <summary>A session a person attached by hand holds the agent: it is left alone.</summary>
    AttachedByHand,

    Stopped,

    /// <summary>The run was told to stop but has not ended yet; its end starts the queued prompt.</summary>
    Stopping,
}

/// <summary>CB-1713: the result of a console command (done, refused or failed, with a plain reason).</summary>
public sealed record ConsoleOutcome(string Status, string Detail);

/// <summary>
/// CB-1713: one ACP console session per agent, shared with that agent's wake turns. It opens with a local MCP token bound
/// to the console session id, streams normalized ACP updates in numbered batches to the board, queues prompts while a wake
/// turn runs, cancels the running turn on Stop, and closes when nobody used it for a while (<see cref="AcpLimits"/>).
/// </summary>
public sealed class ConsoleSessionManager(
    IAcpSessionClient acp,
    IConsoleHost host,
    ConfigStore config,
    LocalTokenRegistry localTokens,
    IAgentTokenSource agentTokens,
    IServerApi api,
    IDeviceTokenSource deviceTokens,
    ActivityLog log,
    TimeProvider clock,
    ConsoleSessionMemory? memory = null,
    IKiloServeAttach? kilo = null,
    ReadingCommands? reading = null,
    IAcpSessionSupervisor? supervisor = null,
    ConsoleBudget? budget = null) : IHostedService, IAsyncDisposable, IConsoleOwner
{
    /// <summary>CB-3910: whether Claude Code would run as root here (a test says it itself).</summary>
    internal bool RunsAsRoot { get; set; } = Claude.ClaudeStartArgs.RunsAsRoot;

    /// <summary>
    /// A console adopted after a restart numbers its events this far past the last one it remembers sending: a batch (at most
    /// 100 events) sent just before the restart but not yet remembered must not be numbered again, or the board would drop the
    /// new events as duplicates. The page refetches over the gap.
    /// </summary>
    internal const long AdoptSequenceGap = 100;

    /// <summary>Why an adopted console's session is reopened; the page shows it on the reopen line.</summary>
    internal const string RestartedReason = "the client restarted";

    /// <summary>CB-1945: why an earlier conversation is opened again: a person chose it on the page.</summary>
    internal const string ContinuedReason = "a person continues this conversation";

    /// <summary>CB-4403: why an open session is opened again after a yes to Auto mode; the page shows it on the reopen line.</summary>
    internal const string AutoReason = "it works without questions from now on";

    /// <summary>CB-4403: what the agent has to know when its session was opened again in the middle of its work.</summary>
    internal const string ReopenedNote =
        "(From the coordboard client: your session was opened again, so that you work without permission questions. Commands and agents you had started in the background have ended; start them again if you still need them.)";

    /// <summary>
    /// CB-2525: the events that end a turn on the board. The board can't write them itself, so they are kept (also over a
    /// restart, <see cref="ConsoleSessionMemory"/>) until it has accepted them.
    /// </summary>
    private static bool IsEnd(ConsoleEventUpload e) => e.Kind is "turn.ended" or "session.lost";

    /// <summary>CB-2525: the pause before the next try of an upload, by the number of the failed try (from 0).</summary>
    internal Func<int, TimeSpan> UploadRetryDelay { get; set; } = attempt => TimeSpan.FromMilliseconds(Math.Min(250 * (1 << Math.Min(attempt, 6)), 15_000));

    /// <summary>
    /// CB-3484: a turn must have only waited for this long before a message ends the wait: an agent that starts to wait and
    /// starts work in the same breath sends the two steps one after the other.
    /// </summary>
    internal TimeSpan WaitSettle { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>CB-3484: how long the agent gets to end its wait itself before the client gives the turn up.</summary>
    internal TimeSpan WaitEndLimit { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>CB-1716: a permission request nobody answers on the page in this long is denied.</summary>
    public static readonly TimeSpan PermissionTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// CB-1716: the longest tool input sent with a permission request (after secrets are masked). CB-3631: as much as the
    /// board keeps and shows whole; of a longer one the board gets this much and the full length, and offers only Deny.
    /// </summary>
    public const int PermissionPreviewMax = 32_000;

    /// <summary>CB-3631: where the client cut the text before; the board counts one this long as cut unless it is told the length.</summary>
    public const int LengthNeededFrom = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly JsonWriterOptions PreviewJson = new()
    {
        Indented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // shown as text on the page, never as HTML
    };
    private readonly IConsoleHost _host = host;
    private readonly ConfigStore _config = config;
    private readonly IDeviceTokenSource _deviceTokens = deviceTokens;
    private readonly IServerApi _api = api;
    private readonly ActivityLog _log = log;
    private readonly TimeProvider _clock = clock;
    private readonly ConsoleSessionMemory _memory = memory ?? ConsoleSessionMemory.For(config);
    private readonly IKiloServeAttach _kilo = kilo ?? new NoKiloServeAttach();
    private readonly IAcpSessionSupervisor _supervisor = supervisor ?? new AcpSessionSupervisor(new SessionRegistry(clock, log), clock, log);

    /// <summary>CB-1974: the limits of this computer, shared by all its projects.</summary>
    private readonly ConsoleBudget _budget = budget ?? new ConsoleBudget(config, clock, log);

    /// <summary>CB-1970: one open or attach of an agent's console at a time, so two that come together don't both start an agent.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _openTurns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>CB-1970: how long a closing session waits for the agent to take the cancel of its turn, and for the turn's end (CB-4048).</summary>
    private static readonly TimeSpan CancelLimit = TimeSpan.FromSeconds(2);

    /// <summary>
    /// CB-4048: what the board knows of one turn, so that it gets one end for each start: from the turn itself, or from the
    /// close that waited for it in vain. Read and set under the console's gate.
    /// </summary>
    private sealed class ConsoleTurn
    {
        public bool Started { get; set; }

        /// <summary>Its end is written, or a close gave it up before its start: nothing more is written for it.</summary>
        public bool Ended { get; set; }

        /// <summary>The turn has written all it had to.</summary>
        public TaskCompletionSource Over { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record QueuedPrompt(string Text, string? By, IReadOnlyList<LocalPromptFile> Files);

    /// <summary>CB-2672: the reason the page shows on a queued prompt that Stop dropped before it ran.</summary>
    private const string StopDroppedReason = "Stop was pressed before it ran";

    /// <summary>CB-4048: why a prompt that was taken from the queue did not run.</summary>
    private const string ClosedBeforeTurn = "the console session closed before it ran";

    /// <summary>CB-1716: a permission request waiting for the board's answer: its session-scope key, risk and title.</summary>
    private sealed record PendingPermission(string Key, string Risk, string Tool, string? Title, string? Kind, TaskCompletionSource<string> Answer);

    private sealed class OpenConsole(string handle, Guid sessionId, ConsoleSessionManager owner, long startSequence, IReadOnlyList<ConsoleEventUpload> unsent)
    {
        public object Gate { get; } = new();
        public string Handle { get; } = handle;
        public Guid SessionId { get; } = sessionId;
        public ConsoleEventUploader Uploader { get; } = new(owner, handle, sessionId, startSequence, unsent);

        /// <summary>Set (under <see cref="Gate"/>) when this console is forgotten: its later uploads are not remembered again.</summary>
        public bool Forgotten { get; set; }
        public IAcpSession? Session { get; set; }

        /// <summary>CB-1970: the hold on the agent's process, from before its start; null for an attached session.</summary>
        public AcpLease? Lease { get; set; }

        /// <summary>CB-1974: it has a process of its own, or is starting one: it takes a place on this computer.</summary>
        public bool TakesPlace { get; set; }

        /// <summary>CB-1974: why the client closed it by itself, for the prompt that opens it again.</summary>
        public string? ClosedReason { get; set; }

        /// <summary>A turn runs or waits. Read it under <see cref="Gate"/>.</summary>
        public bool Busy => TurnRunning || Pumping || Queue.Count > 0;

        /// <summary>CB-1970: a prompt and a reopen that come together open one session.</summary>
        public SemaphoreSlim Opening { get; } = new(1, 1);

        /// <summary>The agent's ACP session id, kept after the session is lost so the reopened one resumes it (session/load).</summary>
        public string? LastAcpSessionId { get; set; }

        /// <summary>CB-1945: open that conversation or none: a person asked for it, so a new one must not take its place.</summary>
        public bool OnlyThat { get; set; }

        /// <summary>CB-1945: where the agent works, from the last session.</summary>
        public string? Folder { get; set; }

        /// <summary>CB-1945: the conversation is one a person had started in their own window.</summary>
        public bool PersonsOwn { get; set; }

        /// <summary>Why the last session was lost (null: none was); the reopen reports it.</summary>
        public string? LostReason { get; set; }

        /// <summary>CB-3910: why the session could not be opened, for the answer to the board's command.</summary>
        public string? OpenError { get; set; }
        public string? LocalToken { get; set; }

        /// <summary>CB-3489: the refusal shown as "lost the board", so it is not shown at every call; null once the board answers again.</summary>
        public string? BoardLost { get; set; }
        public Action<AcpSessionUpdateEvent>? OnUpdate { get; set; }
        public Queue<QueuedPrompt> Queue { get; } = new();
        /// <summary>CB-1943: why the prompts in Queue wait: <c>turn</c>, <c>wake</c> or <c>attached</c>.</summary>
        public string? QueueReason { get; set; }
        public bool TurnRunning { get; set; }
        public bool TurnIsWake { get; set; }
        public string? TurnCancelReason { get; set; }
        public bool Pumping { get; set; }
        public bool Closed { get; set; }
        /// <summary>CB-4345: true once start guidance was sent (via _meta.systemPrompt for Claude Code, or on the first prompt of a new non-Claude session).</summary>
        public bool GuidanceSent { get; set; }

        /// <summary>CB-4402: opened in Auto mode, so with the settings that go with it.</summary>
        public bool Auto { get; set; }

        /// <summary>CB-4403: how often it may still be opened again for Auto mode, so not with every turn; none once it refused that mode.</summary>
        public int AutoTriesLeft { get; set; } = 3;

        /// <summary>CB-4403: the open session has a conversation to keep: it was asked something, or goes on with an earlier one.</summary>
        public bool Talked { get; set; }

        /// <summary>CB-4520: it was opened again for Auto mode, and the agent has not been told yet that its background work ended.</summary>
        public bool ReopenUntold { get; set; }
        public CancellationTokenSource? TurnCts { get; set; }

        /// <summary>CB-4048: the turn of <see cref="TurnCts"/>; it stays when that turn is over.</summary>
        public ConsoleTurn? Turn { get; set; }

        /// <summary>CB-3484: the open steps of the running turn: they say whether it works or only waits.</summary>
        public ConsoleTurnSteps Steps { get; } = new();

        /// <summary>CB-3484: the running turn whose wait is being ended for a message, so it is ended once.</summary>
        public CancellationTokenSource? EndingWaitOf { get; set; }

        /// <summary>CB-3484: the running turn was told to end because a message came while it only waited.</summary>
        public bool WaitEnded { get; set; }
        public DateTimeOffset LastActivityAt { get; set; }

        /// <summary>
        /// CB-2080: this console is attached to the person's live Kilo session (kilo serve), not an ACP process of its own:
        /// when that session ends the console never opens a second agent process in its place.
        /// </summary>
        public bool AttachedOnly { get; set; }

        /// <summary>CB-1717: the last <c>session.models</c> sent, so an unchanged choice is not sent again.</summary>
        public string? ModelsKey { get; set; }

        /// <summary>CB-1937: the last <c>modes</c> state sent, so an unchanged choice is not sent again.</summary>
        public string? ModesKey { get; set; }

        /// <summary>CB-1938: the commands the board has last been told of ("" for none), and the event that said so.</summary>
        public string CommandsKey { get; set; } = "";

        public long CommandsSequence { get; set; }

        /// <summary>CB-1937: the mode a <c>console.mode</c> asked for and who asked, until the agent reports its mode.</summary>
        public string? PendingMode { get; set; }
        public string? PendingModeBy { get; set; }

        /// <summary>
        /// CB-1716: tool kinds (kind plus tool name) allowed for the rest of this console session. It lives on this object,
        /// so Restart, console.close and the idle close (which replace or drop it) forget it.
        /// </summary>
        public HashSet<string> AllowedForSession { get; } = new(StringComparer.Ordinal);

        /// <summary>CB-1716: permission requests waiting for an answer on the page, by request id.</summary>
        public Dictionary<Guid, PendingPermission> Pending { get; } = [];
    }

    private readonly Dictionary<string, OpenConsole> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <summary>CB-4052: the consoles being closed. They have left <see cref="_open"/> already, and a stop waits for them too.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<OpenConsole, Task> _closing = new();
    private readonly CancellationTokenSource _loopCts = new();
    private Task? _loop;

    public bool IsTurnRunning(string handle)
    {
        lock (_gate)
        {
            if (!_open.TryGetValue(handle, out var open)) return false;
            lock (open.Gate)
            {
                return open.TurnRunning || open.Pumping || open.Queue.Count > 0;
            }
        }
    }

    /// <summary>CB-1943: true while an ACP console session is open for the agent (the client still owns its console).</summary>
    public bool IsOpen(string handle)
    {
        var open = Find(handle);
        if (open is null) return false;
        lock (open.Gate) return !open.Closed;
    }

    /// <summary>CB-2177: the permission this console waits on (for the agent's idle reason), or null.</summary>
    public string? PendingPermissionSummary(string handle)
    {
        var open = Find(handle);
        if (open is null) return null;
        lock (open.Gate)
        {
            if (open.Closed || open.Pending.Count == 0) return null;
            var pending = open.Pending.Values.First();
            var what = string.IsNullOrWhiteSpace(pending.Title) ? pending.Tool : pending.Title;
            return $"{what} ({pending.Risk} risk)";
        }
    }

    public async Task<ConsoleOutcome> OpenAsync(string handle, Guid sessionId, CancellationToken ct = default)
    {
        if (sessionId == Guid.Empty) return new ConsoleOutcome("refused", "the console session id is required");
        // CB-1970: another console, also one that is only starting, makes way now and not when its start is over.
        if (Find(handle) is { } other && other.SessionId != sessionId) await CloseAsync(handle, "replaced by a new session", ct).ConfigureAwait(false);
        return await InTurnAsync(handle, () => OpenInTurnAsync(handle, sessionId, ct), ct).ConfigureAwait(false);
    }

    private async Task<ConsoleOutcome> InTurnAsync(string handle, Func<Task<ConsoleOutcome>> open, CancellationToken ct)
    {
        var turn = _openTurns.GetOrAdd(handle, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await open().ConfigureAwait(false);
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task<ConsoleOutcome> OpenInTurnAsync(string handle, Guid sessionId, CancellationToken ct)
    {
        var existing = Find(handle);
        if (existing is not null)
        {
            lock (existing.Gate)
            {
                if (!existing.Closed && existing.SessionId == sessionId && existing.Session is not null)
                    return new ConsoleOutcome("done", "the console session is already open");
            }

            bool reconnect;
            lock (existing.Gate) reconnect = !existing.Closed && existing.SessionId == sessionId && existing.Session is null;
            if (reconnect)
            {
                // The same console whose ACP session was lost: reopen it (resuming the agent's conversation), keep the transcript.
                return await EnsureSessionAsync(handle, existing, ct).ConfigureAwait(false)
                    ? new ConsoleOutcome("done", "console session reopened")
                    : NotOpened(existing, "reopened");
            }

            await CloseAsync(handle, "replaced by a new session", ct).ConfigureAwait(false);
        }

        var check = ResolveCommand(handle, out var command, out var why);
        if (!check) return new ConsoleOutcome("refused", why ?? "this agent has no ACP command");

        var open = Adopt(handle, sessionId) ?? NewOpen(handle, sessionId);
        if (!await EnsureSessionAsync(handle, open, ct).ConfigureAwait(false))
        {
            await RemoveAndCloseAsync(handle, open, "could not open", ct).ConfigureAwait(false);
            return NotOpened(open, "opened");
        }

        return new ConsoleOutcome("done", "console session opened");
    }

    /// <summary>
    /// CB-1945: goes on with an earlier conversation of this console (<paramref name="sessionId"/>), under the same id, in place of
    /// the one that is open. It never becomes a new one: when it can't be opened the answer says why. What can be known before
    /// is looked at first, so a refusal then leaves the open one alone. <paramref name="boardSequence"/> is the last number the
    /// board has for it; the new events are numbered after that.
    /// </summary>
    public async Task<ConsoleOutcome> ContinueAsync(string handle, Guid sessionId, long? boardSequence, CancellationToken ct = default) =>
        sessionId == Guid.Empty
            ? new ConsoleOutcome("refused", "the console session id is required")
            : await InTurnAsync(handle, () => ContinueInTurnAsync(handle, sessionId, boardSequence, ct), ct).ConfigureAwait(false);

    private async Task<ConsoleOutcome> ContinueInTurnAsync(string handle, Guid sessionId, long? boardSequence, CancellationToken ct)
    {
        var live = Find(handle) is { } now && now.SessionId == sessionId ? now : null;
        if (live is not null)
        {
            lock (live.Gate)
            {
                if (live.Closed) return new ConsoleOutcome("refused", "the console session is closing");
                if (live.Session is not null) return new ConsoleOutcome("done", "this conversation is open already");
            }
        }

        LoseOpenTurn(handle, sessionId);
        if (_memory.Find(handle, sessionId, _clock.GetUtcNow()) is not { AcpSessionId.Length: > 0 } kept)
            return new ConsoleOutcome("refused", "this computer does not have that conversation any more");
        if (kept.Attached) return new ConsoleOutcome("refused", "a person started that conversation in their own window; go on with it there");
        if (kept.Folder is { } folder && !SameFolder(folder, WorkDirOf(handle)))
            return new ConsoleOutcome("refused", "that conversation belongs to another work folder than the agent has now");
        if (!ResolveCommand(handle, out _, out var why)) return new ConsoleOutcome("refused", why ?? "this agent has no ACP command");

        var open = live;
        if (open is null)
        {
            await CloseAsync(handle, "replaced by a new session", ct).ConfigureAwait(false);
            var last = boardSequence is { } stored && stored > kept.LastSequence ? stored : kept.LastSequence;
            open = NewOpen(handle, sessionId, ContinueAfter(last), _memory.UnsentOf(handle, sessionId));
        }

        lock (open.Gate)
        {
            open.LastAcpSessionId = kept.AcpSessionId;
            open.LostReason = ContinuedReason;
            open.OnlyThat = true;
        }

        if (await EnsureSessionAsync(handle, open, ct).ConfigureAwait(false)) return new ConsoleOutcome("done", "conversation continued");
        await RemoveAndCloseAsync(handle, open, "could not open", ct).ConfigureAwait(false);
        return new ConsoleOutcome("failed", open.OpenError ?? "its session could not be opened");
    }

    private string? WorkDirOf(string handle) =>
        _config.Current.Agents.GetValueOrDefault(handle)?.WorkDir is { Length: > 0 } dir && Directory.Exists(dir) ? dir : null;

    private static bool SameFolder(string one, string? other) =>
        other is not null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(one)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(other)),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>CB-3910: the page shows this answer, so it says the reason itself.</summary>
    private static ConsoleOutcome NotOpened(OpenConsole open, string what) =>
        new("failed", $"the ACP session could not be {what}: {open.OpenError ?? "see the console error"}");

    /// <summary>CB-2080: attaches the console to the agent's live hand-started session (see the overload with boardSequence).</summary>
    public Task<ConsoleOutcome> AttachAsync(string handle, Guid sessionId, CancellationToken ct = default) =>
        AttachAsync(handle, sessionId, null, ct);

    /// <summary>
    /// CB-2080: attaches the console to the agent's live hand-started Kilo session. Only a real attach is done: the
    /// conversation the person's Kilo window shows under <c>kilo serve</c>, prompted through that same server, so no
    /// second agent process starts and one writer (the console's turn queue and the window) keeps the conversation.
    /// Everywhere else (an app with no live Kilo session, or a Kilo window started without kilo serve) the attach is
    /// refused with the plain reason, uploaded as <c>attach.refused</c>; the page then offers a new console session.
    /// <paramref name="boardSequence"/> is the last sequence the board stored for <paramref name="sessionId"/> when it
    /// reuses that console: a device with no remembered console (expired after 24 h, or reinstalled) numbers its events
    /// past it instead of starting at 1 and having the board drop them as duplicates.
    /// </summary>
    public Task<ConsoleOutcome> AttachAsync(string handle, Guid sessionId, long? boardSequence, CancellationToken ct = default) =>
        InTurnAsync(handle, () => AttachInTurnAsync(handle, sessionId, boardSequence, ct), ct);

    private async Task<ConsoleOutcome> AttachInTurnAsync(string handle, Guid sessionId, long? boardSequence, CancellationToken ct)
    {
        if (sessionId == Guid.Empty) return new ConsoleOutcome("refused", "the console session id is required");
        var existing = Find(handle);
        if (existing is not null)
        {
            lock (existing.Gate)
            {
                if (!existing.Closed && existing.SessionId == sessionId && existing.Session is not null)
                    return new ConsoleOutcome("done", "the console session is already open");
            }

            await CloseAsync(handle, "replaced by an attach", ct).ConfigureAwait(false);
        }

        var app = _host.AppOf(handle) ?? _config.Current.Agents.GetValueOrDefault(handle)?.App;
        var attached = await _kilo.AttachAsync(handle, ct).ConfigureAwait(false);
        if (attached.Session is not { } session)
        {
            var reason = attached.Refused ?? "no live session could be attached";
            await RefuseAttachAsync(handle, sessionId, app, reason, ContinueAfter(boardSequence), ct).ConfigureAwait(false);
            _log.Write(LogKinds.Info, handle, $"console attach refused: {reason}");
            return new ConsoleOutcome("refused", reason);
        }

        var open = Adopt(handle, sessionId, boardSequence) ?? NewOpen(handle, sessionId, ContinueAfter(boardSequence));
        open.Session = session;
        open.AttachedOnly = true;
        lock (open.Gate)
        {
            open.LastAcpSessionId = session.SessionId;
            open.PersonsOwn = true;
        }

        open.OnUpdate = ev =>
        {
            if (ev.Kind == "modes")
            {
                ReportModes(open, session);
                return;
            }
            open.Uploader.Enqueue(ev.Kind, ev.Data);
            if (ev.Kind == "config_options") ReportModels(open, session);
        };
        session.UpdateReceived += open.OnUpdate;
        open.Uploader.Enqueue("session.attached", new
        {
            mode = "existing",
            app,
            conversation = attached.Conversation ?? session.SessionId,
            title = attached.Title,
            updatedAt = attached.UpdatedAt,
            agent = session.Agent,
            acp = "kilo serve",
            mcpPassed = session.McpPassed,
        });
        ReportModels(open, session, always: true);
        ReportModes(open, session, always: true);
        _log.Write(LogKinds.Info, handle, $"console attached to the live {app} session {attached.Conversation ?? session.SessionId}");
        _ = WatchSessionAsync(handle, open, session);
        return new ConsoleOutcome("done", $"attached to the existing {app} session");
    }

    /// <summary>
    /// CB-2080: tells the page an attach was refused (its plain reason) and leaves nothing open or remembered behind: no
    /// console session exists to continue, so the next prompt or the page's new-session action starts fresh.
    /// </summary>
    private async Task RefuseAttachAsync(string handle, Guid sessionId, string? app, string reason, long startSequence, CancellationToken ct)
    {
        var open = NewOpen(handle, sessionId, startSequence);
        lock (open.Gate)
        {
            open.Forgotten = true;
            open.Closed = true;
        }

        open.Uploader.Enqueue("attach.refused", new { reason, app });
        lock (_gate)
        {
            if (_open.TryGetValue(handle, out var current) && ReferenceEquals(current, open)) _open.Remove(handle);
        }

        await open.Uploader.CloseAsync(ct).ConfigureAwait(false);
    }

    /// <summary>CB-1758: why the agent's open session can't take these files; null when it can, or when none is open yet (then the new one says so).</summary>
    public string? RefusesFiles(string handle, IReadOnlyList<PromptFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (Find(handle) is not { } open) return null;
        IAcpSession? session;
        lock (open.Gate) session = open.Session;
        if (session is null || files.All(f => PromptFiles.IsImage(f.Name) ? session.TakesImages : session.TakesFiles)) return null;
        return $"@{handle}'s open session takes no such files with a prompt: put them in its folder and name the path";
    }

    /// <summary>CB-1758: names only, for the page.</summary>
    private static object[]? Names(IReadOnlyList<LocalPromptFile> files) => files.Count == 0 ? null : [.. files.Select(f => new { name = f.Name, type = f.Type })];

    public async Task<ConsoleOutcome> PromptAsync(string handle, Guid? requestedSessionId, string text, string? by, CancellationToken ct = default,
        IReadOnlyList<LocalPromptFile>? files = null)
    {
        files ??= [];
        if (string.IsNullOrWhiteSpace(text)) return new ConsoleOutcome("refused", "the prompt is empty");

        OpenConsole open;
        bool busy;
        string? queueReason = null;
        lock (_gate)
        {
            if (!_open.TryGetValue(handle, out var existing))
            {
                // An attached console has no ACP command of its own to resolve; a new one needs one.
                if (!ResolveCommand(handle, out _, out var why)) return new ConsoleOutcome("refused", why ?? "this agent has no ACP command");
                // After a restart, the board's prompt names the console the client had: continue it (same transcript, the
                // agent's conversation resumed) rather than starting both again. Any other id starts a new console.
                existing = Adopt(handle, requestedSessionId) ?? NewOpen(handle, Guid.NewGuid());
            }

            open = existing;
            lock (open.Gate)
            {
                if (open.Closed) return new ConsoleOutcome("refused", "the console session is closing");
                // CB-1943: a hand-started interactive session attached as the agent holds the queue too; say so.
                var attached = _host.AttachedFor(handle);
                // CB-2087: an ACP bridge agent's own HTTP MCP session is its board-tools channel, not a hand-attached
                // terminal — the same predicate the report uses, so badge, prompt box and queue agree. It re-attaches
                // after a restart, so queueing behind it would wait forever.
                var acpBridge = AcpBridge.IsOwnHttpMcpSession(
                    AcpLineOf(handle), attached, _host.IsAttachedOnly(handle));
                // CB-2080: an attached console prompts the live Kilo session directly; the person's own hand-attached
                // window (and the run row it keeps) is that very session, not a turn this console has to wait behind.
                var reason = open.TurnRunning || open.Pumping || open.Queue.Count > 0
                    ? open.QueueReason ?? "turn"
                    : open.AttachedOnly ? null
                    : attached is not null && !acpBridge ? "attached"
                    // The bridge's HTTP MCP session also reads as Running, so it must not re-queue the prompt as "wake".
                    : _host.IsWakeRunning(handle) && !acpBridge ? "wake" : null;
                busy = reason is not null;
                queueReason = reason;
                open.Queue.Enqueue(new QueuedPrompt(text, by, files));
                open.LastActivityAt = _clock.GetUtcNow();
                if (busy)
                {
                    EndWaitForMessageLocked(open); // CB-3484
                    open.QueueReason ??= reason;
                    if (reason == "attached" && attached is not null)
                    {
                        open.Uploader.Enqueue("prompt.queued", new
                        {
                            text, by, reason, files = Names(files),
                            attached = new
                            {
                                handle,
                                via = attached.Via,
                                kind = AttachedKind(attached),
                                command = attached.WrapperCommand,
                                pid = attached.WrapperPid,
                                since = attached.AttachedAt,
                            },
                        });
                    }
                    else
                    {
                        open.Uploader.Enqueue("prompt.queued", new { text, by, reason, files = Names(files) });
                    }
                }
                else
                {
                    StartPumpLocked(handle, open);
                }
            }
        }

        if (busy)
        {
            _log.Write(LogKinds.Info, handle, queueReason == "attached"
                ? "console prompt queued behind the attached interactive session"
                : "console prompt queued until the current turn ends");
            return new ConsoleOutcome("done", "queued");
        }

        return new ConsoleOutcome("done", "started");
    }

    /// <summary>
    /// CB-3484: a message waits and the turn only waits too, for work the agent started in the background: the wait is ended,
    /// so the message runs next. The app keeps its background commands and tells the agent when they are done. A turn with
    /// any other open step, a background agent (it would be killed) or an open permission request is never touched. One gap
    /// is left that the client can't close: when the wait ends by itself in the milliseconds between the last look and the
    /// app's getting the cancel, the cancel hits a turn that has just begun to work again. The caller holds the console's gate.
    /// </summary>
    private void EndWaitForMessageLocked(OpenConsole open)
    {
        if (!MessageMayEndWait(open) || ReferenceEquals(open.EndingWaitOf, open.TurnCts)) return;
        open.EndingWaitOf = open.TurnCts;
        _ = EndWaitAsync(open, open.TurnCts!);
    }

    private static bool MessageMayEndWait(OpenConsole open) =>
        !open.Closed && open.TurnRunning && open.TurnCts is not null && open.Queue.Count > 0 && open.Pending.Count == 0 && open.Steps.WaitMayEnd;

    private async Task EndWaitAsync(OpenConsole open, CancellationTokenSource turn)
    {
        await Task.Delay(WaitSettle).ConfigureAwait(false);
        IAcpSession? session;
        lock (open.Gate)
        {
            if (!ReferenceEquals(open.TurnCts, turn)) return;
            session = open.Session;
            if (session is null || !MessageMayEndWait(open))
            {
                open.EndingWaitOf = null; // the next step or message may ask again
                return;
            }

            open.WaitEnded = true;
        }

        _log.Write(LogKinds.Info, open.Handle, "console turn only waits: ended for a queued message");
        try
        {
            await session.CancelAsync(CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // nobody awaits this task; the turn is given up below
        catch (Exception e)
#pragma warning restore CA1031
        {
            _log.Write(LogKinds.Info, open.Handle, $"console wait not ended by the agent: {e.Message}");
        }

        await Task.Delay(WaitEndLimit).ConfigureAwait(false);
        lock (open.Gate)
        {
            if (!ReferenceEquals(open.TurnCts, turn)) return;
            if (!MessageMayEndWait(open))
            {
                // The app did not take the cancel and the wait ended by itself: the agent works again. The message waits as
                // behind any work, and the next wait can be ended.
                open.EndingWaitOf = null;
                open.WaitEnded = false;
                return;
            }
        }

        await CancelTurnAsync(turn).ConfigureAwait(false);
    }

    public async Task<ConsoleOutcome> CancelAsync(string handle, CancellationToken ct = default)
    {
        // CB-2782: a run the board started needs no console session: a person who only looks at the console can stop it too.
        if (Find(handle) is not { } open) return await StopOwnRunAsync(handle, "there is no open console session", ct).ConfigureAwait(false);
        CancellationTokenSource? turn = null;
        List<QueuedPrompt> dropped = [];
        bool closed;
        lock (open.Gate)
        {
            closed = open.Closed;
            if (!closed)
            {
                dropped = open.Queue.ToList();
                open.Queue.Clear();
                open.QueueReason = null;
                turn = open.TurnCts;
            }
        }

        if (closed) return await StopOwnRunAsync(handle, "the console session is closed", ct).ConfigureAwait(false);

        // CB-2672: a prompt Stop drops is lost, not cancelled by the person: the page keeps its bubble, marks it Lost with
        // the reason and offers Send again (prompt.lost, as on session close).
        foreach (var q in dropped)
        {
            open.Uploader.Enqueue("prompt.lost", new { text = q.Text, by = q.By, files = Names(q.Files), reason = StopDroppedReason });
        }
        if (turn is not null)
        {
            await CancelTurnAsync(turn).ConfigureAwait(false);
            if (open.Session is { } session)
            {
                try
                {
                    await session.CancelAsync(ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.Write(LogKinds.Info, handle, $"console cancel failed: {e.Message}");
                }
            }

            return new ConsoleOutcome("done", "the running turn was stopped");
        }

        return await StopOwnRunAsync(handle, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// CB-2672: no console turn is running, but the agent may have a run that started before the console was opened (a wake, or
    /// a run from the board). Stop ends it the same way Stop &amp; take over does (CB-2309), recorded as stopped by a person. A
    /// session started by hand in a terminal is never ended from the console. With no run either, the answer is
    /// <paramref name="noConsole"/> when the console has no open session (CB-2782).
    /// </summary>
    private async Task<ConsoleOutcome> StopOwnRunAsync(string handle, string? noConsole, CancellationToken ct)
    {
        var outcome = await _host.TakeOverRunAsync(handle, "stopped by a person from the console", ct).ConfigureAwait(false);
        return outcome switch
        {
            RunTakeover.Stopped => new ConsoleOutcome("done", "the agent's run was stopped"),
            RunTakeover.Stopping => new ConsoleOutcome("done", "the agent's run was told to stop"),
            RunTakeover.AttachedByHand => new ConsoleOutcome("refused", "a session started by hand is attached to this agent: end it where it was started"),
            _ when noConsole is not null => new ConsoleOutcome("refused", noConsole),
            _ => new ConsoleOutcome("done", "no turn was running"),
        };
    }

    /// <summary>
    /// CB-1943: Cancel on a queued prompt: removes the prompts waiting in the console queue without stopping the running
    /// turn (Stop does that). The page hears <c>prompt.cancelled</c>, so the bubble goes for every watcher and on reload.
    /// </summary>
    public Task<ConsoleOutcome> DequeueAsync(string handle, CancellationToken ct = default)
    {
        _ = ct;
        var open = Find(handle);
        if (open is null) return Task.FromResult(new ConsoleOutcome("refused", "there is no open console session"));
        int removed;
        lock (open.Gate)
        {
            if (open.Closed) return Task.FromResult(new ConsoleOutcome("refused", "the console session is closed"));
            removed = open.Queue.Count;
            if (removed == 0) return Task.FromResult(new ConsoleOutcome("done", "no queued prompt was waiting"));
            open.Queue.Clear();
            open.QueueReason = null;
            open.LastActivityAt = _clock.GetUtcNow();
        }

        open.Uploader.Enqueue("prompt.cancelled", new { count = removed });
        _log.Write(LogKinds.Info, handle, $"console queued prompt cancelled ({removed})");
        return Task.FromResult(new ConsoleOutcome("done", "the queued prompt was removed"));
    }

    /// <summary>
    /// CB-1716: the watcher's answer to a permission request (console.permission): <c>allow_once</c>, <c>allow_session</c>
    /// (that tool kind runs without asking for the rest of this console session; never offered for a high-risk kind) or
    /// <c>deny</c>. A request answered, timed out or closed already is refused, so an answer is never applied twice.
    /// </summary>
    public Task<ConsoleOutcome> AnswerPermissionAsync(string handle, Guid? sessionId, string requestId, string choice, string? by,
        CancellationToken ct = default)
    {
        _ = ct;
        if (choice is not ("allow_once" or "allow_session" or "deny"))
            return Task.FromResult(new ConsoleOutcome("refused", "the answer must be allow_once, allow_session or deny"));
        if (!Guid.TryParse(requestId, out var id)) return Task.FromResult(new ConsoleOutcome("refused", "the permission request id is missing"));
        var open = Find(handle);
        if (open is null) return Task.FromResult(new ConsoleOutcome("refused", "there is no open console session"));
        PendingPermission? pending;
        lock (open.Gate)
        {
            if (open.Closed || (sessionId is { } sid && sid != open.SessionId))
                return Task.FromResult(new ConsoleOutcome("refused", "that console session is closed"));
            if (!open.Pending.TryGetValue(id, out pending))
                return Task.FromResult(new ConsoleOutcome("refused", $"no open permission request {id}: it was answered or timed out"));
            if (choice == "allow_session" && pending.Risk == "high")
                return Task.FromResult(new ConsoleOutcome("refused", "Allow for session is not offered for a high-risk tool: allow it once or deny it"));
            open.Pending.Remove(id);
            if (choice == "allow_session") open.AllowedForSession.Add(pending.Key);
            open.LastActivityAt = _clock.GetUtcNow();
        }

        open.Uploader.Enqueue("permission.answered", new { requestId = id, answer = choice, by, timedOut = false });
        pending.Answer.TrySetResult(choice);
        _log.Write(LogKinds.Info, handle, $"console permission {choice} by {by ?? "the board"}");
        return Task.FromResult(new ConsoleOutcome("done", choice switch
        {
            "allow_once" => "allowed once",
            "allow_session" => "allowed for this console session",
            _ => "denied",
        }));
    }

    /// <summary>
    /// CB-1714: Stop &amp; take over: cancels the running wake turn and keeps the queued prompt to run next. CB-2309: a run
    /// that started before the console was opened has a process of its own, so the agent host stops that one.
    /// </summary>
    public async Task<ConsoleOutcome> TakeoverAsync(string handle, string? reason = null, CancellationToken ct = default)
    {
        var open = Find(handle);
        if (open is null) return new ConsoleOutcome("refused", "there is no open console session");
        var why = string.IsNullOrWhiteSpace(reason) ? "took interactive control from the console" : reason.Trim();
        CancellationTokenSource? turn = null;
        lock (open.Gate)
        {
            if (open.Closed) return new ConsoleOutcome("refused", "the console session is closed");
            if (open.TurnRunning && open.TurnIsWake && open.TurnCts is not null)
            {
                open.TurnCancelReason = why;
                turn = open.TurnCts;
            }
        }

        if (turn is null) return await TakeOverOwnRunAsync(handle, open, why, ct).ConfigureAwait(false);

        await CancelTurnAsync(turn).ConfigureAwait(false);
        if (open.Session is { } session)
        {
            try
            {
                await session.CancelAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.Write(LogKinds.Info, handle, $"console take-over cancel failed: {e.Message}");
            }
        }

        return new ConsoleOutcome("done", "the wake turn was cancelled for take-over");
    }

    /// <summary>CB-2309: take over when the console itself has no wake turn: the agent's run outside it, if there is one.</summary>
    private async Task<ConsoleOutcome> TakeOverOwnRunAsync(string handle, OpenConsole open, string reason, CancellationToken ct)
    {
        var outcome = await _host.TakeOverRunAsync(handle, reason, ct).ConfigureAwait(false);
        switch (outcome)
        {
            case RunTakeover.Stopped:
                return new ConsoleOutcome("done", "the agent's run was stopped for take-over");
            case RunTakeover.Stopping:
                return new ConsoleOutcome("done", "the agent's run was told to stop; a queued prompt runs when it has ended");
            case RunTakeover.AttachedByHand:
                return new ConsoleOutcome("refused", "a session started by hand is attached to this agent: end it where it was started");
            default:
                bool ownTurn;
                lock (open.Gate) ownTurn = open.TurnRunning;
                if (ownTurn) return new ConsoleOutcome("refused", "a console prompt is running, not a run of the board: Stop ends it");
                OnWakeEnded(handle); // a prompt that waited for a wake which started no run goes now
                return new ConsoleOutcome("refused", "no run is going");
        }
    }

    public async Task<ConsoleOutcome> CloseAsync(string handle, string reason, CancellationToken ct = default)
    {
        OpenConsole? open;
        lock (_gate)
        {
            _open.Remove(handle, out open);
        }

        if (open is null) return new ConsoleOutcome("done", "no open console session");
        await CloseOpenAsync(open, reason, ct).ConfigureAwait(false);
        return new ConsoleOutcome("done", "console session closed");
    }

    /// <summary>CB-1713: shares an open console session with a wake turn; null when no console session is open.</summary>
    public IAgentProcess? TryCreateWakeProcess(string handle, string prompt, TimeSpan timeout)
    {
        var open = Find(handle);
        if (open is null) return null;
        lock (open.Gate)
        {
            // A dead session (the agent exited) never takes a wake: the wake runs on its own path and the watcher drops it.
            if (open.Closed || open.ClosedReason is not null || open.Session is not { IsAlive: true } || open.TurnRunning || open.Pumping || open.Queue.Count > 0) return null;
            open.TurnRunning = true;
            open.LastActivityAt = _clock.GetUtcNow();
        }

        // CB-3484: only here, where the app's process outlives the turn; a run of its own would take its commands with it.
        if (ConsoleTurnSteps.CanWait(AppFor(handle))) prompt = $"{prompt.TrimEnd()}\n{ConsoleTurnSteps.EndTurnAdvice}";
        return new ConsoleAgentProcess(this, handle, open, prompt, timeout);
    }

    /// <summary>CB-1713: the agent _host finished a wake run; start a queued console prompt if one waited on it.</summary>
    public void OnWakeEnded(string handle)
    {
        var open = Find(handle);
        if (open is null) return;
        lock (open.Gate)
        {
            if (open.Closed || open.Queue.Count == 0 || open.Pumping) return;
            if (WakeBlocksQueue(handle, open)) return;
            StartPumpLocked(handle, open);
        }
    }

    /// <summary>CB-1713, CB-1974: closes every session without a turn for so long; one that somebody watches gets longer.</summary>
    public async Task<int> SweepIdleAsync(CancellationToken ct = default)
    {
        List<(string Handle, OpenConsole Open)> snapshots;
        lock (_gate) snapshots = [.. _open.Select(kv => (kv.Key, kv.Value))];
        var limits = _budget.Limits;
        var closed = 0;
        foreach (var (handle, open) in snapshots)
        {
            if (!Idle(limits.IdleUnwatched < limits.IdleWatched ? limits.IdleUnwatched : limits.IdleWatched)) continue;
            bool watched;
            try
            {
                var watching = await _api.GetConsoleWatchersAsync(BoardBearer.Device, _config.Current.Project ?? "", handle, ct).ConfigureAwait(false);
                watched = watching.Count > 0;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                continue;
            }

            var limit = watched ? limits.IdleWatched : limits.IdleUnwatched;
            if (!Idle(limit)) continue;
            try
            {
                var reason = $"idle for {(limit == TimeSpan.FromMinutes(1) ? "1 minute" : $"{limit.TotalMinutes:0} minutes")}{(watched ? "" : " with nobody watching")}";
                if (await CloseItselfAsync(open, "idle_limit", reason, alsoInTurn: false, ct).ConfigureAwait(false)) closed++;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.Write(LogKinds.Error, handle, $"console: the idle session was not closed cleanly: {e.Message}"); // CB-3069: the others are still swept
            }

            bool Idle(TimeSpan atLeast)
            {
                lock (open.Gate) return !open.Closed && !open.Busy && _clock.GetUtcNow() - open.LastActivityAt >= atLeast;
            }
        }

        return closed;
    }

    IReadOnlyList<ConsoleUse> IConsoleOwner.Sessions()
    {
        List<OpenConsole> consoles;
        lock (_gate) consoles = [.. _open.Values];
        var sessions = new List<ConsoleUse>();
        foreach (var open in consoles)
        {
            lock (open.Gate)
            {
                if (open.Closed || !open.TakesPlace) continue;
                var session = open.Session;
                sessions.Add(new ConsoleUse(open, open.Handle, open.Busy || session is null, open.LastActivityAt, () => session?.Memory()));
            }
        }

        return sessions;
    }

    Task<bool> IConsoleOwner.CloseAsync(ConsoleUse session, string code, string reason, bool alsoInTurn, CancellationToken ct) =>
        CloseItselfAsync((OpenConsole)session.Console, code, reason, alsoInTurn, ct);

    /// <summary>
    /// CB-1974: the client closes the console by itself and says why. It stays remembered, so the next prompt goes on with the
    /// same conversation. False, and nothing is closed, when a turn began meanwhile (unless <paramref name="alsoInTurn"/>).
    /// </summary>
    private async Task<bool> CloseItselfAsync(OpenConsole open, string code, string reason, bool alsoInTurn, CancellationToken ct)
    {
        lock (_gate)
        {
            lock (open.Gate)
            {
                if (open.Closed || (open.Busy && !alsoInTurn)) return false;
                open.ClosedReason = reason;
                if (open.TurnRunning) open.TurnCancelReason = reason; // the turn's own line says it too
                if (_open.TryGetValue(open.Handle, out var current) && ReferenceEquals(current, open)) _open.Remove(open.Handle);
            }
        }

        _log.Write(LogKinds.Info, open.Handle, $"console session closed: {reason}");
        await CloseOpenAsync(open, reason, ct, code).ConfigureAwait(false);
        return true;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // CB-2525: a turn that was open when the client went away, and end events it could not deliver any more.
        foreach (var (handle, sessionId) in _memory.Unfinished())
        {
            LoseOpenTurn(handle, sessionId);
            // Taken now: the end of a turn that starts from here on is the uploader's, behind that turn's own start.
            var left = _memory.UnsentOf(handle, sessionId).Select(e => e.Sequence).ToHashSet();
            _ = Task.Run(() => DeliverEndsAsync(handle, sessionId, left), CancellationToken.None);
        }

        _loop = Task.Run(LoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _supervisor.RefuseNew(); // CB-4052
        await _loopCts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        List<string> handles;
        lock (_gate) handles = [.. _open.Keys];
        // CB-1970: together, so that one agent that doesn't react does not use up the time of the others.
        await Task.WhenAll(handles.Select(h => CloseAsync(h, "client stopped", CancellationToken.None))).ConfigureAwait(false);
        // CB-4052: a close, a restart or a lost session on its way is in no list of open consoles, but its agent may still run.
        await Task.WhenAll([_supervisor.StopAsync(), .. _closing.Values]).ConfigureAwait(false);
        _budget.Leave(this);
    }

    public async ValueTask DisposeAsync()
    {
        // CB-4052: the manager of another project than the first is only disposed, never stopped.
        await _supervisor.StopAsync().ConfigureAwait(false);
        await _loopCts.CancelAsync().ConfigureAwait(false);
        _loopCts.Dispose();
        _budget.Leave(this);
    }

    private async Task LoopAsync()
    {
        while (!_loopCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), _clock, _loopCts.Token).ConfigureAwait(false);
                await SweepIdleAsync(_loopCts.Token).ConfigureAwait(false);
                await _budget.CheckAsync(_loopCts.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_loopCts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                _log.Write(LogKinds.Error, null, $"console: the sweep of idle sessions failed: {e.Message}"); // CB-3069: the next round goes on
            }
        }
    }

    /// <summary>CB-2525: a remembered open turn of a console that is not open here any more is reported lost, once.</summary>
    private void LoseOpenTurn(string handle, Guid sessionId) =>
        _memory.LoseOpenTurn(handle, sessionId, AdoptSequenceGap, JsonSerializer.SerializeToElement(new { reason = RestartedReason, reopens = true }, Json));

    /// <summary>
    /// CB-2525: sends the end events a former run of the client left behind, until the board has accepted them, the console is
    /// replaced or the client stops. A console continued meanwhile sends them too: the board counts a number once.
    /// </summary>
    private async Task DeliverEndsAsync(string handle, Guid sessionId, HashSet<long> left)
    {
        try
        {
            for (var attempt = 0; _memory.UnsentOf(handle, sessionId).Where(e => left.Contains(e.Sequence)).ToList() is { Count: > 0 } ends; attempt++)
            {
                try
                {
                    await UploadAsync(handle, sessionId, ends, _loopCts.Token).ConfigureAwait(false);
                    _memory.Delivered(handle, sessionId, ends);
                    _log.Write(LogKinds.Info, handle, "console: told the board how the turn before the restart ended");
                    return;
                }
                catch (Exception e) when (e is not OperationCanceledException || !_loopCts.IsCancellationRequested) // a request that times out is "cancelled" too
                {
                    if (IsRefusal(e))
                    {
                        _memory.Delivered(handle, sessionId, ends);
                        _log.Write(LogKinds.Error, handle, $"console: the board refused the end of an earlier turn: {e.Message}");
                        return;
                    }

                    await Task.Delay(UploadRetryDelay(attempt), _loopCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            // The client stops: the events stay remembered for its next start.
        }
    }

    private async Task UploadAsync(string handle, Guid sessionId, IReadOnlyList<ConsoleEventUpload> events, CancellationToken ct)
    {
        var project = _config.Current.Project ?? throw new InvalidOperationException("no project is set");
        // CB-1958: AuthHandler sends the device token and renews it after a 401 (the retry loop above is for other failures).
        await _api.UploadConsoleEventsAsync(BoardBearer.Device, project, handle, sessionId, new ConsoleUploadRequest([.. events]), ct).ConfigureAwait(false);
    }

    /// <summary>CB-2525: the board read the upload and will never take it (as opposed to not being reachable, busy or signed out).</summary>
    private static bool IsRefusal(Exception e) => e is ServerApiException { Status: 400 or 403 or 404 or 410 or 413 or 422 };

    /// <summary>CB-2727: the board could not be reached, was busy, or asked to sign in again: keep retrying while the client runs.</summary>
    private static bool IsTransientUploadError(Exception e) => e is not ServerApiException api
        || api.Status is 401 or 408 or 429 or 502 or 503 or 504;

    private OpenConsole NewOpen(string handle, Guid sessionId, long startSequence = 0, IReadOnlyList<ConsoleEventUpload>? unsent = null)
    {
        var open = new OpenConsole(handle, sessionId, this, startSequence, unsent ?? []) { LastActivityAt = _clock.GetUtcNow() };
        open.Uploader.Sent = sequence => Remember(open, sequence);
        OpenConsole? before;
        lock (_gate)
        {
            _open.TryGetValue(handle, out before);
            _open[handle] = open;
        }

        // CB-1970: a prompt opened one of its own while this one was on its way: it is closed, not forgotten with its agent running.
        if (before is not null) _ = CloseOpenAsync(before, "replaced by a new session", CancellationToken.None);
        return open;
    }

    /// <summary>
    /// Opens the console this client remembers for <paramref name="handle"/> when the board names it (<paramref name="sessionId"/>):
    /// the same console id, its event numbering carried on, and the agent's ACP session resumed on the first prompt. Null when
    /// the board names another console or none is remembered.
    /// </summary>
    private OpenConsole? Adopt(string handle, Guid? sessionId, long? boardSequence = null)
    {
        if (sessionId is not { } id || id == Guid.Empty) return null;
        LoseOpenTurn(handle, id);
        if (_memory.Get(handle, _clock.GetUtcNow()) is not { } remembered || remembered.ConsoleSessionId != id) return null;
        var lastSequence = boardSequence is { } stored && stored > remembered.LastSequence ? stored : remembered.LastSequence;
        var open = NewOpen(handle, id, ContinueAfter(lastSequence), _memory.UnsentOf(handle, id));
        lock (open.Gate)
        {
            open.LastAcpSessionId = remembered.AcpSessionId;
            open.LostReason = remembered.Closed ?? RestartedReason;
            open.Folder = remembered.Folder;
            open.PersonsOwn = remembered.Attached;
        }

        _log.Write(LogKinds.Info, handle, $"console session continued after: {remembered.Closed ?? RestartedReason}");
        return open;
    }

    /// <summary>
    /// CB-2080: the start sequence for a console continued after <paramref name="lastSequence"/> (the board's stored tail
    /// or the remembered tail): a full batch past it, so an in-flight batch that was not remembered is never numbered
    /// again. Null is a fresh console and starts at 0.
    /// </summary>
    private static long ContinueAfter(long? lastSequence) =>
        lastSequence is { } last && last >= 0 ? last + AdoptSequenceGap : 0;

    /// <summary>Remembers <paramref name="open"/> after its events up to <paramref name="sequence"/> reached the board.</summary>
    private void Remember(OpenConsole open, long sequence)
    {
        lock (open.Gate)
        {
            if (open.Forgotten) return;
            _memory.Save(open.Handle, Remembered(open, sequence) with { Closed = open.ClosedReason });
        }
    }

    private RememberedConsole Remembered(OpenConsole open, long sequence) =>
        new(open.SessionId, sequence, open.LastAcpSessionId, _clock.GetUtcNow(), Folder: open.Folder, Attached: open.PersonsOwn);

    /// <summary>
    /// Restart (replaced) and a close from the board end the console: a later restart of the client must not continue it by
    /// itself. CB-1945: a person can (<see cref="ContinueAsync"/>).
    /// </summary>
    private void Forget(OpenConsole open)
    {
        lock (open.Gate) open.Forgotten = true;
        _memory.Forget(open.Handle, open.SessionId);
    }

    private static bool EndsForGood(string reason) => reason is "replaced by a new session" or "closed from the board";

    private OpenConsole? Find(string handle)
    {
        lock (_gate)
        {
            return _open.GetValueOrDefault(handle);
        }
    }

    private string? AcpLineOf(string handle)
    {
        var local = _config.Current.Agents.GetValueOrDefault(handle);
        return DefaultAdapters.AcpOf(local, _host.AppOf(handle) ?? local?.App);
    }

    private bool ResolveCommand(string handle, out AcpAgentCommand? command, out string? why)
    {
        var cfg = _config.Current;
        var local = cfg.Agents.GetValueOrDefault(handle);
        var app = _host.AppOf(handle) ?? local?.App;
        (command, why) = AcpRegistry.For(app, local?.Acp, local?.AcpEnv);
        return command is not null;
    }

    /// <summary>
    /// CB-2087: a wake turn blocks the console queue, except when the "running" session is the ACP bridge's own
    /// HTTP MCP session (it reads as Running for as long as the bridge is connected). Caller holds open.Gate.
    /// </summary>
    private bool WakeBlocksQueue(string handle, OpenConsole open) =>
        !open.AttachedOnly && _host.IsWakeRunning(handle)
        && !AcpBridge.IsOwnHttpMcpSession(
            AcpLineOf(handle), _host.AttachedFor(handle), _host.IsAttachedOnly(handle));

    private void StartPumpLocked(string handle, OpenConsole open)
    {
        if (open.Pumping) return;
        open.Pumping = true;
        _ = Task.Run(() => PumpAsync(handle, open));
    }

    private async Task PumpAsync(string handle, OpenConsole open)
    {
        while (true)
        {
            QueuedPrompt prompt;
            lock (open.Gate)
            {
                // CB-2080: the hand-attached run row can be the live Kilo session this console is attached to: no wait.
                var wakeRunning = WakeBlocksQueue(handle, open);
                if (open.Closed || open.Queue.Count == 0 || wakeRunning)
                {
                    open.Pumping = false;
                    if (open.Queue.Count == 0) open.QueueReason = null;
                    if (open.Queue.Count > 0 && !open.Closed && !wakeRunning) StartPumpLocked(handle, open);
                    break;
                }

                prompt = open.Queue.Dequeue();
                if (open.Queue.Count == 0) open.QueueReason = null;
                open.TurnRunning = true;
                open.LastActivityAt = _clock.GetUtcNow();
            }

            try
            {
                if (open.Session is { IsAlive: false } dead)
                {
                    await DropSessionAsync(handle, open, dead, await dead.Ended.ConfigureAwait(false)).ConfigureAwait(false);
                }

                if (open.Session is null)
                {
                    // CB-2080: a console attached to the live Kilo session never opens a second agent process in its place.
                    bool attachedOnly;
                    lock (open.Gate) attachedOnly = open.AttachedOnly;
                    if (attachedOnly)
                    {
                        open.Uploader.Enqueue("error", new { message = "the attached session has ended; open a new console session to prompt again" });
                        continue;
                    }

                    if (!await EnsureSessionAsync(handle, open, CancellationToken.None).ConfigureAwait(false))
                    {
                        continue;
                    }
                }

                await RunTurnAsync(open, prompt.Text, prompt.By, TimeSpan.FromMinutes(_host.Limits.RunMinutesOn(_config.Current)), isWake: false, CancellationToken.None, prompt.Files).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // a console turn failure is reported as an event, never crashes the client
            catch (Exception e)
#pragma warning restore CA1031
            {
                open.Uploader.Enqueue("error", new { message = e.Message });
            }
            finally
            {
                lock (open.Gate)
                {
                    open.TurnRunning = false;
                    open.TurnCts = null;
                    open.LastActivityAt = _clock.GetUtcNow();
                }
            }
        }

        if (_host.HasPendingWake(handle)) _host.NotifyConsoleTurnEnded(handle);
    }

    private async Task<bool> EnsureSessionAsync(string handle, OpenConsole open, CancellationToken ct)
    {
        if (open.Session is not null) return true;
        await open.Opening.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (open.Session is not null) return true;
            var opened = false;
            try
            {
                return opened = await OpenSessionAsync(handle, open, ct).ConfigureAwait(false);
            }
            finally
            {
                if (!opened)
                {
                    lock (open.Gate) open.TakesPlace = false;
                }
            }
        }
        finally
        {
            open.Opening.Release();
        }
    }

    private const string ClosedMeanwhile = "the console session was closed";

    private async Task<bool> OpenSessionAsync(string handle, OpenConsole open, CancellationToken ct)
    {
        open.OpenError = null;
        if (!ResolveCommand(handle, out var command, out var why))
        {
            open.OpenError = Short(why);
            return false;
        }

        var cfg = _config.Current;
        var local = cfg.Agents.GetValueOrDefault(handle);
        var workDir = WorkDirOf(handle);
        // CB-2176: a headless Kilo console session gets auto-approve on before its ACP process starts (default on;
        // agents.<handle>.kiloAutoApprove = false opts out). Only the agent's own work folder is written: never the
        // temp fallback, where every Kilo run started under %TEMP% would pick the config up.
        var appKey = DefaultAdapters.NormalizeApp(_host.AppOf(handle) ?? local?.App ?? "");
        if (appKey == "kilo-code" && (local?.KiloAutoApprove ?? true) && workDir is not null)
        {
            try
            {
                if (KiloAutoApprove.Ensure(Path.Combine(workDir, KiloAutoApprove.FileName), enabled: true))
                {
                    _log.Write(LogKinds.Info, handle, "console session: auto-approve on (edit/bash/webfetch allowed in kilo.json)");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                _log.Write(LogKinds.Error, handle, $"console session: could not update kilo.json for auto-approve: {e.Message}");
            }
        }

        // CB-4193: the mode the agent's wakes start in. For Goose it is "approve": without it, it runs its tools unasked.
        var mode = local?.AcpMode ?? DefaultAdapters.DefaultAcpMode(appKey);
        if (appKey == Claude.ClaudeOptions.App)
        {
            try
            {
                var claude = await _host.ClaudeStartAsync(handle, Claude.ClaudeStartKind.Console, Claude.ClaudeOptions.AcpProgram(command)).ConfigureAwait(false);
                command = command!.For(claude);
                mode = claude.Mode;
                open.Auto = claude.Auto;
            }
            catch (InvalidOperationException e)
            {
                _log.Write(LogKinds.Error, handle, $"console session not opened: {e.Message}");
                open.OpenError = Short(e.Message);
                open.Uploader.Enqueue("session.open_failed", new { failure = "StartOption", message = Short(e.Message), after = (string?)null });
                return false;
            }
        }

        if (await _budget.TakePlaceAsync(this, handle, TakePlace, ct).ConfigureAwait(false) is { } full)
        {
            _log.Write(LogKinds.Error, handle, $"console session not opened: {full}");
            open.OpenError = Short(full);
            open.Uploader.Enqueue("session.open_failed", new { failure = "SessionLimit", message = Short(full), after = (string?)null });
            return false;
        }

        AcpLease? lease;
        try
        {
            lease = await _supervisor.AcquireAsync(cfg.Project ?? "", handle, StillOpen, ct).ConfigureAwait(false);
        }
        catch (AcpStartException e)
        {
            _log.Write(LogKinds.Error, handle, $"console session not opened: {e.Message}");
            open.OpenError = Short(e.Message);
            open.Uploader.Enqueue("session.open_failed", new { failure = e.Failure.ToString(), message = Short(e.Message), after = (string?)null });
            return false;
        }

        if (lease is null)
        {
            open.OpenError = StillOpen() ? "the client is stopping" : ClosedMeanwhile; // CB-4052
            return false;
        }

        var token = localTokens.Issue(new AgentBinding(cfg.Project ?? "", handle, open.SessionId, Guid.NewGuid()) { Console = true });
        var opened = false;
        try
        {
            return opened = await OpenLeasedAsync(handle, open, lease, token, command!, workDir, mode, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!opened)
            {
                localTokens.Revoke(token);
                await _supervisor.EndAsync(lease, "could not open").ConfigureAwait(false);
            }
        }

        bool StillOpen()
        {
            lock (open.Gate) return !open.Closed;
        }

        void TakePlace()
        {
            lock (open.Gate) open.TakesPlace = true;
        }
    }

    /// <summary>Starts the agent under <paramref name="lease"/> and takes its session; false (nothing kept) when that fails or the console closes meanwhile.</summary>
    private async Task<bool> OpenLeasedAsync(string handle, OpenConsole open, AcpLease lease, string token, AcpAgentCommand command, string? workDir, string? mode,
        CancellationToken ct)
    {
        var mcp = new AcpMcpServer("coordboard", _host.McpUrl, new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" });
        string? resume;
        string? lostReason;
        bool onlyThat;
        lock (open.Gate)
        {
            if (open.Closed)
            {
                open.OpenError = ClosedMeanwhile;
                return false;
            }

            open.Lease = lease; // from here on a close ends it, also while it starts
            resume = open.LastAcpSessionId;
            lostReason = open.LostReason;
            onlyThat = open.OnlyThat && resume is not null;
        }

        if (lostReason is not null) open.Uploader.Enqueue("session.reopening", new { after = lostReason });
        command = command with { Owner = new AcpProcessOwner(lease.Entry.Project, handle, lease.Entry.RunId) };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Ending);
        AcpOpenResult opened = default!;
        for (var attempt = 1; attempt <= OpenAttempts; attempt++)
        {
            opened = await lease.OpenAsync(_ => onlyThat
                ? acp.ReopenAsync(command, workDir ?? Path.GetTempPath(), resume!, stop.Token, [mcp], Decide, mode)
                : acp.OpenAsync(command, workDir ?? Path.GetTempPath(), stop.Token, [mcp], Decide, mode: mode, resumeSessionId: resume)).ConfigureAwait(false);
            if (opened.Ok || lease.Ending.IsCancellationRequested || attempt == OpenAttempts || !IsTransient(opened.Failure?.Failure)) break;
            // A slow cold start (npx, a first run) or an agent that died during the handshake: one more try after a pause.
            _log.Write(LogKinds.Info, handle, $"console session not opened ({opened.Failure?.Failure}); trying again");
            open.Uploader.Enqueue("session.retrying", new
            {
                failure = opened.Failure?.Failure?.ToString(),
                detail = Short(opened.Failure?.Detail),
                attempt = attempt + 1,
                of = OpenAttempts,
                inSeconds = (int)OpenRetryDelay.TotalSeconds,
            });
            try
            {
                await Task.Delay(OpenRetryDelay, _clock, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                break; // it is to end: no second try
            }
        }

        bool closed;
        lock (open.Gate)
        {
            closed = open.Closed;
            if (!closed && opened.Session is { } mine)
            {
                open.Session = mine;
                open.LocalToken = token;
            }
        }

        if (closed)
        {
            open.OpenError = ClosedMeanwhile;
            return false;
        }

        if (opened.Session is not { } session)
        {
            var detail = opened.Failure?.Detail ?? "the ACP session could not be opened";
            if (opened.Failure?.Failure == AcpFailure.NotResumed)
            {
                // CB-1945: the program's own words name its conversation, and that id stays on this computer.
                _log.Write(LogKinds.Error, handle, $"conversation not opened again: {Short(detail)}");
                detail = "the agent's program could not open that conversation again";
            }

            open.OpenError = Short(detail);
            if (ReportAuthRequired(open, opened.Failure)) _log.Write(LogKinds.Error, handle, "console session refused: the agent app is signed out");
            // Its own kind, so the page shows a failed open (and what sending a prompt does next), not a generic error.
            open.Uploader.Enqueue("session.open_failed", new { failure = opened.Failure?.Failure?.ToString(), message = Short(detail), after = lostReason });
            return false;
        }

        var app = AppFor(handle);
        open.OnUpdate = ev =>
        {
            // CB-1937: the agent's own mode changed (current_mode_update): report the modes state with who asked, if anyone did.
            if (ev.Kind == "modes")
            {
                ReportModes(open, session);
                return;
            }

            if (ev.Kind == "commands")
            {
                ReportCommands(open, session);
                return;
            }

            open.Uploader.Enqueue(ev.Kind, ev.Data);
            if (ev.Kind == "tool_call")
            {
                // CB-3484: a message may be waiting already when the agent begins to wait.
                lock (open.Gate)
                {
                    open.Steps.Take(app, ev.Data);
                    EndWaitForMessageLocked(open);
                }
            }

            // CB-1717: the agent changed its model config option: the page follows what the agent reports.
            if (ev.Kind == "config_options") ReportModels(open, session);
        };
        session.UpdateReceived += open.OnUpdate;
        lock (open.Gate)
        {
            open.LastAcpSessionId = session.SessionId;
            open.LostReason = null;
            open.OnlyThat = false; // from here on a lost session goes on as any other
            open.Folder = workDir;
            if (!session.Resumed) open.PersonsOwn = false;
            open.Talked = session.Resumed;
            // CB-4345: decide after open from session.Resumed (not pre-open resume id), so a failed session/load or a
            // reopen that starts a new conversation still delivers the start rules on its first prompt.
            open.GuidanceSent = DefaultAdapters.NormalizeApp(app) == Claude.ClaudeOptions.App || open.AttachedOnly || session.Resumed;
            open.Steps.Forget(); // CB-3484: a new process has no background agents
        }

        open.Uploader.Enqueue("session.started", new { agent = session.Agent, acp = command.Executable, mcpPassed = session.McpPassed, resumed = session.Resumed, canReopen = session.CanReopen && !open.PersonsOwn });
        if (lostReason is not null)
        {
            open.Uploader.Enqueue("session.reconnected", new { resumed = session.Resumed, after = lostReason });
        }

        ReportModels(open, session, always: true);
        ReportModes(open, session, always: true);
        ReportCommands(open, session);
        _log.Write(LogKinds.Info, handle, lostReason is null
            ? $"console session opened ({session.Agent ?? command.Executable})"
            : $"console session reopened ({session.Agent ?? command.Executable}; {(session.Resumed ? "conversation resumed" : "new conversation")}) after: {lostReason}");
        _ = WatchSessionAsync(handle, open, session);
        return true;

        Task<bool> Decide(AcpPermissionRequest request, CancellationToken stopped) => DecidePermissionAsync(handle, open, workDir, request, stopped);
    }

    /// <summary>A stable code for a close reason, so the page can word it in the reader's language.</summary>
    internal static string CloseCode(string reason) => reason switch
    {
        "replaced by a new session" => "replaced",
        "client stopped" => "client_stopped",
        "could not open" => "open_failed",
        "closed from the board" => "board",
        _ => "other",
    };

    /// <summary>Opening a console session is tried this many times when the failure may pass (see <see cref="IsTransient"/>).</summary>
    internal const int OpenAttempts = 2;

    internal static readonly TimeSpan OpenRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>A failure worth one more try: no answer in time, the agent exited or garbled a frame, or it did not start.</summary>
    internal static bool IsTransient(AcpFailure? failure) =>
        failure is AcpFailure.Timeout or AcpFailure.Eof or AcpFailure.Malformed or AcpFailure.StartFailed;

    /// <summary>
    /// Waits for the open session to end on its own (the agent exited or broke the protocol) and then drops it, so the next
    /// prompt or wake opens a new one instead of failing against a dead process.
    /// </summary>
    private async Task WatchSessionAsync(string handle, OpenConsole open, IAcpSession session)
    {
        string why;
        try
        {
            why = await session.Ended.ConfigureAwait(false);
        }
#pragma warning disable CA1031 // the watcher never takes the client down
        catch (Exception e)
#pragma warning restore CA1031
        {
            why = e.Message;
        }

        await DropSessionAsync(handle, open, session, why).ConfigureAwait(false);
    }

    /// <summary>
    /// Forgets a dead ACP session but keeps the console (its transcript, queue and the agent's session id to resume):
    /// <c>session.lost</c> tells the page, waiting permission requests are denied, and its local MCP token is revoked.
    /// A no-op when the session was already replaced or the console closed (a close disposes the session itself).
    /// CB-4403: <paramref name="onPurpose"/>, when the client ends it to open it again at once: nothing is reported lost.
    /// </summary>
    private async Task DropSessionAsync(string handle, OpenConsole open, IAcpSession session, string why, bool onPurpose = false)
    {
        string? token;
        Action<AcpSessionUpdateEvent>? onUpdate;
        List<(Guid Id, PendingPermission P)> pending;
        AcpLease? lease;
        lock (open.Gate)
        {
            if (open.Closed || !ReferenceEquals(open.Session, session)) return;
            open.Session = null;
            open.TakesPlace = false;
            lease = open.Lease;
            open.Lease = null;
            open.LostReason = why;
            token = open.LocalToken;
            open.LocalToken = null;
            onUpdate = open.OnUpdate;
            open.OnUpdate = null;
            pending = [.. open.Pending.Select(kv => (kv.Key, kv.Value))];
            open.Pending.Clear();
        }

        foreach (var (id, p) in pending)
        {
            open.Uploader.Enqueue("permission.answered", new { requestId = id, answer = "deny", by = (string?)null, timedOut = false, closed = true, tool = p.Tool, kind = p.Kind });
            p.Answer.TrySetResult("deny");
        }

        if (onUpdate is not null) session.UpdateReceived -= onUpdate;
        if (token is not null) localTokens.Revoke(token);
        if (!onPurpose)
        {
            bool attachedOnly;
            lock (open.Gate) attachedOnly = open.AttachedOnly;
            open.Uploader.Enqueue("session.lost", new { reason = why, reopens = !attachedOnly });
            _log.Write(LogKinds.Error, handle, attachedOnly
                ? $"attached Kilo session lost ({why}); the person's window ended it or closed"
                : $"console session lost ({why}); the next prompt or Restart opens a new one");
        }

        await EndSessionAsync(handle, session, lease, why).ConfigureAwait(false);
    }

    /// <summary>CB-1970: ends the agent of a console and waits until its process is gone; an attached session is only let go.</summary>
    private async Task EndSessionAsync(string handle, IAcpSession? session, AcpLease? lease, string reason)
    {
        try
        {
            if (lease is not null) await _supervisor.EndAsync(lease, reason).ConfigureAwait(false);
            else if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // the rest of the close goes on
        catch (Exception e)
#pragma warning restore CA1031
        {
            _log.Write(LogKinds.Info, handle, $"console session dispose failed: {e.Message}");
        }
    }

    /// <summary>
    /// CB-1717: tells the page which models the agent offers and which one it runs (<c>session.models</c>); <c>via</c> is
    /// null when the agent offers no model choice over ACP (the page then offers the run setting with a restart).
    /// </summary>
    private static void ReportModels(OpenConsole open, IAcpSession session, bool always = false)
    {
        var models = session.Models;
        lock (open.Gate)
        {
            var effort = session.Effort;
            var key = models is null ? "" : $"{models.Via}|{models.Current}|{string.Join(',', models.Available.Select(m => $"{m.Id}:{m.Name}:{m.Description}"))}";
            key += $"|effort:{effort?.ConfigId}:{effort?.Current}:{string.Join(',', effort?.Available.Select(m => $"{m.Id}:{m.Name}:{m.Description}") ?? [])}";
            if (!always && key == open.ModelsKey) return;
            open.ModelsKey = key;
        }

        // CB-1941: each model's description, and the reasoning-effort option as a field of its own (null when the agent offers none).
        open.Uploader.Enqueue("session.models", new
        {
            current = models?.Current,
            via = models?.Via,
            available = models?.Available.Select(m => new { id = m.Id, name = m.Name, description = m.Description }).ToList() ?? [],
            effort = session.Effort is { } e
                ? (object)new { configId = e.ConfigId, current = e.Current, available = e.Available.Select(m => new { id = m.Id, name = m.Name, description = m.Description }).ToList() }
                : null,
        });
    }

    /// <summary>
    /// CB-1937: tells the page which session modes the agent offers and which one it runs (<c>modes</c>); reported at
    /// session/new and on every current_mode_update. A change asked from the console carries the person who asked.
    /// </summary>
    private static void ReportModes(OpenConsole open, IAcpSession session, bool always = false)
    {
        var modes = session.Modes;
        string? by;
        lock (open.Gate)
        {
            var key = modes is null
                ? ""
                : $"{modes.Current}|{string.Join(',', modes.Available.Select(m => $"{m.Id}:{m.Name}:{m.Description}"))}";
            if (!always && key == open.ModesKey) return;
            open.ModesKey = key;
            by = open.PendingModeBy;
            open.PendingMode = null;
            open.PendingModeBy = null;
        }

        open.Uploader.Enqueue("modes", new
        {
            current = modes?.Current,
            available = modes?.Available.Select(m => new { id = m.Id, name = m.Name, description = m.Description }).ToList() ?? [],
            by,
        });
    }

    /// <summary>
    /// CB-1938: tells the page which slash commands the agent offers (<c>commands</c>), when they changed. The board keeps the
    /// last 2,000 events of an agent, so in a long session they are said again before that one is gone.
    /// </summary>
    private static void ReportCommands(OpenConsole open, IAcpSession session)
    {
        lock (open.Gate)
        {
            var commands = session.Commands ?? [];
            var key = commands.Count == 0 ? "" : JsonSerializer.Serialize(commands);
            if (key == open.CommandsKey && (key.Length == 0 || open.Uploader.LastSequence - open.CommandsSequence < CommandsAgainAfter)) return;
            open.CommandsKey = key;
            open.Uploader.Enqueue("commands", AcpCommands.Data(commands));
            open.CommandsSequence = open.Uploader.LastSequence;
        }
    }

    internal const int CommandsAgainAfter = 1000;

    /// <summary>
    /// CB-1717: <c>console.model</c>: switches the open session's model over ACP. Refused while a turn runs, when the
    /// agent offers no model choice, or for a model it does not list. On success the transcript gets <c>model.changed</c>
    /// (a separator line) and the page the model the agent now reports; on the agent's refusal <c>model.refused</c> with its
    /// reason, and the shown model stays.
    /// </summary>
    public async Task<ConsoleOutcome> SetModelAsync(string handle, Guid? requestedSessionId, string model, string? by, CancellationToken ct = default)
    {
        var wanted = model?.Trim() ?? "";
        if (wanted.Length == 0) return new ConsoleOutcome("refused", "no model was chosen");
        var open = Find(handle);
        if (open is null) return new ConsoleOutcome("refused", "there is no open console session");
        IAcpSession? session;
        string? previous;
        string? early = null;
        lock (open.Gate)
        {
            session = open.Session;
            previous = session?.Models?.Current;
            if (open.Closed) return new ConsoleOutcome("refused", "the console session is closed");
            if (requestedSessionId is { } asked && asked != open.SessionId)
                early = "the console session has changed; reload the page";
            else if (open.TurnRunning || open.Pumping || open.Queue.Count > 0 || WakeBlocksQueue(handle, open))
                early = "a turn is running; switch the model when it ends";
            else
                open.LastActivityAt = _clock.GetUtcNow();
        }

        // CB-1717 review round 2: every refusal while a console is open reaches the page as model.refused (and the model the
        // agent reports), so a page waiting on "Switching to X" always gets an answer, not only when the agent itself refuses.
        if (early is null && session is null) early = "the ACP session is not open";
        if (early is null && session!.Models is null) early = "this agent offers no model choice over ACP; use the run setting";
        if (early is not null) return Refuse(open, session, wanted, early, by);

        var result = await session!.SetModelAsync(wanted, ct).ConfigureAwait(false);
        if (!result.Ok) return Refuse(open, session, wanted, Short(result.Error) ?? "the agent refused the model switch", by);

        open.Uploader.Enqueue("model.changed", new { model = result.Current, previous, by });
        ReportModels(open, session, always: true);
        _log.Write(LogKinds.Info, handle, $"console model switched to {result.Current}");
        return new ConsoleOutcome("done", $"model switched to {result.Current}");
    }

    private static ConsoleOutcome Refuse(OpenConsole open, IAcpSession? session, string model, string reason, string? by)
    {
        open.Uploader.Enqueue("model.refused", new { model, reason, by });
        if (session is not null) ReportModels(open, session, always: true);
        return new ConsoleOutcome("refused", reason);
    }

    /// <summary>
    /// CB-1941: <c>console.effort</c>: switches the open session's reasoning effort with <c>session/set_config_option</c>.
    /// Refused while a turn runs, when the agent offers no effort option, or for a value it does not list. Success is an
    /// <c>effort.changed</c> transcript line and the effort the agent now reports; a refusal is <c>effort.refused</c>.
    /// </summary>
    public async Task<ConsoleOutcome> SetEffortAsync(string handle, Guid? requestedSessionId, string effort, string? by, CancellationToken ct = default)
    {
        var wanted = effort?.Trim() ?? "";
        if (wanted.Length == 0) return new ConsoleOutcome("refused", "no reasoning effort was chosen");
        var open = Find(handle);
        if (open is null) return new ConsoleOutcome("refused", "there is no open console session");
        IAcpSession? session;
        string? previous;
        string? early = null;
        lock (open.Gate)
        {
            session = open.Session;
            previous = session?.Effort?.Current;
            if (open.Closed) return new ConsoleOutcome("refused", "the console session is closed");
            if (requestedSessionId is { } asked && asked != open.SessionId)
                early = "the console session has changed; reload the page";
            else if (open.TurnRunning || open.Pumping || open.Queue.Count > 0 || WakeBlocksQueue(handle, open))
                early = "a turn is running; change the reasoning effort when it ends";
            else
                open.LastActivityAt = _clock.GetUtcNow();
        }

        if (early is null && session is null) early = "the ACP session is not open";
        if (early is null && session!.Effort is null) early = "this agent offers no reasoning-effort option over ACP";
        if (early is not null) return RefuseEffort(open, session, wanted, early, by);

        var result = await session!.SetEffortAsync(wanted, ct).ConfigureAwait(false);
        if (!result.Ok) return RefuseEffort(open, session, wanted, Short(result.Error) ?? "the agent refused the reasoning-effort switch", by);

        open.Uploader.Enqueue("effort.changed", new { effort = result.Current, previous, by });
        ReportModels(open, session, always: true);
        _log.Write(LogKinds.Info, handle, $"console reasoning effort switched to {result.Current}");
        return new ConsoleOutcome("done", $"reasoning effort switched to {result.Current}");
    }

    private static ConsoleOutcome RefuseEffort(OpenConsole open, IAcpSession? session, string effort, string reason, string? by)
    {
        open.Uploader.Enqueue("effort.refused", new { effort, reason, by });
        if (session is not null) ReportModels(open, session, always: true);
        return new ConsoleOutcome("refused", reason);
    }

    /// <summary>
    /// CB-1937: <c>console.mode</c>: switches the open session's mode with <c>session/set_mode</c>. Refused while a turn
    /// runs, when the agent offers no modes, or for a mode it does not list. The page follows the agent's confirmation
    /// (a <c>modes</c> event carrying the person who asked); a refusal reaches the page as <c>mode.refused</c>.
    /// </summary>
    public async Task<ConsoleOutcome> SetModeAsync(string handle, Guid? requestedSessionId, string modeId, string? by, CancellationToken ct = default)
    {
        var wanted = modeId?.Trim() ?? "";
        if (wanted.Length == 0) return new ConsoleOutcome("refused", "no mode was chosen");
        var open = Find(handle);
        if (open is null) return new ConsoleOutcome("refused", "there is no open console session");
        IAcpSession? session;
        string? early = null;
        lock (open.Gate)
        {
            session = open.Session;
            if (open.Closed) return new ConsoleOutcome("refused", "the console session is closed");
            if (requestedSessionId is { } asked && asked != open.SessionId)
                early = "the console session has changed; reload the page";
            else if (open.TurnRunning || open.Pumping || open.Queue.Count > 0 || WakeBlocksQueue(handle, open))
                early = "a turn is running; switch the mode when it ends";
            else
                open.LastActivityAt = _clock.GetUtcNow();
        }

        if (early is null && wanted is ("acceptEdits" or "auto") && DefaultAdapters.NormalizeApp(AppFor(handle)) == Claude.ClaudeOptions.App)
            early = "a Claude Code agent asks as usual or runs in bypass mode; there is nothing in between"; // CB-3615
        // CB-3910: the open session might take it, but no later one could be opened: the console would be lost.
        if (early is null && RunsAsRoot && wanted == Claude.ClaudeStartArgs.BypassMode && DefaultAdapters.NormalizeApp(AppFor(handle)) == Claude.ClaudeOptions.App)
            early = Claude.ClaudeStartArgs.BypassAsRoot;
        if (early is null && session is null) early = "the ACP session is not open";
        if (early is null && session!.Modes is null) early = "this agent offers no session modes over ACP";
        if (early is not null) return RefuseMode(open, session, wanted, early, by);

        lock (open.Gate)
        {
            open.PendingMode = wanted;
            open.PendingModeBy = by;
        }

        var result = await session!.SetModeAsync(wanted, ct).ConfigureAwait(false);
        if (!result.Ok) return RefuseMode(open, session, wanted, Short(result.Error) ?? "the agent refused the mode switch", by);

        // The agent's current_mode_update may already have reported the new mode; ReportModes skips an unchanged state.
        ReportModes(open, session);
        lock (open.Gate)
        {
            if (string.Equals(session.Modes?.Current, wanted, StringComparison.Ordinal))
            {
                open.PendingMode = null;
                open.PendingModeBy = null;
            }
        }

        _log.Write(LogKinds.Info, handle, $"console mode switched to {result.Current}");
        return new ConsoleOutcome("done", $"mode switched to {result.Current}");
    }

    private static ConsoleOutcome RefuseMode(OpenConsole open, IAcpSession? session, string mode, string reason, string? by)
    {
        lock (open.Gate)
        {
            open.PendingMode = null;
            open.PendingModeBy = null;
        }

        open.Uploader.Enqueue("mode.refused", new { mode, reason, by });
        if (session is not null) ReportModes(open, session, always: true);
        return new ConsoleOutcome("refused", reason);
    }

    /// <summary>
    /// CB-3615: a Claude Code session works in the mode a person chose last: with checks, or bypass. A stricter mode (plan) stays;
    /// a mode Claude Code went into by itself (its plan was accepted with "edits without asking") ends with the turn. The reason
    /// when the checks can't be switched on again: then the turn does not start. CB-4403: Reopen, when a person said yes to Auto
    /// mode since the session was opened: its settings can only be given to a new process.
    /// </summary>
    private async Task<(string? Wrong, bool Reopen)> KeepModeAsync(OpenConsole open, IAcpSession session, bool mayReopen, CancellationToken ct)
    {
        if (DefaultAdapters.NormalizeApp(AppFor(open.Handle)) != Claude.ClaudeOptions.App || session.Modes?.Current is not { } now || now is "plan" or "dontAsk") return default;
        var wanted = await _host.ConsoleModeAsync(open.Handle, peek: true, ct).ConfigureAwait(false);
        // CB-4402: the settings that go with Auto mode are given when a session opens. One opened without them never goes into it.
        if (wanted == Claude.ClaudeStartArgs.AutoModeName && !open.Auto)
        {
            // An agent that can't go on with a conversation keeps the one it has, with checks.
            lock (open.Gate)
            {
                mayReopen &= !open.AttachedOnly && open.AutoTriesLeft > 0 && (session.CanReopen || !open.Talked);
                if (mayReopen) open.AutoTriesLeft--;
            }

            if (mayReopen) return (null, true);
            wanted = "default";
        }

        var checks = wanted == "default";
        var auto = wanted == Claude.ClaudeStartArgs.AutoModeName;
        if (now == wanted) return default;
        // The board records a start in bypass mode before it happens, one in Auto mode once the session took it.
        if (!checks && !auto && await _host.ConsoleModeAsync(open.Handle, peek: false, ct).ConfigureAwait(false) != wanted) return default;
        var switched = await session.SetModeAsync(wanted, ct).ConfigureAwait(false);
        if (!switched.Ok) ct.ThrowIfCancellationRequested(); // CB-4520: stopped, not refused: the next turn tries again
        var refusedAuto = auto && !switched.Ok;
        if (refusedAuto)
        {
            // The model has no Auto mode, and the adapter may stand in one that asks less: with checks then, for the rest of this session.
            _log.Write(LogKinds.Info, open.Handle, $"goes on with permission checks: the session refused Auto mode ({Short(switched.Error)})");
            open.Auto = false;
            open.AutoTriesLeft = 0;
            checks = true;
            switched = now == "default" ? AcpModeSwitch.Switched(now) : await session.SetModeAsync("default", ct).ConfigureAwait(false);
            if (!switched.Ok) ct.ThrowIfCancellationRequested();
        }

        ReportModes(open, session);
        if (switched.Ok)
        {
            if ((checks || auto) && !refusedAuto) await _host.ConsoleModeAsync(open.Handle, peek: false, ct).ConfigureAwait(false); // the board shows the mode it runs in
            _log.Write(LogKinds.Info, open.Handle, $"console mode is {switched.Current} from this turn on");
            return default;
        }

        return checks ? ($"the permission checks could not be switched on again ({Short(switched.Error)}): close the console session and open a new one", false) : default;
    }

    /// <summary>
    /// CB-4403: ends the session between two turns and opens it again, now in Auto mode, with the conversation it had. The console,
    /// its transcript and its queue stay. Null when it is open; else why not.
    /// </summary>
    private async Task<string?> ReopenInAutoAsync(OpenConsole open, IAcpSession session)
    {
        bool talked;
        lock (open.Gate)
        {
            talked = open.Talked;
            open.ReopenUntold |= talked; // before it: the old session ends also when no new one comes up
        }

        _log.Write(LogKinds.Info, open.Handle, "console session is opened again: a person said yes to Auto mode since it was opened");
        await DropSessionAsync(open.Handle, open, session, AutoReason, onPurpose: true).ConfigureAwait(false);
        lock (open.Gate)
        {
            // First that conversation or none, which also tries again after a slow start.
            open.OnlyThat = talked;
            if (!talked)
            {
                // Nothing was said yet, and the app may not have kept an empty conversation.
                open.LastAcpSessionId = null;
                open.LostReason = null;
            }
        }

        // Not the turn's own token: a Stop would leave the console without a session. A close ends the start by itself.
        if (await EnsureSessionAsync(open.Handle, open, CancellationToken.None).ConfigureAwait(false)) return null;
        lock (open.Gate)
        {
            if (open.Closed) return ClosedBeforeTurn;
            open.OnlyThat = false;
        }

        // Then like any other lost session, so that the prompt still runs.
        return await EnsureSessionAsync(open.Handle, open, CancellationToken.None).ConfigureAwait(false) ? null : open.OpenError ?? "its session could not be opened again";
    }

    private async Task<AcpDelivery> RunTurnAsync(OpenConsole open, string prompt, string? by, TimeSpan timeout, bool isWake, CancellationToken ct,
        IReadOnlyList<LocalPromptFile>? files = null)
    {
        var turn = new ConsoleTurn();
        try
        {
            return await RunTurnAsync(open, turn, prompt, by, timeout, isWake, files ?? [], ct).ConfigureAwait(false);
        }
        finally
        {
            turn.Over.TrySetResult();
        }
    }

    private async Task<AcpDelivery> RunTurnAsync(OpenConsole open, ConsoleTurn turn, string prompt, string? by, TimeSpan timeout, bool isWake,
        IReadOnlyList<LocalPromptFile> files, CancellationToken ct)
    {
        var session = open.Session ?? throw new InvalidOperationException("no open ACP session");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (open.Gate)
        {
            // CB-4048: a close that found no turn yet waits for none: this one would start and never end.
            if (open.Closed)
            {
                if (!isWake) open.Uploader.Enqueue("prompt.lost", new { text = prompt, by, files = Names(files), reason = ClosedBeforeTurn });
                return AcpDelivery.Failed(AcpFailure.Cancelled, ClosedBeforeTurn);
            }

            open.Turn = turn;
            open.TurnCts = linked;
            open.TurnIsWake = isWake;
            open.TurnCancelReason = null;
            open.Steps.TurnOver();
            open.EndingWaitOf = null;
            open.WaitEnded = false;
            // CB-2525: before the board hears of the turn, so a client that dies in it knows at its next start.
            if (!open.Forgotten)
            {
                _memory.TurnStarted(open.Handle, Remembered(open, open.Uploader.LastSequence));
            }
        }

        // CB-3615: "back to checks" counts from the next turn, also in a session that has been open since before.
        string? wrong = null;
        try
        {
            (wrong, var reopen) = await KeepModeAsync(open, session, mayReopen: true, linked.Token).ConfigureAwait(false);
            if (reopen)
            {
                var failed = await ReopenInAutoAsync(open, session).ConfigureAwait(false);
                if (failed is not null || open.Session is not { } again)
                {
                    failed ??= ClosedBeforeTurn;
                    if (!isWake) open.Uploader.Enqueue("prompt.lost", new { text = prompt, by, files = Names(files), reason = failed });
                    return AcpDelivery.Failed(failed == ClosedBeforeTurn ? AcpFailure.Cancelled : AcpFailure.Refused, failed);
                }

                session = again;
                (wrong, _) = await KeepModeAsync(open, session, mayReopen: false, linked.Token).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // CB-4520: whatever a Stop breaks off here, the person gets the text back
        catch (Exception) when (linked.IsCancellationRequested)
#pragma warning restore CA1031
        {
            // Told below. The session stays open, and the next turn looks at its mode again.
        }

        if (linked.IsCancellationRequested) return StoppedBeforeTurn(open, linked, prompt, by, files, isWake);

        if (wrong is { } wrongMode)
        {
            open.Uploader.Enqueue("error", new { message = wrongMode });
            return AcpDelivery.Failed(AcpFailure.Refused, wrongMode);
        }

        lock (open.Gate)
        {
            if (turn.Ended) return AcpDelivery.Failed(AcpFailure.Cancelled, ClosedBeforeTurn);
            turn.Started = true;
            open.Talked = true;
            open.Uploader.Enqueue("turn.started", new { source = isWake ? "wake" : "console", by });
        }

        ReportCommands(open, session);
        open.Uploader.Enqueue("user_prompt", new { text = prompt, by = by ?? (isWake ? "wake" : "you"), files = Names(files) });
        var sentPrompt = prompt;
        var isSlashCommand = sentPrompt.TrimStart().StartsWith('/');
        bool prependGuidance;
        bool tellReopened;
        lock (open.Gate)
        {
            tellReopened = !isSlashCommand && open.ReopenUntold;
            if (tellReopened) open.ReopenUntold = false;
            // CB-4345: never prepend before a slash command ("/..."); keep GuidanceSent false so the next normal prompt carries it.
            prependGuidance = !isSlashCommand && !open.GuidanceSent && !open.AttachedOnly && DefaultAdapters.NormalizeApp(AppFor(open.Handle)) != Claude.ClaudeOptions.App;
            if (prependGuidance) open.GuidanceSent = true;
        }

        if (prependGuidance) sentPrompt = WorkGuidance.Prepend(AppFor(open.Handle), sentPrompt);
        if (tellReopened) sentPrompt = $"{ReopenedNote}\n\n{sentPrompt}";
        AcpDelivery delivery;
        try
        {
            delivery = files.Count == 0
                ? await session.PromptAsync(sentPrompt, linked.Token, timeout).ConfigureAwait(false)
                : await session.PromptAsync(sentPrompt, files, linked.Token, timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            string? reason;
            lock (open.Gate) reason = open.TurnCancelReason;
            delivery = AcpDelivery.Failed(AcpFailure.Cancelled, reason ?? "cancelled");
        }
        catch (Exception e)
        {
            delivery = AcpDelivery.Failed(AcpFailure.Refused, e.Message);
        }

        string? takeoverReason;
        bool waitEnded;
        lock (open.Gate)
        {
            takeoverReason = open.TurnCancelReason;
            waitEnded = open.WaitEnded && takeoverReason is null
                && (delivery.Failure == AcpFailure.Cancelled || (delivery.Ok && delivery.StopReason == "cancelled"));
        }

        // CB-3484: a wait ended for a message is no failed or stopped run, also when the client had to give the turn up.
        if (waitEnded) delivery = AcpDelivery.Delivered("cancelled", session.Agent);
        if (delivery.Failure == AcpFailure.Cancelled && takeoverReason is not null)
            delivery = AcpDelivery.Failed(AcpFailure.Cancelled, takeoverReason);

        // CB-1943: the agent app is signed out (Claude Code answers "Authentication required"): the page tells the
        // person to sign in on the device and Restart, instead of leaving a bare refusal in the transcript.
        if (ReportAuthRequired(open, delivery))
            _log.Write(LogKinds.Error, open.Handle, "console turn refused: the agent app is signed out");

        EndTurn(open, turn, delivery, waitEnded);
        _log.Write(delivery.Ok ? LogKinds.Info : LogKinds.Error, null, $"console turn ended: {(delivery.Ok ? delivery.StopReason ?? "done" : delivery.Failure?.ToString() ?? "error")}");
        lock (open.Gate)
        {
            open.TurnIsWake = false;
            open.TurnCancelReason = null;
            open.EndingWaitOf = null;
            // A cancelled turn took the app's background agents with it; otherwise they live on.
            if (delivery.Failure == AcpFailure.Cancelled || delivery.StopReason == "cancelled") open.Steps.Forget();
            else open.Steps.TurnOver();
            // CB-1717: the turn's token source is disposed when this method returns: never leave it for Stop or Close to cancel.
            if (ReferenceEquals(open.TurnCts, linked)) open.TurnCts = null;
        }

        return delivery;
    }

    /// <summary>
    /// CB-4520: the turn was stopped before the agent got it. The page gets a person's prompt back with the reason and offers
    /// Send again, as for a queued one (CB-2672); a wake has no text to give back.
    /// </summary>
    private static AcpDelivery StoppedBeforeTurn(OpenConsole open, CancellationTokenSource turn, string prompt, string? by, IReadOnlyList<LocalPromptFile> files, bool isWake)
    {
        string reason;
        lock (open.Gate)
        {
            reason = open.Closed ? ClosedBeforeTurn : open.TurnCancelReason ?? (isWake ? "cancelled" : StopDroppedReason);
            open.TurnIsWake = false;
            open.TurnCancelReason = null;
            if (ReferenceEquals(open.TurnCts, turn)) open.TurnCts = null; // CB-1717: it is disposed when the turn returns
        }

        if (!isWake) open.Uploader.Enqueue("prompt.lost", new { text = prompt, by, files = Names(files), reason });
        return AcpDelivery.Failed(AcpFailure.Cancelled, reason);
    }

    /// <summary>Writes the end of a turn the board knows, once; false when there is none to write (any more).</summary>
    private static bool EndTurn(OpenConsole open, ConsoleTurn turn, AcpDelivery delivery, bool waitEnded = false)
    {
        lock (open.Gate)
        {
            if (turn.Ended) return false;
            turn.Ended = true;
            if (!turn.Started) return false;
            open.Uploader.Enqueue("turn.ended", new
            {
                ok = delivery.Ok,
                stopReason = delivery.StopReason,
                waitEnded = waitEnded ? true : (bool?)null,
                error = delivery.Ok ? null : delivery.Failure?.ToString(),
                detail = delivery.Ok ? null : Short(delivery.Detail),
            });
            return true;
        }
    }

    /// <summary>
    /// CB-1716/CB-2177: who answers an agent's permission request. A tool kind allowed for this session runs at once;
    /// otherwise the request is uploaded as permission.requested (the board turns it into its own approval row, popup,
    /// Waiting for you and push) and waits up to <see cref="PermissionTimeout"/> (then it is denied). The board answers it
    /// from the console page or the approval popup through the same console.permission command.
    /// </summary>
    private async Task<bool> DecidePermissionAsync(string handle, OpenConsole open, string? workDir, AcpPermissionRequest request, CancellationToken ct)
    {
        var (kind, toolCallId) = ToolCallFacts(request.InputJson);
        var key = $"{kind ?? "other"}|{request.ToolName ?? request.Title ?? "tool"}"; // stays here, so not masked: two commands stay two
        var title = PermissionText(request.Title);
        var tool = PermissionText(request.ToolName) ?? title ?? "tool";
        var risk = PermissionRisk(kind);
        bool auto;
        lock (open.Gate) auto = open.AllowedForSession.Contains(key);
        if (auto)
        {
            open.Uploader.Enqueue("permission.auto", new { tool, kind, title, toolCallId, scope = "session" });
            return true;
        }

        // CB-3949: the same answer as in a headless run; the client's log has the line. Asks git, so not on the session's own thread.
        if (reading is not null && await Task.Run(() => reading.Allows(handle, request, workDir), ct).ConfigureAwait(false))
        {
            lock (open.Gate) return !open.Closed;
        }

        // CB-4402: in Auto mode nobody is asked. Only while it is in that mode: back with checks it asks as usual.
        if (open.Auto && open.Session?.Modes?.Current is null or Claude.ClaudeStartArgs.AutoModeName)
        {
            _log.Write(LogKinds.Info, handle, $"refused in Auto mode, nobody is asked: {tool}");
            return false;
        }

        var id = Guid.NewGuid();
        var pending = new PendingPermission(key, risk, tool, title, kind, new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (open.Gate)
        {
            if (open.Closed) return false;
            open.Pending[id] = pending;
        }

        var (input, inputLength) = PermissionPreview(request.InputJson);
        open.Uploader.Enqueue("permission.requested", new
        {
            requestId = id,
            tool,
            kind,
            title,
            toolCallId,
            input,
            inputLength,
            risk,
            allowSession = risk != "high",
            expiresAt = _clock.GetUtcNow() + PermissionTimeout,
        });
        try
        {
            return await pending.Answer.Task.WaitAsync(PermissionTimeout, _clock, ct).ConfigureAwait(false) != "deny";
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            // Claimed here unless an answer or the close got there first (then that answer stands).
            bool mine;
            lock (open.Gate) mine = open.Pending.Remove(id);
            if (!mine) return pending.Answer.Task.IsCompletedSuccessfully && pending.Answer.Task.Result != "deny";
            if (e is TimeoutException)
            {
                // The board audits this deny from the event (tool and kind, never the input).
                open.Uploader.Enqueue("permission.answered", new { requestId = id, answer = "deny", by = (string?)null, timedOut = true, tool, kind });
                _log.Write(LogKinds.Info, handle, "console permission denied: no answer in 5 min");
            }

            return false;
        }
    }

    /// <summary>CB-1716: the risk of an ACP tool kind: read, search, think and fetch are low; edit and move medium; the rest high.</summary>
    public static string PermissionRisk(string? kind) => kind?.ToLowerInvariant() switch
    {
        "read" or "search" or "think" or "fetch" => "low",
        "edit" or "move" => "medium",
        _ => "high",
    };

    /// <summary>CB-1716: the tool input shown on the page: secrets masked on this device, at most
    /// <see cref="PermissionPreviewMax"/> characters. CB-3631: with the length of the whole masked text, so that the board
    /// knows when it has only a part. A title that only repeats the command is left out: it has its own field, and here the
    /// command would count twice.</summary>
    public static (string? Text, int? Length) PermissionPreview(string? inputJson)
    {
        if (string.IsNullOrEmpty(inputJson)) return (null, null);
        string masked;
        try
        {
            masked = MaskedJson(inputJson);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // no JSON, or text in it that is none
        {
            masked = ReportRedactor.RedactKeepLines(inputJson);
        }

        if (masked.Length <= PermissionPreviewMax) return (masked, masked.Length);
        // Never half of a character that takes two places.
        var end = char.IsHighSurrogate(masked[PermissionPreviewMax - 1]) ? PermissionPreviewMax - 1 : PermissionPreviewMax;
        return (masked[..end], masked.Length);
    }

    /// <summary>CB-3631: a request's title or tool name, masked like its input. Claude Code's title is the whole command, with some
    /// versions between backticks, behind which the patterns would not see the name of a secret.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? PermissionText(string? text) => text is null ? null : ReportRedactor.RedactKeepLines(PlainTitle(text));

    /// <summary>The tool call for the page, one value a line. Each value is masked before it is written as JSON: a line break or a
    /// quote is two characters there, and the patterns then miss a secret on a later line or behind a quote (CB-3631).</summary>
    private static string MaskedJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        using var bytes = new MemoryStream();
        using (var to = new Utf8JsonWriter(bytes, PreviewJson))
        {
            WriteMasked(to, doc.RootElement, name: null, top: true);
        }

        return System.Text.Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static void WriteMasked(Utf8JsonWriter to, JsonElement value, string? name, bool top = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                to.WriteStartObject();
                foreach (var p in value.EnumerateObject())
                {
                    if (top && p.NameEquals("title") && p.Value.ValueKind == JsonValueKind.String
                        && value.TryGetProperty("rawInput", out var input) && Says(input, PlainTitle(p.Value.GetString()!))) continue;
                    to.WritePropertyName(ReportRedactor.RedactKeepLines(p.Name));
                    WriteMasked(to, p.Value, p.Name);
                }

                to.WriteEndObject();
                break;
            case JsonValueKind.Array:
                to.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) to.WriteStringValue(ReportRedactor.RedactArgument(item.GetString()!));
                    else WriteMasked(to, item, name: null);
                }

                to.WriteEndArray();
                break;
            case JsonValueKind.String:
                var text = value.GetString()!;
                to.WriteStringValue(name is not null && ReportRedactor.NamesSecret(name) ? ReportRedactor.Mask
                    : name == "title" ? PermissionText(text) : ReportRedactor.RedactKeepLines(text));
                break;
            default:
                value.WriteTo(to);
                break;
        }
    }

    /// <summary>Whether a text in the tool's input says all of the title.</summary>
    private static bool Says(JsonElement input, string title) => input.ValueKind switch
    {
        JsonValueKind.String => input.GetString()!.Contains(title, StringComparison.Ordinal),
        JsonValueKind.Object => input.EnumerateObject().Any(p => Says(p.Value, title)),
        JsonValueKind.Array => input.EnumerateArray().Any(v => Says(v, title)),
        _ => false,
    };

    private static string PlainTitle(string title) => title.Length > 2 && title[0] == '`' && title[^1] == '`' ? title[1..^1] : title;

    private static (string? Kind, string? ToolCallId) ToolCallFacts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            string? kind = null, id = null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                if (p.Name.Equals("kind", StringComparison.OrdinalIgnoreCase)) kind = p.Value.GetString();
                else if (p.Name.Equals("toolCallId", StringComparison.OrdinalIgnoreCase)) id = p.Value.GetString();
            }

            return (kind, id);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>CB-1943: the kind of attached interactive session the page names: a terminal (run or mcp stdio) or an MCP session.</summary>
    private static string AttachedKind(AttachedRunView attached) =>
        attached.Via == AttachVia.Http ? "mcp" : "terminal";

    /// <summary>CB-1943: an ACP refusal caused by the agent app not being signed in on this device.</summary>
    public static bool LooksLikeSignIn(string? detail) =>
        detail is not null
        && (detail.Contains("authentication required", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("not authenticated", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("sign in", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("login required", StringComparison.OrdinalIgnoreCase));

    private bool ReportAuthRequired(OpenConsole open, AcpDelivery? delivery)
    {
        if (delivery is null || delivery.Ok || !LooksLikeSignIn(delivery.Detail)) return false;
        open.Uploader.Enqueue("auth.required", new { app = AppFor(open.Handle), detail = Short(delivery.Detail), message = Short(delivery.Detail) });
        return true;
    }

    private string AppFor(string handle)
    {
        var local = _config.Current.Agents.GetValueOrDefault(handle);
        if (local?.App is { Length: > 0 } configured && configured != AgentLocalConfig.AttachedSessionApp) return configured;
        return _host.AppOf(handle) is { Length: > 0 } hosted ? hosted : "agent";
    }

    private static string? Short(string? detail) => detail is null ? null : detail.Length <= 300 ? detail : detail[..300];

    private async Task RemoveAndCloseAsync(string handle, OpenConsole open, string reason, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_open.TryGetValue(handle, out var current) && ReferenceEquals(current, open)) _open.Remove(handle);
        }

        await CloseOpenAsync(open, reason, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// CB-1717: cancels a turn read under the gate. The turn may end (and dispose its token source) between that read and
    /// this call; a disposed source means the turn is already over, which is what the caller wanted.
    /// </summary>
    private static async Task CancelTurnAsync(CancellationTokenSource turn)
    {
        try { await turn.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Closes the console; <c>code</c> is the page's code for the reason, and without one <see cref="CloseCode"/> knows it.</summary>
    private async Task CloseOpenAsync(OpenConsole open, string reason, CancellationToken ct, string? code = null)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _closing.TryAdd(open, closed.Task);
        try
        {
            await CloseOnceAsync(open, reason, ct, code).ConfigureAwait(false);
        }
        finally
        {
            if (first) _closing.TryRemove(open, out _);
            closed.TrySetResult();
        }
    }

    private async Task CloseOnceAsync(OpenConsole open, string reason, CancellationToken ct, string? code)
    {
        CancellationTokenSource? turn;
        ConsoleTurn? running;
        IAcpSession? session;
        AcpLease? lease;
        List<(Guid Id, PendingPermission P)> pending;
        List<QueuedPrompt> dropped;
        lock (open.Gate)
        {
            if (open.Closed) return;
            open.Closed = true;
            dropped = [.. open.Queue];
            open.Queue.Clear();
            open.QueueReason = null;
            turn = open.TurnCts;
            running = turn is null ? null : open.Turn;
            session = open.Session;
            lease = open.Lease;
            pending = [.. open.Pending.Select(kv => (kv.Key, kv.Value))];
            open.Pending.Clear();
        }

        // CB-1943: prompts still waiting when the session closes never run: say so with a reason the page can show.
        foreach (var q in dropped)
        {
            open.Uploader.Enqueue("prompt.lost", new { text = q.Text, by = q.By, files = Names(q.Files), reason = $"the console session closed ({reason})" });
        }

        // CB-1716: a request still waiting when the session closes is denied, and the page says so.
        foreach (var (id, p) in pending)
        {
            open.Uploader.Enqueue("permission.answered", new { requestId = id, answer = "deny", by = (string?)null, timedOut = false, closed = true, tool = p.Tool, kind = p.Kind });
            p.Answer.TrySetResult("deny");
        }

        if (turn is not null)
        {
            await CancelTurnAsync(turn).ConfigureAwait(false);
            // CB-4048: the turn writes its end itself, from its own task: after session.closed nothing is taken any more.
            var over = running?.Over.Task ?? Task.CompletedTask;
            try { await Task.WhenAll(session?.CancelAsync(ct) ?? Task.CompletedTask, over).WaitAsync(CancelLimit, ct).ConfigureAwait(false); }
#pragma warning disable CA1031 // CB-1970: also when the caller gives up: the console is closed by now, so its agent has to end
            catch (Exception e) { _log.Write(LogKinds.Info, null, $"console close cancel failed: {e.Message}"); }
#pragma warning restore CA1031
        }

        if (session is not null && open.OnUpdate is not null) session.UpdateReceived -= open.OnUpdate;
        if (running is not null)
        {
            string? why;
            lock (open.Gate) why = open.TurnCancelReason;
            if (EndTurn(open, running, AcpDelivery.Failed(AcpFailure.Cancelled, why ?? "cancelled")))
                _log.Write(LogKinds.Info, open.Handle, "console turn ended by the close: the agent did not take the cancel in time");
        }

        // A stopped client, an idle close or a failed open keep what is remembered: the board may name this console again.
        if (EndsForGood(reason)) Forget(open);
        open.Uploader.Enqueue("session.closed", new { reason, code = code ?? CloseCode(reason) });
        // CB-1970: the agent ends whether or not the board can be told, and neither waits for the other.
        var ended = EndSessionAsync(open.Handle, session, lease, reason);
        await open.Uploader.CloseAsync(ct).ConfigureAwait(false);
        await ended.ConfigureAwait(false);

        if (open.LocalToken is { } token)
        {
            // CB-3489: the console may go on with a newer board session than the one it was opened with.
            var board = localTokens.TryResolve(token, out var binding) ? binding.SessionId : open.SessionId;
            localTokens.Revoke(token);
            agentTokens.EndSession(open.Handle, board); // CB-1965
        }
    }

    /// <summary>CB-3489: the board gives this console's agent a token again, so its next refusal is news, also for the same reason.</summary>
    public void ReportBoardBack(AgentBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        OpenConsole? open;
        lock (_gate) _open.TryGetValue(binding.Handle, out open);
        if (open is null) return;
        lock (open.Gate) open.BoardLost = null;
    }

    /// <summary>
    /// CB-3489: the board refuses this console's agent and the client may not renew it: the page says so, once per reason
    /// until the board answers again (<see cref="ReportBoardBack"/>).
    /// </summary>
    public void ReportBoardLost(AgentBinding binding, string reason)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ReportLost(binding.Handle, reason);
    }

    /// <summary>
    /// CB-3489: the agent's local tokens were dropped (a revoke, a retirement). The console's calls no longer reach the check
    /// that sees a refusal, so the page is told here. A console without a session of its own has no token to lose.
    /// </summary>
    public void ReportBoardRevoked(string handle, string reason) => ReportLost(handle, reason, onlyWithToken: true);

    /// <summary>CB-3489: why the open console with this local token lost the board; null when it is no such token.</summary>
    public string? BoardLostReason(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        List<OpenConsole> all;
        lock (_gate) all = [.. _open.Values];
        foreach (var open in all)
        {
            lock (open.Gate)
            {
                if (open.LocalToken == token) return open.BoardLost;
            }
        }

        return null;
    }

    private void ReportLost(string handle, string reason, bool onlyWithToken = false)
    {
        OpenConsole? open;
        lock (_gate) _open.TryGetValue(handle, out open);
        if (open is null) return;
        lock (open.Gate)
        {
            if (open.Closed || open.BoardLost == reason || (onlyWithToken && open.LocalToken is null)) return;
            open.BoardLost = reason;
        }

        open.Uploader.Enqueue("error", new { message = $"the agent has lost the board: {Short(reason)}. Its board tools don't work in this console; after a pause they work again once the agent is resumed, otherwise open a new console session." });
    }

    private sealed class ConsoleAgentProcess : IAgentProcess
    {
        private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task<int> _exit;
        private readonly OpenConsole _open;
        private AcpDelivery? _delivery;

        public ConsoleAgentProcess(ConsoleSessionManager owner, string handle, OpenConsole open, string prompt, TimeSpan timeout)
        {
            _open = open;
            _exit = Task.Run(async () =>
            {
                try
                {
                    var delivery = await owner.RunTurnAsync(open, prompt, "wake", timeout, isWake: true, _cts.Token).ConfigureAwait(false);
                    _delivery = delivery;
                    if (delivery.Ok || delivery.Failure == AcpFailure.Cancelled) return 0;
                    // CB-3801: a turn whose program died is no good run. The same neutral line as AcpTurnProcess writes, so
                    // that a usage limit and a missing sign-in are seen here too.
                    _output.Writer.TryWrite(JsonSerializer.Serialize(new { acp = new { error = $"{delivery.Failure}: {delivery.Detail}" } }));
                    return 1;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    open.Uploader.Enqueue("error", new { message = e.Message });
                    return 1;
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
                finally
                {
                    lock (open.Gate)
                    {
                        open.TurnRunning = false;
                        open.TurnCts = null;
                        open.LastActivityAt = owner._clock.GetUtcNow();
                    }

                    _output.Writer.TryComplete();
                    if (owner._host.HasPendingWake(handle)) owner._host.NotifyConsoleTurnEnded(handle);
                }
            });
        }

        public ChannelReader<string> Output => _output.Reader;

        public Task<int> Exit => _exit;

        public string? ResultOverride => _delivery?.Failure switch
        {
            AcpFailure.Cancelled => RunResults.Cancelled,
            AcpFailure.Timeout => RunResults.Timeout,
            _ => null,
        };

        public string? ErrorOverride =>
            _delivery?.Failure == AcpFailure.Cancelled ? _delivery.Detail ?? "cancelled" : null;

        public void Kill()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            if (_open.Session is { } s) _ = s.CancelAsync(CancellationToken.None);
        }

        public Task<StopHow> StopAsync(StopTimings timings)
        {
            Kill();
            return Task.FromResult(StopHow.Killed);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            _cts.Dispose();
        }
    }

    private sealed class ConsoleEventUploader
    {
        /// <summary>Tries before logging that a transient upload is delayed, and consecutive non-transient server errors (e.g. 500) before splitting a batch to drop only the failing event(s) — about 30 s of backoff (CB-2727).</summary>
        private const int LogAfterAttempts = 8;
        private const int MaxServerErrorAttempts = 8;

        private readonly ConsoleSessionManager _owner;
        private readonly string _handle;
        private readonly Guid _sessionId;
        private readonly Channel<ConsoleEventUpload> _queue = Channel.CreateUnbounded<ConsoleEventUpload>(new UnboundedChannelOptions { SingleReader = true });
        private readonly object _seqGate = new();
        private readonly CancellationTokenSource _abandonCts = new();
        private long _sequence;
        private bool _completed;
        private volatile bool _giveUpNonEnds;
        private readonly Task _pump;

        public long LastSequence
        {
            get { lock (_seqGate) return _sequence; }
        }

        /// <summary>Called with the highest sequence of each batch the board accepted.</summary>
        public Action<long>? Sent { get; set; }

        public ConsoleEventUploader(ConsoleSessionManager owner, string handle, Guid sessionId, long startSequence, IReadOnlyList<ConsoleEventUpload> unsent)
        {
            _owner = owner;
            _handle = handle;
            _sessionId = sessionId;
            _sequence = startSequence;
            foreach (var end in unsent) _queue.Writer.TryWrite(end); // CB-2525: first what an earlier run left behind
            _pump = Task.Run(PumpAsync);
        }

        public void Enqueue(string kind, object? data)
        {
            var json = data is JsonElement el ? el : JsonSerializer.SerializeToElement(data ?? new { }, Json);
            lock (_seqGate)
            {
                if (_completed) return;
                _sequence++;
                var upload = new ConsoleEventUpload(_sequence, kind, json);
                if (IsEnd(upload)) _owner._memory.EndQueued(_handle, _sessionId, upload); // CB-2525: remembered before it is sent
                _queue.Writer.TryWrite(upload);
            }
        }

        public async Task CloseAsync(CancellationToken ct)
        {
            lock (_seqGate)
            {
                _completed = true;
                _queue.Writer.TryComplete();
            }

            try
            {
                await _pump.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException)
            {
                // Best effort: the session is closing anyway; stop retrying non-end batches once the close gives up,
                // while remembered end events still wait for the board (CB-2525).
                _giveUpNonEnds = true;
                if (_owner._memory.UnsentOf(_handle, _sessionId).Count == 0)
                {
                    try { await _abandonCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
                }
            }
        }

        private async Task PumpAsync()
        {
            try
            {
                while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    if (!_queue.Reader.TryRead(out var first)) continue;
                    var batch = new List<ConsoleEventUpload> { first };
                    await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
                    while (batch.Count < 100 && _queue.Reader.TryRead(out var next)) batch.Add(next);
                    if (!await SendAsync(batch).ConfigureAwait(false)) return;
                }

                var tail = new List<ConsoleEventUpload>();
                while (_queue.Reader.TryRead(out var last)) tail.Add(last);
                if (tail.Count > 0) await SendAsync(tail).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _owner._log.Write(LogKinds.Error, null, $"console event upload stopped: {e.Message}");
            }
            finally
            {
                _abandonCts.Dispose();
            }
        }

        private bool IsStopping()
        {
            try { return _owner._loopCts.IsCancellationRequested; }
            catch (ObjectDisposedException) { return true; }
        }

        private async Task<bool> SendAsync(List<ConsoleEventUpload> batch, bool allowSplit = true)
        {
            if (_owner._config.Current.Project is null) return true;
            var nonTransient = 0;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await _owner.UploadAsync(_handle, _sessionId, batch, CancellationToken.None).ConfigureAwait(false);
                    _owner._memory.Delivered(_handle, _sessionId, batch);
                    Sent?.Invoke(batch.Max(b => b.Sequence));
                    return true;
                }
                catch (Exception e) // also a request that timed out: that is a TaskCanceledException, and nothing cancels an upload here
                {
                    var ends = batch.Where(IsEnd).ToList();
                    if (IsRefusal(e))
                    {
                        if (ends.Count > 0 && ends.Count < batch.Count)
                        {
                            // CB-2525: something else in the batch may be what the board refuses: the end goes alone.
                            batch = ends;
                            nonTransient = 0;
                            attempt = -1;
                            continue;
                        }

                        _owner._memory.Delivered(_handle, _sessionId, ends);
                        _owner._log.Write(LogKinds.Error, null, $"console event batch upload failed ({batch.Count} events): {e.Message}");
                        return true;
                    }

                    // A stopping client leaves remembered end events on disk for its next start.
                    if (IsStopping()) return false;

                    var hasRememberedEnd = ends.Count > 0 && _owner._memory.UnsentOf(_handle, _sessionId).Count > 0;
                    if (IsTransientUploadError(e))
                    {
                        nonTransient = 0;
                    }
                    else
                    {
                        // CB-2727: a short database outage can answer 500, so retry the batch several times first. If a 500
                        // (or another non-transient error) still persists, send the events one by one and drop only non-end
                        // events that still fail so one un-storable event never blocks later console events; a remembered
                        // end event (turn.ended, session.lost) is kept and retried with backoff until the board accepts it (CB-2525).
                        nonTransient++;
                        var limit = allowSplit ? MaxServerErrorAttempts : 1;
                        if (nonTransient >= limit)
                        {
                            if (allowSplit && batch.Count > 1)
                            {
                                _owner._log.Write(LogKinds.Info, _handle, $"console event batch upload failed after {nonTransient} tries ({batch.Count} events), sending one by one: {e.Message}");
                                foreach (var item in batch)
                                {
                                    if (!await SendAsync([item], allowSplit: false).ConfigureAwait(false)) return false;
                                }

                                return true;
                            }

                            if (!hasRememberedEnd)
                            {
                                _owner._memory.Delivered(_handle, _sessionId, ends);
                                _owner._log.Write(LogKinds.Error, null, $"console event batch upload failed ({batch.Count} events): {e.Message}");
                                return true;
                            }
                        }
                    }

                    // Once CloseAsync has given up waiting, drop batches that carry no remembered end event.
                    if (_giveUpNonEnds && !hasRememberedEnd)
                    {
                        _owner._memory.Delivered(_handle, _sessionId, ends);
                        _owner._log.Write(LogKinds.Error, null, $"console event batch upload failed ({batch.Count} events): {e.Message}");
                        return true;
                    }

                    if (attempt == LogAfterAttempts - 1)
                    {
                        _owner._log.Write(LogKinds.Info, _handle, $"console event batch upload delayed ({batch.Count} events), retrying: {e.Message}");
                    }

                    // CB-2727: back off up to 15 s and keep trying while the client runs, so a connection loss delays the transcript instead of dropping pieces of an answer.
                    try
                    {
                        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_owner._loopCts.Token, _abandonCts.Token);
                        await Task.Delay(_owner.UploadRetryDelay(attempt), stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception waitEx) when (waitEx is OperationCanceledException or ObjectDisposedException)
                    {
                        // CB-2727: if the client is stopping while a batch is waiting between retries, give it one last try
                        // in case the board came back during the wait; if that try fails, IsStopping() above stops the pump.
                        if (IsStopping()) continue;
                        if (_giveUpNonEnds && (ends.Count == 0 || _owner._memory.UnsentOf(_handle, _sessionId).Count == 0))
                        {
                            _owner._memory.Delivered(_handle, _sessionId, ends);
                            _owner._log.Write(LogKinds.Error, null, $"console event batch upload failed ({batch.Count} events): {e.Message}");
                            return true;
                        }
                    }
                }
            }
        }
    }

}
