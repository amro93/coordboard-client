using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-357: how each agent homed on this client runs and where to open it, for the board's <i>Connected client</i> page and
/// the client's own local page. Paths and command lines only: the command is built from the adapter's template with the
/// session id and model filled in and <c>&lt;prompt&gt;</c> for the prompt; the environment (where the local token
/// travels) is never read, and command lines are passed through <see cref="ReportRedactor"/>.
/// </summary>
public sealed partial class AgentReportBuilder
{
    private readonly AgentHost _host;
    private readonly ConfigStore _config;
    private readonly IWorkspaceProbe _probe;
    private readonly TimeProvider _clock;
    private readonly Func<string, string?> _find;
    private readonly string _userProfile;
    private readonly string? _claudeHome; // null: the default folder of Claude's settings
    private readonly IAgentAppCatalog _apps;
    private readonly AgentCliRegistry? _clis;
    private readonly Func<string, bool?>? _kiloBusy;
    private readonly Func<string, string?>? _kiloModel;
    private readonly Func<string, string?>? _kiloPermission;
    private readonly GateProbe? _gates;
    private readonly KiloPortProbe? _kiloPorts;
    private readonly WorkRulesService? _rules;

    /// <summary>CB-4349: whether this client runs as root (tests replace it).</summary>
    internal bool RunsAsRoot { get; set; } = Claude.ClaudeStartArgs.RunsAsRoot;

    /// <summary>CB-727: the model names Claude Code takes (<c>--model</c>), offered on the board's agent page.</summary>
    private static readonly string[] ClaudeModels = ["opus", "sonnet", "haiku"];
    private readonly ConcurrentDictionary<string, (string Status, string? Reason, DateTimeOffset Since)> _since = new(StringComparer.Ordinal);

    /// <param name="host">The agents homed here and their attached sessions.</param>
    /// <param name="config">client.json: the agents' folders and the app command templates.</param>
    /// <param name="probe">Reads the work folder's branch.</param>
    /// <param name="clock">The time, for statuses and their "since".</param>
    /// <param name="find">Finds a command (tests replace it): <see cref="CommandResolver.TryFind"/>.</param>
    /// <param name="userProfile">The user's home folder, where Claude Code keeps its transcripts (tests replace it).</param>
    /// <param name="clis">Optional per-machine CLI registry (CB-501).</param>
    /// <param name="kiloBusy">CB-693: whether a turn is running in the agent's live Kilo session; null when unknown.</param>
    /// <param name="kiloModel">CB-705: the model the agent's live Kilo session runs ("provider/model"); null when unknown.</param>
    /// <param name="gates">CB-1310: the machine's running test gate (its gate lock); null: none is read.</param>
    /// <param name="kiloPorts">CB-1739: whether a Kilo session's local server still listens; null: not probed.</param>
    /// <param name="kiloPermission">CB-1587: the permission prompt a Kilo session's running turn waits on ("bash: git push"); null: none.</param>
    /// <param name="rules">CB-2493: the command list and what each agent can do with it; null: not reported.</param>
    /// <param name="apps">The app catalog (names and settings files); tests may replace it.</param>
    public AgentReportBuilder(AgentHost host, ConfigStore config, IWorkspaceProbe probe, TimeProvider clock, Func<string, string?>? find = null, string? userProfile = null, AgentCliRegistry? clis = null,
        Func<string, bool?>? kiloBusy = null, Func<string, string?>? kiloModel = null, GateProbe? gates = null, KiloPortProbe? kiloPorts = null,
        Func<string, string?>? kiloPermission = null, IAgentAppCatalog? apps = null, WorkRulesService? rules = null)
    {
        _rules = rules;
        _kiloPermission = kiloPermission;
        _gates = gates;
        _kiloPorts = kiloPorts;
        _host = host;
        _config = config;
        _probe = probe;
        _clock = clock;
        _find = find ?? CommandResolver.TryFind;
        _claudeHome = userProfile is null ? null : Path.Combine(userProfile, ".claude");
        _userProfile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _apps = apps ?? AgentAppCatalog.Default;
        _clis = clis;
        _kiloBusy = kiloBusy;
        _kiloModel = kiloModel;
    }

