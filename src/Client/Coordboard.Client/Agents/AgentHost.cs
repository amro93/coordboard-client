using System.Collections.Concurrent;
using System.Text.Json;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>
/// Starts agent runs and enforces the waking guards of SOP 12:
/// one run at a time per agent; never restart on the same unread set (as many repeats as the project says → <c>stuck</c>);
/// exponential back-off after fast failures; fresh session per card or past the context limit, with a
/// hand-over note; maximum run time; loop stop; pause/resume/revoke; usage-limit reports.
/// </summary>
public sealed class AgentHost : IDisposable, IConsoleHost
{
    public static readonly TimeSpan FastFailure = TimeSpan.FromSeconds(60);

    /// <summary>CB-3801: how often a run whose program died by itself is started again before the board is told.</summary>
    public const int MaxDiedRetries = 3;

    /// <summary>CB-3801: the pause before that, when the run was no fast failure (those wait for their back-off).</summary>
    public static readonly TimeSpan DiedRetryPause = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);

    /// <summary>Why a run was stopped by the client stopping or restarting (it is resumed after the start).</summary>
    public const string InterruptedReason = "interrupted: the client stopped during the run";

    private readonly IServerApi _api;
    private readonly IDeviceTokenSource _deviceTokens;
    private readonly IAgentTokenSource _agentTokens;
    private readonly IAdapterFactory _adapters;
    private readonly IProcessRunner _runner;
    private readonly LocalTokenRegistry _localTokens;
    private readonly LoopDetector _loops;
    private readonly WorktreeLeftovers _leftovers;
    private readonly WorktreeManager? _worktrees;
    private readonly IWorkspaceProbe _workspace;
    private readonly ConfigStore _config;
    private readonly RunSettingsApplier _runSettings;
    private readonly MachineSlots _slots;
    private readonly Hosting.ClientMetrics? _metrics; // CB-414
    private readonly Hosting.SupervisorAlertEvents _alertEvents; // CB-710
    private readonly Hosting.SupervisorMetrics _supervisorMetrics; // CB-710
    private readonly TimeProvider _clock;
    private readonly ActivityLog _log;
    private readonly ConcurrentDictionary<string, AgentState> _agents = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<PendingReport> _pendingReports = new();
    private readonly CancellationTokenSource _reportRetryCts = new();
    private int _reportRetryRunning;

    /// <summary>CB-85: background report retry waits; the last one repeats until the board accepts the report.</summary>
    private static readonly TimeSpan[] ReportRetryDelays =
        [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    private sealed record PendingReport(string Handle, string What, Func<Task> Send, Action? Sent);

    /// <summary>CB-493: supervisor identity and drain state (local or per-project); drained hosts claim nothing new.</summary>
    public SupervisorState? Supervisor { get; set; }

    /// <summary>CB-494: the supervisor's per-card driver (fenced run-step changes and lease renewal for supervised agents).</summary>
    public SupervisedDriver Driver { get; }

    /// <summary>
    /// CB-494: the supervised agents of this project the supervisor may wake to claim: homed here, not running or waking, not
    /// paused, retired, at a limit or backing off. The supervisor loop wakes them while the machine has room.
    /// </summary>
    public IReadOnlyList<string> IdleSupervised()
    {
        var now = _clock.GetUtcNow();
        var idle = new List<string>();
        foreach (var a in _agents.Values.OrderBy(x => x.Handle, StringComparer.Ordinal))
        {
            if (!Driver.IsSupervised(a.Handle)) continue;
            lock (a.Gate)
            {
                if (a.Running || a.Waking || a.Paused || a.Retired || a.ServerPaused
                    || a.LimitUntil is { } l && l > now || a.BackoffUntil is { } b && b > now) continue;
            }

            idle.Add(a.Handle);
        }

        return idle;
    }
    private sealed class AttachedEntry(RunRecord run, string tokenHash, IDisposable loopReg, int? ownerPid, bool isMcpSession, string? mcpSessionId, DateTimeOffset lastHeartbeat,
        string? via = null, string? command = null, string? restartReason = null, AttachOrigin? origin = null)
    {
        public RunRecord Run { get; } = run;

        /// <summary>
        /// CB-1304: the app above the session, its pid and the session's folder (null after a client restart: kept in
        /// memory only). The refusal of a second session names them, for the local caller only.
        /// </summary>
        public AttachOrigin? Origin { get; } = origin;
        public string? RestartReason { get; } = restartReason;

        /// <summary>CB-357: which launcher attached the run (<see cref="AttachVia"/>); null after a client restart.</summary>
        public string? Via { get; } = via;

        /// <summary>CB-357: the launcher's command line, secrets masked (<see cref="ReportRedactor"/>).</summary>
        public string? Command { get; } = command;

        /// <summary>CB-664: replaced when the same process re-attaches after the client restart restored its own run.</summary>
        public string TokenHash { get; set; } = tokenHash;

        public IDisposable LoopReg { get; } = loopReg;

        public int? OwnerPid { get; } = ownerPid;

        public bool IsMcpSession { get; set; } = isMcpSession;

        public string? McpSessionId { get; set; } = mcpSessionId;

        public DateTimeOffset LastHeartbeat { get; set; } = lastHeartbeat;

        /// <summary>
        /// CB-841: the sessions this run took the agent over from (newest first) whose processes may still be open. When
        /// this run ends, the first one still alive gets the agent back, so a short session (a one-shot call) does not
        /// leave the agent detached while the app's own session is still open.
        /// </summary>
        public IReadOnlyList<DisplacedSession> Displaced { get; set; } = [];
    }

    /// <summary>CB-841: a session taken over while its process was alive (see <see cref="AttachedEntry.Displaced"/>).</summary>
    private sealed record DisplacedSession(int Pid, DateTimeOffset StartedAt, string? Via, string? Command);

    /// <summary>CB-334: how long an idle daemon-hosted MCP session stays attached without a request/heartbeat.</summary>
    public static readonly TimeSpan McpSessionTimeout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// CB-1084: within this window after an MCP session took the agent over, another takeover is refused (409, naming the
    /// session in use) while that session is calling; once it has been quiet this long, a new session takes over again.
    /// </summary>
    public static readonly TimeSpan McpLiveWindow = TimeSpan.FromSeconds(60);

    /// <summary>CB-1676: three lost or taken-over runs inside this window stop a new session/run from starting (restart storm).</summary>
    public static readonly TimeSpan LostRunWindow = TimeSpan.FromMinutes(5);

    public const int LostRunStormThreshold = 3;

    private readonly ConcurrentDictionary<Guid, AttachedEntry> _attached = new();

    /// <summary>CB-3389: the last refused board connection per agent, so a window that can't join the board names the reason.</summary>
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string Reason)> _attachRefused = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Hand-started runs saved before the start, by run id, until their agent is restored (SOP 25).</summary>
    private ConcurrentDictionary<Guid, AttachedRunRow> _savedAttached;
    private readonly AgentStateStore _store;
    private readonly Lock _saveGate = new();
    private ConcurrentDictionary<string, SavedAgent> _saved;

    /// <summary>Agents no longer homed here: kept (not dropped) until they come back or the project changes.</summary>
    private readonly ConcurrentDictionary<string, AgentState> _detached = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentState> _checked = new(StringComparer.Ordinal); // CB-2493: held for their check

    /// <summary>CB-2892: the apps whose failed sign-in this host told a board of, with the project and the agent that did.</summary>
    private readonly ConcurrentDictionary<string, (string Project, string Handle)> _signInTrips = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The project the agents and the saved state belong to.</summary>
    private string? _project;
    private volatile bool _stopping;
    private readonly Proxy.McpSessionStore? _mcpSessions;
    private readonly ISessionRegistry _sessions;

    /// <summary>CB-2497: whether the Claude Code agents run here may change files.</summary>
    public ClaudeWorkCheck ClaudeWork { get; }

    public AgentHost(
        IServerApi api,
        IDeviceTokenSource deviceTokens,
        IAgentTokenSource agentTokens,
        IAdapterFactory adapters,
        IProcessRunner runner,
        LocalTokenRegistry localTokens,
        LoopDetector loops,
        ConfigStore config,
        TimeProvider clock,
        ActivityLog log,
        AgentStateStore? store = null,
        WorktreeLeftovers? leftovers = null,
        Proxy.McpSessionStore? mcpSessions = null,
        MachineSlots? slots = null,
        Hosting.ClientMetrics? metrics = null,
        SupervisorState? supervisor = null,
        IWorkspaceProbe? workspace = null,
        WorktreeManager? worktrees = null,
        Hosting.SupervisorAlertEvents? alertEvents = null,
        Hosting.SupervisorMetrics? supervisorMetrics = null,
        AgentFolders? folders = null,
        ClaudeWorkCheck? claudeWork = null,
        ISessionRegistry? sessions = null,
        CardCommandLedger? cardCommands = null)
    {
        _sessions = sessions ?? new SessionRegistry(clock);
        Supervisor = supervisor;
        Folders = folders;
        ClaudeWork = claudeWork ?? new ClaudeWorkCheck();
        _metrics = metrics;
        _alertEvents = alertEvents ?? new Hosting.SupervisorAlertEvents(clock);
        _supervisorMetrics = supervisorMetrics ?? new Hosting.SupervisorMetrics(_alertEvents);
        _slots = slots ?? new MachineSlots(config, clock, _supervisorMetrics);
        _slots.Eased += OnPauseEased;
        _leftovers = leftovers ?? new WorktreeLeftovers(new GitCli());
        _workspace = workspace ?? new GitWorkspaceProbe();
        _worktrees = worktrees;
        _api = api;
        _mcpSessions = mcpSessions;
        _deviceTokens = deviceTokens;
        _agentTokens = agentTokens;
        _adapters = adapters;
        _runner = runner;
        _localTokens = localTokens;
        _loops = loops;
        _config = config;
        _runSettings = new RunSettingsApplier(config, log);
        _clock = clock;
        _log = log;
        Driver = new SupervisedDriver(api, config, log, clock, _supervisorMetrics, _alertEvents, cardCommands ?? CardCommandLedger.For(config));
        _store = store ?? AgentStateStore.InMemory();
        _project = config.Current.Project;
        _saved = new ConcurrentDictionary<string, SavedAgent>(_store.Load(_project).Agents, StringComparer.Ordinal);
        _savedAttached = LoadAttached(_store, _project);
    }

    private static ConcurrentDictionary<Guid, AttachedRunRow> LoadAttached(AgentStateStore store, string? project) =>
        new(store.LoadAttached(project).Select(r => KeyValuePair.Create(r.RunId, r)));

    public string McpUrl => $"http://127.0.0.1:{_config.LocalPort}{_config.Current.LocalPrefix}/mcp?project={Uri.EscapeDataString(_config.Current.Project ?? "")}";

    /// <summary>CB-499: direct board MCP endpoint for a supervised run (no local proxy).</summary>
    public static string BoardMcpUrl(Uri serverUri, string project) =>
        new Uri(serverUri, $"/mcp?project={Uri.EscapeDataString(project)}").AbsoluteUri;

    public IReadOnlyCollection<AgentState> Agents => _agents.Values.ToList();

    /// <summary>CB-3244: the project's run limits, as the board's last agent list had them.</summary>
    public ProjectLimits Limits { get; private set; } = ProjectLimits.None;

    /// <summary>CB-506: worktree leases currently held by active supervised agents on this host.</summary>
    public IReadOnlyList<ActiveLeaseKey> ActiveWorktreeLeases()
    {
        var list = new List<ActiveLeaseKey>();
        foreach (var a in _agents.Values)
        {
            lock (a.Gate)
            {
                if (a.ActiveWorktree is { } wt && (a.Running || a.Waking || a.Card is not null))
                    list.Add(new ActiveLeaseKey(wt.Project, wt.Repo, wt.CardKey, wt.Fence));
            }
        }
        return list;
    }

    public AgentState? Find(string handle) => _agents.GetValueOrDefault(handle);

    /// <summary>CB-3461: the agent works on this computer: it is homed here and not retired.</summary>
    public bool IsAtHome(string handle) => _agents.Values.Any(a => !a.Retired && string.Equals(a.Handle, handle, StringComparison.OrdinalIgnoreCase));

    public AgentState? FindByParticipant(Guid participantId) => _agents.Values.FirstOrDefault(a => a.ParticipantId == participantId);

    // ───────────────────────── agents list (§5) ─────────────────────────

    /// <summary>The time by this host's clock.</summary>
    public DateTimeOffset Now => _clock.GetUtcNow();

    /// <summary>
    /// Upserts the agents homed on this device. Returns the handles that are new. <paramref name="askedAt"/>: when the board was
    /// asked for the list (null: now); a limit reported since then is not in it (CB-3925).
    /// </summary>
    public IReadOnlyList<string> SyncAgents(IReadOnlyList<AgentInfo> agents, DateTimeOffset? askedAt = null)
    {
        var asked = askedAt ?? _clock.GetUtcNow();
        SwitchProjectIfChanged();
        TakeLimits(agents);
        var added = new List<string>();
        var unreported = new List<RunRecord>();
        foreach (var info in agents)
        {
            var a = _agents.GetOrAdd(info.Handle, h =>
            {
                added.Add(h);
                if (_detached.TryRemove(h, out var back))
                {
                    return back; // homed here again in the same run of the client: its session is kept
                }

                var state = new AgentState(h);
                if (_saved.TryRemove(h, out var saved))
                {
                    unreported.AddRange(Restore(state, saved));
                }

                return state;
            });
            var limitEased = false;
            lock (a.Gate)
            {
                a.ParticipantId = info.ParticipantId;
                a.Name = info.Name;
                a.App = info.App;
                a.Model = info.Model;
                a.Roles = info.Roles ?? [];
                a.ServerPaused = info.Paused;
                a.Retired = info.Retired;
                // CB-434: the board is the source of truth for limits: a limit the board cleared (wrongly reported, or
                // lifted by a project admin) is cleared here too, so the agent is woken again.
                limitEased = a.TakeBoardLimit(info.LimitUntil, asked, _clock.GetUtcNow());
                a.RunCommand = info.RunCommand;
                a.RunArgs = info.RunArgs;
                a.AutoCompact = info.AutoCompact ?? true;
                a.StartMode = info.StartMode;
                a.HandoverStatuses = info.HandoverStatuses;
            }

            if (limitEased)
            {
                // CB-3822: the pause of the app on this computer came from that limit. Left alone it held every agent of the app
                // until the old time, or until the client was started again.
                _slots.Shorten(ProviderOf(a), info.LimitUntil, AccountOf(a));
                _log.Write(LogKinds.Limit, info.Handle, info.LimitUntil is { } end ? $"the board shortened the usage limit: until {end:u}" : "the board cleared the usage limit");
                _ = WakeAsync(info.Handle, "usage limit cleared on the board");
            }

            // CB-754: compact (one conversation, compacted when long) or fresh (one per card), as the board says.
            SessionPusher?.SetConversation(info.Handle, info.Conversation);
            SessionPusher?.SetAutoCompact(info.Handle, info.AutoCompact ?? true);

            // CB-727: run settings changed on the board since this device last applied them: apply them now.
            int appliedHere;
            lock (a.Gate)
            {
                appliedHere = a.AppliedSettingsVersion;
            }

            if (RunSettingsApplier.Pending(info, appliedHere))
            {
                var oldFolder = _config.Current.Agents.GetValueOrDefault(info.Handle)?.WorkDir;
                if (_runSettings.Apply(info, SessionPusher).Any(c => c.StartsWith("folder ", StringComparison.Ordinal)))
                {
                    MoveConversation(a, oldFolder, info.WorkDir!);
                    _ = CheckNewFolderAsync(info.Handle);
                }

                lock (a.Gate)
                {
                    a.AppliedSettingsVersion = info.SettingsVersion;
                }
            }
            else if (info.AppliedSettingsVersion > appliedHere)
            {
                lock (a.Gate)
                {
                    a.AppliedSettingsVersion = info.AppliedSettingsVersion;
                }
            }

            // CB-644: a paused or retired agent has no turn to resume: end its Kilo event watcher (a resume wake starts a new one).
            if (info.Paused || info.Retired)
            {
                SessionPusher?.StopWatch(info.Handle);
                _store.DeleteRememberedRun(_project, info.Handle); // CB-722
            }
        }

        foreach (var gone in _agents.Keys.Except(agents.Select(a => a.Handle), StringComparer.Ordinal).ToList())
        {
            if (_agents.TryRemove(gone, out var removed))
            {
                // CB-644: the agent is no longer homed here; its Kilo event watcher must not keep streaming.
                SessionPusher?.StopWatch(gone);
                _store.DeleteRememberedRun(_project, gone); // CB-722
                // Kept, not dropped: its run's end and its session are still saved, and it comes back with them.
                _detached[gone] = removed;
                Stop(removed, RunResults.Killed, "agent no longer homed on this device");
                _localTokens.RevokeAgent(gone);
                _agentTokens.Revoke(gone);
                ForgetAttached(gone);
                removed.WakeTimer?.Dispose();
            }
        }

        foreach (var run in unreported)
        {
            if (run.Error == InterruptedReason)
            {
                _log.Write(LogKinds.Run, run.Handle, "the last run was cut off by a client stop: it is resumed in the same session");
            }

            _ = ReportAsync(run);
        }

        Save();
        return added;
    }

    /// <summary>CB-3244: the project's limits, before any agent is woken with the old ones. A list without agents says nothing about them.</summary>
    private void TakeLimits(IReadOnlyList<AgentInfo> agents)
    {
        if (agents.Count == 0) return;
        var limits = ProjectLimits.Of(agents[0]);
        if (limits == Limits) return;
        Limits = limits;
        var cfg = _config.Current;
        _log.Write(LogKinds.Info, null, $"run limits: {limits.RunMinutesOn(cfg)} min a run, {limits.ContextTokensOn(cfg)} context tokens, stuck after {limits.StuckAfter} repeats");
    }

    /// <summary>
    /// The client was pointed at another project: the agents are saved under the old project, then the new project's
    /// saved state is loaded. Handles repeat across projects, so one project's session never reaches another.
    /// </summary>
    private void SwitchProjectIfChanged()
    {
        var now = _config.Current.Project;
        if (string.Equals(now, _project, StringComparison.Ordinal))
        {
            return;
        }

        lock (_saveGate)
        {
            if (string.Equals(now, _project, StringComparison.Ordinal))
            {
                return;
            }

            foreach (var a in _agents.Values.Concat(_detached.Values))
            {
                Stop(a, RunResults.Killed, "the client was pointed at another project");
                a.WakeTimer?.Dispose();
            }

            SaveCore();
            _localTokens.RevokeAll();
            ForgetAttached(null);
            foreach (var h in _agents.Keys.Concat(_detached.Keys))
            {
                _agentTokens.Revoke(h);
                SessionPusher?.StopWatch(h); // CB-644: the old project's sessions are not watched
            }

            _agents.Clear();
            _detached.Clear();
            _log.Write(LogKinds.Info, null, $"project changed {_project ?? "(none)"} → {now ?? "(none)"}: agents saved, the new project's state loaded");
            _project = now;
            Limits = ProjectLimits.None; // CB-3244: the new project's come with its agents
            _saved = new ConcurrentDictionary<string, SavedAgent>(_store.Load(_project).Agents, StringComparer.Ordinal);
            _savedAttached = LoadAttached(_store, _project);
        }
    }

    // ───────────────────────── wake ─────────────────────────

    /// <summary>A wake for a pushed message. The caller tries it again when it fails for a reason that passes (CB-2973).</summary>
    public Task<WakeResult> WakeByParticipantAsync(Guid participantId, string reason, CancellationToken ct = default) =>
        FindByParticipant(participantId) is { } a ? WakeAsync(a.Handle, reason, callerRetries: true, ct) : Task.FromResult(new WakeResult(WakeOutcome.Unknown));

    /// <summary>
    /// A wake a person asked for (the local page's Wake): it runs even when the agent's unread set has not changed
    /// since its last run, which the automatic guard would skip (for example after its permissions were fixed).
    /// </summary>
    public Task<WakeResult> WakeByHandAsync(string handle, CancellationToken ct = default)
    {
        Update(handle, a =>
        {
            a.ForceRun = true;
            a.SameUnreadRepeats = 0;
            a.StuckReported = false;
        }, "wake requested by hand");
        return WakeAsync(handle, "woken from the local UI", ct);
    }

    /// <summary>CB-342: the provider (agent app) whose machine slots a client-started run of this agent uses.</summary>
    /// <summary>The agent's app as its adapter is looked up (the local setting first).</summary>
    private string AppOf(AgentState a) => _config.Current.Agents.GetValueOrDefault(a.Handle)?.App ?? a.App ?? "generic";

    private string ProviderOf(AgentState a)
    {
        var local = _config.Current.Agents.GetValueOrDefault(a.Handle);
        return DefaultAdapters.NormalizeApp(local?.App ?? a.App ?? "generic");
    }

    /// <summary>CB-3187: the account a usage limit of this agent belongs to, when it is less than the whole app.</summary>
    private string? AccountOf(AgentState a) => MachineSlots.AccountOf(ProviderOf(a), a.Model);

    /// <summary>
    /// CB-2493: asked before an agent's messages and card are claimed; a reason holds the agent back (its first check has not
    /// ended yet, or a check showed that a push to the main branch was not refused).
    /// </summary>
    public Func<string, string?>? HoldBack { get; set; }

    /// <summary>
    /// CB-2493: keeps the agent free for its check, with one of the computer's run slots: no run starts until
    /// <see cref="EndCheck"/>. Null when it is held; otherwise why the agent is not free. Whatever stops the agent's runs (the
    /// client stops, the device is revoked, a person's Stop) cancels <paramref name="stop"/>.
    /// </summary>
    public string? TryBeginCheck(string handle, CancellationTokenSource stop)
    {
        if (_stopping || !_agents.TryGetValue(handle, out var a)) return "the agent is not on this computer";
        lock (a.Gate)
        {
            if (a.Retired) return "the agent is retired";
            if (a.Running || a.Waking || Console?.IsTurnRunning(handle) == true) return "the agent is working now";
            if (AttachedFor(handle) is not null) return "a person has this agent's session open";
            var app = ProviderOf(a);
            if (!_slots.TryAcquire(app, out _, out var why, AccountOf(a))) return why;
            a.SlotApp = app;
            a.Waking = true;
            a.CheckStop = stop;
            _checked[handle] = a;
            return null;
        }
    }

    /// <summary>CB-2493: the check's run joins the list of runs (CB-1969) and gets its token for the board; <see cref="CloseCheckRunAsync"/> ends both.</summary>
    public string OpenCheckRun(string handle, Guid sessionId, Guid runId)
    {
        var project = _config.Current.Project ?? "";
        var token = _localTokens.Issue(new AgentBinding(project, handle, sessionId, runId));
        _sessions.Register(new SessionEntry(runId, SessionKind.Run, project, handle, _clock.GetUtcNow(), null), _ =>
        {
            _localTokens.Revoke(token);
            _mcpSessions?.End(runId);
            return ValueTask.CompletedTask;
        });
        return token;
    }

    public ValueTask CloseCheckRunAsync(Guid runId) => _sessions.EndAsync(runId, "check ended");

    /// <summary>CB-2493: the check is over; a wake that came meanwhile runs now.</summary>
    public void EndCheck(string handle)
    {
        if (!_checked.TryRemove(handle, out var a)) return; // also of an agent that left this computer meanwhile: its slot is given back
        bool pending;
        lock (a.Gate)
        {
            a.Waking = false;
            a.CheckStop = null;
            a.StopBeforeStart = null;
            ReleaseSlot(a);
            pending = a.PendingWake && !_stopping;
            a.PendingWake = false;
        }

        if (pending) _ = WakeAsync(handle, "queued wake");
    }

    /// <summary>Gives back the machine run slot the agent holds, if any (call under the agent's gate).</summary>
    private void ReleaseSlot(AgentState a)
    {
        if (a.SlotApp is { } app)
        {
            _slots.Release(app);
            a.SlotApp = null;
        }
    }

    /// <summary>
    /// CB-1254: a headless run needs the agent's work folder on this device; without one it ran in the client's own folder
    /// (a Claude Code run there had no board tools and failed at once, then backed off for hours). Before a wake that would
    /// start a headless run, an agent with no folder gets one set up (<see cref="AgentFolders"/>); when none can be set up,
    /// the wake claims nothing and starts nothing, counts no back-off, and the doctor's finding tells the board. A wake
    /// that starts no headless run (paused, at a limit, backing off, busy, a live Kilo session, a hand-attached agent) is
    /// left as before. CB-1327: an agent with a recorded folder goes through the same check, so a headless run never
    /// starts in a repository's main checkout (trunk) or in a folder other agents share on the default branch.
    /// </summary>
    private async Task<bool> NeedsFolderAsync(string handle, AgentState a, CancellationToken ct)
    {
        if (Folders is null)
        {
            return false;
        }

        var now = _clock.GetUtcNow();
        lock (a.Gate)
        {
            if (a.Retired || a.Paused || a.Running || a.Waking || a.LimitUntil > now || a.BackoffUntil > now)
            {
                return false;
            }
        }

        if (IsAttachedOnly(handle) || (SessionPusher is not null && KiloSession(handle) is not null))
        {
            return false;
        }

        return (await EnsureWorkFolderAsync(handle, ct).ConfigureAwait(false)).Folder is null;
    }

    private bool HasWorkFolder(string handle) =>
        _config.Current.Agents.GetValueOrDefault(handle)?.WorkDir is { Length: > 0 } w && Directory.Exists(w);

    /// <summary>
    /// CB-1254: the agent's work folder on this device, set up when it has none (<see cref="AgentFolders.EnsureAsync"/>):
    /// called when the board homes the agent here and before a headless run. Without <see cref="Folders"/> (tests, a
    /// client without a client.json file) it only reports the configured folder. CB-1304: a configured folder goes through
    /// <see cref="AgentFolders.EnsureAsync"/> too, which refuses a repository's main checkout that has worktrees.
    /// </summary>
    public async Task<AgentFolderResult> EnsureWorkFolderAsync(string handle, CancellationToken ct = default)
    {
        var local = _config.Current.Agents.GetValueOrDefault(handle);
        if (Folders is not { } folders)
        {
            return new(HasWorkFolder(handle) ? local!.WorkDir : null, null, false);
        }

        var app = local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : Find(handle)?.App;
        return await folders.EnsureAsync(handle, app, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// CB-3633: makes the recorded folders that were deleted again. The board offers an agent without its folder no work, so
    /// nothing else may wake it. Only for an agent whose wake would start a run now; a failed try is repeated after
    /// <see cref="AgentFolders.RetryAfter"/>, and a folder that exists is not looked at. With its folder back the agent is woken
    /// for what waited.
    /// </summary>
    public async Task RestoreFoldersAsync(CancellationToken ct = default)
    {
        foreach (var a in Agents.ToList())
        {
            if (_config.Current.Agents.GetValueOrDefault(a.Handle)?.WorkDir is not { Length: > 0 } || HasWorkFolder(a.Handle))
            {
                continue;
            }

            try
            {
                await NeedsFolderAsync(a.Handle, a, ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // the other agents' folders and the doctor's run go on
            catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
            {
                _log.Write(LogKinds.Error, a.Handle, $"making the deleted work folder again failed: {e.Message}");
                continue;
            }

            if (HasWorkFolder(a.Handle)) _ = WakeAsync(a.Handle, "its work folder was made again");
        }
    }

    /// <summary>
    /// CB-3635: after a move the agent's runs go on with their conversation in the new folder, so Open window has to look for it
    /// there. A conversation of a card's own worktree stays where it is.
    /// </summary>
    private void MoveConversation(AgentState a, string? from, string to)
    {
        if (string.IsNullOrWhiteSpace(from)) return;
        lock (a.Gate)
        {
            if (a.CliSessionDir is { } dir && GitCheckout.SamePath(dir, from)) a.CliSessionDir = to;
            if (a.Running && a.RunDir is { } ran && GitCheckout.SamePath(ran, from)) a.MovedFrom = from;
        }

        if (_project is { } project && _store.LoadConversation(project, a.Handle) is { } recorded && GitCheckout.SamePath(recorded.WorkDir, from))
        {
            _store.SaveConversation(project, a.Handle, recorded with { WorkDir = to });
        }
    }

    /// <summary>The conversation of the agent's runs, and its folder: the new work folder when the agent was moved during the run. Called in its gate.</summary>
    private void RecordConversation(AgentState a, string id)
    {
        a.CliSessionId = id;
        a.CliSessionDir = a.MovedFrom is { } left && a.RunDir is { } ran && GitCheckout.SamePath(left, ran)
            ? _config.Current.Agents.GetValueOrDefault(a.Handle)?.WorkDir ?? ran
            : a.RunDir;
    }

    /// <summary>
    /// CB-3608: a folder the board just gave the agent is judged now, not at its next wake: whoever set it hears at once that it is
    /// refused. CB-3635: a good one is ready for work here, so the agent is woken for what waited; nobody has to press Start.
    /// </summary>
    private async Task CheckNewFolderAsync(string handle)
    {
        _checkingFolder.AddOrUpdate(handle, 1, (_, n) => n + 1);
        var ready = false;
        try
        {
            ready = (await EnsureWorkFolderAsync(handle).ConfigureAwait(false)).Folder is not null;
        }
#pragma warning disable CA1031 // nobody awaits it: the next wake checks the folder again
        catch (Exception e)
#pragma warning restore CA1031
        {
            _log.Write(LogKinds.Error, handle, $"checking the new work folder failed: {e.Message}");
        }
        finally
        {
            _checkingFolder.AddOrUpdate(handle, 0, (_, n) => n - 1);
        }

        if (ready) _ = WakeAsync(handle, "its new work folder is ready");
    }

    /// <summary>CB-3762: how many checks run or wait per agent: with two saves shortly after each other, the end of the first is not the end of the second.</summary>
    private readonly ConcurrentDictionary<string, int> _checkingFolder = new(StringComparer.Ordinal);

    /// <summary>CB-3608: the folder the board gave the agent is still being judged, so its settings don't count as applied yet.</summary>
    internal bool CheckingFolder(string handle) => _checkingFolder.GetValueOrDefault(handle) > 0;

    public Task<WakeResult> WakeAsync(string handle, string reason, CancellationToken ct = default) =>
        WakeAsync(handle, reason, callerRetries: false, ct);

    private async Task<WakeResult> WakeAsync(string handle, string reason, bool callerRetries, CancellationToken ct)
    {
        if (_stopping || !_agents.TryGetValue(handle, out var a))
        {
            return new WakeResult(WakeOutcome.Unknown);
        }

        _metrics?.Record(Hosting.MetricSeries.Wakes, handle);
        if (await NeedsFolderAsync(handle, a, ct).ConfigureAwait(false))
        {
            lock (a.Gate)
            {
                a.TurnedAway = null;
            }

            return new WakeResult(WakeOutcome.NeedsFolder);
        }

        var now = _clock.GetUtcNow();
        lock (a.Gate)
        {
            a.TurnedAway = null; // set again below when it is still so
            if (a.Retired)
            {
                return new WakeResult(WakeOutcome.Retired);
            }

            if (a.Paused)
            {
                return new WakeResult(WakeOutcome.Paused);
            }

            if (a.LimitUntil is { } limit && limit > now)
            {
                ScheduleWake(a, limit, "usage limit reset");
                return new WakeResult(WakeOutcome.AtLimit);
            }

            // CB-545: an agent with a live Kilo session gets the push as a prompt in that session (once it is idle).
            if (SessionPusher is { } pusher && KiloSession(handle) is { } kilo)
            {
                // CB-675: a conversation that filled up, or that finished its card, is replaced; 60% of the configured
                // context limit is the budget (the headless runs use the whole limit for a fresh session).
                var budget = (long)(Limits.ContextTokensOn(_config.Current) * 0.6);
                _ = pusher.NotifyAsync(kilo, new KiloPushContext(
                    c => OpenWorkAsync(handle, c),
                    c => CardInProgressAsync(handle, c),
                    budget,
                    (reason, card, c) => ReportContextRestartAsync(handle, reason, card, c),
                    (text, card, c) => ReportCompactedAsync(handle, text, card, c),
                    c => OpenMessagesAsync(handle, c)), CancellationToken.None);
                WatchKiloSession(kilo);
                return new WakeResult(WakeOutcome.Pushed);
            }

            // CB-330: an agent that only works in hand-attached sessions is never started by the client. Claiming for it
            // without a session marks messages delivered that nobody reads and makes the agent look active.
            if (!a.Running && !a.Waking && IsAttachedOnly(handle))
            {
                if (a.WaitingForSessionSince is null)
                {
                    a.WaitingForSessionSince = now;
                    _log.Write(LogKinds.Wake, handle, $"no session attached: nothing claimed, messages stay unread until a session attaches ({reason})");
                }

                return new WakeResult(WakeOutcome.WaitingForSession);
            }

            if (a.Running || a.Waking || Console?.IsTurnRunning(handle) == true)
            {
                a.PendingWake = true; // handled when the run or console turn ends
                if (a.Activity.Waits) _ = TellWaitingRunAsync(a); // CB-2351: or at once, when the run only waits
                return new WakeResult(WakeOutcome.Queued);
            }

            // CB-1676: a burst of lost / taken-over sessions is a restart storm: back off instead of starting another run.
            if (LostRunStorm(a, now) is { } storm)
            {
                var was = a.BackoffUntil;
                var stormUntil = was is { } prior && prior > storm.Until ? prior : storm.Until;
                a.BackoffUntil = stormUntil;
                if (was is null || was <= now)
                {
                    _log.Write(LogKinds.Backoff, handle,
                        $"run storm: {storm.Count} lost/taken-over runs in 5 min; backing off until {stormUntil:HH:mm:ss} UTC");
                }

                ScheduleWake(a, stormUntil, "lost-run back-off over");
                return new WakeResult(WakeOutcome.BackingOff);
            }

            if (a.BackoffUntil is { } until && until > now)
            {
                ScheduleWake(a, until, "back-off over");
                return new WakeResult(WakeOutcome.BackingOff);
            }

            // CB-342: the machine's run slots and provider pauses, shared by every project this client serves.
            var app = ProviderOf(a);
            if (!_slots.TryAcquire(app, out var retryAt, out var why, AccountOf(a)))
            {
                _log.Write(LogKinds.Wake, handle, $"waits: {why}; tries again at {retryAt:HH:mm:ss} UTC ({reason})");
                _metrics?.Record(Hosting.MetricSeries.SlotRefusals, handle);
                ScheduleWake(a, retryAt, why);
                a.TurnedAway = why;
                return new WakeResult(WakeOutcome.SlotsBusy);
            }

            a.SlotApp = app;
            a.Waking = true;
        }

        try
        {
            var result = await WakeCoreAsync(a, reason, ct);
            lock (a.Gate)
            {
                a.WakeRetries = 0;
            }

            return result;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle, $"wake failed: {e.Message}");
            if (e is ServerApiException { IsUnauthorized: true })
            {
                _deviceTokens.Invalidate();
            }

            var passes = Passes(e);
            lock (a.Gate)
            {
                a.MissedWake = passes;
            }

            if (passes && !callerRetries && !ct.IsCancellationRequested) RetryWakeLater(a);
            return new WakeResult(WakeOutcome.Failed, TryAgain: passes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            lock (a.Gate)
            {
                a.MissedWake = true; // the HTTP time limit, not the client's own end
            }

            if (!callerRetries) RetryWakeLater(a);
            throw;
        }
        finally
        {
            var pending = false;
            lock (a.Gate)
            {
                a.Waking = false;
                a.StopBeforeStart = null; // CB-2642: a STOP during a start that began no run has nothing left to stop
                if (!a.Running) ReleaseSlot(a); // the wake started no run
                if (!a.Running && a.PendingWake && !_stopping)
                {
                    pending = true;
                    a.PendingWake = false;
                }
            }

            Save();
            if (pending)
            {
                _ = WakeAsync(a.Handle, "queued wake");
            }
        }
    }

    /// <summary>CB-2973: a failure that passes by itself: no connection, a time limit, or a board that is busy or restarts.</summary>
    private static bool Passes(Exception e) =>
        e is HttpRequestException or IOException or TimeoutException or ServerApiException { Status: 408 or 429 or >= 500 };

    /// <summary>CB-2973: the board is back: wakes once each agent whose last wake failed because of it.</summary>
    public void WakeMissed(CancellationToken ct = default)
    {
        foreach (var a in _agents.Values)
        {
            lock (a.Gate)
            {
                if (!a.MissedWake) continue;
                a.MissedWake = false;
                a.WakeRetries = 0;
            }

            _ = WakeAsync(a.Handle, "the board is back", ct);
        }
    }

    /// <summary>CB-2973: how long after the last try of a wake the agent is woken once more, when the push stream never dropped.</summary>
    public static readonly TimeSpan MissedWakeDelay = TimeSpan.FromMinutes(1);

    /// <summary>CB-2973: a wake was given up although the push stream is up, so nothing will say "the board is back".</summary>
    public void WakeMissedLater(Guid participantId)
    {
        if (FindByParticipant(participantId) is not { } a) return;
        lock (a.Gate)
        {
            if (!a.MissedWake || a.NextWakeAt is not null) return;
            a.WakeRetries = WakeRetryDelays.Length; // the caller has used up the tries: this one is the last
        }

        ScheduleWake(a, _clock.GetUtcNow() + MissedWakeDelay, "the last wake failed");
    }

    /// <summary>CB-2973: the waits before the tries of a wake that the host makes itself: as the push loop, and one a minute later.</summary>
    private static readonly TimeSpan[] WakeRetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), MissedWakeDelay];

    /// <summary>
    /// CB-2973: a wake nobody follows (a push during a run, a back-off that is over) failed for a reason that passes: it is
    /// tried again a few times. After the last one only a reconnect (<see cref="WakeMissed"/>) or a new wake goes on.
    /// </summary>
    private void RetryWakeLater(AgentState a)
    {
        DateTimeOffset at;
        lock (a.Gate)
        {
            if (_stopping || a.WakeRetries >= WakeRetryDelays.Length) return;
            var now = _clock.GetUtcNow();
            at = now + WakeRetryDelays[a.WakeRetries];
            if (a.NextWakeAt is { } next && next > now && next <= at) return; // a wake comes sooner anyway, and is followed here too
            a.WakeRetries++;
        }

        _log.Write(LogKinds.Wake, a.Handle, $"the wake is tried again at {at:HH:mm:ss} UTC");
        ScheduleWake(a, at, "the last wake failed");
    }

    /// <summary>CB-2892: a pause of the app on this computer ended early or got shorter: the board first, then the agents it turned away.</summary>
    private void OnPauseEased(string app)
    {
        // CB-2892: this project's board was told of the failed sign-in: its pause ends first, or the next claim is refused.
        if (_signInTrips.TryGetValue(app, out var trip) && !_slots.SignedOut().Any(x => string.Equals(x.App, app, StringComparison.OrdinalIgnoreCase))
            && _signInTrips.TryRemove(app, out _))
        {
            foreach (var a in _agents.Values.Where(x => string.Equals(ProviderOf(x), app, StringComparison.OrdinalIgnoreCase)))
            {
                lock (a.Gate) a.SignedOutReason = null;
            }

            _ = EndThenWakeAsync();
        }
        else
        {
            WakeTurnedAway(app);
        }

        async Task EndThenWakeAsync()
        {
            await Driver.EndSignInPauseAsync(trip.Project, trip.Handle, app, CancellationToken.None).ConfigureAwait(false);
            if (!_stopping) WakeTurnedAway(app);
        }
    }

    /// <summary>
    /// CB-4101: the pause of <paramref name="app"/> on this computer ended early or got shorter: the agents it turned away are
    /// tried again now, not at the old end. One that still can't start is turned away again, until the new end.
    /// </summary>
    private void WakeTurnedAway(string app)
    {
        foreach (var a in _agents.Values.Where(x => string.Equals(ProviderOf(x), app, StringComparison.OrdinalIgnoreCase)))
        {
            lock (a.Gate)
            {
                if (a.TurnedAway is null) continue;
                a.WakeTimer?.Dispose(); // it was set for the old end
                a.NextWakeAt = null;
            }

            _ = WakeAsync(a.Handle, $"the pause of {app} on this computer was ended or shortened");
        }
    }

    private async Task<WakeResult> WakeCoreAsync(AgentState a, string reason, CancellationToken ct)
    {
        var cfg = _config.Current;
        var project = cfg.Project!;
        var deviceToken = await _deviceTokens.GetAsync(ct);

        bool preFresh;
        string? freshReason;
        Guid claimSession;
        lock (a.Gate)
        {
            // CB-32 (SOP 12): continue by default; fresh only when continuing is impossible or the PO asks.
            (preFresh, freshReason) = SessionContinuity.Decide(cfg, AppOf(a), a, Limits);
            claimSession = preFresh ? Guid.CreateVersion7() : a.SessionId!.Value;
        }

        // CB-63: the board claims the next card for a free agent in the same call (only when autoClaim is on for it; off by default, CB-543).
        // CB-494: the supervisor claims a supervised agent's next card itself, as a supervised claim (fence, lease, run step).
        var supervised = Driver.IsSupervised(a.Handle);
        var autoClaim = !(Supervisor?.IsDraining(project) ?? false)
                        && (supervised || (cfg.Agents.TryGetValue(a.Handle, out var agentConfig) && agentConfig.AutoClaim));

        // CB-2304 (review item 3): no rules, no claim. The board keeps the cards and messages for the agent, so nothing is
        // handed out that no run could act on. Only work runs are held back: the claim of an agent with rules is unchanged.
        if (cfg.Agents.TryGetValue(a.Handle, out var rulesCfg)
            && !Setup.HeadlessPermissions.WorkMayStart(rulesCfg.App ?? a.App, rulesCfg.WorkDir,
                folder => CommandRulesCheck(folder, AsItStarts(a.Handle, DefaultAdapters.Resolve(cfg, rulesCfg.App ?? a.App ?? "generic").FreshArgs),
                    IsClaude(a.Handle) ? null : rulesCfg.AcpMode ?? DefaultAdapters.DefaultAcpMode(rulesCfg.App ?? a.App))))
        {
            _log.Write(LogKinds.Wake, a.Handle, $"not started, nothing claimed: {Setup.HeadlessPermissions.NoRulesReason} (run coordboard-client headless-rules approve on this device)");
            return new WakeResult(WakeOutcome.NothingNew);
        }

        if (HoldBack?.Invoke(a.Handle) is { } held)
        {
            _log.Write(LogKinds.Wake, a.Handle, $"not started, nothing claimed: {held}");
            return new WakeResult(WakeOutcome.NothingNew);
        }

        // CB-2973: the board books the messages when it answers, before the agent has them. On disk first, so an answer that is
        // lost, or a client that ends before it comes, leaves a trace for the next wake.
        DateTimeOffset? unanswered;
        lock (a.Gate)
        {
            unanswered = a.ClaimUnansweredSince;
            a.ClaimUnansweredSince ??= _clock.GetUtcNow();
        }

        Save();
        ClaimResponse claim;
        try
        {
            claim = await _api.ClaimAsync(deviceToken, project, a.Handle, new ClaimRequest(claimSession, cfg.BatchSize, ClaimCard: autoClaim, Supervised: supervised), ct);
        }
        catch (ServerApiException e) when (e.Status < 500)
        {
            lock (a.Gate)
            {
                a.ClaimUnansweredSince = unanswered; // refused: this claim booked nothing
            }

            throw;
        }

        var holds = claim.CardClaimed || claim.Messages.Count > 0;
        lock (a.Gate)
        {
            a.MissedWake = false;
            if (unanswered is null) a.ClaimUnansweredSince = null;
            if (holds)
            {
                a.ClaimedMessages = [.. claim.Messages.Select(m => m.Number)];
                a.ClaimedCard = claim.CurrentCard?.Key;
            }
        }

        if (holds) Save();
        if (preFresh)
        {
            lock (a.Gate)
            {
                // CB-4177: the board has the new session now, not the one kept here. A run that begins clears this.
                if (a.SessionId is not null) a.NewConversationBecause ??= SessionContinuity.EndedOnBoard;
            }
        }

        if (claim.CardClaimed)
        {
            // CB-680 (sop-v2/09 §1): the claims meter carries the project and the agent's app (the CLI).
            _supervisorMetrics.Claimed(project, cfg.Agents.TryGetValue(a.Handle, out var claimedCfg) ? claimedCfg.App ?? "unknown" : "unknown", supervised);
        }

        var now = _clock.GetUtcNow();
        _metrics?.Record(Hosting.MetricSeries.MessagesWaiting, a.Handle, claim.Messages.Count);
        _log.Write(LogKinds.Claim, a.Handle, (claim.CardClaimed
            ? $"claimed {claim.Messages.Count} message(s) and card {claim.CurrentCard?.Key} ({reason})"
            : $"claimed {claim.Messages.Count} message(s) ({reason})")
            + (string.IsNullOrWhiteSpace(claim.LeftOut) ? "" : $". {claim.LeftOut}")); // CB-3340

        try
        {
            if (unanswered is { } since) await TakeUpLostClaimAsync(a, deviceToken, project, claim, since, autoClaim, ct);
            var result = await StartFromClaimAsync(a, reason, cfg, project, deviceToken, preFresh, freshReason, claimSession, claim, now, ct);
            lock (a.Gate)
            {
                a.ClaimedMessages = [];
                a.ClaimedCard = null;
            }

            return result;
        }
        catch
        {
            // Also when the client ends or a call ran into the time limit (CB-2973): the board gives these messages out only once.
            lock (a.Gate)
            {
                if (holds) KeepClaimedForNextRun(a);
            }

            throw;
        }
    }

    /// <summary>CB-2973: under <see cref="AgentState.Gate"/>: what was claimed and reached no run goes into the next one.</summary>
    private static void KeepClaimedForNextRun(AgentState a)
    {
        if (!a.ResumeInterrupted) a.InterruptedUnseen = true; // else the prompt speaks of a run the agent has seen
        a.ResumeInterrupted = true;
        a.InterruptedCard = a.ClaimedCard ?? a.InterruptedCard;
        a.InterruptedMessages = [.. a.InterruptedMessages.Union(a.ClaimedMessages)];
        a.ClaimedMessages = [];
        a.ClaimedCard = null;
    }

    /// <summary>CB-2973: how far this computer's clock and the board's may be apart when a lost claim's messages are looked for.</summary>
    private static readonly TimeSpan ClaimClockSlack = TimeSpan.FromMinutes(5);

    /// <summary>
    /// CB-2973: an earlier claim got no answer, but the board may have booked it. The messages it has handed out since then, and
    /// that no run here ever had, go into this wake's run; so does a card it claimed for the agent. A message that only informs
    /// (<see cref="IsOnlyInformation"/>) starts no run.
    /// </summary>
    private async Task TakeUpLostClaimAsync(AgentState a, string deviceToken, string project, ClaimResponse claim, DateTimeOffset since, bool askedForCard, CancellationToken ct)
    {
        IReadOnlyList<ReceiptStateDto> open = [];
        try
        {
            open = await _api.GetReceiptsAsync(deviceToken, project, a.Handle, openOnly: true, ct);
        }
        catch (ServerApiException e) when (!Passes(e))
        {
            // Refused, and it will be again: don't hold up the wake for it. Any other failure ends the wake; the next one asks again.
            _log.Write(LogKinds.Error, a.Handle, $"could not look for the messages of a claim without an answer: {e.Message}");
        }

        List<long> lost;
        string? card;
        lock (a.Gate)
        {
            var known = a.Runs.SelectMany(r => r.AllMessages).Concat(a.InterruptedMessages).Concat(claim.Messages.Select(m => m.Number)).ToHashSet();
            lost = [.. open
                .Where(r => r.DeliveredAt >= since - ClaimClockSlack && r.DoneAt is null && !r.Blocked && !r.Held
                            && !IsOnlyInformation(r) && !known.Contains(r.Number))
                .Select(r => (long)r.Number)];
            card = askedForCard && !claim.CardClaimed && claim.CurrentCard is { } c
                   && !string.Equals(a.Runs.LastOrDefault(r => !r.HandStarted)?.Card, c.Key, StringComparison.Ordinal) ? c.Key : null;
            a.ClaimUnansweredSince = null;
            if (lost.Count == 0 && card is null) return;
            if (!a.ResumeInterrupted) a.InterruptedUnseen = true;
            a.ResumeInterrupted = true;
            a.InterruptedCard = card ?? a.InterruptedCard;
            a.InterruptedMessages = [.. a.InterruptedMessages.Union(lost)];
        }

        Save();
        var what = string.Join(", ", lost.Select(n => $"#{n}").Concat(card is null ? [] : [card]));
        _log.Write(LogKinds.Claim, a.Handle, $"the board had handed out {what} in a claim whose answer never came: the next run gets it");
    }

    /// <summary>The board events that mean there is work to take (the board's own list: InboxClaimService.WorkNoticePrefixes).</summary>
    private static readonly string[] WorkEvents =
        ["Board event: Work ready", "Board event: Code review waiting", "Board event: Changes requested", "Board event: Merge queue"];

    /// <summary>CB-2973: an "info" message, or a board event about anything but work to take. A receipt does not name the message's kind.</summary>
    private static bool IsOnlyInformation(ReceiptStateDto r) =>
        string.Equals(r.Priority, "info", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(r.From, "board", StringComparison.Ordinal) && r.Title.StartsWith("Board event: ", StringComparison.Ordinal)
            && !Array.Exists(WorkEvents, w => r.Title.StartsWith(w, StringComparison.Ordinal)));

    private async Task<WakeResult> StartFromClaimAsync(
        AgentState a, string reason, Config.ClientConfig cfg, string project, string deviceToken,
        bool preFresh, string? freshReason, Guid claimSession, ClaimResponse claim, DateTimeOffset now, CancellationToken ct)
    {

        if (claim.Paused)
        {
            lock (a.Gate)
            {
                a.ServerPaused = true;
            }

            return new WakeResult(WakeOutcome.Paused);
        }

        bool forced;
        InterruptedRun? resumed;
        lock (a.Gate)
        {
            // A wake by hand or a requested fresh session always runs; only automatic wakes are guarded.
            // A run cut off by a client stop is resumed even when nothing is new.
            // A card the board just claimed for the agent is new work too.
            // CB-494: a supervised card still at running with no run going was cut off (the client was killed): continue it.
            forced = a.ForceRun || a.ForceFresh || a.ResumeInterrupted || claim.CardClaimed
                     || (Driver.IsSupervised(a.Handle) && Driver.IsInterrupted(claim.CurrentCard))
                     // CB-496: the check step put the card at nudging: the nudge turn is due.
                     || (Driver.IsSupervised(a.Handle) && Driver.IsNudging(claim.CurrentCard))
                     || a.LostBackground is not null; // CB-2351: the agent waits for a result that will never come
            a.ForceRun = false;
            resumed = a.ResumeInterrupted
                ? new InterruptedRun(a.InterruptedCard, [.. a.InterruptedMessages], a.DiedRuns > 0, EndedWithoutBoardTools(a.Runs.LastOrDefault(r => !r.HandStarted)), a.InterruptedUnseen)
                : null;
        }

        // CB-543: with auto-claim off, a free agent starts when the board says work waits for it (WorkWaiting: a "Work ready",
        // review, rework, merge-turn or CAN CLAIM notice), and claims for itself (task_claim). Info notices start nothing (no
        // run storms, SOP 12), and an agent with a card has its work.
        bool autoClaim = cfg.Agents.TryGetValue(a.Handle, out var agentCfg) && agentCfg.AutoClaim;
        bool claimOwn = !autoClaim && claim.CurrentCard is null && claim.WorkWaiting;
        forced |= claimOwn;

        var sameUnread = !forced && claim.UnreadFingerprint is not null && claim.UnreadFingerprint == a.LastRunFingerprint;
        RecordQueue(a, claim, claimSession, now, sameUnread ? "read · not run (same unread)" : "delivered · read");

        // CB-496 review: a card this supervisor left at checking (its check could not run, or the client stopped between the
        // turn and the check) is checked again now, without a turn; a nudge it asks for runs on the next wake.
        if (!forced && claim.Messages.Count == 0 && Driver.IsSupervised(a.Handle) && Driver.IsUnchecked(claim.CurrentCard)
            && claim.CurrentCard is { Fence: { } uncheckedFence } uncheckedCard)
        {
            // CB-3129: in the folder of its turn. Without one no gate ran, and the card passed unverified.
            var left = new DrivenCard(uncheckedCard.Key, uncheckedFence);
            var (checkDir, checkTree) = await TurnFolderAsync(a.Handle, cfg, project, left, ct);
            lock (a.Gate)
            {
                a.ActiveWorktree = checkTree;
            }

            var recheck = await Driver.CheckAsync(project, a.Handle, left, new TurnFacts(false, null, null, null, null, false, null), ct, checkDir);
            lock (a.Gate)
            {
                a.NudgePrompt = recheck.Outcome == CheckOutcome.Nudged ? recheck.NudgePrompt : a.NudgePrompt;
                a.Card = recheck.Outcome is CheckOutcome.Blocked or CheckOutcome.Fenced ? null : claim.CurrentCard;
            }

            await SettleWorktreeAsync(a, recheck.Outcome);
            return new WakeResult(WakeOutcome.NothingNew);
        }

        // Nothing new: an automatic wake has nothing to do; a wake by hand still runs ("continue your work").
        if (claim.Messages.Count == 0 && !forced)
        {
            lock (a.Gate)
            {
                a.Card = claim.CurrentCard ?? a.Card;
            }

            return new WakeResult(WakeOutcome.NothingNew);
        }

        if (sameUnread)
        {
            int repeats;
            bool report;
            lock (a.Gate)
            {
                repeats = ++a.SameUnreadRepeats;
                report = repeats >= Limits.StuckAfter && !a.StuckReported;
                if (report)
                {
                    a.StuckReported = true;
                    a.StuckReason = $"same unread {repeats}×";
                }
            }

            _log.Write(LogKinds.Wake, a.Handle, $"not restarted: unread set unchanged since the last run ({repeats}×)");
            if (!report)
            {
                return new WakeResult(WakeOutcome.SameUnread);
            }

            _log.Write(LogKinds.Stuck, a.Handle, $"stuck: same unread {repeats}× — reported to the board for escalation");
            await TryReportAsync(a.Handle, new RunReport(
                a.SessionId ?? claimSession, now, now, RunResults.Stuck, null, false, null, null, null,
                claim.Messages.Select(m => m.Number).ToList(), claim.UnreadFingerprint, $"same unread {repeats} times", false), ct);
            return new WakeResult(WakeOutcome.Stuck);
        }

        // Fresh or continue (SOP 12).
        Guid? previousSession;
        string? previousCard;
        RunRecord? lastRun;
        lock (a.Gate)
        {
            previousSession = a.SessionId;
            previousCard = a.SessionCard;
            lastRun = a.Runs.LastOrDefault(r => !r.HandStarted);
        }

        var cardChanged = claim.CurrentCard?.Key is { } key && previousCard is not null && !string.Equals(key, previousCard, StringComparison.Ordinal);
        // CB-497: a nudge resumes the same session only when the CLI is the same; a changed agent app starts fresh with
        // the hand-over notes (the previous CLI's session id means nothing to the new one).
        var checkpointCli = CheckpointCli(claim.CurrentCard);
        var appChanged = checkpointCli is { } lastApp && !string.Equals(lastApp, a.App, StringComparison.OrdinalIgnoreCase);
        // CB-32: a new card continues the session; the prompt names the change instead.
        var fresh = preFresh || appChanged;
        if (!preFresh && appChanged)
        {
            freshReason = $"the agent app changed {checkpointCli} → {a.App}";
        }

        var cardChange = !fresh && cardChanged ? new CardChange(previousCard!, claim.CurrentCard!.Key) : null;

        var sessionId = fresh ? (preFresh ? claimSession : Guid.CreateVersion7()) : claimSession;
        string? handover = null;
        string? roleBrief = null;
        if (fresh)
        {
            // CB-32: a first session on this device for an agent that already has a card (it moved here, or its state was
            // lost) gets a hand-over note built from that card.
            if (previousSession is not null || claim.CurrentCard is not null)
            {
                handover = HandoverNote.Build(freshReason!, previousSession, previousCard, claim.CurrentCard, lastRun, a.LastProgressNote);
            }

            await _api.StartSessionAsync(deviceToken, project, a.Handle, new SessionStart(sessionId, claim.CurrentCard?.Key, handover), ct);
            _log.Write(LogKinds.Wake, a.Handle, $"fresh session {sessionId} ({freshReason})");
            roleBrief = await TryRoleBriefAsync(a.Handle, project, sessionId, ct);
        }

        // CB-4282: the card can't start, but the board has booked the messages that came with it (or that an earlier start left
        // behind): this run gets them, without the card (null). Without messages the wake ends with the given outcome.
        WakeResult? DropCard(WakeOutcome outcome)
        {
            var dropped = claim.CurrentCard!.Key;
            lock (a.Gate)
            {
                a.Card = null;
                if (claim.Messages.Count == 0 && resumed is not { Messages.Count: > 0 }) return new WakeResult(outcome);
                // Should this start break off too, the next run must not be told that it was at work on this card.
                a.ClaimedCard = null;
                if (string.Equals(a.InterruptedCard, dropped, StringComparison.Ordinal)) a.InterruptedCard = null;
            }

            claim = claim with { CurrentCard = null, CardClaimed = false, TaskToken = null };
            if (string.Equals(resumed?.Card, dropped, StringComparison.Ordinal)) resumed = resumed! with { Card = null };
            cardChange = null;
            if (handover is not null)
            {
                handover = previousSession is null ? null : HandoverNote.Build(freshReason!, previousSession, previousCard, null, lastRun, a.LastProgressNote);
            }

            _log.Write(LogKinds.Wake, a.Handle, $"{dropped} can't start here ({outcome}): the run starts without it, for {claim.Messages.Count + (resumed?.Messages.Count ?? 0)} message(s)");
            return null;
        }

        // CB-494: the supervisor moves its card to running for the turn (a fenced write); a stale fence drops the card.
        DrivenCard? driven = null;
        if (claim.CurrentCard is { } turnCard && Driver.IsSupervised(a.Handle))
        {
            var (start, card) = await Driver.BeforeTurnAsync(project, a.Handle, turnCard, ct);
            if (start == TurnStart.Fenced && DropCard(WakeOutcome.Fenced) is { } fenced) return fenced;

            // CB-3067: a command of the card is not allowed on this computer: the card is blocked and says so; no agent run.
            if (start == TurnStart.Blocked)
            {
                _supervisorMetrics.CardBlocked(project, a.App ?? "", "commands");
                lock (a.Gate)
                {
                    a.NudgePrompt = null;
                }

                if (DropCard(WakeOutcome.CommandsNotAllowed) is { } blocked) return blocked;
            }

            // CB-3340: only a person or an agent in assist mode can write the plan this card needs.
            if (start == TurnStart.NeedsPlan)
            {
                lock (a.Gate)
                {
                    a.NudgePrompt = null;
                }

                if (DropCard(WakeOutcome.NeedsPlan) is { } needsPlan) return needsPlan;
            }

            driven = card;
        }

        // CB-499/CB-491: only a supervised run talks to the board directly, so only it gets (and re-mints) a board
        // task token. Any other card run keeps the local proxy and its local token, even when the claim carries one.
        if (driven is not null && claim.CurrentCard is { } supervisedCard)
        {
            // The token a claim minted in this wake is fresh. Any other turn (a nudge, a resume, a recovery) mints a new one:
            // a cached token may have too little life left for a whole turn, and the env var cannot be refreshed inside a
            // running CLI (sop-v2 pack fix: re-mint the agent token at every turn).
            var mintedByClaim = claim.CardClaimed && claim.TaskToken is not null;
            if (mintedByClaim)
            {
                _agentTokens.SeedTaskToken(project, a.Handle, sessionId, claim.TaskToken!);
            }

            if (!mintedByClaim || _agentTokens.CurrentTaskToken(project, a.Handle, supervisedCard.Key) is null)
            {
                try
                {
                    await _agentTokens.MintForTurnAsync(a.Handle, sessionId, supervisedCard.Key, ct);
                }
                catch (ServerApiException ex) when (ex.Status == 409)
                {
                    _log.Write(LogKinds.Wake, a.Handle, $"fenced: stopped before starting turn on {supervisedCard.Key} ({ex.Message})");
                    if (DropCard(WakeOutcome.Fenced) is { } lost) return lost;
                    driven = null;
                }
            }
        }

        var local = cfg.Agents.GetValueOrDefault(a.Handle);
        var wakeApp = DefaultAdapters.NormalizeApp(local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : a.App ?? "generic");
        var prompt = PromptBuilder.Build(a.Handle, project, roleBrief, handover, claim, resumed, cardChange,
            app: wakeApp, includeGuidance: fresh && wakeApp != Claude.ClaudeOptions.App);
        // CB-613: the same wake line the Kilo push uses, naming what the run was woken for (board-made fields only).
        if (WakePeekFor(claim) is { } wake)
        {
            prompt = WakePrompt.Build(wake) + "\n\n" + prompt;
        }
        // CB-582: the messages the operator sent from the console start the next turn, in their order (CB-3279). CB-2642: they are
        // cleared only when a run begins (below), so a start that is cancelled keeps them for the next run.
        var operatorNotes = a.OperatorNotes;
        prompt = string.Concat(operatorNotes.Select(note => $"## Message from the operator\n{note}\n\n")) + prompt;
        // CB-496 (sop-v2/04 §6.3): a nudge turn starts with the nudge (why the last turn did not ack, and how to ack).
        string? nudgeUsed = null;
        if (driven is not null && claim.CurrentCard?.RunStep == SupervisedDriver.Nudging)
        {
            lock (a.Gate)
            {
                nudgeUsed = a.NudgePrompt;
            }

            prompt = (nudgeUsed ?? SupervisedDriver.NudgePromptFor(driven.Key, new TurnFacts(false, null, null, null, null, false, null))) + "\n\n" + prompt;
        }
        var (workDir, wtSpec) = await TurnFolderAsync(a.Handle, cfg, project, driven, ct);
        lock (a.Gate)
        {
            a.ActiveWorktree = wtSpec;
        }

        // CB-363: a stopped run may have left uncommitted changes: keep them as a WIP commit and say so first.
        if (await KeepLeftoversAsync(a, workDir, claim.CurrentCard?.Key ?? previousCard, lastRun, deviceToken, project, ct) is { } leftover)
        {
            prompt = leftover.PromptNote() + prompt;
        }
        var app = local?.App ?? a.App ?? "generic";

        RunRecord run;
        string? newConversation = null;
        lock (a.Gate)
        {
            // CB-2642: a pause (this client's or the board's) or a STOP that came while this wake was starting acts here, before
            // any run begins.
            if (_stopping || a.Paused || a.StopBeforeStart is not null)
            {
                // Ctrl-C, a pause or a STOP came while this wake was claiming: no run starts; the claimed messages stay read
                // and are put in the first prompt after the start (an interrupted run resumes them). The operator's note and
                // the nudge, lost-background note stay in their fields for the next run.
                a.ResumeInterrupted = true;
                a.InterruptedCard = claim.CurrentCard?.Key ?? a.InterruptedCard;
                a.InterruptedMessages = [.. a.InterruptedMessages.Union(claim.Messages.Select(m => m.Number))];
                a.StopBeforeStart = null;
                return new WakeResult(a.Paused ? WakeOutcome.Paused : WakeOutcome.Unknown);
            }

            // The run begins now: what the prompt carries is taken out of the state.
            if (a.LostBackground is { } lost && !_stopping)
            {
                prompt = lost.PromptNote() + prompt; // CB-2351
                a.LostBackground = null;
            }

            a.OperatorNotes = [.. a.OperatorNotes.Skip(operatorNotes.Count)]; // one sent during the start is kept for the next run

            if (nudgeUsed is not null && a.NudgePrompt == nudgeUsed)
            {
                a.NudgePrompt = null;
            }

            if (fresh)
            {
                EndTokens(a, sessionId);
                a.SessionId = sessionId;
                a.CliSessionId = null;
                a.CliSessionDir = null;
                a.SessionStartedAt = now;
                a.SessionCard = claim.CurrentCard?.Key;
                a.ForceFresh = false;
                a.SessionNeverBegan = false;
                newConversation = freshReason == a.NewConversationBecause ? freshReason : null;
                a.NewConversationBecause = null;
                a.LastStartFailed = false;
                a.StartFailures = 0;
                a.LastContextTokens = null;
            }
            else if (a.SessionCard is null || cardChange is not null)
            {
                a.SessionCard = claim.CurrentCard?.Key;
            }

            a.Card = claim.CurrentCard;
            a.ResumeInterrupted = false;
            a.InterruptedCard = null;
            // CB-3801: a resumed run that is cut off again must not lose what it took over.
            a.RunMessages = [.. a.InterruptedMessages.Union(claim.Messages.Select(m => m.Number))];
            var claimed = claim.Messages.Select(m => m.Number).ToList();
            List<long> tookOver = [.. a.InterruptedMessages.Except(claimed)];
            a.InterruptedMessages = [];
            a.InterruptedUnseen = false;
            a.ClaimedMessages = []; // CB-2973: the run has them now
            a.ClaimedCard = null;
            a.SameUnreadRepeats = 0;
            a.StuckReported = false;
            a.StuckReason = null;
            a.LastWakeAt = now;
            a.RunStarts.Add(now);
            a.RunStarts.RemoveAll(t => now - t > TimeSpan.FromDays(2));
            a.Running = true;
            a.StopResult = null;
            a.StopReason = null;
            run = new RunRecord
            {
                RunId = Guid.CreateVersion7(),
                Handle = a.Handle,
                SessionId = sessionId,
                StartedAt = now,
                FreshSession = fresh,
                Card = claim.CurrentCard?.Key,
                MessageNumbers = claimed,
                TookOver = tookOver,
                UnreadFingerprint = claim.UnreadFingerprint,
            };
            a.RunId = run.RunId;
            a.Activity = RunActivity.None;
            a.ToldFingerprint = claim.UnreadFingerprint;
            a.RunDir = workDir;
            a.MovedFrom = null;
            a.Runs.Add(run);
            if (a.Runs.Count > 200)
            {
                a.Runs.RemoveAt(0);
            }
        }

        _log.Write(LogKinds.Wake, a.Handle, cardChange is null
            ? $"run started ({(fresh ? "fresh" : "continued")} session, {claim.Messages.Count} message(s))"
            : $"run started (continued session, card changed {cardChange.From} → {cardChange.To}, {claim.Messages.Count} message(s))");
        var task = RunAsync(a, run, app, workDir, prompt, project, driven);
        lock (a.Gate)
        {
            a.RunTask = task;
        }

        _metrics?.Record(Hosting.MetricSeries.WakesStarted, a.Handle);
        if (newConversation is not null) _ = ReportNewConversationAsync(a.Handle, newConversation, claim.CurrentCard?.Key);
        return new WakeResult(WakeOutcome.Started, task);
    }

    /// <summary>The folder a turn works in: the agent's own, or for a supervised card in a repository the card's worktree (CB-506).</summary>
    private async Task<(string? WorkDir, WorktreeSpec? Worktree)> TurnFolderAsync(string handle, Config.ClientConfig cfg, string project, DrivenCard? driven, CancellationToken ct)
    {
        var workDir = cfg.Agents.GetValueOrDefault(handle)?.WorkDir;
        if (driven is null || _worktrees is null || string.IsNullOrWhiteSpace(workDir)) return (workDir, null);
        var facts = _workspace.Probe(workDir);
        if (!facts.Repo) return (workDir, null);
        var repoName = Path.GetFileName(workDir.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(repoName)) repoName = "repo";
        var spec = new WorktreeSpec(cfg.Tenant ?? "default", project, repoName, facts.Remote ?? workDir, driven.Key, driven.Fence, SourceRepoDir: workDir);
        return (await _worktrees.EnsureAsync(spec, ct), spec);
    }

    /// <summary>After a card's check: its commits go back to the agent's repository, and a worktree nothing needs any more goes.</summary>
    private async Task SettleWorktreeAsync(AgentState a, CheckOutcome outcome)
    {
        WorktreeSpec? worktree;
        lock (a.Gate)
        {
            worktree = a.ActiveWorktree;
            if (outcome is CheckOutcome.Blocked or CheckOutcome.Fenced or CheckOutcome.Verifying) a.ActiveWorktree = null;
        }

        if (worktree is null || _worktrees is null) return;
        if (outcome is CheckOutcome.Verifying or CheckOutcome.Nudged or CheckOutcome.Blocked)
        {
            await _worktrees.SyncBranchToSourceAsync(worktree, ct: CancellationToken.None);
        }

        WorktreeOutcome? end = outcome switch
        {
            CheckOutcome.Verifying => WorktreeOutcome.Done,
            CheckOutcome.Blocked => WorktreeOutcome.Blocked,
            CheckOutcome.Fenced => WorktreeOutcome.Cancelled,
            _ => null,
        };
        if (end is { } known) await _worktrees.CompleteAsync(worktree, known, CancellationToken.None);
    }

    private async Task<Leftovers?> KeepLeftoversAsync(AgentState a, string? workDir, string? card, RunRecord? lastRun, string deviceToken, string project, CancellationToken ct)
    {
        string? reason;
        lock (a.Gate)
        {
            reason = a.StopReason ?? lastRun?.Error ?? lastRun?.Result;
        }

        var left = await Task.Run(() => _leftovers.Keep(workDir, card, lastRun?.RunId, reason), ct);
        if (left is null) return null;
        if (left.Commit is not null)
        {
            _log.Write(LogKinds.Info, a.Handle, $"kept a stopped run's changes as WIP commit {left.Commit[..Math.Min(12, left.Commit.Length)]} on {left.Branch} ({left.Files.Count} file(s))");
            try
            {
                // CB-453: the card note also names the files that were left out as local config.
                var noted = left.SkippedNote() is { } skippedNote ? $"{reason}. {skippedNote}" : reason;
                await _api.ReportWipAsync(deviceToken, project, a.Handle, new WipReport(card, left.Commit, left.Branch!, left.Files, noted), ct);
            }
#pragma warning disable CA1031 // the card note is best effort: the prompt already names the commit
            catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
            {
                _log.Write(LogKinds.Info, a.Handle, $"could not note the WIP commit on the board: {e.Message}");
            }
        }
        else
        {
            _log.Write(LogKinds.Info, a.Handle, $"a stopped run left {left.Files.Count} uncommitted file(s), not committed: {left.Why}");
        }

        return left;
    }

    /// <summary>CB-497 (sop-v2/13 C1): true when a run printed nothing for a whole idle window.</summary>
    private static async Task<bool> WatchIdleAsync(Func<long> lastOutputTicks, Func<bool> waits, TimeSpan every, TimeProvider clock, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var seen = lastOutputTicks();
            try
            {
                await Task.Delay(every, clock, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            if (lastOutputTicks() == seen && !waits()) return true;
        }

        return false;
    }

    /// <summary>CB-497: the agent app of the last run, from the card's checkpoint (null when there is none).</summary>
    private static string? CheckpointCli(CurrentCard? card)
    {
        if (string.IsNullOrWhiteSpace(card?.Checkpoint)) return null;
        try
        {
            using var doc = JsonDocument.Parse(card.Checkpoint);
            return doc.RootElement.TryGetProperty("cli", out var cli) ? cli.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>CB-495: what this run has done so far, stored by the supervisor's heartbeat.</summary>
    private SupervisedCheckpoint CheckpointFor(string app, RunRecord run, string? workDir, RunUsage usage)
    {
        var dir = string.IsNullOrWhiteSpace(workDir) ? null : workDir;
        return new SupervisedCheckpoint(app, run.SessionId.ToString(),
            dir is null ? null : _workspace.Branch(dir),
            dir,
            dir is null ? null : _workspace.Probe(dir).Head,
            usage.ToolCalls ?? 0);
    }

    /// <summary>
    /// CB-3068: one run, which always ends here. A step before, during or after its turn that fails is only logged: without
    /// <see cref="FinishRunAsync"/> the agent stays running, keeps its slot and gets no other run until the client restarts.
    /// </summary>
    private async Task<RunRecord> RunAsync(AgentState a, RunRecord run, string app, string? workDir, string prompt, string project, DrivenCard? driven = null)
    {
        await Task.Yield();
        var usage = new RunUsage();
        try
        {
            await RunTurnAsync(a, run, app, workDir, prompt, project, driven, usage);
        }
#pragma warning disable CA1031 // whatever failed, the run has to end
        catch (Exception e)
#pragma warning restore CA1031
        {
            // The program's own end says how the run went; a run that never came that far failed with this error.
            if (run.ExitCode is null) run.Error ??= e.Message;
            _log.Write(LogKinds.Error, a.Handle, $"a step of the run failed, the run ends anyway: {e.Message}");
        }

        await FinishRunAsync(a, run, app, usage);
        return run;
    }

    /// <summary>The turn itself and, for a supervised card, the steps after it.</summary>
    private async Task RunTurnAsync(AgentState a, RunRecord run, string app, string? workDir, string prompt, string project, DrivenCard? driven, RunUsage usage)
    {
        var cfg = _config.Current;
        var maxRunMinutes = Limits.RunMinutesOn(cfg); // once: a run keeps the limit it started with
        // CB-670: the run's denied tools, read once from its work folder, let the Kilo parser read "I have no Bash tool"
        // as a permission denial (7.8.40 removes a denied tool instead of failing the call).
        usage.DeniedTools = string.IsNullOrWhiteSpace(workDir) ? null
            : (app == "opencode" ? OpenCodeCli.ContextFromProject(workDir) : KiloCli.ContextFromProject(workDir)).DeniedTools;
        // CB-680: a supervised attempt is one trace, and its traceparent goes to the child (sop-v2/09 §2).
        using var attempt = driven is not null ? _supervisorMetrics.BeginAttempt(project, driven.Key, driven.Fence) : null;
        // CB-496: the no-progress guard compares the commit before and after a supervised turn.
        var headBefore = driven is not null ? GitWorkspaceProbe.Head(workDir) : null;
        var taskToken = run.Card is not null ? _agentTokens.CurrentTaskToken(project, a.Handle, run.Card) : null;
        // CB-499 review: the supervisor (driven card), not the mere presence of a token, decides the board path.
        var supervised = driven is not null && cfg.ServerUri is not null;
        var token = supervised ? taskToken!.AccessToken : _localTokens.Issue(new AgentBinding(project, a.Handle, run.SessionId, run.RunId));
        var mcpUrl = supervised ? BoardMcpUrl(cfg.ServerUri!, project) : McpUrl;
        using var leaseCts = new CancellationTokenSource();
        Task? lease = null;
        var loopReg = _loops.Register(run.RunId, tool => StopRun(a, run.RunId, RunResults.Loop, LoopDetector.Reason(tool)));
        // CB-1969: all that belongs to the run, dropped at its one end below.
        _sessions.Register(
            new SessionEntry(run.RunId, supervised ? SessionKind.SupervisedClaim : SessionKind.Run, project, a.Handle, run.StartedAt, null),
            _ =>
            {
                // The token first: whatever fails after it, nobody can use the run any more.
                if (supervised)
                {
                    _agentTokens.EndTask(a.Handle, run.Card!);
                }
                else
                {
                    _localTokens.Revoke(token);
                }

                loopReg.Dispose();
                _mcpSessions?.End(run.RunId);
                return ValueTask.CompletedTask;
            });
        IAgentProcess? process = null;
        try
        {
            var adapter = _adapters.For(app);
            // CB-1298: for an app whose output shows every tool call, a run that prints none made none (0, not unknown), so a
            // silent nudge turn is blocked no_progress instead of being nudged on to max_nudges.
            if (adapter.CountsToolCalls) usage.ToolCalls ??= 0;
            if (adapter is TemplateAdapter { InvalidLimitPatterns.Count: > 0 } t)
            {
                // CB-435 review: a bad limitPatterns entry is skipped, and said, instead of failing every run.
                _log.Write(LogKinds.Error, a.Handle, $"adapters.{app}.limitPatterns: skipped invalid pattern(s): {string.Join(" | ", t.InvalidLimitPatterns)}");
            }

var readOnly = a.Card?.PlanRequired ?? false;
            Claude.ClaudeStartArgs? chosen = null;
            if (DefaultAdapters.NormalizeApp(app) == Claude.ClaudeOptions.App)
            {
                try
                {
                    chosen = WithOwnersRules(a.Handle, await ClaudeStartAsync(a.Handle, Claude.ClaudeStartKind.Run, ClaudeOptions.Program()).ConfigureAwait(false), workDir, write: true);
                }
                catch (InvalidOperationException e)
                {
                    run.Error = $"not started: {e.Message}";
                    lock (a.Gate)
                    {
                        a.LastStartFailed = true;
                        run.StartFailed = true;
                    }

                    throw;
                }
            }

            var spec = adapter.Build(new RunContext(a.Handle, project, a.Model, run.SessionId, run.FreshSession, prompt, workDir, token, mcpUrl,
                IsSupervised: supervised, ReadOnly: readOnly, CliSessionId: a.CliSessionId, TraceParent: attempt?.TraceParent, MaxRunMinutes: maxRunMinutes,
                Claude: chosen));
            // CB-1204: an agent with an ACP command takes the turn over ACP; when it can't be opened, the same wake runs the CLI.
            try
            {
                process = await StartAcpTurnAsync(a, workDir, prompt, token, mcpUrl, cfg, maxRunMinutes, run.FreshSession ? null : a.CliSessionId, chosen).ConfigureAwait(false);
                process ??= _runner.Start(spec with { Owner = new Acp.AcpProcessOwner(project, a.Handle, run.RunId) });
            }
            catch (Exception e)
            {
                run.Error = $"failed to start {spec.FileName}: {e.Message}";
                lock (a.Gate)
                {
                    a.LastStartFailed = true;
                    run.StartFailed = true; // CB-32: counted once, when the run ends
                }

                throw;
            }

            bool stoppedWhileStarting;
            lock (a.Gate)
            {
                a.Process = process;
                stoppedWhileStarting = a.StopResult is not null;
            }

            if (stoppedWhileStarting)
            {
                StopProcess(a, process); // CB-498: the same graceful stop
            }

            // CB-494: the supervisor renews its card's lease while the turn runs; a stale fence stops the run (no zombie).
            // CB-495: every beat also stores the checkpoint (cli, session, branch/worktree, last commit, tool calls).
            if (driven is not null)
            {
                lease = Driver.KeepLeaseAsync(project, a.Handle, driven,
                    () => CheckpointFor(app, run, workDir, usage),
                    reason => StopRun(a, run.RunId, RunResults.Killed, reason),
                    reason => StopRun(a, run.RunId, RunResults.Interrupted, reason), leaseCts.Token);
            }

            var tail = new Queue<string>();
            var claude = DefaultAdapters.NormalizeApp(app) == "claude-code";
            if (claude) ClaudeWork.RunStarts(a.Handle, workDir);
            var live = new OutputTail(); // CB-417: the console's Live sessions page shows the last lines while it runs
            a.Tail = live;
            // CB-516: a supervised run feeds the card; Add never blocks the reader.
            await using var feed = driven is null ? null : new RunFeedPublisher(_api, _deviceTokens.GetAsync, project, a.Handle, driven.Key, run.RunId, driven.Fence, _clock);
            var lastOutputTicks = _clock.GetUtcNow().UtcTicks;
            string? recorded = null;
            var reader = Task.Run(async () =>
            {
                await foreach (var line in process.Output.ReadAllAsync())
                {
                    Interlocked.Exchange(ref lastOutputTicks, _clock.GetUtcNow().UtcTicks);
                    adapter.ParseLine(line, usage, _clock.GetUtcNow());
                    ActivityChanged(a, process, usage.Activity, canTell: driven is null);
                    // CB-3635: at once, so Open window during the first run, or after a move, finds the runs' conversation.
                    if (usage.ClaudeConversation is { } conversation && conversation != recorded)
                    {
                        recorded = conversation;
                        lock (a.Gate)
                        {
                            if (a.RunId == run.RunId) RecordConversation(a, conversation);
                        }
                    }

                    while (usage.WorkOutcomes.TryDequeue(out var outcome))
                    {
                        // CB-2497: the next status check (4 s) tells the board; a refusal that doesn't stop the work is only logged.
                        if (!claude) continue;
                        var stops = ClaudeWork.Saw(a.Handle, workDir, outcome);
                        if (outcome.Refused)
                            _log.Write(LogKinds.Run, a.Handle, $"Claude Code refused {ClaudeWorkCheck.Describe(outcome)}: no rule allows it{(stops ? "; the board gives it no work until its rules change" : "")}");
                    }

                    // CB-1261: without the board's tools every board call fails and nothing is settled: stop now, not at the end.
                    if (usage.BoardToolsMissing is { } missing)
                    {
                        StopRun(a, run.RunId, RunResults.Error, $"{NoBoardToolsReason}: {missing}");
                    }

                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        live.Add(line);
                        feed?.Add(line, line.Contains("error", StringComparison.OrdinalIgnoreCase) ? "error" : "output");
                        // Keep the last lines so a failed run says why (not just "exit code 1").
                        lock (tail)
                        {
                            tail.Enqueue(line.Length > 300 ? line[..300] : line);
                            if (tail.Count > 5) tail.Dequeue();
                        }
                    }
                }
            });

            using var timeoutCts = new CancellationTokenSource();
            // CB-2351: the limit is on work: a run that only waits for its background command is not over time.
            var timeout = BackgroundWork.WorkedTooLongAsync(() => ActivityOf(a), TimeSpan.FromMinutes(maxRunMinutes), process.CloseInput, _clock, timeoutCts.Token);
            // CB-497 (sop-v2/13 C1): a supervised run that prints nothing for the idle timeout is *stalled*; a hang must
            // not sit until the time box. Hand-started runs keep their time box only.
            var idleEvery = TimeSpan.FromSeconds(Math.Max(1, cfg.IdleTimeoutSeconds));
            var watch = driven is null
                ? null
                : WatchIdleAsync(() => Volatile.Read(ref lastOutputTicks), () => ActivityOf(a).Waits, idleEvery, _clock, timeoutCts.Token);
            var pending = new List<Task> { process.Exit, timeout };
            if (watch is not null) pending.Add(watch);
            var first = await Task.WhenAny(pending);
            if (first == timeout)
            {
                StopRun(a, run.RunId, RunResults.Timeout, $"run exceeded {maxRunMinutes} min of work");
            }
            else if (first == watch && await watch)
            {
                StopRun(a, run.RunId, RunResults.Stalled, $"no output for {idleEvery.TotalSeconds:0}s");
            }

            await timeoutCts.CancelAsync();
            run.ExitCode = await process.Exit;
            if (process.ResultOverride is { } resultOverride) run.Result = resultOverride;
            if (process.ErrorOverride is { } errorOverride) run.Error ??= errorOverride;
            try
            {
                await reader;
            }
            catch (Exception e)
            {
                _log.Write(LogKinds.Error, a.Handle, $"output reader: {e.Message}");
            }

            if (run.ExitCode != 0)
            {
                lock (tail)
                {
                    if (tail.Count > 0) run.Error ??= $"exit code {run.ExitCode}: {string.Join(" | ", tail)}";
                }
            }
        }
        catch (Exception e)
        {
            run.Error ??= e.Message;
            run.Result = RunResults.Error;
        }
        finally
        {
            await _sessions.EndAsync(run.RunId, "run ended");
            await leaseCts.CancelAsync(); // before anything that can fail: a card without a run must not be kept (its check renews by itself, CB-3129)
            process?.Dispose();
            if (lease is not null) await lease;
        }

        // CB-494 / CB-512: classify provider errors first (RateLimited -> release 2 min, no nudge; UsageLimit/Auth -> trip breaker + release, no attempt).
        if (driven is not null)
        {
            string? stop;
            lock (a.Gate)
            {
                stop = a.StopResult;
            }

            var facts = new TurnFacts(stop == RunResults.Loop, usage.ToolCalls, headBefore, GitWorkspaceProbe.Head(workDir),
                run.ExitCode, stop == RunResults.Timeout, run.Error, Stalled: stop == RunResults.Stalled, Interrupted: stop == RunResults.Interrupted);
            // CB-497 (next to CB-512's classifier): a stalled run is RunResults.Stalled, its own cause; the idle watchdog
            // stopped it, so it is never released as a rate/usage/auth provider error whatever its tail says.
            var classified = facts.Stalled
                ? new ClassifiedError(RunErrorKind.None, null, "stalled")
                : ErrorClassifier.Classify(facts, usage, _clock.GetUtcNow());
            if (!facts.Stalled && classified.Kind is RunErrorKind.RateLimited or RunErrorKind.UsageLimit or RunErrorKind.Auth or RunErrorKind.PermissionDenied)
            {
                if (classified.Kind == RunErrorKind.RateLimited)
                {
                    await Driver.ReleaseForErrorAsync(project, a.Handle, driven, "rate_limited",
                        classified.RetryAt ?? _clock.GetUtcNow() + RestTimes.RateLimit, classified.Reason, CancellationToken.None);
                }
                else if (classified.Kind == RunErrorKind.PermissionDenied)
                {
                    // CB-670: the work folder's config denies a tool the card needs; release so a person can fix the
                    // config, without tripping the app's breaker (the CLI itself is fine).
                    await Driver.ReleaseForErrorAsync(project, a.Handle, driven, "permission_denied", null, classified.Reason, CancellationToken.None);
                }
                else
                {
                    var until = classified.RetryAt ?? _clock.GetUtcNow() + (classified.Kind == RunErrorKind.Auth ? RestTimes.SignIn : RestTimes.UsageLimit);
                    if (classified.Kind == RunErrorKind.Auth) _alertEvents.AuthFailed();
                    var kind = classified.Kind == RunErrorKind.Auth ? "auth" : "usage_limit";
                    if (classified.Kind == RunErrorKind.Auth)
                    {
                        _signInTrips[DefaultAdapters.NormalizeApp(app)] = (project, a.Handle);
                        _slots.PauseForSignIn(app, until);
                    }
                    else
                    {
                        _slots.Pause(app, until, AccountOf(a));
                    }

                    await Driver.TripBreakerAsync(project, a.Handle, app, kind, until, classified.Reason, CancellationToken.None);
                    await Driver.ReleaseForErrorAsync(project, a.Handle, driven, kind, null, classified.Reason, CancellationToken.None);
                }

                WorktreeSpec? releasedWt;
                lock (a.Gate)
                {
                    a.NudgePrompt = null;
                    a.Card = null;
                    releasedWt = a.ActiveWorktree;
                    a.ActiveWorktree = null;
                }
                if (releasedWt is not null && _worktrees is not null)
                {
                    await _worktrees.CompleteAsync(releasedWt, WorktreeOutcome.Cancelled, CancellationToken.None);
                }
            }
            else
            {
                var afterTurn = await Driver.AfterTurnAsync(project, a.Handle, driven, CancellationToken.None);
                if (afterTurn == AfterTurn.Fenced)
                {
                    WorktreeSpec? fencedWt;
                    lock (a.Gate)
                    {
                        a.Card = null;
                        fencedWt = a.ActiveWorktree;
                        a.ActiveWorktree = null;
                    }
                    if (fencedWt is not null && _worktrees is not null)
                    {
                        await _worktrees.CompleteAsync(fencedWt, WorktreeOutcome.Cancelled, CancellationToken.None);
                    }
                }
                else if (afterTurn == AfterTurn.Failed)
                {
                    WorktreeSpec? failedWt;
                    lock (a.Gate)
                    {
                        failedWt = a.ActiveWorktree;
                        if (run.Result != RunResults.Ok) a.ActiveWorktree = null;
                    }
                    if (failedWt is not null && _worktrees is not null && run.Result != RunResults.Ok)
                    {
                        await _worktrees.CompleteAsync(failedWt, WorktreeOutcome.Failed, CancellationToken.None);
                    }
                }
                else if (afterTurn == AfterTurn.Checking)
                {
                    // CB-496 (sop-v2/04 §6.2): the check step: trust only a same-fence ack; no ack is a nudge, within the bounds.
                    var check = await Driver.CheckAsync(project, a.Handle, driven, facts, CancellationToken.None, workDir);
                    // CB-680: nudges and blocks by reason (sop-v2/09 §1).
                    if (check.Outcome == CheckOutcome.Nudged)
                    {
                        _supervisorMetrics.Nudged(project, app, "no_ack");
                    }
                    else if (check.Outcome == CheckOutcome.Blocked)
                    {
                        _supervisorMetrics.CardBlocked(project, app, BlockReasonOf(check.Reason));
                    }

                    lock (a.Gate)
                    {
                        a.NudgePrompt = check.Outcome == CheckOutcome.Nudged ? check.NudgePrompt : null;
                        if (check.Outcome is CheckOutcome.Blocked or CheckOutcome.Fenced) a.Card = null;
                    }

                    await SettleWorktreeAsync(a, check.Outcome);
                }
            }
        }
    }

    /// <summary>CB-680: the meter's block reason from the board note ("max_nudges: ..." -> "max_nudges").</summary>
    private static string BlockReasonOf(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return "agent";
        }

        var cut = note.IndexOfAny([':', ' ']);
        return cut > 0 ? note[..cut] : note;
    }

    private async Task FinishRunAsync(AgentState a, RunRecord run, string app, RunUsage usage)
    {
        var end = _clock.GetUtcNow();
        string? stopResult;
        string? stopReason;
        TimeSpan duration;
        bool fastFailure;
        DateTimeOffset? backoffUntil = null;
        bool pending;
        LostBackground? lost = null;
        DateTimeOffset? diedRetryAt = null;
        DateTimeOffset? unseenRetryAt = null;
        IReadOnlyList<long>? gaveUpOn = null;
        bool conversationGone;
        // One locked step: a save in between sees either the running run or the ended run with its resume flags.
        lock (a.Gate)
        {
            stopResult = a.StopResult;
            stopReason = a.StopReason;
            run.EndedAt = end;
            run.ContextTokens = usage.ContextTokens;
            run.TokensIn = usage.TokensIn;
            run.TokensOut = usage.TokensOut;
            // CB-2624: Claude Code and ACP report the session's cost so far; the run, its note and the metrics get this run's part.
            (usage.CostUsd, a.SessionCost) = SessionCost.OfRun(usage, run, a.SessionCost, a.Runs);
            usage.CostIsSessionTotal = false;
            run.CostUsd = usage.CostUsd;
            run.PaidByUse = usage.PaidByUse;
            run.TranscriptPath = usage.TranscriptPath;
            run.LoopDetected = stopResult == RunResults.Loop;
            run.Result = stopResult ?? run.Result ?? (run.ExitCode == 0 ? RunResults.Ok : RunResults.Error);
            // CB-670 review: only a run that answered "I do not have that tool" without doing anything is a denial; a healthy
            // turn that mentions a denied rule (and may have progressed) stays Ok.
            // CB-504: a denial the app reported itself (Antigravity's soft deny exits 0) fails the run whatever else it did.
            if (usage.PermissionDenied && run.Result == RunResults.Ok
                && (usage.DenialReported || ((usage.ToolCalls ?? 0) == 0 && usage.Commits.Count == 0)))
            {
                run.Result = RunResults.Error;
                run.Error ??= usage.DenialReported
                    ? $"permission denied: {app} refused {usage.DeniedTool ?? "a tool"} (allow it in the app's settings)"
                    : $"permission denied: the run's config denies {usage.DeniedTool ?? "a tool"}";
            }

            run.Summary = RunSummaryBuilder.Build(run.Result, usage);
            // CB-2304 part 5: a run that was refused commands says which, so the board and the sponsor see it.
            if (usage.RefusedCommands.Count > 0)
            {
                run.Summary = $"{run.Summary} {PermissionDenialReport.Describe(usage.RefusedCommands)}. Allow them in the agent's command rules to let it run them.";
            }

            // CB-434: a run that ended well was not stopped by a usage limit, whatever its text said (a text-parser app's
            // own prose can mention "usage limit"); only a failed run can report one.
            if (usage.LimitHit && run.Result == RunResults.Ok)
            {
                usage.LimitHit = false;
                usage.LimitUntil = null;
                _log.Write(LogKinds.Info, a.Handle, "a usage-limit phrase in the output of a successful run was ignored");
            }

            if (stopReason is not null)
            {
                run.Error = stopReason;
            }
            else if (run.Result == RunResults.Error && run.Error is null)
            {
                run.Error = usage.LimitHit ? "usage limit reached" : $"exit code {run.ExitCode}";
            }

            // CB-2483: the app is not signed in: say so in our own words, the app's may name an account. A run the client
            // stopped says nothing about the sign-in.
            if (stopResult is null)
            {
                a.SignedOutReason = usage.SignedOut && run.Result == RunResults.Error ? SignInFailure.Reason(app) : null;
                run.Error = a.SignedOutReason ?? run.Error;
            }

            // CB-3497: the conversation to continue does not exist, so another try can't find it either.
            conversationGone = usage.ConversationMissing && usage.ClaudeConversation is null && !run.FreshSession
                               && stopResult is null && run.Result == RunResults.Error;
            if (conversationGone)
            {
                run.Error = $"{SessionContinuity.ConversationGone}: the next run starts a new one";
                a.NewConversationBecause = SessionContinuity.ConversationGone;
            }

            duration = end - run.StartedAt;
            // CB-1261: a run without the board's tools always backs off, however long it took to say so.
            fastFailure = run.Result is RunResults.Error or RunResults.Loop && (duration < FastFailure || usage.BoardToolsMissing is not null) && !usage.LimitHit && !conversationGone;

            if (!string.IsNullOrWhiteSpace(usage.ExternalSessionId))
            {
                RecordConversation(a, usage.ExternalSessionId);
            }

            if (usage.ContextTokens is not null || usage.ContextCompacted)
            {
                a.LastContextTokens = usage.ContextTokens; // CB-2645: unknown after a compaction, so size starts nothing fresh
            }

            if (!string.IsNullOrWhiteSpace(usage.LastText))
            {
                a.LastProgressNote = usage.LastText.Length > 1200 ? usage.LastText[^1200..] : usage.LastText;
            }

            // CB-3424: a new session whose program never started has no conversation; a continued one still has its own.
            a.SessionNeverBegan = run.FreshSession && a.Process is null;

            // CB-32: a continued run that failed fast without the app reporting any session output did not resume; the
            // first is retried in the same session, the second starts fresh (SOP 12).
            if (run.StartFailed || (!run.FreshSession && stopResult is null && fastFailure && usage.ContextTokens is null
                && string.IsNullOrWhiteSpace(usage.ExternalSessionId) && (usage.ToolCalls ?? 0) == 0))
            {
                a.StartFailures++;
                _log.Write(LogKinds.Wake, a.Handle, $"the session did not start ({a.StartFailures} in a row): {run.Error}");
            }
            else if (run.Result == RunResults.Ok)
            {
                a.StartFailures = 0;
            }

            if (run.Result == RunResults.Ok)
            {
                a.LastRunFingerprint = run.UnreadFingerprint;
                a.BackoffLevel = 0;
                a.BackoffUntil = null;
                a.BoardToolsReported = false;
            }
            else if (fastFailure)
            {
                a.BackoffLevel++;
                var minutes = Math.Min(Math.Pow(2, a.BackoffLevel - 1), MaxBackoff.TotalMinutes);
                a.BackoffUntil = backoffUntil = end.AddMinutes(minutes);
            }

            if (run.Result is RunResults.Loop or RunResults.Timeout)
            {
                a.StuckReason = run.Result == RunResults.Loop ? "loop detected" : "run over the time limit";
            }

            if (usage.LimitHit)
            {
                a.FoundLimit(usage.LimitUntil);
            }

            // CB-498: a run the client stopped resumes in its session only when the app is verified to resume after a stop
            // (CB-485); any other starts fresh at the next wake (the fallback: the work on the branch carries on).
            if (stopResult is not null && !DefaultAdapters.ResumesAfterStop(_config.Current, ProviderOf(a)))
            {
                a.ForceFresh = true;
            }

            if (stopReason == InterruptedReason)
            {
                a.ResumeInterrupted = true;
                a.InterruptedCard = run.Card;
                a.InterruptedMessages = [.. a.RunMessages];
            }

            // CB-3801: the program ended by itself with an error, in the middle of its work. The board gives a claimed message
            // out only once, so without this nothing would go on until the next message comes. A supervised card has its own
            // check after each turn; a usage limit, a missing sign-in and a refused tool are not solved by another try. A program
            // that never started did not die (CB-3424), unless it was to go on with a run that did: that work must not be lost.
            if (run.Result == RunResults.Ok)
            {
                a.DiedRuns = 0;
            }
            // CB-1259: a run without the board's tools did none of its work. The board gave its messages out already, so the next
            // try after the pause takes them, and the card, again; there is no last try, for the pauses grow (up to MaxBackoff).
            // A supervised card has its own check after each turn.
            else if (EndedWithoutBoardTools(run) && !usage.LimitHit
                     && (a.RunMessages.Count > 0 || (run.Card is not null && !Driver.IsSupervised(a.Handle))))
            {
                a.ResumeInterrupted = true;
                a.InterruptedCard = Driver.IsSupervised(a.Handle) ? null : run.Card;
                a.InterruptedMessages = [.. a.RunMessages];
            }
            // CB-3497: the run never reached the agent, so what it was given was not delivered: the next one gets it again. After a
            // missing conversation that is at once, in a new one; after a program that can't be started it follows the back-off.
            else if (stopResult is null && run.Result == RunResults.Error && !usage.LimitHit
                     && (conversationGone || (a.Process is null && a.DiedRuns == 0 && a.RunMessages.Count > 0)))
            {
                a.ResumeInterrupted = true;
                a.InterruptedUnseen = true;
                a.InterruptedCard = Driver.IsSupervised(a.Handle) ? null : run.Card;
                a.InterruptedMessages = [.. a.RunMessages];
                if (!conversationGone && backoffUntil is null) unseenRetryAt = end + DiedRetryPause;
            }
            else if (stopResult is null && run.Result == RunResults.Error && !usage.LimitHit && a.SignedOutReason is null
                     && !usage.PermissionDenied && !Driver.IsSupervised(a.Handle)
                     && (a.Process is not null || a.DiedRuns > 0) && (a.RunMessages.Count > 0 || run.Card is not null))
            {
                if (++a.DiedRuns <= MaxDiedRetries)
                {
                    a.ResumeInterrupted = true;
                    a.InterruptedCard = run.Card;
                    a.InterruptedMessages = [.. a.RunMessages];
                    diedRetryAt = backoffUntil ?? end + DiedRetryPause;
                }
                else
                {
                    gaveUpOn = [.. a.RunMessages];
                    a.DiedRuns = 0; // the next message gets its own tries
                    a.StuckReason = $"its program ended with an error {MaxDiedRetries + 1} times in a row";
                }
            }

            // CB-2351: what the agent had in the background ended with a run the client stopped: the next prompt and the card say so.
            if (stopResult is not null && a.Activity.Background.Count > 0)
            {
                a.LostBackground = lost = new LostBackground(a.Activity.Background, stopReason ?? stopResult);
            }

            a.Activity = RunActivity.None;
            Interlocked.Increment(ref _reporting); // CB-1354: before the run stops counting as running, so a stop sees one or the other
            a.Running = false;
            ReleaseSlot(a);
            if (usage.LimitHit && usage.LimitUntil is { } pauseUntil)
            {
                // CB-342: one subscription per machine: the app pauses for every agent here that spends it (CB-3187), in every project.
                _slots.Pause(ProviderOf(a), pauseUntil, AccountOf(a));
            }

            a.RunTask = null;
            a.Process = null;
            a.RunId = null;
            a.StopResult = null;
            a.StopReason = null;
            pending = a.PendingWake;
            a.PendingWake = false;
        }

        _log.Write(
            run.Result == RunResults.Ok ? LogKinds.Run : run.Result is RunResults.Loop ? LogKinds.Loop : run.Result is RunResults.Timeout ? LogKinds.Timeout : LogKinds.Error,
            a.Handle,
            $"run ended: {run.Result} after {duration.TotalSeconds:0}s" + (run.Error is null ? "" : $" — {run.Error}"));
        if (_metrics is { } m)
        {
            m.Record(Hosting.MetricSeries.Runs, a.Handle, duration.TotalSeconds);
            if (run.Result != RunResults.Ok) m.Record(Hosting.MetricSeries.RunErrors, a.Handle);
            if (run.TokensIn is { } tin) m.Record(Hosting.MetricSeries.TokensIn, a.Handle, tin);
            if (run.TokensOut is { } tout) m.Record(Hosting.MetricSeries.TokensOut, a.Handle, tout);
        }

        // CB-680 (sop-v2/09 §1): the run's duration, outcome, tokens and cost per project and app.
        _supervisorMetrics.RunEnded(_config.Current.Project ?? Hosting.SupervisorMetrics.Machine, app, run.Result ?? RunResults.Error,
            duration.TotalSeconds, run.TokensIn ?? 0, run.TokensOut ?? 0, run.CostUsd);
        if (backoffUntil is not null)
        {
            _log.Write(LogKinds.Backoff, a.Handle, $"fast failure: next try not before {backoffUntil:HH:mm:ss} UTC (level {a.BackoffLevel})");
            if (!_stopping)
            {
                ScheduleWake(a, backoffUntil.Value, "back-off over");
            }
        }

        if (diedRetryAt is { } retryAt)
        {
            _log.Write(LogKinds.Wake, a.Handle, $"the program ended in the middle of its work: it is started again at {retryAt:HH:mm:ss} UTC");
            if (!_stopping && backoffUntil is null)
            {
                ScheduleWake(a, retryAt, "the last run died");
            }
        }

        if (unseenRetryAt is { } startAgainAt && !_stopping)
        {
            ScheduleWake(a, startAgainAt, "the last run could not start");
        }

        // CB-3130: the wake that waited for this run starts whatever happens to its reports.
        try
        {
            await ReportEndAsync(a, run, app, usage, gaveUpOn, lost, backoffUntil);
        }
        finally
        {
            Console?.OnWakeEnded(a.Handle);
            if ((pending || conversationGone) && !_stopping)
            {
                _ = WakeAsync(a.Handle, conversationGone ? "the last conversation is gone" : "push during run");
            }
        }
    }

    /// <summary>Everything the board hears about a run that ended; what it does not take is sent again in the background.</summary>
    private async Task ReportEndAsync(AgentState a, RunRecord run, string app, RunUsage usage, IReadOnlyList<long>? gaveUpOn, LostBackground? lost,
        DateTimeOffset? backoffUntil)
    {
        await SaveAndReportAsync(run);
        if (gaveUpOn is not null)
        {
            await ReportDiedRunsAsync(a, run, gaveUpOn);
        }

        if (lost is not null && run.Card is { } lostCard)
        {
            Task SendNoteAsync() => SendCardNoteAsync(a.Handle, lostCard, lost.CardNote());
            if (!await TrySendAsync(a.Handle, "card note", SendNoteAsync))
            {
                QueueReportRetry(new PendingReport(a.Handle, "card note", SendNoteAsync, null));
            }
        }

        if (usage.BoardToolsMissing is { } noTools)
        {
            await ReportNoBoardToolsAsync(a, app, noTools, backoffUntil);
        }

        if (usage.LimitHit)
        {
            _log.Write(LogKinds.Limit, a.Handle, $"usage limit until {usage.LimitUntil:u} ({usage.LimitWindow})");
            var limit = new LimitReport(usage.LimitUntil!.Value, usage.LimitWindow);
            Task SendLimitAsync()
            {
                return SendLimitReportAsync(a.Handle, limit);
            }

            if (!await TrySendAsync(a.Handle, "limit report", SendLimitAsync))
            {
                QueueReportRetry(new PendingReport(a.Handle, "limit report", SendLimitAsync, null));
            }
        }
    }

    /// <summary>CB-1713: the console session manager attached to this host.</summary>
    public ConsoleSessionManager? Console { get; private set; }

    public void AttachConsole(ConsoleSessionManager console) => Console = console;

    /// <summary>CB-3949: answers a wake turn's requests for commands that only read; null: the board is always asked.</summary>
    public ReadingCommands? Reading { get; set; }

    public string? AppOf(string handle) => _agents.TryGetValue(handle, out var a) ? a.App : null;

    public bool IsWakeRunning(string handle) => _agents.TryGetValue(handle, out var a) && (a.Running || a.Waking);

    public bool HasPendingWake(string handle) => _agents.TryGetValue(handle, out var a) && a.PendingWake;

    public void NotifyConsoleTurnEnded(string handle)
    {
        if (!_agents.TryGetValue(handle, out var a)) return;
        var pending = false;
        lock (a.Gate)
        {
            if (a.PendingWake)
            {
                pending = true;
                a.PendingWake = false;
            }
        }

        if (pending && !_stopping) _ = WakeAsync(handle, "console turn ended");
    }

    // ───────────────────────── controls ─────────────────────────

    public bool Pause(string handle)
    {
        var ok = Update(handle, a => a.LocalPaused = true, "paused");
        if (ok)
        {
            // CB-644: nothing to resume while paused; the resume wake starts a new watcher.
            SessionPusher?.StopWatch(handle);
            EndWaitingRun(_agents[handle], "paused on this device");
        }

        return ok;
    }

    /// <summary>
    /// CB-2351: a pause ends a run that only waits for a background command: nothing else would tell it. A run in the middle
    /// of a turn is told by its next board call and ends its turn itself, with its work committed.
    /// </summary>
    private void EndWaitingRun(AgentState a, string reason)
    {
        Guid? waiting;
        lock (a.Gate)
        {
            waiting = a.Running && a.Activity.Waits ? a.RunId : null;
        }

        if (waiting is { } run) StopRun(a, run, RunResults.Killed, reason);
    }

    private static RunActivity ActivityOf(AgentState a)
    {
        lock (a.Gate)
        {
            return a.Activity;
        }
    }

    /// <summary>CB-2351: follows what the run is doing after each output line (see <see cref="RunActivity"/>).</summary>
    private void ActivityChanged(AgentState a, IAgentProcess process, RunActivity activity, bool canTell)
    {
        RunActivity before;
        bool tell;
        lock (a.Gate)
        {
            before = a.Activity;
            if (ReferenceEquals(before, activity) || (before.TurnEnded == activity.TurnEnded && before.Background.SequenceEqual(activity.Background))) return;
            a.Activity = activity;
            a.TellsMessages = canTell;
            tell = activity.Waits && a.PendingWake;
        }

        if (activity.Waits && !before.Waits)
        {
            _log.Write(LogKinds.Run, a.Handle, $"the turn ended; the run waits for: {string.Join("; ", activity.Background)}");
        }

        if (!before.Background.SequenceEqual(activity.Background)) Save(); // a client that is killed can say after its start what was lost
        if (activity.TurnEnded && !before.TurnEnded && activity.Background.Count == 0)
        {
            process.CloseInput(); // done: the app ends, and a noted wake starts the next run
        }
        else if (tell)
        {
            _ = TellWaitingRunAsync(a);
        }
    }

    /// <summary>
    /// CB-2351: hands the board's open messages to a run that only waits for a background command; the command goes on. The
    /// wake stays noted, so whatever is still open when the run ends starts the next one as before. When the board is stopped
    /// or paused the run is ended instead.
    /// </summary>
    private async Task TellWaitingRunAsync(AgentState a)
    {
        lock (a.Gate)
        {
            a.TellAgain = true;
            if (a.Telling || !a.TellsMessages) return;
            a.Telling = true;
        }

        while (true)
        {
            Guid run;
            lock (a.Gate)
            {
                if (!a.TellAgain || !a.Running || !a.Activity.Waits || a.StopResult is not null || a.RunId is not { } id)
                {
                    a.Telling = false;
                    return;
                }

                a.TellAgain = false;
                run = id;
            }

            try
            {
                var open = await OpenWorkAsync(a.Handle, CancellationToken.None).ConfigureAwait(false);
                if (open is null) continue;
                if (open.Stop || open.Paused)
                {
                    StopRun(a, run, RunResults.Killed, "the board is paused");
                    continue;
                }

                bool sent;
                lock (a.Gate)
                {
                    if (a.RunId != run || !a.Activity.Waits || a.StopResult is not null || a.ToldFingerprint == open.Fingerprint) continue;
                    sent = a.Process?.TrySend(TemplateAdapter.ClaudeMessage(WakePrompt.Build(open))) == true;
                    if (sent) a.ToldFingerprint = open.Fingerprint;
                }

                _log.Write(LogKinds.Wake, a.Handle, sent
                    ? $"{open.Count} open item(s) handed to the waiting run; its background command goes on"
                    : $"{open.Count} open item(s) not handed to the waiting run: it takes no more input. It reads them when its background command ends");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.Write(LogKinds.Error, a.Handle, $"could not hand the messages to the waiting run (it reads them when its command ends): {e.Message}");
            }
        }
    }

    public bool Resume(string handle)
    {
        var ok = Update(handle, a =>
        {
            a.LocalPaused = false;
            a.ServerPaused = false;
        }, "resumed");
        if (ok)
        {
            _ = WakeAsync(handle, "resumed");
        }

        return ok;
    }

    /// <summary>CB-1145: the agent's headless conversation (the app's session id) and the folder it was made in, or null.</summary>
    public (string Id, string? Dir)? HeadlessConversation(string handle)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return null;
        }

        lock (a.Gate)
        {
            return a.CliSessionId is { Length: > 0 } id ? (id, a.CliSessionDir) : null;
        }
    }

    /// <summary>CB-1145: paused on this device (Pause, or the console's toggle); the server's pause is apart.</summary>
    public bool IsLocallyPaused(string handle) => _agents.TryGetValue(handle, out var a) && a.LocalPaused;

    /// <summary>
    /// CB-1145: ends the client's own (headless) run of the agent, recorded as taken over, so a window can attach on the
    /// conversation; waits up to <paramref name="wait"/> for it to end. True when no headless run is going (any more).
    /// </summary>
    public async Task<bool> EndHeadlessRunAsync(string handle, string reason, TimeSpan wait, CancellationToken ct = default)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return true;
        }

        var reads = Math.Max(1, (int)(wait.TotalMilliseconds / 100));
        Guid? own = null;
        for (var i = 0; ; i++)
        {
            lock (a.Gate)
            {
                own = a.Running && a.RunId is { } id && !_attached.ContainsKey(id) ? id : null;
                // CB-3635: a wake that is still starting has no run yet, but no session can attach meanwhile (AttachAsync).
                if (a.Running || !a.Waking) break;
            }

            if (i >= reads) return false;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        if (own is not { } stop)
        {
            return true;
        }

        StopRun(a, stop, RunResults.TakenOver, reason);
        for (var i = 0; i < reads && IsRunGoing(a, stop); i++)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return !IsRunGoing(a, stop);
    }

    /// <summary>CB-2309: how long a take over from the console waits for the run to end (tests shorten it).</summary>
    public TimeSpan TakeOverWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public async Task<RunTakeover> TakeOverRunAsync(string handle, string reason, CancellationToken ct = default)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return RunTakeover.NoRun;
        }

        // A wake that is still claiming its work has no run yet: wait until it has one, or ends without one.
        for (var i = 0; i < Math.Max(1, (int)(TakeOverWait.TotalMilliseconds / 100)); i++)
        {
            lock (a.Gate)
            {
                if (a.Running || !a.Waking)
                {
                    break;
                }
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        lock (a.Gate)
        {
            if (!a.Running)
            {
                return a.Waking ? RunTakeover.Stopping : RunTakeover.NoRun;
            }

            // HandStarted is on the run from its first moment; the attachment is registered just after it.
            if (HandStartedLocked(a) || a.Runs.Exists(r => r.RunId == a.RunId && r.HandStarted))
            {
                return RunTakeover.AttachedByHand;
            }
        }

        return await EndHeadlessRunAsync(handle, reason, TakeOverWait, ct).ConfigureAwait(false) ? RunTakeover.Stopped : RunTakeover.Stopping;
    }

    /// <summary>CB-1145: lifts the device pause Open window set; wakes the agent when asked (the window did not attach).</summary>
    public bool Unpause(string handle, bool wake)
    {
        var ok = Update(handle, a => a.LocalPaused = false, "resumed after Open window");
        if (ok && wake)
        {
            _ = WakeAsync(handle, "Open window did not attach");
        }

        return ok;
    }

    public bool RequestFreshSession(string handle) => Update(handle, a => a.ForceFresh = true, "next wake starts a fresh session");

    /// <summary>CB-3489: what Fresh session does. An open console takes the wakes and keeps its conversation, so it says that.</summary>
    public string FreshSessionResult(string handle) => Console?.IsOpen(handle) == true
        ? "a console is open and keeps its conversation; close it first, then the next wake starts a fresh one"
        : "fresh session on the next wake";

    /// <summary>Cuts the agent's current session off now: local tokens and cached agent JWTs are dropped, the run is killed.</summary>
    public bool RevokeToken(string handle, string why = "its token was revoked on this computer")
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return false;
        }

        var n = _localTokens.RevokeAgent(handle);
        _agentTokens.Revoke(handle);
        Guid? attached;
        lock (a.Gate)
        {
            attached = a.RunId is { } id && _attached.ContainsKey(id) ? id : null;
            a.ForceFresh = true;
        }

        if (attached is { } runId)
        {
            // CB-86: a hand-started run has no local process to kill. Release its attachment and record the run as
            // killed, so the agent is not left "working" and a new session can attach.
            _ = DetachRevokedAsync(runId, "agent token revoked");
        }
        else
        {
            Stop(a, RunResults.Killed, "agent token revoked");
        }

        ForgetAttached(handle);
        Console?.ReportBoardRevoked(handle, why); // CB-3489: an open console says so now, not only at the agent's next call
        _log.Write(LogKinds.Info, handle, $"agent token revoked ({n} local token(s))");
        return true;
    }

    /// <summary>CB-86: releases a revoked hand-started run without letting a failed board report escape.</summary>
    private async Task DetachRevokedAsync(Guid runId, string reason)
    {
        try
        {
            await DetachAsync(runId, RevokedExitCode, RunResults.Killed, reason).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // the attachment is already released; a failed report must not crash the host
        catch (Exception e)
#pragma warning restore CA1031
        {
            _log.Write(LogKinds.Error, null, $"revoked attached run {runId} was released but its end could not be reported: {e.Message}");
        }
    }

    public void HandleControl(PushEvent e)
    {
        var kind = e.Kind;
        var target = e.ParticipantId is { } pid ? FindByParticipant(pid) : null;
        switch (kind)
        {
            case "pause" when target is not null:
                lock (target.Gate)
                {
                    target.ServerPaused = true;
                }

                _log.Write(LogKinds.Push, target.Handle, "paused by the board");
                SessionPusher?.StopWatch(target.Handle); // CB-644: no resume prompts while paused
                EndWaitingRun(target, "paused by the board");
                Save();
                break;
            case "resume" when target is not null:
                lock (target.Gate)
                {
                    target.ServerPaused = false;
                }

                _log.Write(LogKinds.Push, target.Handle, "resumed by the board");
                _ = WakeAsync(target.Handle, "resumed by the board");
                break;
            case "revoke-agent" when target is not null:
                // The board sends the same for a revoke, a retirement and a move to another computer.
                RevokeToken(target.Handle, "the board ended its access (revoked, retired or moved to another computer)");
                break;
            case "revoke-device":
                StopAll("device revoked");
                break;
            case "settings":
                // CB-727: the agent's run settings changed on the board: read the agent list now instead of at the next sync.
                _log.Write(LogKinds.Push, target?.Handle, "run settings changed on the board");
                SettingsChanged?.Invoke();
                break;
            default:
                _log.Write(LogKinds.Push, target?.Handle, $"control {kind}");
                break;
        }
    }

    public void StopAll(string reason)
    {
        SessionPusher?.StopWatches();
        foreach (var a in _agents.Values)
        {
            Stop(a, RunResults.Killed, reason);
            a.WakeTimer?.Dispose();
        }

        _localTokens.RevokeAll();
        ForgetAttached(null);
        foreach (var a in _agents.Keys)
        {
            _agentTokens.Revoke(a);
        }

        _log.Write(LogKinds.Error, null, $"all agents stopped: {reason}");
    }

    /// <summary>CB-582: stop the agent's current run from the console (the CB-498 graceful path: polite stop, terminate, kill).</summary>
    public bool StopAgent(string handle, bool kill)
    {
        if (!_agents.TryGetValue(handle, out var a)) return false;
        Stop(a, RunResults.Killed, kill ? "killed from the console" : "stopped from the console", immediate: kill);
        return true;
    }

    /// <summary>CB-582: interrupt the current turn (it ends gracefully as *interrupted*) and start the next turn with the operator's message, after those that wait already.</summary>
    public bool Interrupt(string handle, string message)
    {
        if (!_agents.TryGetValue(handle, out var a)) return false;
        if (string.IsNullOrWhiteSpace(message)) return false;
        lock (a.Gate)
        {
            a.OperatorNotes = [.. a.OperatorNotes, message.Trim()];
        }

        Stop(a, RunResults.Interrupted, "interrupted from the console; the next turn starts with the operator's message");
        return true;
    }

    /// <summary>
    /// CB-582: the operator's message waits for the agent's next turn. CB-4169: for every agent: neither this computer nor the
    /// agent itself may post it to the agent's inbox (a computer has no right to any board tool, an agent can't write to itself).
    /// </summary>
    public bool SendMessage(string handle, string message)
    {
        if (!_agents.TryGetValue(handle, out var a) || string.IsNullOrWhiteSpace(message)) return false;
        lock (a.Gate)
        {
            a.OperatorNotes = [.. a.OperatorNotes, message.Trim()];
        }

        _log.Write(LogKinds.Info, handle, "operator message queued for the next turn");
        return true;
    }

    /// <summary>
    /// CB-721 slice 2: asks a connected agent how to run an agent this client cannot start. The ask goes to the
    /// scrum-master role (the monitor), else the PM, else a person (<see cref="AgentStartAsk.PickRecipient"/>), with what was
    /// tried, the exact error and this machine. It goes out as the agent it is about (CB-4169, as CB-1259's report). Returns
    /// whether the ask was posted (CB-721 rework round 3: a post whose answer carries no message number is still
    /// posted); the ask time, number and recipient are kept on the agent, for the one-ask-per-hour guard and the reply check.
    /// Best effort: a failed post is logged, never thrown.
    /// </summary>
    public async Task<bool> AskForRunRecipeAsync(string handle, string tried, string error, string expectedCommand,
        CancellationToken ct = default)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return false;
        }

        // CB-721 rework round 3: the recipient comes from the board's list of the project's agents (every device),
        // not from the agents homed here, which rarely hold scrum_master.
        var recipient = AgentStartAsk.PickRecipient(await ReadBoardParticipantsAsync(handle, ct).ConfigureAwait(false) ?? [], handle);
        var (title, body) = AgentStartAsk.BuildAsk(handle, Environment.MachineName, tried, error, expectedCommand);
        try
        {
            var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
            var result = await _api.CallToolAsync(token, _config.Current.Project!, "board_post",
                new { to = recipient, title, body, priority = "normal" }, ct).ConfigureAwait(false);
            var number = AgentStartAsk.TryParseMessageNumber(result);
            lock (a.Gate)
            {
                a.FallbackAskedAt = _clock.GetUtcNow();
                a.FallbackAskMessage = number;
                // CB-721 rework round 2: remember which role the ask went to, so a reply is only trusted
                // from a holder of that role, a project manager, or a person. None when it went to people (CB-4169).
                a.FallbackAskRecipient = recipient.StartsWith("role:", StringComparison.Ordinal) ? recipient["role:".Length..] : null;
            }

            _log.Write(LogKinds.Info, handle,
                number is null
                    ? $"asked {recipient} how to run it (the board's answer carried no message number, so replies cannot be checked)"
                    : $"asked {recipient} how to run it (message #{number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle, $"asking the board how to run it failed: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// CB-721 rework round 3: the project's participants as the board lists them (the <c>agents</c> tool): every
    /// agent of every device and every person, with kind and roles. Null when the read fails, so a caller that
    /// decides trust from it trusts no one. Read as the agent <paramref name="handle"/> (CB-4169).
    /// </summary>
    public async Task<IReadOnlyList<AgentStartAsk.BoardParticipant>?> ReadBoardParticipantsAsync(string handle,
        CancellationToken ct = default)
    {
        try
        {
            var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
            var text = await _api.CallToolAsync(token, _config.Current.Project!, "agents", new { }, ct).ConfigureAwait(false);
            return AgentStartAsk.ParseParticipants(text);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) // CB-3130: a time-out is a failed read
        {
            _log.Write(LogKinds.Error, handle, $"reading the project's agents from the board failed: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// CB-3801: the program died again and again: the client stops trying and says so. The board hands the messages on (a
    /// "stuck" run); a card in progress gets a note. Without messages no stuck run is sent: the board would hand on all of the
    /// agent's open messages.
    /// </summary>
    private async Task ReportDiedRunsAsync(AgentState a, RunRecord run, IReadOnlyList<long> messages)
    {
        var why = $"its program ended with an error {MaxDiedRetries + 1} times in a row";
        _log.Write(LogKinds.Stuck, a.Handle, $"stuck: {why}; not started again until something new comes");
        if (messages.Count > 0)
        {
            var at = run.EndedAt ?? _clock.GetUtcNow();
            await TryReportAsync(a.Handle, new RunReport(
                run.SessionId, at, at, RunResults.Stuck, null, false, null, null, null,
                messages, run.UnreadFingerprint, $"{why}: {run.Error}", false), CancellationToken.None);
        }

        if (run.Card is { } card)
        {
            Task SendNoteAsync() => SendCardNoteAsync(a.Handle, card,
                $"{a.Handle} on {Environment.MachineName}: {why}; the reason is with its last run. The client starts it again when a message comes or somebody presses Start.");
            if (!await TrySendAsync(a.Handle, "card note", SendNoteAsync))
            {
                QueueReportRetry(new PendingReport(a.Handle, "card note", SendNoteAsync, null));
            }
        }
    }

    /// <summary>CB-1261: the start of a run's error when it started without the board's tools.</summary>
    public const string NoBoardToolsReason = "no board tools";

    private static bool EndedWithoutBoardTools(RunRecord? run) =>
        run is { Result: RunResults.Error, Error: { } error } && error.StartsWith(NoBoardToolsReason, StringComparison.Ordinal);

    /// <summary>
    /// CB-1261: tells the board once (the scrum master, else the project manager, else a person: CB-4169) that this agent's runs start without the
    /// board's tools, with the reason, the machine and the next try; again only after a run has ended well. Best effort:
    /// a failed post is logged and tried at the next such run. It goes out with the agent's own token (CB-1259): the
    /// computer's has no right to any board tool.
    /// </summary>
    private async Task ReportNoBoardToolsAsync(AgentState a, string app, string missing, DateTimeOffset? nextTry)
    {
        lock (a.Gate)
        {
            if (a.BoardToolsReported) return;
            a.BoardToolsReported = true;
        }

        var recipient = AgentStartAsk.PickRecipient(
            await ReadBoardParticipantsAsync(a.Handle, CancellationToken.None).ConfigureAwait(false) ?? [], a.Handle);
        var title = $"{a.Handle} runs without the board's tools on {Environment.MachineName}";
        var body = $"{a.Handle} ({app}) on {Environment.MachineName} started a run without the board's tools: {missing}. " +
                   "Every board call of such a run fails, so the client stopped it" +
                   (nextTry is { } t ? $" and tries again at {t:HH:mm} UTC, waiting longer after each failure (up to {MaxBackoff.TotalMinutes:0} min)." : ".") +
                   " Whoever runs that machine: check the agent's MCP config (coordboard-client doctor) and the board server's start " +
                   "(the client's Logs page). This is said once; the next run that works clears it.";
        try
        {
            var token = await ReportTokenAsync(a.Handle, CancellationToken.None).ConfigureAwait(false);
            await _api.CallToolAsync(token, _config.Current.Project!, "board_post",
                new { to = recipient, title, body, priority = "high" }, CancellationToken.None).ConfigureAwait(false);
            _log.Write(LogKinds.Info, a.Handle, $"told {recipient}: runs start without the board's tools ({missing})");
        }
        catch (Exception e) when (e is not OperationCanceledException || !_reportRetryCts.IsCancellationRequested) // CB-3130: a time-out too
        {
            lock (a.Gate)
            {
                a.BoardToolsReported = false;
            }

            _log.Write(LogKinds.Error, a.Handle, $"telling the board about the missing board tools failed: {e.Message}");
        }
    }

    /// <summary>CB-721 slice 2: reads the ask's thread (board_thread), for the reply check. Null when it fails.</summary>
    public async Task<string?> ReadAskThreadAsync(long messageNumber, string handle, CancellationToken ct = default)
    {
        try
        {
            var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
            return await _api.CallToolAsync(token, _config.Current.Project!, "board_thread",
                new { id = messageNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle,
                $"reading the run-recipe ask thread #{messageNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)} failed: {e.Message}");
            return null;
        }
    }

    /// <summary>CB-721 slice 2: answers in the ask's thread (board_reply). False when the reply fails.</summary>
    public async Task<bool> ReplyToAskAsync(long messageNumber, string handle, string body, CancellationToken ct = default)
    {
        try
        {
            var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
            await _api.CallToolAsync(token, _config.Current.Project!, "board_reply",
                new { id = messageNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), body }, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle,
                $"replying in the run-recipe ask thread #{messageNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)} failed: {e.Message}");
            return false;
        }
    }

    // ───────────────────────── hand-started agents ─────────────────────────

    /// <summary>
    /// Whether the process that attached a hand-started run (the <c>coordboard-client run</c> wrapper) is still
    /// alive: its pid and when the run was attached. Replaceable for tests.
    /// </summary>
    public Func<int, DateTimeOffset, bool> IsOwnerAlive { get; set; } = OwnerProcess.IsAlive;

    /// <summary>The process table for the lost-run sweep (CB-366); set by the worker, none in tests unless given.</summary>
    public Doctor.ISystemProbe? SystemProbe { get; set; }

    /// <summary>CB-1254: makes a work folder for a Claude Code agent that has none here (null: runs go as configured).</summary>
    public AgentFolders? Folders
    {
        get;
        set
        {
            field = value;
            field?.AtHome = IsAtHome; // CB-3461
            field?.Repaired = handle => _ = WakeAsync(handle, "its work folder is repaired"); // CB-3386
        }
    }

    /// <summary>
    /// CB-2304 (review item 6, round 2): whether a headless Claude run in this folder, with these start options, may work
    /// (<see cref="Setup.HeadlessPermissions.Assess"/>: the same answer as the agent report and the doctor). A test harness
    /// with no real folders sets its own.
    /// </summary>
    public Func<string, IReadOnlyList<string>, string?, bool> CommandRulesCheck { get; set; } =
        (folder, args, acpMode) => Setup.HeadlessPermissions.Assess(folder, args, acpMode: acpMode).Allowed;

    /// <summary>CB-545: posts board pushes into agents' live Kilo sessions (set by the worker).</summary>
    public KiloSessionPusher? SessionPusher { get; set; }

    /// <summary>CB-3616: the agents' own start options for Claude Code.</summary>
    public Claude.ClaudeOptions ClaudeOptions { get => field ??= new Claude.ClaudeOptions(_config); set; }

    /// <summary>
    /// CB-3616: the agent's options for a start; notes (what was left out) go to the log. A wrong option throws, so nothing starts
    /// with half of them.
    /// </summary>
    public async Task<Claude.ClaudeStartArgs> ClaudeStartAsync(string handle, Claude.ClaudeStartKind start, string? program)
    {
        var chosen = await ClaudeStartArgsAsync(handle, start, program).ConfigureAwait(false);
        return chosen.Error is { } wrong ? throw new InvalidOperationException($"a start option of @{handle} is wrong. {wrong}") : chosen;
    }

    /// <summary>
    /// CB-3615: every start of Claude Code by this client comes through here: a run, a window, the console. The board is asked how
    /// it starts now, and the answer is said on the command line. <paramref name="peek"/>: only to show what a start would be.
    /// <paramref name="sameStart"/>: the answer this start got already, for its other way of running. <paramref name="running"/>:
    /// the session is open already and only its mode is asked, so its options stay those it began with (CB-3617).
    /// </summary>
    public async Task<Claude.ClaudeStartArgs> ClaudeStartArgsAsync(string handle, Claude.ClaudeStartKind start, string? program, bool peek = false,
        Claude.ClaudeStartArgs? sameStart = null, bool running = false, CancellationToken ct = default)
    {
        var chosen = await ClaudeOptions.ForStartAsync(handle, start, Find(handle)?.Model, program, ct, starts: !peek && !running).ConfigureAwait(false);
        if (!peek) foreach (var note in chosen.Notes) _log.Write(LogKinds.Info, handle, $"start option {note.Message}");
        if (chosen.Error is not null) return chosen;
        if (sameStart is not null)
            return WithOwnersRules(handle, (sameStart.Auto ? chosen.WithAuto() : chosen.WithMode(sameStart.Bypass, RunsAsRoot)).WithGuidance(start, program) with { Env = sameStart.Env }, folder: null, write: !peek);

        // CB-3898: before the board is asked, so it hears whether bypass can be used here at all.
        var env = LockFor(handle, write: !peek);
        var cannot = NoBypass(chosen);
        var noAuto = await NoAutoAsync(chosen, program, ct).ConfigureAwait(false); // CB-4402: the same for Auto mode
        // Where it can't, ask first without saying that something starts: an older board says "bypass" all the same, and would record
        // a start in it that never was.
        var mode = await ModeNowAsync(handle, start, peek || cannot is not null, cannot, noAuto, ct).ConfigureAwait(false);
        if (cannot is not null && !peek)
        {
            if (mode != Server.StartModeAnswer.Bypass) mode = await ModeNowAsync(handle, start, peek: false, cannot, noAuto, ct).ConfigureAwait(false);
            else LogNoBypass(handle, cannot);
        }

        var decided = Decided(chosen, mode, env, noAuto).WithGuidance(start, program);
        return running ? decided : WithOwnersRules(handle, decided, folder: null, write: !peek);
    }

    /// <summary>
    /// CB-4490: the start with the owner's allowed commands (<see cref="Claude.GivenRules"/>), so that they don't depend on a file in the
    /// repository. Also keeps that file out of git from now on, for a folder set up by an older client.
    /// </summary>
    /// <param name="handle">The agent.</param>
    /// <param name="chosen">Its start.</param>
    /// <param name="folder">The folder it starts in; null: its work folder.</param>
    /// <param name="write">Whether something starts; else only to show it.</param>
    internal Claude.ClaudeStartArgs WithOwnersRules(string handle, Claude.ClaudeStartArgs chosen, string? folder, bool write)
    {
        var cfg = _config.Current;
        folder ??= cfg.Agents.GetValueOrDefault(handle)?.WorkDir;
        if (chosen.Error is not null || chosen.Bypass || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return chosen;
        try
        {
            if (write) Setup.AgentLink.KeepRulesOutOfGit(folder);
            if (Claude.GivenRules.For(cfg, handle, folder) is not { } rules) return chosen;
            // Claude Code takes one --settings. One given by hand on this computer stays, and the folder's own file has to do.
            var own = DefaultAdapters.Resolve(cfg, Claude.ClaudeOptions.App);
            if (Claude.ClaudeStartArgs.GivesSettings([.. own.FreshArgs, .. own.ResumeArgs, .. own.ReadOnlyArgs])) return chosen;
            var file = Path.Combine(ClaudeWindow.SettingsFolder(_config), $"{new AgentAddress(cfg.Project, handle).ToString().Replace('/', '-')}.rules.json");
            var with = chosen.WithRules(rules, file);
            if (write)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, with.StartSettings()!.ToJsonString());
            }

            return with;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It starts all the same: a command that is allowed is asked about then.
            if (write) _log.Write(LogKinds.Error, handle, $"the allowed commands could not be given to Claude Code at the start: {e.Message}");
            return chosen;
        }
    }

    /// <summary>CB-4402: whether this client runs in a Claude cloud session, the only place for Auto mode; a test sets its own.</summary>
    internal bool InCloud { get; set; } = Claude.AutoMode.InCloud();

    /// <summary>
    /// CB-4402: why a start can't be in Auto mode on this computer (<see cref="Server.AutoUse"/>); null when it can. It then starts with
    /// permission checks, whatever the board says.
    /// </summary>
    internal async Task<string?> NoAutoAsync(Claude.ClaudeStartArgs chosen, string? program, CancellationToken ct = default) =>
        !InCloud ? Server.AutoUse.NotCloud
            : NoAuto(chosen, (await ClaudeOptions.HelpAsync(program ?? ClaudeOptions.Program(), ct).ConfigureAwait(false))?.Version);

    private string? NoAuto(Claude.ClaudeStartArgs chosen, string? version)
    {
        // Settings given by hand would take the place of the ones that go with the mode.
        var own = DefaultAdapters.Resolve(_config.Current, Claude.ClaudeOptions.App);
        return chosen.NoBypass(root: false) is not null || Claude.ClaudeStartArgs.GivesSettings([.. own.FreshArgs, .. own.ResumeArgs, .. own.ReadOnlyArgs])
                ? Server.AutoUse.OwnOption
            : HooksStillUnwritten() ? Server.AutoUse.GitHooks
            : !Claude.AutoMode.Knows(version) ? Server.AutoUse.OldClaude
            : null;
    }

    /// <summary>CB-4402: what the board hears of it; null for an agent of another app, and until Claude Code has said its version.</summary>
    public string? AutoReport(string handle)
    {
        if (!IsClaude(handle)) return null;
        if (!InCloud) return Server.AutoUse.NotCloud;
        // Read once per installed version; a report does not wait for the first time.
        var help = ClaudeOptions.HelpAsync(ClaudeOptions.Program());
        return help.IsCompletedSuccessfully ? NoAuto(ClaudeOptions.ForReport(handle, null, null), help.Result?.Version) ?? Server.AutoUse.Open : null;
    }

    /// <summary>CB-4402: whether the agent starts in Auto mode next, as the board last said and as this computer can.</summary>
    public bool StartsInAuto(string handle) => Find(handle)?.StartMode == Server.StartModeAnswer.Auto && AutoReport(handle) == Server.AutoUse.Open;

    /// <summary>Whether nobody is asked at the agent's next start: in bypass mode or in Auto mode. For the checks of whether it can work.</summary>
    public bool StartsUnasked(string handle) => StartsInBypass(handle) || StartsInAuto(handle);

    /// <summary>The start in the mode that comes next, for a report.</summary>
    internal Claude.ClaudeStartArgs WithNextMode(string handle, Claude.ClaudeStartArgs chosen) =>
        StartsInAuto(handle) ? chosen.WithAuto() : chosen.WithMode(StartsInBypass(handle));

    private void LogNoBypass(string handle, string cannot) =>
        _log.Write(LogKinds.Info, handle, $"starts with permission checks: bypass mode can't be used, {Server.BypassUse.Say(cannot)}");

    /// <summary>CB-3898: whether this client runs as root, so that Claude Code refuses bypass mode; a test sets its own.</summary>
    internal bool RunsAsRoot { get; set; } = Claude.ClaudeStartArgs.RunsAsRoot;

    /// <summary>CB-3898: why the git hooks could not be written when last tried; null when they were, or none has started yet.</summary>
    private volatile string? _hooksUnwritten;
    private long _hooksTriedAt;

    /// <summary>How long an obstacle to the git hooks counts before the client looks again.</summary>
    internal static readonly TimeSpan HooksRetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// CB-3898: whether the git hooks still can't be written. Tried again here and not only at a start: with checks the agent may be
    /// held for its command list, so without this no start would come that finds the folder in order.
    /// </summary>
    private bool HooksStillUnwritten()
    {
        if (_hooksUnwritten is null) return false;
        if (_clock.GetElapsedTime(Volatile.Read(ref _hooksTriedAt)) >= HooksRetryAfter) TryHooks();
        return _hooksUnwritten is not null;
    }

    private IReadOnlyDictionary<string, string>? TryHooks()
    {
        var folder = GitLockFolder();
        Volatile.Write(ref _hooksTriedAt, _clock.GetTimestamp());
        try
        {
            var env = Claude.GitLock.Install(folder);
            _hooksUnwritten = null;
            return env;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _hooksUnwritten = $"they could not be written to {folder} ({e.Message})";
            return null;
        }
    }

    /// <summary>
    /// CB-3898: why the agent can't use bypass mode on this computer (<see cref="Server.BypassUse"/>); null when nothing stands
    /// against it. It then starts with permission checks, whatever the board says: always this way round, never the other.
    /// </summary>
    public string? NoBypass(string handle) => NoBypass(ClaudeOptions.ForReport(handle, null, null));

    private string? NoBypass(Claude.ClaudeStartArgs chosen) =>
        chosen.NoBypass(RunsAsRoot) ?? (HooksStillUnwritten() ? Server.BypassUse.GitHooks : null);

    /// <summary>
    /// CB-3615: the environment with the lock inside git, its hooks written; null where they can't be. CB-4195: also for the window's
    /// line on the page, which a person can paste as it stands. Not <paramref name="write"/>: only to show it.
    /// </summary>
    internal IReadOnlyDictionary<string, string>? LockFor(string handle, bool write) => write ? GitLockEnv(handle) : GitLockPreview();

    /// <summary>The start with its mode and the lock. CB-3898: bypass that can't be used here is a start with checks, and a note says why.</summary>
    /// <param name="chosen">The agent's own options.</param>
    /// <param name="mode">What the board said (<see cref="Server.StartModeAnswer"/>).</param>
    /// <param name="env">The lock's environment; null: its hooks could not be written.</param>
    /// <param name="noAuto">CB-4402: why Auto mode can't be used here; null when it can.</param>
    internal Claude.ClaudeStartArgs Decided(Claude.ClaudeStartArgs chosen, string? mode, IReadOnlyDictionary<string, string>? env, string? noAuto)
    {
        var bypass = mode == Server.StartModeAnswer.Bypass;
        var auto = mode == Server.StartModeAnswer.Auto;
        if (env is null) noAuto ??= Server.AutoUse.GitHooks;
        // Without the hooks a push still asks with checks; in bypass mode they are what is left.
        var cannot = NoBypass(chosen) ?? (env is null ? Server.BypassUse.GitHooks : null);
        var decided = auto && noAuto is null ? chosen.WithAuto() : chosen.WithMode(bypass && cannot is null, RunsAsRoot);
        if (decided.Error is not null) return decided;
        var notes = decided.Notes.ToList();
        if (bypass && cannot is not null) notes.Add(new("", $"It starts with permission checks: bypass mode can't be used, {Server.BypassUse.Say(cannot)}."));
        if (auto && noAuto is not null) notes.Add(new("", $"It starts with permission checks: Auto mode can't be used, {Server.AutoUse.Say(noAuto)}."));
        if (env is null) notes.Add(new("", $"It starts without the git hooks that refuse a push to main: {_hooksUnwritten}."));
        return decided with { Notes = notes, Env = env ?? decided.Env };
    }

    /// <summary>
    /// CB-3615: how the agent starts now (<see cref="Server.StartModeAnswer"/>). Only a clear yes of the board to bypass or Auto mode
    /// counts: not reachable, an older board, no answer yet or a person who no longer answers for this computer all mean with checks.
    /// </summary>
    private async Task<string> ModeNowAsync(string handle, Claude.ClaudeStartKind start, bool peek, string? cannot, string? noAuto, CancellationToken ct = default)
    {
        var cfg = _config.Current;
        if (cfg.Project is not { } project || cfg.DeviceId is not { } device) return Server.StartModeAnswer.Checks;
        Server.StartModeAnswer? answer = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(StartModeWait);
        try
        {
            answer = await _api.AskStartModeAsync(BoardBearer.Device, project, device, handle, start.ToString().ToLowerInvariant(), BypassSetByHand(handle), peek, cannot, noAuto ?? Server.AutoUse.Open, limit.Token)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is ServerApiException or HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            _log.Write(LogKinds.Info, handle, $"the board did not say how to start (with permission checks then): {e.Message}");
        }

        if (Find(handle) is { } a)
        {
            // Not reached: the last word stays for the checks of whether it can work; the start itself is with checks.
            if (answer is not null) lock (a.Gate) a.StartMode = answer.Mode;
        }

        if (cannot is not null && !peek && answer?.Reason == cannot) LogNoBypass(handle, cannot); // CB-3898: it would else be in bypass mode
        var mode = answer?.Mode is Server.StartModeAnswer.Bypass or Server.StartModeAnswer.Auto ? answer.Mode : Server.StartModeAnswer.Checks;
        if (mode == Server.StartModeAnswer.Auto && !peek)
        {
            _log.Write(LogKinds.Info, handle, noAuto is null ? $"starts in Auto mode, chosen by {answer!.By ?? "?"} on {answer.At:yyyy-MM-dd}; shell commands can leave its folder"
                : $"starts with permission checks: Auto mode can't be used, {Server.AutoUse.Say(noAuto)}");
        }

        if (mode == Server.StartModeAnswer.Bypass && !peek && cannot is null)
        {
            _log.Write(LogKinds.Info, handle, answer!.By is { } by ? $"starts in bypass mode, chosen by {by} on {answer.At:yyyy-MM-dd}" : "starts in bypass mode, set by hand on this computer");
        }

        return mode;
    }

    /// <summary>
    /// CB-3615: the mode (ACP's name) a start of the console would get now: with checks where bypass or Auto mode (CB-4402) can't be
    /// used here.
    /// </summary>
    public async Task<string> ConsoleModeAsync(string handle, bool peek, CancellationToken ct = default) =>
        await ClaudeStartArgsAsync(handle, Claude.ClaudeStartKind.Console, program: null, peek, running: true, ct: ct).ConfigureAwait(false) switch
        {
            { Error: null, Bypass: true } => Claude.ClaudeStartArgs.BypassMode,
            { Error: null, Auto: true } => Claude.ClaudeStartArgs.AutoModeName,
            _ => "default",
        };

    /// <summary>CB-3615: how long a start waits for the board's answer.</summary>
    public TimeSpan StartModeWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>CB-3615: somebody set bypass mode for this agent in a file on this computer (client.json or Claude Code's settings).</summary>
    public bool BypassSetByHand(string handle)
    {
        if (!IsClaude(handle)) return false;
        var local = _config.Current.Agents.GetValueOrDefault(handle);
        var own = DefaultAdapters.Resolve(_config.Current, Claude.ClaudeOptions.App);
        return local?.AcpMode == Claude.ClaudeStartArgs.BypassMode || ClaudeWork.BypassByHand(local?.WorkDir, [.. own.FreshArgs, .. own.ResumeArgs]);
    }

    /// <summary>CB-3615: whether the agent starts in bypass mode next, as the board last said and as this computer can (CB-3898).</summary>
    public bool StartsInBypass(string handle) => Find(handle)?.StartMode == Server.StartModeAnswer.Bypass && NoBypass(handle) is null;

    /// <summary>CB-3898: what the board hears of it (<see cref="Server.BypassUse"/>); null for an agent of another app.</summary>
    public string? BypassReport(string handle) => IsClaude(handle) ? NoBypass(handle) ?? Server.BypassUse.Usable : null;

    /// <summary>CB-3615: the arguments of a run with the mode it will start in; another app's stay as they are.</summary>
    public IReadOnlyList<string> AsItStarts(string handle, IReadOnlyList<string> args) =>
        IsClaude(handle) ? Claude.ClaudeStartArgs.RunArgs(args, StartsUnasked(handle)) : args;

    /// <summary>CB-3615: "with permission checks", chosen on this client's own page. True when the board took it.</summary>
    public async Task<bool> ChooseChecksAsync(string handle, CancellationToken ct = default)
    {
        if (Find(handle) is not { } a || !IsClaude(handle) || _config.Current.Project is not { } project) return false;
        await _api.ChooseChecksAsync(BoardBearer.Device, project, handle, ct).ConfigureAwait(false);
        lock (a.Gate) a.StartMode = Server.StartModeAnswer.Checks;
        return true;
    }

    private bool IsClaude(string handle) =>
        DefaultAdapters.NormalizeApp((_config.Current.Agents.GetValueOrDefault(handle)?.App is { Length: > 0 } local && local != AgentLocalConfig.AttachedSessionApp
            ? local : Find(handle)?.App) ?? "generic") == Claude.ClaudeOptions.App;

    private IReadOnlyDictionary<string, string>? GitLockEnv(string handle)
    {
        if (TryHooks() is { } env) return env;
        _log.Write(LogKinds.Error, handle, $"the git hooks that refuse a push to main: {_hooksUnwritten}");
        return null;
    }

    /// <summary>CB-3881: the environment a start would get from <see cref="GitLockEnv"/>, to show it: no hook is written.</summary>
    public IReadOnlyDictionary<string, string> GitLockPreview() => Claude.GitLock.Env(GitLockFolder());

    /// <summary>CB-3898: another folder for the git hooks, for a test where they can't be written.</summary>
    internal string? HooksFolder { get; set; }

    private string GitLockFolder() =>
        HooksFolder ?? (_config.FilePath is { Length: > 0 } file && Path.GetDirectoryName(Path.GetFullPath(file)) is { Length: > 0 } settings
            ? Path.Combine(settings, "git-hooks")
            : Path.Combine(Path.GetTempPath(), $"coordboard-git-hooks-{Environment.ProcessId}"));

    /// <summary>CB-1204: the ACP client a wake run uses for an agent with an <see cref="AgentLocalConfig.Acp"/> command (null: never).</summary>
    public global::Coordboard.Client.Agents.Acp.IAcpSessionClient? AcpClient { get; set; }

    /// <summary>CB-727: called when the board says an agent's run settings changed (the worker re-reads the agent list).</summary>
    public Action? SettingsChanged { get; set; }

    /// <summary>CB-545: the agent's live Kilo session, when <c>coordboard-client kilo-session</c> registered one.</summary>
    public KiloSessionTarget? KiloSession(string handle) =>
        _config.Current.Agents.TryGetValue(handle, out var local) && local.KiloSessionPort is { } port && _config.Current.Project is { } project
            ? new KiloSessionTarget(handle, port, string.IsNullOrWhiteSpace(local.WorkDir) ? null : local.WorkDir, Security.CredentialKeys.KiloSessionPassword(project, handle))
            : null;

    /// <summary>CB-693: every registered Kilo session, for the client's periodic state read.</summary>
    public IReadOnlyList<KiloSessionTarget> KiloSessionTargets() =>
        _agents.Keys.Select(KiloSession).OfType<KiloSessionTarget>().ToList();

    /// <summary>
    /// CB-693: (re)starts the error-recovery watch of every registered Kilo session, so a client restart resumes it
    /// without waiting for the next board push (<see cref="KiloSessionPusher.Watch"/> keeps one watch per agent).
    /// </summary>
    public void SubscribeKiloSessions()
    {
        if (SessionPusher is not { } pusher)
        {
            return;
        }

        foreach (var a in _agents.Values)
        {
            // CB-644: a sync must not restart a paused, retired or removed agent's watcher.
            if (WatchActive(a.Handle) && KiloSession(a.Handle) is { } kilo)
            {
                WatchKiloSession(kilo);
            }
        }
    }

    /// <summary>
    /// CB-644/CB-693: (re)start an agent's Kilo error-recovery watch with the pause/retire check, so neither a board
    /// push nor the periodic client sync can resume a paused, retired or removed agent.
    /// </summary>
    private void WatchKiloSession(KiloSessionTarget kilo) =>
        SessionPusher?.Watch(kilo, c => CardInProgressAsync(kilo.Handle, c), (card, error, c) => ReportErroredAsync(kilo.Handle, card, error, c),
            (reason, card, c) => ReportContextRestartAsync(kilo.Handle, reason, card, c),
            _ => Task.FromResult(WatchActive(kilo.Handle)),
            (card, error, until, c) => ReportSessionLimitAsync(kilo.Handle, kilo.WorkDir, card, error, until, c),
            (text, card, c) => ReportCompactedAsync(kilo.Handle, text, card, c),
            (reason, card, c) => ReportContextFullAsync(kilo.Handle, reason, card, c),
            (reason, card, c) => ReportNotReplacedAsync(kilo.Handle, reason, card, c));

    /// <summary>
    /// CB-767: the agent's own app session (a Kilo session) hit the provider's usage limit. Like a headless run's limit:
    /// the agent is limited until the reset (no pushes, no fresh conversations; a wake at the reset brings it back), the
    /// board hands its card back with a WIP note, and the provider breaker trips so no other agent of that app claims
    /// into the same wall.
    /// </summary>
    internal async Task ReportSessionLimitAsync(string handle, string? workDir, string? card, string error, DateTimeOffset until, CancellationToken ct)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return;
        }

        lock (a.Gate)
        {
            a.FoundLimit(until);
        }

        // A timer far out is capped (a monthly quota): the wake at the cap sees the limit and schedules the next one.
        var wakeAt = until - _clock.GetUtcNow() > TimeSpan.FromDays(7) ? _clock.GetUtcNow().AddDays(7) : until;
        ScheduleWake(a, wakeAt, "usage limit reset");
        Save();

        var window = ProviderLimits.Window(error, until, _clock.GetUtcNow());
        var wip = GitWorkspaceProbe.WipSummary(workDir);
        var said = error.Length > 300 ? error[..300] + "…" : error;
        var note = $"{(card is null ? "No card in progress" : card)}: the provider's usage limit stopped the agent's session ({said}); back after {until:yyyy-MM-dd HH:mm} UTC."
                   + (wip is null ? "" : $" WIP: {wip}.");
        _log.Write(LogKinds.Limit, handle, $"usage limit until {until:u} ({window}): {said}");
        var report = new LimitReport(until, window, note);
        Task SendAsync() => SendLimitReportAsync(handle, report);
        if (!await TrySendAsync(handle, "limit report", SendAsync).ConfigureAwait(false))
        {
            QueueReportRetry(new PendingReport(handle, "limit report", SendAsync, null));
        }

        await Driver.TripBreakerAsync(_config.Current.Project!, handle, ProviderOf(a), "usage_limit", until, $"usage limit: {said}", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// CB-545/CB-613: a peek at the board (nothing claimed or marked): what is open for the agent (the wake prompt's
    /// items and the open-messages fingerprint), or null when nothing is open for it.
    /// </summary>
    private async Task<WakePeek?> OpenWorkAsync(string handle, CancellationToken ct)
    {
        var project = _config.Current.Project!;
        var token = await _deviceTokens.GetAsync(ct).ConfigureAwait(false);
        // A throwaway session id: with max 0 the board answers before it creates or ends any session (a pure peek). If the
        // claim ever handles the session before the max check, this must pass the agent's current session instead, or
        // every push would end the agent's sessions.
        var peek = await _api.ClaimAsync(token, project, handle, new ClaimRequest(Guid.NewGuid(), 0), ct).ConfigureAwait(false);
        return peek.UnreadFingerprint is { } f && f != EmptyFingerprint ? WakePeek.From(peek) : null;
    }

    /// <summary>CB-2017: the agent's open messages, for the note in its Kilo window. A read: it marks nothing as delivered.</summary>
    private async Task<IReadOnlyList<ReceiptStateDto>> OpenMessagesAsync(string handle, CancellationToken ct)
    {
        var token = await _deviceTokens.GetAsync(ct).ConfigureAwait(false);
        return await _api.GetReceiptsAsync(token, _config.Current.Project!, handle, openOnly: true, ct).ConfigureAwait(false);
    }

    /// <summary>CB-644: the card the agent has in progress right now, or null.</summary>
    private async Task<string?> CardInProgressAsync(string handle, CancellationToken ct)
    {
        var token = await _deviceTokens.GetAsync(ct).ConfigureAwait(false);
        var peek = await _api.ClaimAsync(token, _config.Current.Project!, handle, new ClaimRequest(Guid.NewGuid(), 0), ct).ConfigureAwait(false);
        // CB-644 review: a max-0 claim is a read-only peek; it never claims, so CardClaimed is always false here. The
        // peek's CurrentCard is the card the agent has in progress.
        return peek.CurrentCard?.Key;
    }

    /// <summary>
    /// CB-644: whether the agent may still be resumed: homed here, not paused (locally or by the board) or retired, and
    /// its Kilo session still registered. The same state a wake and the pusher's open work consult, so a provider error
    /// that arrives after a pause posts no continue prompt.
    /// </summary>
    private bool WatchActive(string handle)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return false;
        }

        lock (a.Gate)
        {
            if (a.Paused || a.Retired)
            {
                return false;
            }
        }

        return KiloSession(handle) is not null;
    }

    /// <summary>
    /// CB-1204: the wake run's turn over ACP when the agent has an ACP command: the session opens in the agent's work folder
    /// with the board's MCP (the run's URL and token; only to an agent that takes HTTP MCP servers). Null, after telling the
    /// board, when it can't be opened: the caller then starts the headless CLI for the same wake (the MCP path).
    /// </summary>
    private async Task<IAgentProcess?> StartAcpTurnAsync(AgentState a, string? workDir, string prompt, string token, string mcpUrl, Config.ClientConfig cfg, int maxRunMinutes,
        string? resumeSessionId = null, Claude.ClaudeStartArgs? sameStart = null)
    {
        if (Console is { } console && string.Equals(mcpUrl, McpUrl, StringComparison.Ordinal)
            && console.TryCreateWakeProcess(a.Handle, prompt, TimeSpan.FromMinutes(maxRunMinutes)) is { } shared)
        {
            _log.Write(LogKinds.Wake, a.Handle, "wake over the open console session");
            return shared;
        }

        cfg.Agents.TryGetValue(a.Handle, out var local);
        var app = local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : a.App;
        var commandLine = DefaultAdapters.AcpOf(local, app);
        if (AcpClient is not { } acp
            || string.Equals(commandLine?.Trim(), global::Coordboard.Client.Agents.Acp.AcpRegistry.None, StringComparison.OrdinalIgnoreCase) // CB-1202: MCP-only
            || global::Coordboard.Client.Agents.Acp.AcpAgentCommand.Parse(commandLine, local?.AcpEnv) is not { } command)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(workDir))
        {
            _log.Write(LogKinds.Wake, a.Handle, "ACP wake skipped: the agent has no work folder; the CLI runs this wake");
            return null;
        }

        // CB-2176: a headless Kilo ACP wake gets auto-approve on before its process starts (default on; opt-out in client.json).
        // Only the agent's real work folder is written: a missing folder never creates a kilo.json elsewhere.
        if (DefaultAdapters.NormalizeApp(app ?? "") == "kilo-code" && (local?.KiloAutoApprove ?? true) && Directory.Exists(workDir))
        {
            try
            {
                KiloAutoApprove.Ensure(Path.Combine(workDir, KiloAutoApprove.FileName), enabled: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                _log.Write(LogKinds.Wake, a.Handle, $"could not update kilo.json for auto-approve: {e.Message}");
            }
        }

        command = global::Coordboard.Client.Agents.Acp.AcpRegistry.WithClaudeExecutable(command); // CB-2286: a repaired adapter works for wakes too
        var required = true;
        var auto = false; // CB-4402
        string? chosenMode = null; // CB-3616: a chosen permission mode is required like Goose's: without it the wake fails
        if (DefaultAdapters.NormalizeApp(app ?? "") == Claude.ClaudeOptions.App)
        {
            var claude = await ClaudeStartArgsAsync(a.Handle, Claude.ClaudeStartKind.Console, Claude.ClaudeOptions.AcpProgram(command), sameStart: sameStart).ConfigureAwait(false);
            if (claude.Error is { } wrong) throw new InvalidOperationException($"a start option of @{a.Handle} is wrong. {wrong}");
            command = command.For(claude);
            // CB-3615: always said, or the adapter takes a mode of its own or the conversation's last one.
            auto = claude.Auto;
            chosenMode = !claude.Bypass && !auto && !claude.ModeChosen && local?.AcpMode == "plan" ? "plan" : claude.Mode;
            // The headless run in its place has the same mode, unless a person chose one of their own.
            required = claude.ModeChosen || local?.AcpMode is not null;
        }

        var board = new global::Coordboard.Client.Agents.Acp.AcpMcpServer("coordboard", mcpUrl, new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" });
        var mode = chosenMode ?? local?.AcpMode ?? DefaultAdapters.DefaultAcpMode(app);
        command = command with { Owner = new Acp.AcpProcessOwner(cfg.Project ?? "", a.Handle, _localTokens.TryResolve(token, out var binding) ? binding.RunId : null) }; // CB-1971
        var opened = await acp.OpenAsync(command, workDir, CancellationToken.None, [board],
            (request, ct) => AskBoardPermissionAsync(a.Handle, workDir, request, auto, ct), mode, resumeSessionId).ConfigureAwait(false);
        if (opened.Session is not { } session)
        {
            var failure = opened.Failure!;
            if (mode is not null && required)
            {
                // A required ACP mode (Goose's "approve": every tool call is a board approval_request) is a safety setting:
                // the headless CLI has no approval routing, so it must not run this wake in its place.
                _log.Write(LogKinds.Wake, a.Handle, $"ACP wake failed ({failure.Failure}): {failure.Detail}; mode {mode} is required, so the CLI does not run this wake");
                _ = ReportAcpAsync(a.Handle, $"ACP wake failed ({failure.Failure}): {Short(failure.Detail)}; ACP mode {mode} is required, so no headless run took its place");
                throw new InvalidOperationException($"ACP wake failed with mode {mode} required: {Short(failure.Detail)}");
            }

            _log.Write(LogKinds.Wake, a.Handle, $"ACP wake failed ({failure.Failure}): {failure.Detail}; the CLI runs this wake (MCP)");
            _ = ReportAcpAsync(a.Handle, $"ACP wake failed ({failure.Failure}): {Short(failure.Detail)}; this wake runs over MCP (headless CLI)");
            return null;
        }

        _log.Write(LogKinds.Wake, a.Handle, $"wake over ACP ({session.Agent ?? command.Executable}; {(session.Resumed ? "resumed session" : "new session")}; mode {mode ?? "default"}; board MCP {(session.McpPassed ? "passed" : "not passed: the agent's own")})");
        return new global::Coordboard.Client.Agents.Acp.AcpTurnProcess(session, prompt, TimeSpan.FromMinutes(maxRunMinutes),
            failure => _ = ReportAcpAsync(a.Handle, $"ACP turn failed ({failure.Failure}): {Short(failure.Detail)}; the run ended, the next wake tries again"));

        static string Short(string? s) => s is null ? "" : s.Length <= 200 ? s : s[..200];
    }

    /// <summary>
    /// CB-1204/CB-2177: an ACP wake turn's permission request goes to the board as an ACP permission approval (popup,
    /// Waiting for you, risk, expiry, audit, five-minute wait and default deny). It sends only the masked preview the
    /// console page would show, never the raw tool input; anything but an explicit allow is a rejection.
    /// </summary>
    private async Task<bool> AskBoardPermissionAsync(string handle, string folder, global::Coordboard.Client.Agents.Acp.AcpPermissionRequest request, bool auto, CancellationToken ct)
    {
        if (Reading is { } reading && await Task.Run(() => reading.Allows(handle, request, folder), ct).ConfigureAwait(false)) return true;
        if (auto)
        {
            _log.Write(LogKinds.Run, handle, $"refused in Auto mode, nobody is asked: {ConsoleSessionManager.PermissionText(request.ToolName ?? request.Title) ?? "tool"}");
            return false;
        }

        string? toolKind = null;
        if (request.InputJson is { } json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String)
                    toolKind = k.GetString();
            }
            catch (JsonException)
            {
                // no kind: the board treats an unknown tool kind as high risk
            }
        }

        var title = ConsoleSessionManager.PermissionText(request.Title);
        var tool = ConsoleSessionManager.PermissionText(request.ToolName) ?? title ?? "tool";
        var risk = ConsoleSessionManager.PermissionRisk(toolKind);
        var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
        var (preview, length) = ConsoleSessionManager.PermissionPreview(request.InputJson);
        var args = new Dictionary<string, object?>
        {
            ["tool_name"] = tool, ["input_preview"] = preview, ["tool_kind"] = toolKind, ["title"] = title, ["risk"] = risk,
        };
        // CB-3631: without a length the board takes a text of this size for one that an older client cut. A shorter one goes
        // without, so that a board from before CB-3631, which refuses an argument it doesn't know, still answers it.
        if (length >= ConsoleSessionManager.LengthNeededFrom) args["input_length"] = length;
        var answer = await _api.CallToolAsync(token, _config.Current.Project!, "acp_permission_request", args, ct).ConfigureAwait(false);
        var allowed = AllowedBy(answer);
        _log.Write(LogKinds.Run, handle, $"ACP permission for {tool}: {(allowed ? "allowed" : "refused")} by the board");
        return allowed;
    }

    /// <summary>CB-1204: true only for approval_request's {"behavior":"allow"} answer.</summary>
    internal static bool AllowedBy(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(answer);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("behavior", out var b) && b.ValueKind == System.Text.Json.JsonValueKind.String
                && b.GetString() == "allow";
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>CB-1965: the agent starts a fresh session: the board tokens of the one it had are dropped. Called in its gate.</summary>
    private void EndTokens(AgentState a, Guid? next)
    {
        if (a.SessionId is { } old && old != next)
        {
            _agentTokens.EndSession(a.Handle, old);
        }
    }

    /// <summary>
    /// CB-1823: a token for the client's own reports about an agent (no run of its own): the agent's current session when it
    /// has one, else a client-side session; a session the board has ended since falls back to the client-side one.
    /// </summary>
    private async Task<string> ReportTokenAsync(string handle, CancellationToken ct)
    {
        if (_agents.TryGetValue(handle, out var a) && a.SessionId is { } session)
        {
            try
            {
                return await _agentTokens.GetAsync(handle, session, ct).ConfigureAwait(false);
            }
            catch (ServerApiException e) when (AgentTokenSource.IsEndedSession(e))
            {
                _agentTokens.Invalidate(handle, session);
            }
        }

        return await _agentTokens.GetAsync(handle, Guid.Empty, ct).ConfigureAwait(false);
    }

    /// <summary>CB-1204: tells the board, as the agent (board_status), how an ACP wake went wrong.</summary>
    private async Task ReportAcpAsync(string handle, string text)
    {
        try
        {
            var token = await ReportTokenAsync(handle, CancellationToken.None).ConfigureAwait(false);
            await _api.CallToolAsync(token, _config.Current.Project!, "board_status", new { text }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle, $"report ACP failure failed: {e.Message}");
        }
    }

    /// <summary>CB-675: tell the board the Kilo session got a fresh conversation after its context filled up.</summary>
    private async Task ReportContextRestartAsync(string handle, string reason, string? card, CancellationToken ct)
    {
        try
        {
            var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
            var text = reason.Length <= 200 ? reason : reason[..200];
            await _api.CallToolAsync(token, _config.Current.Project!, "board_status",
                new { text = $"context reset{(card is null ? "" : $" on {card}")}: {text}; a fresh conversation was started" }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle, $"report context restart failed: {e.Message}");
        }
    }

    /// <summary>CB-3497: the agent's page says that a new conversation was started, and why.</summary>
    private async Task ReportNewConversationAsync(string handle, string because, string? card)
    {
        Task SendAsync() => SendNewConversationAsync(handle, because, card);
        if (!await TrySendAsync(handle, "new conversation", SendAsync).ConfigureAwait(false))
        {
            QueueReportRetry(new PendingReport(handle, "new conversation", SendAsync, null));
        }
    }

    private async Task SendNewConversationAsync(string handle, string because, string? card)
    {
        var token = await ReportTokenAsync(handle, CancellationToken.None).ConfigureAwait(false);
        await _api.CallToolAsync(token, _config.Current.Project!, "board_status",
            new { text = $"started a new conversation{(card is null ? "" : $" on {card}")}: {because}" }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>CB-2018: tell the board a conversation is full and, with auto compact off, was left as it is.</summary>
    private async Task ReportContextFullAsync(string handle, string reason, string? card, CancellationToken ct)
    {
        try
        {
            var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
            var text = reason.Length <= 200 ? reason : reason[..200];
            await _api.CallToolAsync(token, _config.Current.Project!, "board_status",
                new { text = $"context full{(card is null ? "" : $" on {card}")}: {text}; auto compact is off, so nothing was changed: compact the conversation in the agent app or start a fresh one" }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle, $"report full context failed: {e.Message}");
        }
    }

    /// <summary>CB-3166: tell the board a conversation is full and Kilo refused to start another one.</summary>
    private async Task ReportNotReplacedAsync(string handle, string reason, string? card, CancellationToken ct)
    {
        try
        {
            var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
            var text = reason.Length <= 200 ? reason : reason[..200];
            await _api.CallToolAsync(token, _config.Current.Project!, "board_status",
                new { text = $"context full{(card is null ? "" : $" on {card}")}: {text}; the conversation could not be replaced: start a new one in Kilo, or restart the agent's session" }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle, $"report full context failed: {e.Message}");
        }
    }

    /// <summary>CB-754: tell the board the agent's conversation was compacted (its status line and run history show it).</summary>
    private async Task ReportCompactedAsync(string handle, string text, string? card, CancellationToken ct)
    {
        try
        {
            var token = await ReportTokenAsync(handle, ct).ConfigureAwait(false);
            var line = text.Length <= 200 ? text : text[..200];
            await _api.CallToolAsync(token, _config.Current.Project!, "board_status",
                new { text = $"conversation compacted{(card is null ? "" : $" on {card}")}: {line}" }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle, $"report compaction failed: {e.Message}");
        }
    }

    /// <summary>CB-644: tell the board the session is errored after three resumes did not help.</summary>
    private async Task ReportErroredAsync(string handle, string card, string error, CancellationToken ct)
    {
        var text = error.Length <= 200 ? error : error[..200];
        Task SendAsync()
        {
            return SendErroredStatusAsync(handle, card, text);
        }

        if (!await TrySendAsync(handle, "errored report", SendAsync))
        {
            QueueReportRetry(new PendingReport(handle, "errored report", SendAsync, null));
        }
    }

    private async Task SendErroredStatusAsync(string handle, string card, string text)
    {
        var token = await ReportTokenAsync(handle, CancellationToken.None).ConfigureAwait(false);
        await _api.CallToolAsync(token, _config.Current.Project!, "board_status", new { text = $"errored on {card}: {text}" }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task SendCardNoteAsync(string handle, string card, string note)
    {
        var token = await ReportTokenAsync(handle, CancellationToken.None).ConfigureAwait(false);
        await _api.CallToolAsync(token, _config.Current.Project!, "task_update", new { key = card, note }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>CB-613: the wake summary for a headless run, from what the claim handed the agent.</summary>
    private static WakePeek? WakePeekFor(ClaimResponse claim)
    {
        var items = claim.Messages
            .Select(m => new WakeItem(m.Kind ?? "message", m.Priority, m.From, m.Card, m.CardTitle))
            .ToList();
        if (claim.CurrentCard is { } card)
        {
            items.Insert(0, new WakeItem("card", "normal", null, card.Key, card.Title));
        }

        return items.Count == 0 ? null : new WakePeek(claim.UnreadFingerprint ?? "", claim.Paused, claim.Stop, items, Math.Max(items.Count, claim.PeekCount));
    }

    /// <summary>The board's fingerprint of no open messages (SHA-256 of the empty string).</summary>
    public const string EmptyFingerprint = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>Ends a process and its children (CB-366: the orphans of a dead run wrapper). Tests replace it.</summary>
    public Action<int> KillTree { get; set; } = pid =>
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            if (!p.TryWaitForExitStatus(TimeSpan.FromSeconds(5), out _))
            {
                // the process could not be confirmed gone; the OS will reap it
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already gone, or not ours to end
        }
    };

    /// <summary>CB-417: an HTTP MCP session with no heartbeat for this long looks dead (its SSE stream beats every 15 s).</summary>
    public static readonly TimeSpan SessionStaleAfter = TimeSpan.FromSeconds(45);

    private const int EndedKept = 20;
    private readonly ConcurrentQueue<EndedSession> _ended = new();

    private static string KindOf(AttachedEntry e) =>
        e.OwnerPid is null && (e.IsMcpSession || e.Via == AttachVia.Http) ? SessionKinds.McpHttp
        : e.Via == AttachVia.Mcp ? SessionKinds.McpStdio
        : SessionKinds.RunWrapper;

    /// <summary>
    /// CB-417: every live session the client holds (the console's Live sessions page): runs it started itself, run
    /// wrappers, stdio shims and HTTP MCP sessions. A session whose process is gone, or an HTTP session with no heartbeat
    /// for <see cref="SessionStaleAfter"/>, says why it looks dead; the lost-run sweep (every 30 s) then ends it.
    /// </summary>
    public IReadOnlyList<LiveSession> LiveSessions()
    {
        var now = _clock.GetUtcNow();
        var rows = new List<LiveSession>();
        foreach (var e in _attached.Values)
        {
            var kind = KindOf(e);
            string? stale = null;
            if (e.OwnerPid is { } pid && !IsOwnerAlive(pid, e.Run.StartedAt))
            {
                stale = $"process {pid} is gone: the session is released within 30 s";
            }
            else if (kind == SessionKinds.McpHttp && now - e.LastHeartbeat > SessionStaleAfter)
            {
                stale = $"no heartbeat for {(int)(now - e.LastHeartbeat).TotalSeconds} s: the app's stream is closed";
            }

            _agents.TryGetValue(e.Run.Handle, out var agent);
            rows.Add(new LiveSession(e.Run.Handle, agent?.App, kind, e.Run.RunId, e.Run.SessionId, e.Run.Card ?? agent?.SessionCard, e.Run.StartedAt,
                kind == SessionKinds.McpHttp ? e.LastHeartbeat : null, _loops.LastCallAt(e.Run.RunId), e.OwnerPid, e.Command, stale, [], e.RestartReason));
        }

        foreach (var a in _agents.Values)
        {
            lock (a.Gate)
            {
                if (!a.Running || a.RunId is not { } runId || _attached.ContainsKey(runId) || a.Process is null)
                {
                    continue;
                }

                rows.Add(new LiveSession(a.Handle, a.App, SessionKinds.ClientRun, runId, a.SessionId ?? Guid.Empty, a.SessionCard,
                    a.SessionStartedAt ?? now, null, _loops.LastCallAt(runId), null, null, null, a.Tail?.Snapshot() ?? []));
            }
        }

        return [.. rows.OrderBy(r => r.Handle, StringComparer.Ordinal).ThenBy(r => r.StartedAt)];
    }

    /// <summary>CB-417: the sessions that ended lately (newest first), with the reason.</summary>
    public IReadOnlyList<EndedSession> EndedSessions() => [.. _ended.Reverse()];

    /// <summary>CB-3389: remembers why an agent's board connection was refused.</summary>
    public void NoteAttachRefused(string handle, string reason) => _attachRefused[handle] = (_clock.GetUtcNow(), reason);

    /// <summary>CB-3389: why the agent's board connection was refused at or after <paramref name="since"/>, or null.</summary>
    public string? AttachRefusedSince(string handle, DateTimeOffset since) =>
        _attachRefused.TryGetValue(handle, out var last) && last.At >= since ? last.Reason : null;

    /// <summary>CB-368: the hand-started runs attached right now (for the doctor).</summary>
    public IReadOnlyList<Doctor.AttachedRunInfo> AttachedRuns() =>
        [.. _attached.Values.Select(e => new Doctor.AttachedRunInfo(e.Run.RunId, e.Run.Handle, e.OwnerPid, e.Run.StartedAt, _loops.IsLooping(e.Run.RunId),
                _loops.LastCallAt(e.Run.RunId)))
            .OrderBy(r => r.Handle, StringComparer.Ordinal)];

    /// <summary>
    /// CB-357: the hand-started run attached to the agent right now (launcher, its pid and command, since when), or null
    /// when none is: then the client runs the agent itself, or (attached-only) it waits for a session.
    /// </summary>
    public AttachedRunView? AttachedFor(string handle)
    {
        foreach (var e in _attached.Values)
        {
            if (string.Equals(e.Run.Handle, handle, StringComparison.Ordinal))
            {
                var via = e.Via ?? (e.IsMcpSession ? AttachVia.Http : null);
                return new AttachedRunView(e.Run.RunId, via, e.OwnerPid, e.Command, e.Run.StartedAt, e.IsMcpSession || via is AttachVia.Mcp or AttachVia.Http, e.RestartReason);
            }
        }

        return null;
    }

    /// <summary>CB-330: the client never starts or claims for this agent; only hand-attached sessions work it.</summary>
    public bool IsAttachedOnly(string handle) =>
        (_config.Current.Agents.TryGetValue(handle, out var local) && local.IsAttachedOnly)
        // The server-reported app is how a hand-attached agent is usually configured (the client's Agents map may have
        // no entry); CB-349: without this the wake path ran the attached-session adapter's no-op and counted a restart.
        || string.Equals(Find(handle)?.App, AgentLocalConfig.AttachedSessionApp, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>coordboard-client run &lt;handle&gt; -- cmd</c>: a local token for a hand-started agent.</summary>
    /// <param name="handle">The agent homed on this device.</param>
    /// <param name="ownerPid">The wrapper's pid: when it dies without ending the run (killed), the run is released.</param>
    /// <param name="takeover">
    /// CB-331: a new session of this agent on this device takes over a hand-started run that is still attached (the
    /// old run ends as killed and its local token stops working). Without it a second attach is refused.
    /// A run the client started itself is never taken over: pause the agent first.
    /// </param>
    /// <param name="via">CB-357: <c>run</c> (the wrapper) or <c>mcp</c> (the stdio MCP server an app started).</param>
    /// <param name="command">CB-357: the launcher's command line (paths and arguments; secrets are masked here).</param>
    /// <param name="stopHeadless">
    /// CB-528: with <paramref name="takeover"/>, a headless run the client started itself is stopped first (recorded as
    /// "stopped by takeover"); without it such a run refuses the attach and names the run going.
    /// </param>
    /// <param name="restartReason">CB-722: reason when restarted automatically by the client.</param>
    /// <param name="origin">CB-1304: the launcher app, its pid and the session's folder (named when a second session is refused).</param>
    public async Task<(string Token, Guid SessionId, Guid RunId)> AttachAsync(string handle, int? ownerPid = null, bool takeover = false, string? via = null, string? command = null,
        bool stopHeadless = false, string? restartReason = null, AttachOrigin? origin = null)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            throw new KeyNotFoundException($"Agent '{handle}' is not homed on this device.");
        }

        // A wrapper that was killed never ends its run: release such runs before refusing a second one.
        await ReleaseLostRunsAsync().ConfigureAwait(false);

        lock (a.Gate)
        {
            if (a.Waking && !a.Running)
            {
                throw new InvalidOperationException($"Agent '{handle}' is starting a run: wait for it to start before attaching a session.");
            }

            var sameOwnerReattach = !takeover && ownerPid is { } pid && a.Running && a.RunId is { } liveId
                && _attached.TryGetValue(liveId, out var live) && live.OwnerPid == pid;
            if (!sameOwnerReattach)
            {
                RefuseRunStorm(a, handle, _clock.GetUtcNow());
            }
        }

        // CB-331: take over the attached run of an earlier session (at most twice, in case another attach races us).
        (string Token, Guid SessionId, Guid RunId, DateTimeOffset StartedAt)? resumed = null;
        IReadOnlyList<DisplacedSession> displaced = []; // CB-841: who this attach takes the agent over from
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Guid? previous = null;
            int? previousPid = null;
            Guid? headless = null;
            lock (a.Gate)
            {
                if (!a.Running)
                {
                    break;
                }

                if (a.RunId is { } own && !_attached.ContainsKey(own))
                {
                    var going = a.Runs.LastOrDefault(r => r.RunId == own);
                    if (!(takeover && stopHeadless))
                    {
                        throw new InvalidOperationException(
                            $"Agent '{handle}' is being run headless by this client: {(going?.Card is { } c ? $"card {c}, " : "")}since {going?.StartedAt:u}. " +
                            "To stop that run and take the agent over here, add --takeover --force (or pause the agent on this device first). " +
                            $"Its runs: coordboard-client status {FolderOwner.Address(handle, _config.Current)}");
                    }

                    headless = own;
                }
                else if (a.RunId is not { } id0 || !_attached.ContainsKey(id0))
                {
                    throw new InvalidOperationException($"Agent '{handle}' is already running: the client started it itself. Pause it on this device first.");
                }
            }

            if (headless is { } stop)
            {
                // CB-528: stop the client's own run (recorded as stopped by takeover), then attach once it has ended.
                StopRun(a, stop, RunResults.TakenOver, TakeoverReason);
                for (var i = 0; i < 300 && IsRunGoing(a, stop); i++)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                }

                continue;
            }

            lock (a.Gate)
            {
                if (!a.Running)
                {
                    break;
                }

                if (a.RunId is not { } id || !_attached.TryGetValue(id, out var entry))
                {
                    throw new InvalidOperationException($"Agent '{handle}' is already running: the client started it itself. Pause it on this device first.");
                }

                if (!takeover)
                {
                    // CB-664: after a client restart the service restores a still-live run (a run wrapper or an MCP
                    // server, keeping its saved token). When that same process re-attaches without takeover it is the
                    // owner coming back, not a second session: re-issue its local token for the same run instead of
                    // refusing it "already running".
                    if (ownerPid is { } caller && entry.OwnerPid == caller)
                    {
                        _localTokens.RevokeHash(entry.TokenHash); // the process is asking again: its old token is out
                        var reissued = _localTokens.Issue(new AgentBinding(_project!, handle, entry.Run.SessionId, entry.Run.RunId));
                        entry.TokenHash = LocalTokenRegistry.HashOf(reissued);
                        if (_sessions.HasEnded(id)) _localTokens.RevokeHash(entry.TokenHash); // CB-1969: ended at this very moment
                        resumed = (reissued, entry.Run.SessionId, entry.Run.RunId, entry.Run.StartedAt);
                    }
                    else
                    {
                        throw new InvalidOperationException(HeldRefusal(handle, entry));
                    }
                }

                previous = id;
                previousPid = entry.OwnerPid;
                // CB-841: remember the session taken over (and those it had displaced), so it gets the agent back when
                // this newer session ends while it is still open.
                displaced = entry.OwnerPid is { } displacedPid && displacedPid != ownerPid
                    ? [new DisplacedSession(displacedPid, entry.Run.StartedAt, entry.Via, entry.Command), .. entry.Displaced]
                    : entry.Displaced;
                a.PendingWake = false; // the new session reads the inbox itself; no wake between the two sessions
            }

            if (resumed is { } r)
            {
                // The same process came back to its own restored run: keep the run, save the new token hash, hand the
                // token back. Do not take over or create a second run.
                _store.SaveAttached(new AttachedRunRow(r.RunId, _project!, handle, r.SessionId, LocalTokenRegistry.HashOf(r.Token), ownerPid, r.StartedAt));
                _log.Write(LogKinds.Wake, handle, $"local token re-issued to the same process after the client restart (process {ownerPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"})");
                return (r.Token, r.SessionId, r.RunId);
            }

            if (await DetachAsync(previous.Value, TakenOverExitCode).ConfigureAwait(false))
            {
                _log.Write(LogKinds.Wake, handle, $"hand-started run taken over by a new session (process {ownerPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}; previous process {previousPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"})");
            }
        }

        var now = _clock.GetUtcNow();
        RunRecord run;
        lock (a.Gate)
        {
            if (a.Running)
            {
                throw new InvalidOperationException($"Agent '{handle}' is already running.");
            }

            var fresh = a.SessionId is null || a.ForceFresh || a.SessionNeverBegan || a.NewConversationBecause is SessionContinuity.EndedOnBoard;
            if (fresh)
            {
                EndTokens(a, null);
                a.SessionId = Guid.CreateVersion7();
                a.SessionStartedAt = now;
                a.ForceFresh = false;
                a.SessionNeverBegan = false;
                a.NewConversationBecause = SessionContinuity.ResumesBySessionId(_config.Current, AppOf(a)) ? SessionContinuity.BegunInWindow : null;
            }

            a.Running = true;
            a.WaitingForSessionSince = null;
            run = new RunRecord { RunId = Guid.CreateVersion7(), Handle = handle, SessionId = a.SessionId!.Value, StartedAt = now, FreshSession = fresh, HandStarted = true };
            a.RunId = run.RunId;
            a.Runs.Add(run);
        }

        var project = _config.Current.Project!;
        var token = _localTokens.Issue(new AgentBinding(project, handle, run.SessionId, run.RunId));
        var hash = LocalTokenRegistry.HashOf(token);
        var reg = _loops.Register(run.RunId, tool => _log.Write(LogKinds.Loop, handle, $"loop in hand-started run: {tool}"));
        via = via is AttachVia.Mcp ? AttachVia.Mcp : AttachVia.Run;
        KeepAttached(new AttachedEntry(run, hash, reg, ownerPid, isMcpSession: false, mcpSessionId: null, now, via, ReportRedactor.Redact(command), restartReason, origin)
        {
            Displaced = displaced,
        });
        lock (a.Gate)
        {
            a.LastAttachVia = via;
        }

        _store.SaveAttached(new AttachedRunRow(run.RunId, project, handle, run.SessionId, hash, ownerPid, run.StartedAt));
        Save();
        _log.Write(LogKinds.Wake, handle, "hand-started run attached");
        return (token, run.SessionId, run.RunId);
    }

    /// <summary>
    /// CB-1304: the refusal of a second session (without takeover) names the session holding the agent: its app and pid,
    /// the mcp (or run wrapper) pid, its folder and since when (local HH:mm; the full time when it started on an earlier
    /// day), and the agent's own work folder. Unknown parts are left out: a run restored after a client restart names
    /// only its pid and the time. Only the local caller (loopback) gets this text.
    /// </summary>
    private string HeldRefusal(string handle, AttachedEntry entry)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var parts = new List<string>();
        var o = entry.Origin;
        if (o?.LauncherApp is { Length: > 0 } app)
        {
            parts.Add(o.LauncherPid is { } lp ? $"{app} pid {lp.ToString(inv)}" : app);
        }
        else if (o?.LauncherPid is { } lp)
        {
            parts.Add($"app pid {lp.ToString(inv)}");
        }

        if (entry.OwnerPid is { } pid)
        {
            var kind = entry.Via switch
            {
                AttachVia.Mcp => "mcp pid",
                AttachVia.Run => "run pid",
                _ => "pid",
            };
            parts.Add($"{kind} {pid.ToString(inv)}");
        }

        if (o?.WorkDir is { Length: > 0 } cwd)
        {
            parts.Add($"cwd {cwd}");
        }

        var zone = _clock.LocalTimeZone;
        var started = TimeZoneInfo.ConvertTime(entry.Run.StartedAt, zone);
        var today = TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), zone);
        parts.Add(started.Date == today.Date ? $"since {started.ToString("HH:mm", inv)}" : $"since {entry.Run.StartedAt.ToString("u", inv)}");
        var own = _config.Current.Agents.GetValueOrDefault(handle)?.WorkDir is { Length: > 0 } w ? $", or run from {handle}'s own worktree {w}" : "";
        return $"{handle} is attached by another session ({string.Join(", ", parts)}): close it{own}.";
    }

    /// <summary>
    /// CB-81: puts back the local token of a hand-started run saved before a client restart, on first use. The agent
    /// list may not have reached the board yet (the board can be restarting too), so waiting for the sync would refuse
    /// the still-running wrapper's token and force a re-attach. The saved run must still be open in the agent's saved
    /// state and its wrapper must still be alive; otherwise its row is dropped and the token stays refused.
    /// </summary>
    public bool TryRestoreSavedToken(string? token, out Proxy.AgentBinding binding)
    {
        binding = default!;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var hash = LocalTokenRegistry.HashOf(token);
        var row = _savedAttached.Values.FirstOrDefault(r => string.Equals(r.TokenHash, hash, StringComparison.Ordinal));
        if (row is null)
        {
            return false;
        }

        var open = _saved.TryGetValue(row.Handle, out var saved)
            && saved.Runs is { } runs
            && runs.Any(r => r.RunId == row.RunId && r.EndedAt is null);
        var alive = row.OwnerPid is not { } pid || IsOwnerAlive(pid, row.StartedAt);
        if (!open || !alive)
        {
            _savedAttached.TryRemove(row.RunId, out _);
            _store.DeleteAttached(runId: row.RunId);
            return false;
        }

        binding = new Proxy.AgentBinding(row.Project, row.Handle, row.SessionId, row.RunId);
        _localTokens.Restore(row.TokenHash, binding);
        _log.Write(LogKinds.Wake, row.Handle, "local token of a hand-started run put back after the client restart (the wrapper still runs)");
        return true;
    }

    /// <summary>
    /// CB-334: ensures an attached run for a daemon-hosted HTTP MCP session (<c>POST /agents/{handle}/mcp</c>).
    /// Reuses the current MCP session attach and refreshes its heartbeat; starts a new attach (taking over any
    /// previous attach) on <c>initialize</c> or a new <c>Mcp-Session-Id</c>.
    /// </summary>
    /// <summary>
    /// CB-428: the binding of the agent's current attached session (a hand-started run or an MCP session), read without
    /// touching it (no heartbeat, no takeover); null when the agent is not attached here.
    /// </summary>
    public Proxy.AgentBinding? AttachedBinding(string handle)
    {
        if (_config.Current.Project is not { } project)
        {
            return null;
        }

        if (_agents.TryGetValue(handle, out var a))
        {
            lock (a.Gate)
            {
                return a.Running && a.RunId is { } id && _attached.TryGetValue(id, out var e)
                    ? new Proxy.AgentBinding(project, handle, e.Run.SessionId, e.Run.RunId)
                    : null;
            }
        }

        // CB-692: before SyncAgents runs after a client restart, a saved hand-started run whose wrapper is still
        // alive is already valid for TryRestoreSavedToken — treat it as attached for wait too.
        if (_saved.TryGetValue(handle, out var saved) && saved.Runs is { } runs)
        {
            var row = _savedAttached.Values.FirstOrDefault(r =>
                string.Equals(r.Handle, handle, StringComparison.Ordinal)
                && string.Equals(r.Project, project, StringComparison.Ordinal)
                && runs.Any(run => run.RunId == r.RunId && run.EndedAt is null));
            if (row is not null)
            {
                if (row.OwnerPid is { } pid && !IsOwnerAlive(pid, row.StartedAt))
                {
                    _savedAttached.TryRemove(row.RunId, out _);
                    _store.DeleteAttached(runId: row.RunId);
                    return null;
                }

                return new Proxy.AgentBinding(row.Project, row.Handle, row.SessionId, row.RunId);
            }
        }

        return null;
    }

    public async Task<Proxy.AgentBinding> EnsureMcpSessionAsync(string handle, string? mcpSessionId, bool isInitialize, CancellationToken ct = default)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            throw new KeyNotFoundException($"Agent '{handle}' is not homed on this device.");
        }

        // CB-1969: a late call of a session that has ended neither attaches the agent again nor takes it over. Asked under the
        // gate, where the agent becomes free: by then the ended session's id is remembered.
        void RefuseEndedSession()
        {
            if (!isInitialize && mcpSessionId is not null && _mcpSessions?.HasEnded(handle, mcpSessionId) == true)
            {
                throw new SessionEndedException($"MCP session {mcpSessionId}");
            }
        }

        var project = _config.Current.Project!;
        lock (a.Gate)
        {
            RefuseEndedSession();
            if (a.Running && a.RunId is { } existingId && _attached.TryGetValue(existingId, out var active)
                && !isInitialize
                && (mcpSessionId is null || active.McpSessionId is null || string.Equals(active.McpSessionId, mcpSessionId, StringComparison.Ordinal)))
            {
                active.IsMcpSession = true;
                if (mcpSessionId is not null && active.McpSessionId is null)
                {
                    active.McpSessionId = mcpSessionId;
                }

                active.LastHeartbeat = _clock.GetUtcNow();
                return new Proxy.AgentBinding(project, handle, active.Run.SessionId, active.Run.RunId);
            }
        }

        if (a.Running)
        {
            await ReleaseLostRunsAsync().ConfigureAwait(false);
        }

        lock (a.Gate)
        {
            if (a.Waking && !a.Running)
            {
                throw new InvalidOperationException($"Agent '{handle}' is starting a run: wait for it to start before opening an MCP session.");
            }

            RefuseRunStorm(a, handle, _clock.GetUtcNow());
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            Guid? previous = null;
            lock (a.Gate)
            {
                if (!a.Running)
                {
                    break;
                }

                if (a.RunId is not { } id || !_attached.TryGetValue(id, out var entry))
                {
                    throw new InvalidOperationException($"Agent '{handle}' is already running: the client started it itself. Pause it on this device first.");
                }

                if (!isInitialize
                    && (mcpSessionId is null || entry.McpSessionId is null || string.Equals(entry.McpSessionId, mcpSessionId, StringComparison.Ordinal)))
                {
                    entry.IsMcpSession = true;
                    if (mcpSessionId is not null && entry.McpSessionId is null)
                    {
                        entry.McpSessionId = mcpSessionId;
                    }

                    entry.LastHeartbeat = _clock.GetUtcNow();
                    return new Proxy.AgentBinding(project, handle, entry.Run.SessionId, entry.Run.RunId);
                }

                // CB-1084: two MCP sessions for one agent took it over from each other in a loop: each initialize took
                // the agent over, the displaced session got 404, re-initialized and took it back (muse-builder: 12 killed
                // runs in 4 min). One takeover stays allowed (an app that reloads starts a new session), but a second one
                // within McpLiveWindow, while the session that took over is in use, is refused and names that session.
                // The live session's own id re-initializing joins its run.
                if (entry.IsMcpSession)
                {
                    var live = entry.McpSessionId;
                    if (isInitialize && live is not null && string.Equals(live, mcpSessionId, StringComparison.Ordinal))
                    {
                        entry.LastHeartbeat = _clock.GetUtcNow();
                        return new Proxy.AgentBinding(project, handle, entry.Run.SessionId, entry.Run.RunId);
                    }

                    var at = _clock.GetUtcNow();
                    var quiet = at - entry.LastHeartbeat;
                    if (quiet < McpLiveWindow && a.LastMcpTakeoverAt is { } took && at - took < McpLiveWindow)
                    {
                        throw new InvalidOperationException(
                            $"Agent '{handle}' is in use by MCP session {live ?? "(still initializing)"} " +
                            $"(last call {(int)Math.Max(0, quiet.TotalSeconds)} s ago): one MCP session per agent. " +
                            $"Use that session, end it, or retry after it has been quiet for {(int)McpLiveWindow.TotalSeconds} s.");
                    }
                }

                RefuseEndedSession();
                previous = id;
                a.PendingWake = false;
            }

            if (await DetachAsync(previous.Value, TakenOverExitCode).ConfigureAwait(false))
            {
                _log.Write(LogKinds.Wake, handle, "mcp session taken over by a new session");
                lock (a.Gate)
                {
                    a.LastMcpTakeoverAt = _clock.GetUtcNow();
                }
            }
        }

        var now = _clock.GetUtcNow();
        RunRecord run;
        lock (a.Gate)
        {
            if (a.Running)
            {
                throw new InvalidOperationException($"Agent '{handle}' is already running.");
            }

            RefuseEndedSession();
            var fresh = a.SessionId is null || a.ForceFresh || a.SessionNeverBegan || a.NewConversationBecause is SessionContinuity.EndedOnBoard;
            if (fresh)
            {
                EndTokens(a, null);
                a.SessionId = Guid.CreateVersion7();
                a.SessionStartedAt = now;
                a.ForceFresh = false;
                a.SessionNeverBegan = false;
                a.NewConversationBecause = SessionContinuity.ResumesBySessionId(_config.Current, AppOf(a)) ? SessionContinuity.BegunInWindow : null;
            }

            a.Running = true;
            a.WaitingForSessionSince = null;
            run = new RunRecord { RunId = Guid.CreateVersion7(), Handle = handle, SessionId = a.SessionId!.Value, StartedAt = now, FreshSession = fresh, HandStarted = true };
            a.RunId = run.RunId;
            a.Runs.Add(run);
        }

        var binding = new Proxy.AgentBinding(project, handle, run.SessionId, run.RunId);
        var token = _localTokens.Issue(binding);
        var hash = LocalTokenRegistry.HashOf(token);
        var reg = _loops.Register(run.RunId, tool => _log.Write(LogKinds.Loop, handle, $"loop in mcp session: {tool}"));
        KeepAttached(new AttachedEntry(run, hash, reg, ownerPid: null, isMcpSession: true, mcpSessionId, now, AttachVia.Http, null));
        lock (a.Gate)
        {
            a.LastAttachVia = AttachVia.Http;
        }

        _store.SaveAttached(new AttachedRunRow(run.RunId, project, handle, run.SessionId, hash, null, run.StartedAt));
        Save();
        _log.Write(LogKinds.Wake, handle, "mcp session attached");
        return binding;
    }

    /// <summary>CB-334: refreshes the MCP session heartbeat and records any session id issued by the board.</summary>
    public void UpdateMcpSession(Guid runId, string? mcpSessionId)
    {
        if (!_attached.TryGetValue(runId, out var entry))
        {
            return;
        }

        if (_agents.TryGetValue(entry.Run.Handle, out var a))
        {
            lock (a.Gate)
            {
                entry.IsMcpSession = true;
                entry.LastHeartbeat = _clock.GetUtcNow();
                if (!string.IsNullOrEmpty(mcpSessionId))
                {
                    entry.McpSessionId = mcpSessionId;
                }
            }
        }
    }

    /// <summary>CB-334: ends the active daemon-hosted MCP session for <paramref name="handle"/> (on HTTP DELETE).</summary>
    public async Task<bool> EndMcpSessionAsync(string handle, string? mcpSessionId)
    {
        foreach (var (runId, entry) in _attached)
        {
            if (!entry.IsMcpSession || !string.Equals(entry.Run.Handle, handle, StringComparison.Ordinal))
            {
                continue;
            }

            if (mcpSessionId is not null && entry.McpSessionId is not null && !string.Equals(entry.McpSessionId, mcpSessionId, StringComparison.Ordinal))
            {
                continue;
            }

            return await DetachAsync(runId, 0).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// CB-369 (doctor --fix): releases one attached run the client holds whose owner process is gone, or whose daemon-hosted
    /// MCP session timed out. Detach only: unlike the sweep it ends no process (what the dead wrapper started is inferred
    /// from the process list, so the doctor only reports it). False when the run is unknown or its owner is still alive.
    /// </summary>
    public async Task<bool> ReleaseLostRunAsync(Guid runId)
    {
        if (!_attached.TryGetValue(runId, out var entry)) return false;
        var lost = entry.OwnerPid is { } pid
            ? !IsOwnerAlive(pid, entry.Run.StartedAt)
            : entry.IsMcpSession && _clock.GetUtcNow() - entry.LastHeartbeat > McpSessionTimeout;
        if (!lost || !await DetachAsync(runId, LostExitCode).ConfigureAwait(false)) return false;
        _log.Write(LogKinds.Info, entry.Run.Handle, $"doctor --fix released run {runId}: its owner is gone");
        return true;
    }

    /// <summary>
    /// Ends hand-started runs whose wrapper process is gone (it was killed, so its own "end" never came),
    /// or daemon-hosted MCP sessions whose heartbeat timed out; without this the agent stays "running" until
    /// the client restarts and every new attach is refused. Returns how many were released.
    /// </summary>
    public async Task<int> ReleaseLostRunsAsync()
    {
        var now = _clock.GetUtcNow();
        var released = 0;
        foreach (var (runId, entry) in _attached)
        {
            if (entry.OwnerPid is { } pid)
            {
                if (IsOwnerAlive(pid, entry.Run.StartedAt))
                {
                    continue;
                }

                // CB-366: what the dead wrapper started (a bridge, an app) must not keep running with the revoked token.
                await EndOrphansAsync(entry.Run.Handle, pid, entry.Run.StartedAt).ConfigureAwait(false);
                entry.Run.Error ??= $"lost: process {pid} is gone (the app was killed or crashed)"; // CB-417: the reason
                if (await DetachAsync(runId, LostExitCode).ConfigureAwait(false))
                {
                    released++;
                    _log.Write(LogKinds.Error, entry.Run.Handle, $"hand-started run ended without detaching (process {pid} is gone): released");
                }
            }
            else if (entry.IsMcpSession && now - entry.LastHeartbeat > McpSessionTimeout)
            {
                entry.Run.Error ??= $"lost: no MCP request or heartbeat for {McpSessionTimeout.TotalMinutes:0} min"; // CB-417: the reason
                if (await DetachAsync(runId, LostExitCode).ConfigureAwait(false))
                {
                    released++;
                    _log.Write(LogKinds.Wake, entry.Run.Handle, $"mcp session timed out (no heartbeat for {McpSessionTimeout.TotalMinutes:0}m): released");
                }
            }
        }

        return released;
    }

    /// <summary>CB-1676: recent lost/taken-over runs for this agent; caller holds <paramref name="a"/>'s gate.</summary>
    private (int Count, DateTimeOffset Until)? LostRunStorm(AgentState a, DateTimeOffset now)
    {
        var since = now - LostRunWindow;
        var recent = a.Runs
            .Where(r => r.EndedAt is { } ended && ended >= since && r.ExitCode is LostExitCode or TakenOverExitCode)
            .ToList();
        if (recent.Count < LostRunStormThreshold)
        {
            return null;
        }

        return (recent.Count, recent.Max(r => r.EndedAt!.Value) + LostRunWindow);
    }

    /// <summary>CB-1676: refuses a new session in a restart storm, sets the back-off and says why.</summary>
    private void RefuseRunStorm(AgentState a, string handle, DateTimeOffset now)
    {
        if (LostRunStorm(a, now) is not { } storm)
        {
            return;
        }

        var was = a.BackoffUntil;
        var until = was is { } prior && prior > storm.Until ? prior : storm.Until;
        a.BackoffUntil = until;
        if (was is null || was <= now)
        {
            _log.Write(LogKinds.Backoff, handle,
                $"run storm: {storm.Count} lost/taken-over runs in 5 min; no new session until {until:HH:mm:ss} UTC");
        }

        throw new InvalidOperationException(
            $"Agent '{handle}' is backing off after {storm.Count} lost/taken-over runs in the last 5 minutes: no new session until {until:HH:mm:ss} UTC. Check the client log and the app's session first.");
    }

    /// <summary>
    /// CB-366: ends the processes a dead run wrapper started (its children, which keep the wrapper's pid as their parent),
    /// so an orphaned bridge can't keep the port with a revoked token. Only processes that started after the run was
    /// attached count, so a reused pid never ends someone else's process.
    /// </summary>
    private async Task EndOrphansAsync(string handle, int wrapperPid, DateTimeOffset attachedAt)
    {
        if (SystemProbe is not { } probe) return;
        Doctor.SystemSnapshot snap;
        try
        {
            snap = await probe.SnapshotAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // best effort: the run is released either way
        catch (Exception)
#pragma warning restore CA1031
        {
            return;
        }

        // Review r1: Windows may already have given the dead wrapper's pid to a new process. Its children also have that
        // ParentPid, so only children that started before that new process can be the wrapper's.
        DateTimeOffset? reusedAt = null;
        if (snap.Find(wrapperPid) is { } holder)
        {
            if (holder.StartedAt is not { } h)
            {
                _log.Write(LogKinds.Info, handle, $"pid {wrapperPid} of the gone run wrapper is in use again and its start time is unknown: left its children alone");
                return;
            }
            reusedAt = h;
        }

        foreach (var child in snap.ChildrenOf(wrapperPid))
        {
            if (child.StartedAt is not { } at)
            {
                // Can't tell when it started, so can't tell whose it is: leave it (the doctor still reports an orphaned bridge).
                _log.Write(LogKinds.Info, handle, $"left {child.Name} (pid {child.Pid}) running: its start time is unknown, so it may not be the gone wrapper's");
                continue;
            }
            if (at < attachedAt.AddSeconds(-5) || (reusedAt is { } r && at >= r)) continue;
            KillTree(child.Pid);
            _log.Write(LogKinds.Error, handle, $"ended {child.Name} (pid {child.Pid}): its run wrapper {wrapperPid} is gone");
        }
    }

    /// <summary>
    /// CB-528: why a run a session took over ended (shown by status and on the Connected client page). CB-1100: the board
    /// reads the result <see cref="RunResults.TakenOver"/>, not this text; it starts with the prefix boards of the previous
    /// release still match (Coord.Client.Tests (ClientServerWireTests) checks it).
    /// </summary>
    public const string TakeoverReason = "stopped by takeover: a session took the agent over";

    private static bool IsRunGoing(AgentState a, Guid runId)
    {
        lock (a.Gate)
        {
            return a.Running && a.RunId == runId;
        }
    }

    /// <summary>CB-528: the headless run going now for an agent the client runs itself (null when none, or when a session is attached).</summary>
    public RunRecord? HeadlessRunNow(string handle)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return null;
        }

        lock (a.Gate)
        {
            return a.Running && a.RunId is { } id && !_attached.ContainsKey(id) ? a.Runs.LastOrDefault(r => r.RunId == id) : null;
        }
    }

    /// <summary>The exit code recorded for a hand-started run whose wrapper died without ending it.</summary>
    public const int LostExitCode = -1;

    /// <summary>CB-331: the exit code recorded for a hand-started run that a newer session of the agent took over.</summary>
    public const int TakenOverExitCode = -2;

    /// <summary>CB-86: the exit code recorded for a hand-started run whose agent token was revoked.</summary>
    public const int RevokedExitCode = -3;

    /// <summary>
    /// Ends one attached run and reports it. <paramref name="result"/> and <paramref name="error"/> override the outcome
    /// inferred from <paramref name="exitCode"/> (CB-86: a revoked run is killed with the reason, not a bare error).
    /// CB-1927: <paramref name="beforeFree"/> runs before the agent counts as free, so whoever restarts runs knows how this
    /// one ended before it can look; the report to the board, which can take long, comes after both.
    /// CB-3862: with <paramref name="waitForReport"/> false the call comes back once the end is saved: a board that does not
    /// answer holds a call for a minute. The report goes on by itself; a stop waits <see cref="ReportWait"/> for it, and what
    /// is not accepted by then is sent again after the next start.
    /// </summary>
    public async Task<bool> DetachAsync(Guid runId, int exitCode, string? result = null, string? error = null, Action? beforeFree = null,
        bool waitForReport = true)
    {
        if (!_attached.TryRemove(runId, out var entry))
        {
            return false;
        }

        var looping = _loops.IsLooping(runId);
        await _sessions.EndAsync(runId, "session ended").ConfigureAwait(false); // CB-1969: its token, MCP session and counters
        _store.DeleteAttached(runId: runId);
        var run = entry.Run;
        run.ExitCode = exitCode;
        run.EndedAt = _clock.GetUtcNow();
        run.LoopDetected = looping;
        run.Result = result ?? (run.LoopDetected ? RunResults.Loop
            : exitCode == 0 ? RunResults.Ok
            : exitCode == TakenOverExitCode ? RunResults.TakenOver
            : RunResults.Error);
        // CB-528: a run that ends without a note says why (status and the Connected client page show it).
        run.Error ??= error ?? exitCode switch
        {
            TakenOverExitCode => "stopped by takeover: a newer session took the agent over",
            LostExitCode => "lost: its wrapper ended without ending the run (killed or crashed)",
            0 => null,
            _ => $"exit code {exitCode}",
        };
        // CB-417: the console's Live sessions page lists lately ended sessions with the reason.
        _ended.Enqueue(new EndedSession(run.Handle, KindOf(entry), runId, run.StartedAt, run.EndedAt.Value, run.Error ?? "ended"));
        while (_ended.Count > EndedKept) _ended.TryDequeue(out _);
        try
        {
            beforeFree?.Invoke();
        }
        catch (Exception e)
        {
            _log.Write(LogKinds.Error, run.Handle, $"run ended, but how it ended was not recorded: {e.Message}"); // the agent must come free
        }

        var pending = false;
        Interlocked.Increment(ref _reporting); // CB-1354
        if (_agents.TryGetValue(run.Handle, out var a))
        {
            lock (a.Gate)
            {
                a.Running = false;
                a.RunId = null;
                if (!a.Waking && a.PendingWake && !_stopping)
                {
                    pending = true;
                    a.PendingWake = false;
                }
            }
        }

        // CB-3130: the wake that waited for this run starts whatever happens to its report.
        try
        {
            var report = SaveAndReportAsync(run); // saved when this comes back, whether or not the report is waited for
            if (waitForReport) await report;
            // CB-841: a run that ends on its own (not taken over, not revoked) hands the agent back to the newest session it
            // displaced whose process is still open, so the app's session stays attached and `wait` keeps working.
            if (exitCode != TakenOverExitCode && exitCode != RevokedExitCode && !_stopping && entry.Displaced.Count > 0)
            {
                await RestoreDisplacedAsync(run.Handle, entry.Displaced).ConfigureAwait(false);
            }
        }
        finally
        {
            // CB-1943: a console prompt queued behind this attached session starts now that it ended (when a push wake is not
            // already taking the agent); that wake ends its turn through FinishRunAsync, which calls OnWakeEnded too.
            if (!pending) Console?.OnWakeEnded(run.Handle);
            if (pending)
            {
                _ = WakeAsync(run.Handle, "push during attached run");
            }
        }

        return true;
    }

    /// <summary>
    /// CB-841: re-attaches the first displaced session whose process is still alive, carrying the older ones along. The
    /// restored run belongs to that process: its old token was revoked at the takeover, so its next call re-attaches
    /// without takeover and gets a new token for this same run (CB-664). Nothing happens when none is alive, or when
    /// another session attached in the meantime.
    /// </summary>
    private async Task RestoreDisplacedAsync(string handle, IReadOnlyList<DisplacedSession> displaced)
    {
        for (var i = 0; i < displaced.Count; i++)
        {
            var d = displaced[i];
            if (!IsOwnerAlive(d.Pid, d.StartedAt))
            {
                continue;
            }

            try
            {
                var (_, _, runId) = await AttachAsync(handle, d.Pid, takeover: false, d.Via, d.Command).ConfigureAwait(false);
                if (_attached.TryGetValue(runId, out var restored))
                {
                    restored.Displaced = [.. displaced.Skip(i + 1)];
                }

                _log.Write(LogKinds.Wake, handle, $"session of process {d.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)} re-attached: the newer session that took it over ended");
            }
            catch (InvalidOperationException)
            {
                // Someone attached in the meantime (or the client runs the agent itself): theirs wins.
            }

            return;
        }
    }

    // ───────────────────────── views ─────────────────────────

    /// <summary>
    /// CB-3925: why the client starts no run for this agent although it has no limit of its own: its app is paused on this
    /// computer. CB-4101: or a wake found no free run slot, so its work waits. Null when neither is so, or when the agent works in
    /// a session of its own, which takes no slot.
    /// </summary>
    public string? HeldUp(AgentState a)
    {
        if (AttachedFor(a.Handle) is not null || IsAttachedOnly(a.Handle) || KiloSession(a.Handle) is not null) return null;
        string? turnedAway;
        lock (a.Gate)
        {
            turnedAway = a.TurnedAway;
        }

        if (_slots.WhyPaused(ProviderOf(a), AccountOf(a)) is { } paused)
        {
            return paused
                   + (turnedAway is null ? "" : "; work is waiting for this agent");
        }

        return turnedAway is null ? null : $"work is waiting for this agent: {turnedAway}";
    }

    public AgentView View(AgentState a)
    {
        var now = _clock.GetUtcNow();
        var heldUp = HeldUp(a);
        lock (a.Gate)
        {
            var (status, detail) = a switch
            {
                { Paused: true } => ("paused", a.LocalPaused ? "paused on this device" : "paused by the board"),
                _ when a.LimitUntil > now => ("at limit", $"until {a.LimitUntil:u}"),
                { Running: true } => ("working", a.Card?.Key),
                _ when a.StuckReason is not null => ("stuck", a.StuckReason),
                { Retired: false, SignedOutReason: { } signedOut } => (a.BackoffUntil > now ? "waiting" : "idle", signedOut), // CB-2483
                _ when a.BackoffUntil > now => ("waiting", $"back-off until {a.BackoffUntil:HH:mm:ss}"),
                { Retired: true } => ("idle", "retired"),
                { WaitingForSessionSince: { } since } => ("no session", $"messages waiting since {since:HH:mm:ss}: attach a session"),
                _ when heldUp is not null => ("waiting", heldUp),
                _ => ("idle", null),
            };
            var today = now.UtcDateTime.Date;
            return new AgentView(
                a.Handle, a.ParticipantId, a.Name, a.App, a.Model, a.Roles, status, detail, a.Card?.Key ?? a.SessionCard,
                a.SessionId, a.SessionStartedAt, a.LastWakeAt, a.RunStarts.Count(t => t.UtcDateTime.Date == today),
                a.LastContextTokens, a.BackoffUntil > now ? a.BackoffUntil : null, a.LimitUntil > now ? a.LimitUntil : null,
                a.SameUnreadRepeats, a.LocalPaused, a.ForceFresh, a.RunId,
                !IsClaude(a.Handle) ? null : StartsInBypass(a.Handle) ? Server.StartModeAnswer.Bypass
                    : StartsInAuto(a.Handle) ? Server.StartModeAnswer.Auto : Server.StartModeAnswer.Checks);
        }
    }

    public IReadOnlyList<RunRecord> Runs(string? handle = null) =>
        _agents.Values
            .Where(a => handle is null || a.Handle == handle)
            .SelectMany(a =>
            {
                lock (a.Gate)
                {
                    return a.Runs.ToList();
                }
            })
            .OrderByDescending(r => r.StartedAt)
            .ToList();

    public IReadOnlyList<QueueItem> Queue(string handle)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return [];
        }

        lock (a.Gate)
        {
            return a.Queue.AsEnumerable().Reverse().ToList();
        }
    }

    // ───────────────────────── stop, save, restore (SOP 25) ─────────────────────────

    /// <summary>CB-1354: run reports on their way to the board (their runs have ended).</summary>
    private int _reporting;

    /// <summary>
    /// CB-1354: how long a stop waits for those reports once the runs have ended: an unreachable board must not use up the
    /// time the client has left to give its device back. Tests shorten it.
    /// </summary>
    public TimeSpan ReportWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>CB-3862: a stop was asked: from now on nothing that ends here starts a wake (<see cref="ShutdownAsync"/> does the rest).</summary>
    public void BeginStop() => _stopping = true;

    /// <summary>
    /// The client is stopping: no new wakes, running runs are stopped and recorded as interrupted (resumed in the same
    /// session after the start), the board gets their reports, and the state is saved.
    /// </summary>
    public async Task ShutdownAsync(TimeSpan wait, CancellationToken ct = default)
    {
        _stopping = true;
        foreach (var a in _agents.Values)
        {
            a.WakeTimer?.Dispose();
            bool running;
            lock (a.Gate)
            {
                running = a.Running;
            }

            if (running && !HandStarted(a))
            {
                // Stop marks the run; a process still starting is killed as soon as it starts (RunAsync checks).
                Stop(a, RunResults.Killed, InterruptedReason);
            }
        }

        // Wait for runs to end and for wakes that were claiming to give up.
        var until = DateTime.UtcNow + wait;
        while (_agents.Values.Any(Busy) && DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            foreach (var a in _agents.Values.Where(Busy))
            {
                Stop(a, RunResults.Killed, InterruptedReason);
            }

            try
            {
                await Task.Delay(50, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (_agents.Values.Any(Busy))
        {
            _log.Write(LogKinds.Error, null, "stop: a run did not end in time; it is resumed after the start");
        }

        // CB-1354: the reports of the runs that ended are on their way: the board gets them before the client goes.
        var reportUntil = DateTime.UtcNow + ReportWait;
        if (until < reportUntil) reportUntil = until;
        while (Volatile.Read(ref _reporting) > 0 && DateTime.UtcNow < reportUntil && !ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(20, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (Volatile.Read(ref _reporting) > 0)
        {
            _log.Write(LogKinds.Error, null, "stop: the board did not answer a run's report in time; it is sent again after the start");
        }

        Save();

        // A hand-started run lives outside the client: it is kept for the next start, not waited for (SOP 25).
        bool Busy(AgentState a)
        {
            lock (a.Gate)
            {
                return (a.Running && !HandStartedLocked(a)) || a.Waking;
            }
        }
    }

    private bool HandStarted(AgentState a)
    {
        lock (a.Gate)
        {
            return HandStartedLocked(a);
        }
    }

    private bool HandStartedLocked(AgentState a) => a.RunId is { } id && _attached.ContainsKey(id);

    /// <summary>
    /// CB-1969: keeps a hand-attached or MCP session. What the client holds for it ends with its entry in the registry; how the
    /// run ended, the saved row and the report stay with <see cref="DetachAsync"/>, which alone ends it (also after 15 quiet
    /// minutes, <see cref="McpSessionTimeout"/>).
    /// </summary>
    private void KeepAttached(AttachedEntry entry)
    {
        var run = entry.Run;
        _attached[run.RunId] = entry;
        _sessions.Register(
            new SessionEntry(run.RunId, entry.IsMcpSession ? SessionKind.McpProxy : SessionKind.Attach, _project ?? "", run.Handle, run.StartedAt, null),
            _ =>
            {
                _localTokens.RevokeHash(entry.TokenHash);
                entry.LoopReg.Dispose();
                _mcpSessions?.End(run.RunId);
                return ValueTask.CompletedTask;
            });
    }

    /// <summary>Deletes saved hand-started runs (one agent's, or all when null) so a revoked token never comes back after a restart.</summary>
    private void ForgetAttached(string? handle)
    {
        SessionPusher?.StopWatches();
        foreach (var row in _savedAttached.Values.Where(r => handle is null || string.Equals(r.Handle, handle, StringComparison.Ordinal)).ToList())
        {
            _savedAttached.TryRemove(row.RunId, out _);
        }

        foreach (var entry in _attached.Values.Where(e => handle is null || string.Equals(e.Run.Handle, handle, StringComparison.Ordinal)).ToList())
        {
            _localTokens.RevokeHash(entry.TokenHash);
        }

        if (handle is null)
        {
            _store.DeleteAttached();
        }
        else if (_project is not null)
        {
            _store.DeleteAttached(project: _project, handle: handle);
        }
    }

    /// <summary>Writes every agent's state (and the saved state of agents not synced yet) to the local database, in order.</summary>
    public void Save()
    {
        lock (_saveGate)
        {
            SaveCore();
        }
    }

    /// <summary>Under <see cref="_saveGate"/>: snapshots and commits, so saves land in the order they were taken.</summary>
    private void SaveCore()
    {
        var state = new SavedAgents();
        foreach (var (h, saved) in _saved)
        {
            state.Agents[h] = saved;
        }

        foreach (var a in _detached.Values.Concat(_agents.Values))
        {
            state.Agents[a.Handle] = Snapshot(a);
        }

        try
        {
            _store.Save(_project, state);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _log.Write(LogKinds.Error, null, $"could not save the agent state: {e.Message}");
        }
    }

    private static SavedAgent Snapshot(AgentState a)
    {
        lock (a.Gate)
        {
            return new SavedAgent
            {
                SessionId = a.SessionId,
                CliSessionId = a.CliSessionId,
                CliSessionDir = a.CliSessionDir,
                SessionStartedAt = a.SessionStartedAt,
                SessionCard = a.SessionCard,
                LastContextTokens = a.LastContextTokens,
                SessionCost = a.SessionCost,
                ForceFresh = a.ForceFresh,
                SessionNeverBegan = a.SessionNeverBegan,
                NewConversationBecause = a.NewConversationBecause,
                InterruptedUnseen = a.InterruptedUnseen,
                ClaimUnansweredSince = a.ClaimUnansweredSince,
                ClaimedMessages = [.. a.ClaimedMessages],
                ClaimedCard = a.ClaimedCard,
                LastStartFailed = a.LastStartFailed,
                StartFailures = a.StartFailures,
                LastProgressNote = a.LastProgressNote,
                LastRunFingerprint = a.LastRunFingerprint,
                SameUnreadRepeats = a.SameUnreadRepeats,
                StuckReported = a.StuckReported,
                StuckReason = a.StuckReason,
                BackoffLevel = a.BackoffLevel,
                BackoffUntil = a.BackoffUntil,
                LocalPaused = a.LocalPaused,
                LimitUntil = a.LimitUntil,
                LastWakeAt = a.LastWakeAt,
                RunId = a.RunId,
                ResumeInterrupted = a.ResumeInterrupted,
                InterruptedCard = a.InterruptedCard,
                InterruptedMessages = [.. a.InterruptedMessages],
                DiedRuns = a.DiedRuns,
                Background = [.. a.Activity.Background],
                LostBackground = a.LostBackground,
                RunStarts = [.. a.RunStarts],
                Runs = [.. a.Runs.TakeLast(AgentStateStore.KeepRuns)],
                Queue = [.. a.Queue.TakeLast(AgentStateStore.KeepQueue)],
            };
        }
    }

    /// <summary>
    /// The run's end is on disk before it is reported. The caller has counted it in <see cref="_reporting"/> before the run
    /// stopped counting as running; it is taken off here, once the board has the report or it waits for a retry.
    /// </summary>
    private async Task SaveAndReportAsync(RunRecord run)
    {
        try
        {
            Save();
            await ReportAsync(run);
        }
        finally
        {
            Interlocked.Decrement(ref _reporting);
        }
    }

    /// <summary>Reports a run once: marked reported (and saved) only when the board accepted it (CB-85: retried in the background).</summary>
    private async Task ReportAsync(RunRecord run)
    {
        var report = ToReport(run);
        if (await TrySendAsync(run.Handle, "run report", () => SendRunReportAsync(run.Handle, report)))
        {
            MarkReported(run);
            return;
        }

        QueueReportRetry(new PendingReport(run.Handle, "run report", () => SendRunReportAsync(run.Handle, report), () => MarkReported(run)));
    }

    private void MarkReported(RunRecord run)
    {
        var a = Find(run.Handle) ?? _detached.GetValueOrDefault(run.Handle);
        if (a is not null)
        {
            lock (a.Gate)
            {
                run.Reported = true;
            }
        }
        else
        {
            run.Reported = true;
        }

        Save();
    }

    private async Task SendRunReportAsync(string handle, RunReport report)
    {
        var token = await _deviceTokens.GetAsync(CancellationToken.None);
        await _api.ReportRunAsync(token, _config.Current.Project!, handle, report, CancellationToken.None);
    }

    private async Task SendLimitReportAsync(string handle, LimitReport report)
    {
        var token = await _deviceTokens.GetAsync(CancellationToken.None);
        await _api.ReportLimitAsync(token, _config.Current.Project!, handle, report, CancellationToken.None);
        if (Find(handle) is not { } a) return;
        lock (a.Gate)
        {
            if (a.LimitFound == report.Until) a.LimitTakenAt = _clock.GetUtcNow();
        }
    }

    /// <summary>
    /// False when the board did not take it, also when it did not answer in time: a time-out is an OperationCanceledException
    /// too, and only with the host's own stop signal does that mean a stop (CB-3130).
    /// </summary>
    private async Task<bool> TrySendAsync(string handle, string what, Func<Task> send)
    {
        try
        {
            await send().ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException || !_reportRetryCts.IsCancellationRequested)
        {
            _log.Write(LogKinds.Error, handle, $"{what} failed: {e.Message}");
            return false;
        }
    }

    private void QueueReportRetry(PendingReport report)
    {
        _pendingReports.Enqueue(report);
        StartReportRetry();
    }

    private void StartReportRetry()
    {
        if (_reportRetryCts.IsCancellationRequested || Interlocked.CompareExchange(ref _reportRetryRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(RetryReportsAsync);
    }

    /// <summary>CB-85: retries each pending report with back-off until the board accepts it (or the host stops).</summary>
    private async Task RetryReportsAsync()
    {
        var delay = 0;
        try
        {
            while (!_pendingReports.IsEmpty && !_reportRetryCts.IsCancellationRequested)
            {
                await Task.Delay(ReportRetryDelays[Math.Min(delay++, ReportRetryDelays.Length - 1)], _reportRetryCts.Token).ConfigureAwait(false);
                var count = _pendingReports.Count;
                for (var i = 0; i < count && !_reportRetryCts.IsCancellationRequested; i++)
                {
                    if (!_pendingReports.TryDequeue(out var pending)) break;
                    if (await TrySendAsync(pending.Handle, pending.What, pending.Send).ConfigureAwait(false))
                    {
                        pending.Sent?.Invoke();
                    }
                    else
                    {
                        _pendingReports.Enqueue(pending);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // host stopped
        }
        finally
        {
            Interlocked.Exchange(ref _reportRetryRunning, 0);
            if (!_pendingReports.IsEmpty) StartReportRetry();
        }
    }

    /// <summary>
    /// Copies the saved state in. The run that was going when the client stopped is marked interrupted (and resumed).
    /// Returns the runs the board has not accepted yet: that one, and recent ones whose report did not get through.
    /// </summary>
    private List<RunRecord> Restore(AgentState a, SavedAgent s)
    {
        a.SessionId = s.SessionId;
        a.CliSessionId = s.CliSessionId;
        a.CliSessionDir = s.CliSessionDir;
        a.SessionStartedAt = s.SessionStartedAt;
        a.SessionCard = s.SessionCard;
        a.LastContextTokens = s.LastContextTokens;
        a.SessionCost = s.SessionCost;
        a.ForceFresh = s.ForceFresh;
        a.SessionNeverBegan = s.SessionNeverBegan;
        a.NewConversationBecause = s.NewConversationBecause;
        a.InterruptedUnseen = s.InterruptedUnseen;
        a.LastStartFailed = s.LastStartFailed;
        a.StartFailures = s.StartFailures is 0 && s.LastStartFailed ? 1 : s.StartFailures; // state saved before CB-32
        a.LastProgressNote = s.LastProgressNote;
        a.LastRunFingerprint = s.LastRunFingerprint;
        a.SameUnreadRepeats = s.SameUnreadRepeats;
        a.StuckReported = s.StuckReported;
        a.StuckReason = s.StuckReason;
        a.BackoffLevel = s.BackoffLevel;
        a.BackoffUntil = s.BackoffUntil;
        a.LocalPaused = s.LocalPaused;
        a.LimitUntil = s.LimitUntil;
        a.LastWakeAt = s.LastWakeAt;
        a.ResumeInterrupted = s.ResumeInterrupted;
        a.InterruptedCard = s.InterruptedCard;
        a.InterruptedMessages = s.InterruptedMessages ?? [];
        a.ClaimUnansweredSince = s.ClaimUnansweredSince;
        a.ClaimedMessages = s.ClaimedMessages ?? [];
        a.ClaimedCard = s.ClaimedCard;
        if (a.ClaimedMessages.Count > 0 || a.ClaimedCard is not null) KeepClaimedForNextRun(a); // CB-2973: the client ended before their run began
        a.DiedRuns = s.DiedRuns;
        a.LostBackground = s.LostBackground;
        a.RunStarts.AddRange(s.RunStarts ?? []);
        a.Runs.AddRange(s.Runs ?? []);
        a.Queue.AddRange(s.Queue ?? []);

        var now = _clock.GetUtcNow();
        var kept = KeepAttachedRun(a, s);
        var cut = a.Runs.LastOrDefault(r => r.EndedAt is null && r != kept && (s.RunId is null || r.RunId == s.RunId));
        if (cut is not null)
        {
            cut.EndedAt = now;
            cut.Result = RunResults.Killed;
            cut.Error = InterruptedReason;
            if (!cut.HandStarted)
            {
                a.ResumeInterrupted = true;
                a.InterruptedCard = cut.Card;
                a.InterruptedMessages = [.. cut.AllMessages];
                if (s.Background is { Count: > 0 } background) a.LostBackground = new LostBackground(background, InterruptedReason); // CB-2351
            }
        }

        foreach (var r in a.Runs.Where(r => r.EndedAt is null && r != cut && r != kept))
        {
            r.EndedAt = now; // an older run never closed: closed now, reported below
            r.Result = RunResults.Killed;
            r.Error ??= InterruptedReason;
        }

        return [.. a.Runs.Where(r => !r.Reported && r.EndedAt is { } e && now - e < TimeSpan.FromDays(1))];
    }

    /// <summary>
    /// A hand-started run open when the client stopped, whose wrapper process is still alive, is kept (SOP 25
    /// "Hand-started runs"): its saved token hash is put back, so the process's local token keeps working with the
    /// same session and run. A saved run whose wrapper is gone is forgotten and closed like any cut-off run.
    /// </summary>
    private RunRecord? KeepAttachedRun(AgentState a, SavedAgent s)
    {
        var open = a.Runs.LastOrDefault(r => r.EndedAt is null && r.HandStarted && (s.RunId is null || r.RunId == s.RunId));
        if (open is null || !_savedAttached.TryRemove(open.RunId, out var row) || !string.Equals(row.Handle, a.Handle, StringComparison.Ordinal))
        {
            return null;
        }

        if (row.OwnerPid is { } pid)
        {
            if (!IsOwnerAlive(pid, open.StartedAt))
            {
                _store.DeleteAttached(runId: row.RunId);
                return null;
            }

            a.Running = true;
            a.RunId = open.RunId;
            _localTokens.Restore(row.TokenHash, new AgentBinding(row.Project, a.Handle, row.SessionId, row.RunId));
            var handle = a.Handle;
            var reg = _loops.Register(open.RunId, tool => _log.Write(LogKinds.Loop, handle, $"loop in hand-started run: {tool}"));
            KeepAttached(new AttachedEntry(open, row.TokenHash, reg, pid, isMcpSession: false, mcpSessionId: null, _clock.GetUtcNow()));
            _log.Write(LogKinds.Wake, handle, $"hand-started run kept across the restart (process {pid} still runs)");
            return open;
        }

        a.Running = true;
        a.RunId = open.RunId;
        _localTokens.Restore(row.TokenHash, new AgentBinding(row.Project, a.Handle, row.SessionId, row.RunId));
        var mcpHandle = a.Handle;
        var mcpReg = _loops.Register(open.RunId, tool => _log.Write(LogKinds.Loop, mcpHandle, $"loop in mcp session: {tool}"));
        KeepAttached(new AttachedEntry(open, row.TokenHash, mcpReg, ownerPid: null, isMcpSession: true, mcpSessionId: null, _clock.GetUtcNow()));
        _log.Write(LogKinds.Wake, mcpHandle, "mcp session kept across the restart");
        return open;
    }

    public void Dispose()
    {
        _reportRetryCts.Cancel();
        _slots.Eased -= OnPauseEased; // the slots outlive one project's host
        foreach (var a in _agents.Values)
        {
            a.WakeTimer?.Dispose();
        }
    }

    // ───────────────────────── helpers ─────────────────────────

    private bool Update(string handle, Action<AgentState> change, string message)
    {
        if (!_agents.TryGetValue(handle, out var a))
        {
            return false;
        }

        lock (a.Gate)
        {
            change(a);
        }

        _log.Write(LogKinds.Info, handle, message);
        Save();
        return true;
    }

    private void Stop(AgentState a, string result, string reason, bool immediate = false)
    {
        Guid? runId;
        lock (a.Gate)
        {
            runId = a.RunId;
            // CB-2642: a wake still starting has no run yet; the STOP cancels that start before its run begins.
            // An interrupt with a message is not a STOP: the start goes on, and its message is in the prompt.
            if (runId is null && a.Waking && result != RunResults.Interrupted)
            {
                a.StopBeforeStart = reason;
                if (a.CheckStop is { IsCancellationRequested: false } check)
                {
                    _log.Write(LogKinds.Info, a.Handle, $"stopping the agent's check: {reason}");
                    _ = check.CancelAsync(); // not here: ending the app takes seconds and this lock is held
                }
            }
        }

        if (runId is { } id)
        {
            StopRun(a, id, result, reason, immediate);
        }
    }

    private void StopRun(AgentState a, Guid runId, string result, string reason, bool immediate = false)
    {
        IAgentProcess? process;
        lock (a.Gate)
        {
            if (a.RunId != runId || a.StopResult is not null)
            {
                return;
            }

            a.StopResult = result;
            a.StopReason = reason;
            process = a.Process;
        }

        _log.Write(result == RunResults.Loop ? LogKinds.Loop : result == RunResults.Timeout ? LogKinds.Timeout : LogKinds.Info, a.Handle, $"stopping run: {reason}");
        if (process is not null)
        {
            if (immediate)
            {
                _log.Write(LogKinds.Info, a.Handle, "killed at once (the console Kill: no polite-stop wait)");
                process.Kill();
            }
            else
            {
                StopProcess(a, process);
            }
        }
    }

    /// <summary>
    /// CB-498: how long the graceful stop's steps wait (the polite stop, then SIGTERM where there is one, then the kill).
    /// Tests shorten it.
    /// </summary>
    public StopTimings StopTimings { get; set; } = StopTimings.Default;

    // CB-498: the one stop path (sop-v2 D12): polite stop, wait, terminate, wait, kill the tree. In the background: the run
    // loop sees the process exit and records the run with the stop's result and reason.
    private void StopProcess(AgentState a, IAgentProcess process) =>
        _ = Task.Run(async () =>
        {
            try
            {
                var how = await process.StopAsync(StopTimings).ConfigureAwait(false);
                _log.Write(LogKinds.Info, a.Handle, how switch
                {
                    StopHow.Polite => "run stopped politely (Ctrl-Break / SIGINT)",
                    StopHow.Terminated => "run stopped on SIGTERM",
                    StopHow.Killed => "run did not stop on the polite stop: its process tree was killed",
                    _ => "run had already ended",
                });
            }
#pragma warning disable CA1031 // a failed stop must not crash the host: fall back to the kill
            catch (Exception e)
#pragma warning restore CA1031
            {
                _log.Write(LogKinds.Error, a.Handle, $"graceful stop failed ({e.Message}): killing the run");
                process.Kill();
            }
        });

    private void ScheduleWake(AgentState a, DateTimeOffset at, string reason)
    {
        a.WakeTimer?.Dispose();
        var due = at - _clock.GetUtcNow();
        if (due < TimeSpan.Zero)
        {
            due = TimeSpan.Zero;
        }

        lock (a.Gate)
        {
            a.NextWakeAt = _clock.GetUtcNow() + due;
        }

        a.WakeTimer = _clock.CreateTimer(_ =>
        {
            lock (a.Gate)
            {
                a.NextWakeAt = null;
            }

            _ = WakeAsync(a.Handle, reason);
        }, null, due, Timeout.InfiniteTimeSpan);
    }

    private static void RecordQueue(AgentState a, ClaimResponse claim, Guid session, DateTimeOffset now, string state)
    {
        lock (a.Gate)
        {
            foreach (var m in claim.Messages)
            {
                a.Queue.Add(new QueueItem(m.Number, m.Priority, m.From, m.Title, m.Card, m.StillOpen, now, session, state));
            }

            if (a.Queue.Count > 200)
            {
                a.Queue.RemoveRange(0, a.Queue.Count - 200);
            }
        }
    }

    private async Task<string?> TryRoleBriefAsync(string handle, string project, Guid sessionId, CancellationToken ct)
    {
        try
        {
            var token = await _agentTokens.GetAsync(handle, sessionId, ct);
            return await _api.GetRoleBriefAsync(token, project, handle, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write(LogKinds.Error, handle, $"role brief unavailable: {e.Message}");
            return null;
        }
    }

    private async Task<bool> TryReportAsync(string handle, RunReport report, CancellationToken ct)
    {
        if (await TrySendAsync(handle, "run report", () => SendRunReportAsync(handle, report)))
        {
            return true;
        }

        QueueReportRetry(new PendingReport(handle, "run report", () => SendRunReportAsync(handle, report), null));
        return false;
    }

    private static RunReport ToReport(RunRecord r) => new(
        r.SessionId, r.StartedAt, r.EndedAt ?? r.StartedAt, r.Result ?? RunResults.Error, r.ExitCode, r.FreshSession,
        r.ContextTokens, r.TokensIn, r.TokensOut, r.MessageNumbers, r.UnreadFingerprint, r.Error, r.LoopDetected,
        r.Card, r.Summary, r.CostUsd, r.TranscriptPath, r.HandStarted, r.PaidByUse);
}

/// <summary>
/// CB-1304: where an attaching session comes from: the app above it (CB-697), that app's pid and the session's folder
/// (CB-1254). Kept with the attached run in memory only, to name the holder when a second session is refused.
/// </summary>
public sealed record AttachOrigin(string? LauncherApp, int? LauncherPid, string? WorkDir);
