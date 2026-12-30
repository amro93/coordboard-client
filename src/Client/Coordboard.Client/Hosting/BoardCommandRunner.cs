using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Doctor;
using Coordboard.Client.Server;
using Coordboard.Client.Update;

namespace Coordboard.Client.Hosting;

/// <summary>CB-725: one board command as the push carries it; CB-1713 adds the console fields.</summary>
public sealed record BoardCommand(Guid Id, Guid DeviceId, string Kind, string? Agent, bool Force,
    Guid? ConsoleSessionId = null, string? Text = null, string? Choice = null, string? RequestedBy = null, string? Fingerprint = null,
    IReadOnlyList<PromptFile>? Files = null)
{
    /// <summary>The command in a <c>control</c> push (<c>{kind:"command", id, deviceId, command, agent, force}</c>), or null.</summary>
    public static BoardCommand? From(PushEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var d = e.Data;
        if (e.Kind != "command" || d.ValueKind != JsonValueKind.Object) return null;
        if (!TryGuid(d, "id", out var commandId)) return null;
        if (!TryGuid(d, "deviceId", out var deviceId)) return null;
        if (!d.TryGetProperty("command", out var c) || c.ValueKind != JsonValueKind.String) return null;
        var agent = d.TryGetProperty("agent", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        var force = d.TryGetProperty("force", out var f) && f.ValueKind == JsonValueKind.True;
        Guid? session = TryGuid(d, "consoleSessionId", out var sid) ? sid : null;
        var text = d.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var choice = d.TryGetProperty("choice", out var ch) && ch.ValueKind == JsonValueKind.String ? ch.GetString() : null;
        var by = d.TryGetProperty("requestedBy", out var rb) && rb.ValueKind == JsonValueKind.String ? rb.GetString() : null;
        by ??= d.TryGetProperty("by", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
        var fingerprint = d.TryGetProperty("fingerprint", out var fp) && fp.ValueKind == JsonValueKind.String ? fp.GetString() : null;
        return new BoardCommand(commandId, deviceId, c.GetString()!, agent, force, session, text, choice, by, fingerprint, FilesOf(d));
    }

    /// <summary>CB-1758: the files of a console prompt. One this client can't read is kept as unknown, so the prompt is refused and never runs without it.</summary>
    private static List<PromptFile>? FilesOf(JsonElement d)
    {
        if (!d.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0) return null;
        return [.. files.EnumerateArray().Select(f => new PromptFile(TryGuid(f, "id", out var id) ? id : Guid.Empty,
            f.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "", f.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "",
            f.TryGetProperty("size", out var s) && s.TryGetInt64(out var size) ? size : 0))];
    }

    private static bool TryGuid(JsonElement obj, string property, out Guid id)
    {
        id = default;
        return obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetGuid(out id);
    }
}

/// <summary>What a command did: its final step (done, failed, refused) and a plain reason.</summary>
public sealed record BoardCommandOutcome(string Status, string Detail);

/// <summary>The client actions a board command runs (the console's own; a fake in tests).</summary>
public interface IBoardCommandActions
{
    /// <summary>True while the agent is in a turn (a supervised run, or a busy Kilo session).</summary>
    bool InTurn(string handle);

    bool IsKilo(string handle);

    bool IsHandAttached(string handle);

    bool Knows(string handle);

    Task<string> StartAsync(string handle, CancellationToken ct);

    string Stop(string handle);

    Task<BoardCommandOutcome> RestartAsync(string handle, CancellationToken ct);

    /// <summary>Opens the agent's window. <paramref name="progress"/> gets what the window waits for, for the page (CB-3636).</summary>
    Task<BoardCommandOutcome> OpenWindowAsync(string handle, Func<string, Task>? progress, CancellationToken ct);

    string Fresh(string handle);

    Task<BoardCommandOutcome> FixAsync(CancellationToken ct);

    /// <summary>False when this project's services cannot restart the client (a second project on the same client).</summary>
    bool CanRestartClient => true;

    /// <summary>CB-4183: why a restart would leave the computer without a working client; null when it can be done.</summary>
    string? RestartProblem => null;

    /// <summary>Starts the restart helper and stops this client shortly after (the done step goes out first).</summary>
    void RestartClient();

    /// <summary>
    /// CB-1448: installs one agent app from the client's own recipe list through the install service (the board's approval on
    /// the card comes first). <paramref name="progress"/> gets the step the install reaches after the approval (the board shows
    /// "installing" only from then on). The default refuses, so a test double or an older actions class keeps compiling.
    /// </summary>
    Task<BoardCommandOutcome> InstallAppAsync(string app, string who, Func<string, Task>? progress, CancellationToken ct) =>
        Task.FromResult(new BoardCommandOutcome("refused", "this client cannot install apps: update it"));
}

/// <summary>
/// CB-725: runs the commands the board sends to this device. Each command goes received (the board may answer "do not
/// run": expired or already finished, e.g. a replayed push), working, then done / failed / refused with a plain reason.
/// Stop and restart are refused while the agent is in a turn unless the command says "stop anyway" (force). Every command
/// also goes to the local action log.
/// </summary>
public sealed class BoardCommandRunner(
    IServerApi api,
    ConfigStore config,
    IBoardCommandActions actions,
    ActivityLog log,
    AgentStateStore? state = null,
    TimeProvider? clock = null,
    ConsoleSessionManager? console = null,
    WorkRulesService? rules = null,
    PromptFiles? promptFiles = null)
{
    /// <summary>CB-1448: the apps the board may ask this client to install: names with a recipe in <see cref="CliInstallCatalog"/>.</summary>
    public static readonly string[] BoardInstallApps = ["claude-code", "kilo-code", "codex", "antigravity"];

    /// <summary>CB-1969: how many command ids are remembered against a second push of the same command.</summary>
    internal const int SeenKept = 1000;

    private readonly Lock _gate = new();
    private readonly RecentIds<Guid> _seen = new(SeenKept);

    // One lane per agent, only while a command of it runs or waits (CB-1969).
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Lane
    {
        /// <summary>CB-2945: ends when the command that came last is over; the next one waits for it.</summary>
        public Task Last { get; set; } = Task.CompletedTask;

        public int Users { get; set; }

        /// <summary>CB-1758: how many Stops wait in this lane; no files are fetched for a prompt before them.</summary>
        public int Stops { get; set; }

        /// <summary>CB-1758: ends the fetching of the files of the prompt that has the turn; null while none is fetched.</summary>
        public CancellationTokenSource? Fetch { get; set; }
    }

    /// <summary>CB-2945: one command's place in its agent's lane: it runs when <paramref name="Before"/>, the command that came before it, is over.</summary>
    private sealed record Place(string Agent, Lane Lane, bool Stops, Task Before)
    {
        public TaskCompletionSource Over { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>CB-1758: what a person sends to end the agent's work: it doesn't wait for files that are on their way.</summary>
    private static bool EndsFetch(string kind) => kind is "console.cancel" or "console.dequeue" or "console.close" or "agent.stop" or "agent.restart";

    internal (int Seen, int Lanes) Kept
    {
        get
        {
            lock (_gate)
            {
                return (_seen.Count, _lanes.Count);
            }
        }
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// Starts the command in the background when it is for this device (the push loop is never held up). CB-2945: it takes its
    /// place here, in the order of the pushes: of several background tasks, any may be the first to run.
    /// </summary>
    public Task? Handle(PushEvent e)
    {
        if (BoardCommand.From(e) is not { } c || config.Current.DeviceId != c.DeviceId || !IsNew(c.Id)) return null;
        var place = Enter(c);
        return Task.Run(() => RunAsync(c, place, CancellationToken.None));
    }

    private bool IsNew(Guid id)
    {
        lock (_gate)
        {
            return _seen.TryAdd(id);
        }
    }

    private Place Enter(BoardCommand c)
    {
        var agent = c.Agent ?? "";
        lock (_gate)
        {
            if (!_lanes.TryGetValue(agent, out var lane))
            {
                _lanes[agent] = lane = new Lane();
            }

            var place = new Place(agent, lane, EndsFetch(c.Kind), lane.Last);
            lane.Last = place.Over.Task;
            lane.Users++;
            if (place.Stops)
            {
                lane.Stops++;
                _ = lane.Fetch?.CancelAsync(); // its callbacks run elsewhere, not under this lock
            }

            return place;
        }
    }

    private void Leave(Place place)
    {
        lock (_gate)
        {
            if (place.Stops) place.Lane.Stops--;
            if (--place.Lane.Users == 0) _lanes.Remove(place.Agent);
        }

        // One that gave up waiting lets the next one go only when the one before it is over, too.
        if (place.Before.IsCompleted) place.Over.TrySetResult();
        else _ = place.Before.ContinueWith(_ => place.Over.TrySetResult(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Runs one command. Commands for one agent (or for the client itself) run one at a time in the order they came, so a
    /// Stop then a Start never interleave; different agents run side by side.
    /// </summary>
    public Task<BoardCommandOutcome?> RunAsync(BoardCommand c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        return RunAsync(c, Enter(c), ct);
    }

    private async Task<BoardCommandOutcome?> RunAsync(BoardCommand c, Place place, CancellationToken ct)
    {
        try
        {
            await place.Before.WaitAsync(ct).ConfigureAwait(false);
            return await RunInTurnAsync(c, place.Lane, ct).ConfigureAwait(false);
        }
        finally
        {
            Leave(place);
        }
    }

    private async Task<BoardCommandOutcome?> RunInTurnAsync(BoardCommand c, Lane lane, CancellationToken ct)
    {
        if (config.Current is not { Project: { } project, DeviceId: { } device }) return null;
        string? token = null;
        var started = false;
        try
        {
            token = BoardBearer.Device; // CB-1958: AuthHandler sends the device token and renews it after a 401
            var go = await api.ReportDeviceCommandAsync(token, project, device, c.Id, "received", null, ct).ConfigureAwait(false);
            if (!go.Run)
            {
                log.Write(LogKinds.Push, c.Agent, $"board command {c.Kind} not run: {go.Reason ?? go.Status}");
                return null;
            }

            started = true;
            var outcome = await ExecuteAsync(c, lane, token, project, device, ct).ConfigureAwait(false);
            log.Write(outcome.Status == "done" ? LogKinds.Info : LogKinds.Error, c.Agent, $"board command {c.Kind}: {outcome.Status}: {outcome.Detail}");
            state?.AddAction(project, c.Agent ?? "device", _clock.GetUtcNow(), "board:" + c.Kind, outcome.Detail, outcome.Status == "done", "board");
            started = false; // the final step is being reported: a failure from here on is the report's, not the action's
            await api.ReportDeviceCommandAsync(token, project, device, c.Id, outcome.Status, outcome.Detail, ct).ConfigureAwait(false);
            if (c.Kind == "client.restart" && outcome.Status == "done") actions.RestartClient();
            return outcome;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Write(LogKinds.Error, c.Agent, $"board command {c.Kind} could not be run or reported: {e.Message}");
            if (started && token is not null)
            {
                // The action threw after the command was taken: say so on the board, else it reads "expired" later.
                state?.AddAction(project, c.Agent ?? "device", _clock.GetUtcNow(), "board:" + c.Kind, e.Message, false, "board");
                try
                {
                    await api.ReportDeviceCommandAsync(token, project, device, c.Id, "failed", e.Message, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception report) when (report is not OperationCanceledException)
                {
                    log.Write(LogKinds.Error, c.Agent, $"board command {c.Kind}: the failure could not be reported either: {report.Message}");
                }
            }

            return new BoardCommandOutcome("failed", e.Message);
        }
    }

    /// <summary>CB-1758: fetches the files of a prompt; a Stop that came or comes meanwhile ends it.</summary>
    private async Task<(IReadOnlyList<LocalPromptFile> Files, string? Refusal)> FetchAsync(Lane lane, Func<CancellationToken, Task<(IReadOnlyList<LocalPromptFile>, string?)>> fetch)
    {
        using var stop = new CancellationTokenSource();
        lock (_gate)
        {
            if (lane.Stops > 0) return ([], PromptFiles.Stopped);
            lane.Fetch = stop;
        }

        try
        {
            return await fetch(stop.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                lane.Fetch = null;
            }
        }
    }

    private async Task<BoardCommandOutcome> ExecuteAsync(BoardCommand c, Lane lane, string token, string project, Guid device, CancellationToken ct)
    {
        var h = c.Agent;
        if ((c.Kind.StartsWith("agent.", StringComparison.Ordinal) || c.Kind.StartsWith("console.", StringComparison.Ordinal))
            && (h is null || !actions.Knows(h)))
            return new("refused", $"@{h} is not homed on this client");

        async Task Working(string what) =>
            await api.ReportDeviceCommandAsync(token, project, device, c.Id, "working", what, ct).ConfigureAwait(false);

        if (c.Kind.StartsWith("console.", StringComparison.Ordinal))
        {
            if (console is null) return new("refused", "this client has no console session manager");
            switch (c.Kind)
            {
                case "console.open":
                    if (c.ConsoleSessionId is not { } openId) return new("refused", "console.open needs the console session id");
                    // CB-2080: choice "attach" reopens the agent's existing hand-started session; CB-1945: "continue" goes on with an
                    // earlier conversation of the console; no choice (or "new") opens a new one.
                    var opened = c.Choice?.ToLowerInvariant() switch
                    {
                        "attach" => await console.AttachAsync(h!, openId, ConsoleAfterSequence(c.Text), ct).ConfigureAwait(false),
                        "continue" => await console.ContinueAsync(h!, openId, ConsoleAfterSequence(c.Text), ct).ConfigureAwait(false),
                        _ => await console.OpenAsync(h!, openId, ct).ConfigureAwait(false),
                    };
                    return new(opened.Status, opened.Detail);
                case "console.prompt":
                    IReadOnlyList<LocalPromptFile> attached = [];
                    if (c.Files is { Count: > 0 } wanted)
                    {
                        // CB-1758: first a look whether the session takes them, then the files, then the prompt.
                        if (console.RefusesFiles(h!, wanted) is { } no) return new("refused", no);
                        if (promptFiles is null) return new("refused", "this client can't take files with a prompt");
                        await Working("fetching the attached files").ConfigureAwait(false);
                        (attached, var refusal) = await FetchAsync(lane, stop => promptFiles.FetchAsync(token, project, device, c.Id, h!, wanted, ct, Working, stop))
                            .ConfigureAwait(false);
                        if (refusal is not null) return new("refused", refusal);
                    }

                    var queued = await console.PromptAsync(h!, c.ConsoleSessionId, c.Text ?? "", c.RequestedBy, ct, attached).ConfigureAwait(false);
                    return new(queued.Status, queued.Detail);
                case "console.cancel":
                    var cancelled = await console.CancelAsync(h!, ct).ConfigureAwait(false);
                    return new(cancelled.Status, cancelled.Detail);
                case "console.dequeue":
                    var dequeued = await console.DequeueAsync(h!, ct).ConfigureAwait(false);
                    return new(dequeued.Status, dequeued.Detail);
                case "console.close":
                    var closed = await console.CloseAsync(h!, "closed from the board", ct).ConfigureAwait(false);
                    return new(closed.Status, closed.Detail);
                case "console.takeover":
                    var tookOver = await console.TakeoverAsync(h!, c.Choice, ct).ConfigureAwait(false);
                    return new(tookOver.Status, tookOver.Detail);
                case "console.permission":
                    var answered = await console.AnswerPermissionAsync(h!, c.ConsoleSessionId, c.Text ?? "", c.Choice ?? "", c.RequestedBy, ct).ConfigureAwait(false);
                    return new(answered.Status, answered.Detail);
                case "console.model":
                    // CB-1717 (the console.permission case is CB-1716's, kept apart: #22509).
                    var switched = await console.SetModelAsync(h!, c.ConsoleSessionId, c.Choice ?? "", c.RequestedBy, ct).ConfigureAwait(false);
                    return new(switched.Status, switched.Detail);
                case "console.effort":
                    // CB-1941: the reasoning-effort control sends this command; the agent's reply is the effort it runs.
                    var effortSet = await console.SetEffortAsync(h!, c.ConsoleSessionId, c.Choice ?? "", c.RequestedBy, ct).ConfigureAwait(false);
                    return new(effortSet.Status, effortSet.Detail);
                case "console.mode":
                    // CB-1937: the mode pill sends this command; the agent confirms with current_mode_update.
                    var modeChanged = await console.SetModeAsync(h!, c.ConsoleSessionId, c.Choice ?? "", c.RequestedBy, ct).ConfigureAwait(false);
                    return new(modeChanged.Status, modeChanged.Detail);
                default:
                    return new("refused", $"this client does not know the command {c.Kind}: update it");
            }
        }

        switch (c.Kind)
        {
            case "agent.start":
                await Working($"starting @{h}").ConfigureAwait(false);
                return new("done", await actions.StartAsync(h!, ct).ConfigureAwait(false));
            case "agent.stop":
                if (!c.Force && actions.InTurn(h!))
                    return new("refused", $"a turn is running: stopping @{h} now loses that turn's unsaved work. Send \"stop anyway\" to stop it.");
                return new("done", actions.Stop(h!));
            case "agent.restart":
                if (!c.Force && actions.InTurn(h!))
                    return new("refused", $"a turn is running: restarting @{h} now loses that turn's unsaved work. Send \"stop anyway\" to restart it.");
                await Working($"restarting @{h} on its conversation").ConfigureAwait(false);
                return await actions.RestartAsync(h!, ct).ConfigureAwait(false);
            case "agent.open_window":
                await Working($"opening a window for @{h}").ConfigureAwait(false);
                return await actions.OpenWindowAsync(h!, Working, ct).ConfigureAwait(false);
            case "agent.fresh":
                return new("done", actions.Fresh(h!));
            // CB-2493: the command list and what the agents can do with it. The board names a list, it never sends a rule.
            case "rules.approve" when rules is not null:
                return rules.Approve(c.Fingerprint, c.RequestedBy);
            case "rules.revoke" when rules is not null:
                return rules.Revoke(c.RequestedBy);
            case "agent.check" when rules is not null:
                await Working($"checking @{h}").ConfigureAwait(false);
                return await rules.CheckAsync(h!, ct).ConfigureAwait(false);
            case "agent.setup_folder" when rules is not null:
                await Working($"setting up a folder for @{h}").ConfigureAwait(false);
                return await rules.SetUpFolderAsync(h!, ct).ConfigureAwait(false);
            case "agent.install_packages" when rules is not null:
                await Working($"installing packages for @{h}").ConfigureAwait(false);
                return await rules.InstallPackagesAsync(h!, ct).ConfigureAwait(false);
            case "agent.write_instructions" when rules is not null:
                await Working($"writing starter {WorkGuidance.FileName} for @{h}").ConfigureAwait(false);
                return await rules.WriteInstructionsAsync(h!, ct).ConfigureAwait(false);
            case "client.fix":
                await Working("running the health fix (doctor --fix)").ConfigureAwait(false);
                return await actions.FixAsync(ct).ConfigureAwait(false);
            case "client.restart":
                if (!actions.CanRestartClient)
                    return new("refused", "this client serves several projects: restart it from its first project's Connected client page");
                if (actions.RestartProblem is { } problem) return new("refused", problem);
                return new("done", "the client is restarting; it is back in a few seconds with the same agents");
            case "client.install":
                // CB-1448: only a name from this list; the install service checks the recipe and asks the board for approval.
                var app = (c.Text ?? "").Trim().ToLowerInvariant();
                if (!BoardInstallApps.Contains(app)) return new("refused", $"this client installs only {string.Join(", ", BoardInstallApps)}");
                // CB-1448: "checking" until the person approves on the board; the install's own step follows the approval.
                await Working($"checking what {app} needs").ConfigureAwait(false);
                return await actions.InstallAppAsync(app, c.RequestedBy ?? "board", Working, ct).ConfigureAwait(false);
            default:
                return new("refused", $"this client does not know the command {c.Kind}: update it");
        }
    }

    /// <summary>CB-2080, CB-1945: the board's last stored console sequence carried in console.open's text, or null when absent.</summary>
    private static long? ConsoleAfterSequence(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) && sequence >= 0 ? sequence : null;
}

/// <summary>CB-725: the real actions: the same calls the client's console makes.</summary>
public sealed class ClientBoardCommandActions(
    AgentHost host,
    ConfigStore config,
    KiloSessionManager kilo,
    KiloSessionPusher pusher,
    AppRestarter restarter,
    DoctorFixer fixer,
    DoctorReporter reporter,
    ClientRestarter? clientRestarter = null,
    AgentWindowOpener? windows = null,
    CliInstallService? installs = null) : IBoardCommandActions
{
    public bool Knows(string handle) => host.Find(handle) is not null;

    public bool InTurn(string handle) => host.Find(handle)?.Running == true || pusher.IsBusy(handle) == true;

    public bool IsKilo(string handle)
    {
        var local = config.Current.Agents.GetValueOrDefault(handle);
        var app = local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : host.Find(handle)?.App ?? "";
        return DefaultAdapters.NormalizeApp(app) == "kilo-code";
    }

    public bool IsHandAttached(string handle) => host.IsAttachedOnly(handle) && !IsKilo(handle);

    public async Task<string> StartAsync(string handle, CancellationToken ct)
    {
        if (IsKilo(handle))
        {
            var r = await kilo.StartOrRestartAsync(handle, restart: false, fresh: false, ct).ConfigureAwait(false);
            if (r.Outcome is KiloSessionOutcomes.Failed or KiloSessionOutcomes.Refused) throw new InvalidOperationException(r.Detail);
            host.Resume(handle);
            return r.Detail;
        }

        host.Resume(handle);
        var w = await host.WakeAsync(handle, "started from the board", ct).ConfigureAwait(false);
        return $"@{handle} resumed; wake: {w.Outcome}";
    }

    public string Stop(string handle)
    {
        host.Pause(handle); // stays stopped until Start (or Resume) on the board
        host.StopAgent(handle, kill: false);
        return $"@{handle} stopped and paused; Start brings it back";
    }

    public async Task<BoardCommandOutcome> RestartAsync(string handle, CancellationToken ct)
    {
        if (IsKilo(handle))
        {
            var r = await kilo.StartOrRestartAsync(handle, restart: true, fresh: false, ct).ConfigureAwait(false);
            return new(r.Outcome is KiloSessionOutcomes.Started or KiloSessionOutcomes.Restarted ? "done"
                : r.Outcome == KiloSessionOutcomes.Refused ? "refused" : "failed", r.Detail);
        }

        if (IsHandAttached(handle))
        {
            var r = await restarter.RestartAsync(handle, confirmed: true, ct: ct).ConfigureAwait(false);
            return new(r.Outcome == RestartOutcomes.Restarted ? "done" : r.Outcome == RestartOutcomes.Refused ? "refused" : "failed", r.Detail);
        }

        host.StopAgent(handle, kill: false);
        host.Resume(handle);
        var w = await host.WakeAsync(handle, "restarted from the board", ct).ConfigureAwait(false);
        return new("done", $"@{handle} stopped and woken again on its conversation; wake: {w.Outcome}");
    }

    public async Task<BoardCommandOutcome> OpenWindowAsync(string handle, Func<string, Task>? progress, CancellationToken ct)
    {
        if (!IsKilo(handle))
        {
            // CB-1145: Claude Code opens on its conversation, Antigravity on its folder; other apps say why not.
            if (windows is null)
                return new("refused", $"@{handle} runs in the background without a window of its own; Restart starts its app again on the conversation");
            var w = await windows.OpenAsync(handle, progress, ct).ConfigureAwait(false);
            return new(w.Status, w.Detail);
        }

        var r = await kilo.OpenWindowAsync(handle, ct).ConfigureAwait(false);
        return new(r.Outcome is KiloSessionOutcomes.Started or KiloSessionOutcomes.Restarted or KiloSessionOutcomes.AlreadyRunning ? "done"
            : r.Outcome == KiloSessionOutcomes.Refused ? "refused" : "failed", r.Detail);
    }

    public string Fresh(string handle) =>
        !host.RequestFreshSession(handle) ? $"@{handle} is not homed here"
        : host.Console?.IsOpen(handle) == true ? $"@{handle}: {host.FreshSessionResult(handle)}"
        : $"@{handle} starts a fresh conversation on its next wake";

    public async Task<BoardCommandOutcome> FixAsync(CancellationToken ct)
    {
        var report = await fixer.FixAsync(confirm: true, ct).ConfigureAwait(false);
        await reporter.ReportFixesAsync(report, ct).ConfigureAwait(false);
        var fixedOnes = report.Results.Count(r => r.Outcome == "fixed");
        var left = report.After.Findings.Count;
        return new(left == 0 ? "done" : "failed", report.Results.Count == 0 && left == 0
            ? "the health check found nothing to fix"
            : $"{fixedOnes} fixed of {report.Results.Count}; {(left == 0 ? "healthy now" : $"{left} problem(s) left: {string.Join("; ", report.After.Findings.Take(3).Select(f => f.Title))}")}");
    }

    /// <summary>A project served next to the first one has no restarter of its own; its Restart client is refused before this.</summary>
    public bool CanRestartClient => clientRestarter is not null;

    public string? RestartProblem => clientRestarter?.Problem;

    public void RestartClient() => clientRestarter?.Restart();

    /// <summary>
    /// CB-1448: the install service runs the pinned recipe; its approval request goes to the board's card and the person
    /// approves there. The detail sent back never carries the person's user folder (it is shown as ~).
    /// </summary>
    public async Task<BoardCommandOutcome> InstallAppAsync(string app, string who, Func<string, Task>? progress, CancellationToken ct)
    {
        if (installs is null) return new("refused", "this client cannot install apps: update it");
        CliInstallResult result;
        try
        {
            result = await installs.InstallAsync(app, who, ct, progress).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The home folder is hidden here too: this message goes to the board as it is.
            return new("failed", Scrub(e.Message));
        }
        var detail = Scrub(result.Detail);
        return result.Ok ? new("done", detail)
            : result.Outcome == CliInstallService.Failed ? new("failed", detail)
            : new("refused", detail);
    }

    private static string Scrub(string detail)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 ? detail.Replace(home, "~", StringComparison.OrdinalIgnoreCase) : detail;
    }
}