    /// <summary>
    /// The client's version: the informational version with its commit cut to 7 characters (<c>10.0.0+5f3c3cd</c>), so the
    /// board's Devices page can tell whether the client runs the board's build (CB-724). No commit: the version alone.
    /// </summary>
    public static string? ClientVersion =>
        typeof(AgentReportBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion is { } v
            ? ShortVersion(v)
            : typeof(AgentReportBuilder).Assembly.GetName().Version?.ToString();

    /// <summary>CB-724: <c>10.0.0+5f3c3cdd56...</c> to <c>10.0.0+5f3c3cd</c>; a version without a commit stays as it is.</summary>
    public static string ShortVersion(string informational)
    {
        ArgumentNullException.ThrowIfNull(informational);
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        if (plus < 0) return informational;
        var commit = informational[(plus + 1)..];
        return commit.Length == 0 ? informational[..plus] : $"{informational[..plus]}+{commit[..Math.Min(7, commit.Length)]}";
    }

    /// <summary>
    /// CB-724: a cheap fingerprint of what the board's Devices page shows per agent (its status, whether a session is
    /// attached, a live Kilo session): no git or PATH probe, so <see cref="Hosting.ClientStatusPulse"/> can compare it every
    /// few seconds and send the full report only when it changed.
    /// </summary>
    public string StatusSignature()
    {
        var now = _clock.GetUtcNow();
        var parts = new List<string>();
        var gate = _gates?.Running() ?? [];
        var queue = _gates?.Queue() ?? [];
        foreach (var a in _host.Agents.OrderBy(x => x.Handle, StringComparer.Ordinal))
        {
            string status;
            lock (a.Gate)
            {
                status = Status(a, now).Status + (a.SignedOutReason is null ? "" : ":signed out");
                if (OwnRun(a) is { } own) status += $":run {own.RunId}"; // CB-4263: also when the status is another one, or a new run follows at once
            }

            if (_host.HeldUp(a) is { } held) status += ":" + held; // CB-3925, CB-4101: also when the pause gets shorter
            status += $":v{AppliedSettings(a)}"; // CB-3608: whoever changed the settings waits for this
            if (FolderRefusal(a.Handle) is { } refusal) status += ":" + refusal; // CB-3608: a refusal, or its end, is heard of at once

            var attached = _host.AttachedFor(a.Handle) is not null ? "a" : "-";
            // CB-1739: the port probe runs here too (at most every 5 s), so a Kilo session that stopped, or came back, is
            // reported on the next 4 s pulse instead of the 30 s sync.
            var kilo = _host.KiloSession(a.Handle) is { } ks
                ? _kiloPorts?.Stopped(a.Handle, ks.Port) == true ? "ks"
                    : _kiloBusy?.Invoke(a.Handle) == true ? _kiloPermission?.Invoke(a.Handle) is { } perm ? $"kp:{perm}" : "kb" : "k"
                : "-";
            // CB-1310: a gate starting or ending in the agent's folder is a change the board hears of at once.
            // CB-1764: so is taking, losing or moving up the gate queue (the board shows its position and ETA).
            var gated = GateFor(gate, a.Handle) is not null ? "g" : TicketFor(queue, a.Handle) is { } t ? $"q{t.Position}" : "-";
            var permission = _host.Console?.PendingPermissionSummary(a.Handle) ?? "-";
            // CB-2497: changed rules, or a refusal during a run, reach the board at the next pulse.
            var (canWork, whyNot) = CanWork(a);
            parts.Add($"{a.Handle}:{status}:{attached}:{kilo}:{gated}:{permission}:{(canWork == false ? whyNot : canWork is null ? "-" : "w")}:{Notice(a)}");
            // CB-3617: changed start options, and the end of the session that still had the old ones.
            parts.Add($"{string.Join(';', _host.ClaudeOptions.ForBoard(a.Handle))}:{_host.ClaudeOptions.RunsWithOld(_host, a.Handle)}");
        }

        if (_rules is not null) parts.Add(_rules.Signature()); // CB-2493: a yes or a finished check shows at the next pulse
        return string.Join('|', parts);
    }

    /// <summary>The whole report: this client and every agent homed on it.</summary>
    public ClientReport BuildClient()
    {
        var cfg = _config.Current;
        var agents = _host.Agents.OrderBy(a => a.Handle, StringComparer.Ordinal).Select(Build).ToList();
        var dirs = cfg.Agents.Values.Select(v => v.WorkDir).Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!).ToList();
        return new ClientReport(ClientVersion, _config.LocalPort, CommonRoot(dirs), agents, _clis?.AllStatuses, _rules?.Report(), TestQueue: _gates?.Load(),
            RunsAsRoot: RunsAsRoot);
    }

    public AgentReport Build(AgentState a)
    {
        var applied = AppliedSettings(a); // CB-3762: before the folder and its refusal are read below, so both belong to this version
        var cfg = _config.Current;
        var local = cfg.Agents.GetValueOrDefault(a.Handle);
        var now = _clock.GetUtcNow();
        var attached = _host.AttachedFor(a.Handle);

        string? serverApp, lastVia, card;
        Guid? session;
        DateTimeOffset? sessionStarted, nextWake;
        string status;
        string? reason;
        string? lastTranscript;
        OwnRunReport? run;
        lock (a.Gate)
        {
            // CB-4263: the card the status reason names ("working on ..."), so the board says the same while the run waits for a gate.
            run = OwnRun(a) is { } own ? new OwnRunReport(Math.Max(0, (now - own.StartedAt).TotalSeconds), a.Card?.Key) { StartedAt = own.StartedAt } : null;
            serverApp = a.App;
            lastVia = a.LastAttachVia;
            card = a.Card?.Key ?? a.SessionCard;
            session = a.SessionId;
            sessionStarted = a.SessionStartedAt;
            (status, reason) = Status(a, now);
            nextWake = new[] { a.NextWakeAt, a.BackoffUntil, a.LimitUntil }.Where(t => t > now).Min();
            lastTranscript = a.Runs.LastOrDefault(r => r.SessionId == a.SessionId && !string.IsNullOrWhiteSpace(r.TranscriptPath))?.TranscriptPath;
        }

        var appKey = DefaultAdapters.NormalizeApp(local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : serverApp ?? "generic");
        var appName = _apps.DisplayName(appKey, serverApp);
        var workDir = string.IsNullOrWhiteSpace(local?.WorkDir) ? null : local!.WorkDir;
        var branch = workDir is null ? null : _probe.Branch(workDir);
        // CB-2176: Kilo headless sessions run with auto-approve on by default (kiloAutoApprove = false opts out), shown
        // on the board's Agents page so the PO sees the permission mode the session actually runs with. Only report on
        // when the flag is on and the folder's kilo.json really allows the tools (an explicit ask/deny stays off).
        var kiloConfig = workDir is null ? null : Path.Combine(workDir, KiloAutoApprove.FileName);
        var autoApprove = appKey == "kilo-code"
            ? (local?.KiloAutoApprove ?? true) && KiloAutoApprove.IsOn(kiloConfig) ? "on" : "off"
            : null;
        // CB-1310: a test gate running in the agent's work folder is work, whatever the mode: an attached session running a
        // long gate makes no board call for half an hour, and its card must keep its claim lease.
        var gate = GateFor(_gates?.Running() ?? [], a.Handle);
        var refusal = FolderRefusal(a.Handle);
        // CB-1708: an agent whose work folder is gone can't run: the board's sync view says so and how to fix it.
        if (workDir is not null && status is "idle" or "listening" or "no session" && !_probe.FolderExists(workDir))
        {
            status = NoWorkFolder;
            // CB-3633: and why the client could not make it again.
            reason = $"its work folder {workDir} does not exist"
                + (refusal?.StartsWith(AgentFolders.SetUpFailed(Path.GetFullPath(workDir)), StringComparison.Ordinal) == true ? $": {refusal}" : "");
        }
        // CB-3608: so can one whose folder the client refuses: idle would mean it is free, and the board would offer it work.
        // CB-3762: also while it waits after failed runs: no run starts after the wait either.
        else if (refusal is not null && status is "idle" or "no session" or "waiting")
        {
            status = NoWorkFolder;
            reason = refusal;
        }
        if (gate is not null && status is "idle" or "listening")
        {
            status = "working";
            reason = $"running a gate: {gate.Text}";
        }
        // CB-1764: waiting for a gate is shown on the board as waiting, with its place in the queue and estimated wait.
        // A queue ticket wins over the generic busy/working reason too: a turn blocked in gate-lock.sh wait is still busy.
        var ticket = gate is null ? TicketFor(_gates?.Queue() ?? [], a.Handle) : null;
        if (ticket is not null && status is "idle" or "listening" or "working")
        {
            status = "waiting";
            reason = $"queued for a gate: {ticket.Text}";
        }
        // CB-2177: an ACP permission request is an idle/working reason the board shows, not a silent wait.
        if (_host.Console?.PendingPermissionSummary(a.Handle) is { } pendingPermission)
        {
            status = "waiting";
            reason = $"waiting for approval: {pendingPermission} — approve or deny it on the board";
        }

        // CB-3925: an agent without a limit of its own that the client starts for nothing, because its app hit one here.
        // CB-4101: or whose work waits for a free run slot.
        if (status == "idle" && reason is null && _host.HeldUp(a) is { } heldUp)
        {
            (status, reason) = ("waiting", heldUp);
        }

        var since = Since(a.Handle, status, reason, now);

        // CB-1943: a live ACP console session (e.g. a terminal session attached next to it) keeps the agent client-run:
        // the console stays live and queues prompts behind the attached session instead of turning read-only.
        var consoleOpen = _host.Console?.IsOpen(a.Handle) == true;
        // CB-2087: an ACP bridge agent's own HTTP MCP session is not hand-attached (see AcpBridge, shared with the
        // console queue). Reporting mcp-attached made the console read-only despite the ACP badge. The board derives
        // attached from this mode alone (AttachedIdle), so no server/frontend ACP override is needed.
        var acpBridge = AcpBridge.IsOwnHttpMcpSession(DefaultAdapters.AcpOf(local, appKey), attached, _host.IsAttachedOnly(a.Handle));
        var mode = attached is not null && !consoleOpen && !acpBridge
            ? attached.ViaMcp ? AgentModes.McpAttached : AgentModes.RunAttached
            : _host.IsAttachedOnly(a.Handle)
                ? lastVia is AttachVia.Mcp or AttachVia.Http || (lastVia is null && McpSettingsFile(appKey, workDir) is not null) ? AgentModes.McpAttached : AgentModes.RunAttached
                : AgentModes.ClientRun;

        // CB-545: a live Kilo session the client pushes prompts into (the last push error, if any, is the status reason).
        var kiloSession = _host.KiloSession(a.Handle);
        // CB-2816: the agent works in the session a person attached; a Kilo session that died beside it says nothing about it.
        if (kiloSession is not null && attached is not null && mode != AgentModes.ClientRun && _kiloPorts?.Stopped(a.Handle, kiloSession.Port) == true)
        {
            kiloSession = null;
        }
        if (kiloSession is not null)
        {
            mode = AgentModes.KiloSession;
            if (_host.SessionPusher?.LastError(a.Handle) is { } pushError)
            {
                // CB-558: the board then tells a sender that the session will not see the message until it is prompted.
                status = AgentModes.KiloPushFailed;
                reason = pushError;
            }
            else if (_kiloPorts?.Stopped(a.Handle, kiloSession.Port) == true)
            {
                // CB-1739: nothing listens on the session's port (it died with a reboot or crash): stopped now, not after
                // the next push fails. The board shows it as Session stopped.
                status = AgentModes.KiloPushFailed;
                reason = KiloPortProbe.Reason(kiloSession.Port);
            }
            else if (status is "idle" or "working" or "listening")
            {
                // CB-693: the client reads the live conversation, so "working" means a turn is running and otherwise the
                // session is between turns. Paused, at limit and other guards keep their own status.
                status = _kiloBusy?.Invoke(a.Handle) == true ? "working" : "listening";
                reason = status == "working" ? "a turn is running in its Kilo session" : null;
                // CB-1587: a turn that waits on a permission prompt nobody answers is not working: it is stuck until a
                // person approves it in the Kilo window, or the session is restarted.
                if (status == "working" && _kiloPermission?.Invoke(a.Handle) is { } permission)
                {
                    status = "waiting";
                    reason = $"waiting for permission ({permission}): approve it in the Kilo window, or run coordboard-client kilo-session {a.Handle} --restart";
                }
                else if (gate is not null && status == "listening")
                {
                    status = "working";
                    reason = $"running a gate: {gate.Text}";
                }
                else if (ticket is not null && status is "listening" or "idle" or "working")
                {
                    status = "waiting";
                    reason = $"queued for a gate: {ticket.Text}";
                }
            }
        }

        // CB-3762: the report has one status, and another one (working, paused, at its limit, waiting for an approval) can stand
        // where the refusal belongs. Then the settings don't count as applied yet, or the board's edit window would take the new
        // folder for a good one. Decided here, after the last line that changes the status.
        if (refusal is not null && status != NoWorkFolder)
        {
            applied = 0;
        }

        // CB-705: the model the live Kilo session really runs, so the board shows that instead of the model given at
        // agent_connect. Other modes leave it null: their model is the one the board configured.
        var model = kiloSession is not null ? _kiloModel?.Invoke(a.Handle) : null;

        // CB-727: the models the board may offer for this agent (a Kilo session's configured providers; Claude Code's
        // model names), and the run-settings version applied here.
        var models = kiloSession is not null ? _host.SessionPusher?.ModelChoices(a.Handle)
            : appKey == "claude-code" ? ClaudeModels : null;

        var byHand = appKey == Claude.ClaudeOptions.App && _host.BypassSetByHand(a.Handle); // CB-3615
        if (mode != AgentModes.ClientRun)
        {
            // An interactive session: the app keeps its own conversation, the board can't start its next turn.
            return new AgentReport(a.Handle, mode, appName, null, null, null, null, workDir, branch, session, sessionStarted, null, null,
                attached?.WrapperPid, attached?.WrapperCommand ?? (mode == AgentModes.McpAttached && attached?.Via is AttachVia.Mcp ? $"coordboard-client mcp {a.Handle}" : null),
                attached?.AttachedAt, mode == AgentModes.McpAttached ? McpSettingsFile(appKey, workDir) : null, status, reason, since, nextWake, model, models, applied, gate?.Text, autoApprove, StartModeByHand: byHand,
                StartOptions: StartOptions(appKey, a.Handle), QueuedGate: ticket?.Text, Bypass: _host.BypassReport(a.Handle), Auto: _host.AutoReport(a.Handle));
        }

        var template = DefaultAdapters.Resolve(cfg, local?.App ?? serverApp ?? "generic");
        string? fresh = null, resume = null, foundAt = null, via = null;
        if (!string.IsNullOrWhiteSpace(template.Command))
        {
            var claude = appKey == Claude.ClaudeOptions.App ? _host.WithNextMode(a.Handle, _host.ClaudeOptions.ForReport(a.Handle, a.Model, _find(template.Command))) : null;
            fresh = Line(template, a.Handle, cfg.Project ?? "", session, workDir, freshSession: true, a.Model, claude);
            resume = template.ResumeArgs.Count > 0 ? Line(template, a.Handle, cfg.Project ?? "", session, workDir, freshSession: false, a.Model, claude) : null;
            foundAt = _find(template.Command);
            if (foundAt is not null)
            {
                var configured = cfg.Adapters.TryGetValue(appKey, out var c) && !string.IsNullOrWhiteSpace(c.Command);
                via = CommandResolver.IsBundledClaude(foundAt) ? CliFoundVia.ClaudeDesktop
                    : configured ? CliFoundVia.Configured
                    : CliFoundVia.Path;
            }
        }

        var (canWork, whyNot) = CanWork(a);
        string? transcript = null, open = null;
        if (appKey == "claude-code" && session is { } sid)
        {
            transcript = lastTranscript ?? (workDir is null ? null : ClaudeTranscriptPath(_userProfile, workDir, sid));
            var exe = foundAt is null || via == CliFoundVia.Path ? "claude" : ReportRedactor.Quote(foundAt);
            open = $"{exe} --resume {sid}";
        }

        return new AgentReport(a.Handle, mode, appName, fresh, resume, foundAt, via, workDir, branch, session, sessionStarted, transcript, open,
            // CB-2783: a session started by hand goes on beside an open console: the board keeps showing it (not an ACP bridge's own session).
            null, null, acpBridge ? null : attached?.AttachedAt,
            McpSettingsFile(appKey, workDir), // CB-1450: the setup card reads that the permissions are written
            status, reason, since, nextWake, model, models, applied, gate?.Text, autoApprove, canWork, whyNot, _rules?.Readiness(a.Handle), Notice(a), byHand,
            StartOptions(appKey, a.Handle), QueuedGate: ticket?.Text, Run: run, Bypass: _host.BypassReport(a.Handle), Auto: _host.AutoReport(a.Handle));
    }

    /// <summary>CB-3617: a Claude Code agent's own start options, for the board to show; an empty list says that it has none.</summary>
    private StartOptionsReport? StartOptions(string appKey, string handle) => appKey == Claude.ClaudeOptions.App
        ? new StartOptionsReport(_host.ClaudeOptions.ForBoard(handle), _host.ClaudeOptions.RunsWithOld(_host, handle))
        : null;

    /// <summary>
    /// The board's run-settings version applied here; 0 while the folder that came with it is still judged (CB-3608), so the board
    /// never calls a refused one applied. CB-3762: the version is read first: when its check is over by then, its refusal is known.
    /// </summary>
    private int AppliedSettings(AgentState a)
    {
        int version;
        lock (a.Gate)
        {
            version = a.AppliedSettingsVersion;
        }

        return _host.CheckingFolder(a.Handle) ? 0 : version;
    }

    /// <summary>CB-3608: why the client starts no run for the agent; null for one that works in a session of its own, which needs no run.</summary>
    private string? FolderRefusal(string handle) =>
        _host.AttachedFor(handle) is not null || _host.IsAttachedOnly(handle) || _host.KiloSession(handle) is not null
            ? null : _host.Folders?.Refusal(handle);

    /// <summary>CB-2497: may the agent change files? Only for a Claude Code agent the client starts itself; else not known.</summary>
    private (bool? CanWork, string? Reason) CanWork(AgentState a)
    {
        var cfg = _config.Current;
        var local = cfg.Agents.GetValueOrDefault(a.Handle);
        var app = local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : a.App ?? "generic";
        if (DefaultAdapters.NormalizeApp(app) != "claude-code") return (null, null);
        var args = _host.AsItStarts(a.Handle, DefaultAdapters.Resolve(cfg, app).FreshArgs); // CB-3615: the mode it starts in, not one set by hand
        var check = _host.ClaudeWork.Check(a.Handle, local?.WorkDir, args);
        // CB-3616: a wrong start option starts nothing: the board hears which one, never its value.
        if (_host.WithNextMode(a.Handle, _host.ClaudeOptions.ForReport(a.Handle, a.Model, _find(DefaultAdapters.Resolve(cfg, app).Command ?? ""))).Problems is { Count: > 0 } wrong)
        {
            return (false, $"a start option for Claude Code is wrong ({string.Join(", ", wrong.Select(p => Claude.ClaudeStartArgs.Short(p.Option)).Distinct())}), so the agent does not start: correct it in the client on that computer");
        }

        if (_rules?.HeldBack(a.Handle) is { } held) return (false, held); // CB-2493
        // CB-2304 (review round 2): the same answer as the hold on claims and the doctor: the rules a headless run reads (no
        // command permissions approved, or an edit or git commit they refuse) mean the agent can't work yet, with the reason.
        var (allowed, why) = local?.WorkDir is { Length: > 0 } folder ? Setup.HeadlessPermissions.Assess(folder, args, _claudeHome) : (true, null);
        // CB-2493: no rules because nobody said yes yet is said in those words, before any rule that is missing is named.
        if (!allowed && why == Setup.HeadlessPermissions.NoRulesReason && _rules?.WaitsForYes == true) return (false, Setup.WorkRules.WaitsReason);
        if (check.CanWork == false) return (false, Setup.RulesOverview.WithYes(cfg, check.Reason));
        if (!allowed) return (false, Setup.RulesOverview.WithYes(cfg, why));

        return check;
    }

    /// <summary>CB-2919: older or wider rules than the list, for an agent the client starts itself; null when there is nothing to say.</summary>
    private RulesNotice? Notice(AgentState a)
    {
        var cfg = _config.Current;
        return cfg.Agents.GetValueOrDefault(a.Handle) is { IsAttachedOnly: false } local
               && Setup.RulesOverview.Of(cfg, a.Handle, local, _claudeHome, _host.StartsUnasked(a.Handle)) is { } r && (r.WaitsForYes || r.Wider is not null)
            ? new(r.WaitsForYes, r.Wider) : null;
    }

    /// <summary>CB-1310: the running gate that runs in the agent's work folder (or below it), else null. CB-3533: in any place.</summary>
    private GateProbe.Gate? GateFor(IReadOnlyList<GateProbe.Gate> gates, string handle)
    {
        if (gates.Count == 0) return null;
        var workDir = _config.Current.Agents.GetValueOrDefault(handle)?.WorkDir;
        return string.IsNullOrWhiteSpace(workDir) ? null : gates.FirstOrDefault(g => GateProbe.InFolder(g.Dir, workDir));
    }

    /// <summary>CB-1764: the agent's queue ticket when it waits in the gate queue for its work folder, else null.</summary>
    private GateProbe.GateTicket? TicketFor(IReadOnlyList<GateProbe.GateTicket> queue, string handle)
    {
        if (queue.Count == 0) return null;
        var workDir = _config.Current.Agents.GetValueOrDefault(handle)?.WorkDir;
        if (string.IsNullOrWhiteSpace(workDir)) return null;
        return queue.FirstOrDefault(t => GateProbe.InFolder(t.Dir, workDir));
    }

    /// <summary>CB-1708: the status of an agent whose configured work folder does not exist.</summary>
    public const string NoWorkFolder = "no work folder";

    /// <summary>The agent's status and why, in the words of the board's client page.</summary>
    public static (string Status, string? Reason) Status(AgentState a, DateTimeOffset now) => a switch
    {
        { Paused: true } => ("paused", a.LocalPaused ? "paused on this device" : "paused by the board"),
        _ when a.LimitUntil > now => ("at limit", $"at its usage limit until {a.LimitUntil.Value.ToString("u", CultureInfo.InvariantCulture)}"),
        { Running: true } => ("working", a.Card?.Key is { } k ? $"working on {k}" : "working"),
        _ when a.StuckReason is not null => ("stuck", $"stuck: {a.StuckReason}"),
        // CB-2483: before the back-off, which only says that runs failed; the client tries again when it is over.
        { Retired: false, SignedOutReason: { } signedOut } => (a.BackoffUntil > now ? "waiting" : "idle", signedOut),
        _ when a.BackoffUntil > now => ("waiting", $"backing off after failed runs until {a.BackoffUntil.Value.ToString("u", CultureInfo.InvariantCulture)}"),
        { Retired: true } => ("idle", "retired"),
        { WaitingForSessionSince: { } } => ("no session", "messages are waiting: attach a session"),
        _ => ("idle", null),
    };

    /// <summary>CB-4263: the run the client itself started and that still goes; not a session a person attached. Under the agent's gate.</summary>
    private static RunRecord? OwnRun(AgentState a) =>
        a is { Running: true, RunId: { } id } ? a.Runs.LastOrDefault(r => r.RunId == id && !r.HandStarted) : null;

    /// <summary>Since when the agent has had this status (as seen by this client since it started).</summary>
    private DateTimeOffset Since(string handle, string status, string? reason, DateTimeOffset now) =>
        _since.AddOrUpdate(handle, _ => (status, reason, now), (_, old) => old.Status == status && old.Reason == reason ? old : (status, reason, now)).Since;

    private static string? Line(AdapterConfig template, string handle, string project, Guid? session, string? workDir, bool freshSession, string? model,
        Claude.ClaudeStartArgs? claude = null)
    {
        var spec = new TemplateAdapter("report", template).Build(new RunContext(
            handle, project, model, session ?? Guid.Empty, freshSession, "<prompt>", workDir, LocalToken: "", McpUrl: "<mcp-url>"));
        // CB-3616: the agent's own start options, without the text a person added to its instructions.
        var line = ReportRedactor.CommandLine(spec.FileName, (claude?.Before(spec.Args) ?? spec.Args).Select(x => Claude.ClaudeStartArgs.Show(x)));
        // No session yet: show where its id goes rather than a zero guid.
        return session is null ? line?.Replace(Guid.Empty.ToString(), "<session>", StringComparison.Ordinal) : line;
    }

    /// <summary>
    /// Where Claude Code keeps a session's transcript: <c>~/.claude/projects/&lt;folder&gt;/&lt;session&gt;.jsonl</c>, the folder
    /// being the work folder with every character that is not a letter or digit replaced by <c>-</c>.
    /// </summary>
    public static string ClaudeTranscriptPath(string userProfile, string workDir, Guid session) =>
        Path.Combine(userProfile, ".claude", "projects", ProjectSlug(workDir), session + ".jsonl");

    public static string ProjectSlug(string workDir) => NotAlphanumeric().Replace(workDir.TrimEnd('\\', '/'), "-");

    /// <summary>The MCP settings file <c>link</c> writes for the app (only when it exists): never its contents.</summary>
    public string? McpSettingsFile(string appKey, string? workDir) =>
        _apps.ExistingSettingsFile(appKey, workDir, _userProfile);

    /// <summary>The folder every agent work folder sits in (the machine's agent work-folder root), or null.</summary>
    public static string? CommonRoot(IReadOnlyList<string> dirs)
    {
        if (dirs.Count == 0)
        {
            return null;
        }

        var parts = dirs.Select(d => d.TrimEnd('\\', '/').Split('\\', '/')).ToList();
        if (parts.Count == 1)
        {
            return Doctor.PortablePath.DirectoryName(dirs[0].TrimEnd('\\', '/'));
        }

        var n = 0;
        while (parts.All(p => p.Length > n) && parts.All(p => string.Equals(p[n], parts[0][n], StringComparison.OrdinalIgnoreCase)))
        {
            n++;
        }

        if (n == 0)
        {
            return null;
        }

        var sep = dirs[0].Contains('\\', StringComparison.Ordinal) ? "\\" : "/";
        var root = string.Join(sep, parts[0].Take(n));
        return root.EndsWith(':') ? root + sep : root;
    }

    [GeneratedRegex("[^a-zA-Z0-9]")]
    private static partial Regex NotAlphanumeric();
}
