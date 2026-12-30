using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>What Open window did for an app other than Kilo (CB-1145): done, refused or failed, with a plain reason.</summary>
public sealed record AgentWindowResult(string Status, string Detail, string? Conversation = null, string? Folder = null, int? Pid = null);

/// <summary>
/// CB-1145: the board's Open window for agents that are not Kilo (Kilo keeps <see cref="KiloSessionManager.OpenWindowAsync"/>).
/// Claude Code: a visible <c>claude --resume &lt;id&gt;</c> in the folder the conversation was made in (the card's worktree
/// for a headless run), attached to the board as the agent through <c>coordboard-client mcp &lt;handle&gt;</c>. A headless
/// turn going at that moment is ended first (recorded as taken over, like a person taking the agent over), and the
/// agent is paused on this device until the window has attached, so no new headless run starts on the same
/// conversation. Antigravity: the app opened on the agent's folder. Any other app: refused with the reason.
/// Every check runs before anything is stopped, so a refusal leaves the agent as it was.
/// </summary>
public sealed class AgentWindowOpener(
    ConfigStore config,
    AgentHost host,
    AgentStateStore store,
    AppConversationLocator locator,
    IAppProcesses processes,
    TimeProvider clock,
    ActivityLog log,
    Func<string, string?>? find = null,
    string? clientExe = null,
    IAgentAppCatalog? apps = null)
{
    public const string Done = "done";
    public const string Refused = "refused";
    public const string Failed = "failed";

    /// <summary>The reason the headless run is recorded with when a window takes it over.</summary>
    public const string TakeoverReason = "stopped by takeover: Open window on the board opened the agent in a window";

    private readonly Func<string, string?> _find = find ?? CommandResolver.TryFind;
    private readonly IAgentAppCatalog _apps = apps ?? AgentAppCatalog.Default;
    private readonly AgentLanes _lanes = new();

    /// <summary>How long a running headless turn gets to end after the stop.</summary>
    public TimeSpan EndRunWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often, and how far apart, the window's board connection is looked for.</summary>
    public int VerifyReads { get; init; } = 30;

    public TimeSpan VerifyDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>CB-4196: after how many further looks (3: about 6 s) the board is told that the window waits. One that joins sooner has nothing to say.</summary>
    public int NoteAfter { get; init; } = 3;

    /// <param name="handle">The agent whose window opens.</param>
    /// <param name="progress">CB-3636: told once when a Claude Code window has not joined the board after <see cref="NoteAfter"/> looks.</param>
    /// <param name="ct">Ends the wait.</param>
    public Task<AgentWindowResult> OpenAsync(string handle, Func<string, Task>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        return _lanes.RunAsync(handle, async () =>
        {
            var result = await OpenCoreAsync(handle, progress, ct).ConfigureAwait(false);
            log.Write(result.Status == Done ? LogKinds.Info : LogKinds.Error, handle, $"open window: {result.Status}: {result.Detail}");
            return result;
        }, ct);
    }

    /// <summary>
    /// What the board shows while the window is open and not on the board yet. Headless runs never ask these questions, so an
    /// agent can work for weeks before a person meets the first one. Trust is the person's to give: the client answers nothing.
    /// </summary>
    internal static string Waiting(string handle) =>
        $"the window for @{handle} is open on its computer and has not joined the board yet. When Claude Code asks something in it (to trust " +
        "the folder, or to sign in), a person has to answer there: the client never answers for you. The answer that is marked there at first is No";

    private async Task WaitsAsync(string handle, Func<string, Task>? progress)
    {
        if (progress is null) return;
        try
        {
            await progress(Waiting(handle)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Only a note for the page: the window goes on without it.
            log.Write(LogKinds.Error, handle, $"open window: the board could not be told that the window waits: {e.Message}");
        }
    }

    private async Task<AgentWindowResult> OpenCoreAsync(string handle, Func<string, Task>? progress, CancellationToken ct)
    {
        if (host.Find(handle) is null)
        {
            return new(Refused, $"@{handle} is not homed on this client");
        }

        var local = config.Current.Agents.GetValueOrDefault(handle);
        var app = DefaultAdapters.NormalizeApp(local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp
            ? la
            : host.Find(handle)?.App ?? "generic");
        var profile = _apps.For(app);
        var workDir = local?.WorkDir is { Length: > 0 } w && Directory.Exists(w) ? w : null;
        if (workDir is null && profile.SupportsWindow)
        {
            // CB-1254: an agent homed here with no folder gets one set up (host.Folders); else the refusal says how to fix it.
            workDir = (await host.EnsureWorkFolderAsync(handle, ct).ConfigureAwait(false)).Folder;
        }

        return profile.Window switch
        {
            AgentWindowKind.ClaudeConversation => await ClaudeAsync(handle, workDir, progress, ct).ConfigureAwait(false),
            AgentWindowKind.Folder => Antigravity(handle, workDir),
            _ => new(Refused, $"@{handle} runs {app}, which has no window to open; Restart starts it again on its conversation"),
        };
    }

    /// <summary>
    /// The conversation a Claude Code window opens on and the folder it opens in; null: a new conversation, or no folder. It only
    /// looks, so the preview of a window asks the same (CB-3881).
    /// </summary>
    public async Task<(string? Conversation, string? Folder)> ConversationAsync(string handle, string? workDir, CancellationToken ct = default)
    {
        // The conversation and its folder: Claude Code resumes a conversation only from the folder it was made in.
        string? conversation = null;
        var folder = workDir;
        if (host.HeadlessConversation(handle) is { } headless)
        {
            var dir = headless.Dir is { Length: > 0 } d && Directory.Exists(d) ? d : workDir;
            if (dir is not null)
            {
                (conversation, folder) = (headless.Id, dir);
            }
        }

        if (conversation is null && workDir is not null)
        {
            conversation = await locator.LocateAsync("claude-code", workDir, ct).ConfigureAwait(false);
            if (conversation is null && config.Current.Project is { } project && store.LoadConversation(project, handle) is { } recorded
                && recorded.App == "claude-code" && string.Equals(recorded.WorkDir, workDir, StringComparison.OrdinalIgnoreCase))
            {
                conversation = recorded.Id;
            }
        }

        return (conversation, folder);
    }

    private async Task<AgentWindowResult> ClaudeAsync(string handle, string? workDir, Func<string, Task>? progress, CancellationToken ct)
    {
        if (host.AttachedFor(handle) is { } open)
        {
            return new(Refused, $"@{handle} is already open in a session{(open.WrapperPid is { } p ? $" (pid {p})" : "")}: " +
                "switch to that window, or close it first (a second window on one conversation would collide); Restart starts it again");
        }

        var command = DefaultAdapters.Resolve(config.Current, "claude-code").Command;
        if (string.IsNullOrWhiteSpace(command) || _find(command) is not { } exe)
        {
            return new(Refused, $"Claude Code is not installed here ({command} was not found)");
        }

        var (conversation, folder) = await ConversationAsync(handle, workDir, ct).ConfigureAwait(false);
        if (folder is null || !Directory.Exists(folder))
        {
            return new(Refused, AgentFolders.NoFolderRefusal(handle, "claude-code", config.Current));
        }

        // CB-3461: a folder linked for another agent is linked again, or refused while that agent works here.
        if (FolderOwner.Settle(handle, "claude-code", folder, config, clientExe ?? CurrentClientExe(), config.FilePath, host.IsAtHome, log, _apps) is { } others)
        {
            return new(Refused, others, conversation, folder);
        }

        var chosen = await host.ClaudeStartArgsAsync(handle, Claude.ClaudeStartKind.Window, exe, ct: ct).ConfigureAwait(false); // CB-3616, CB-3615
        // CB-3389: the window's own board connection; a window that could never join the board is refused before anything stops.
        if (ClaudeWindow.Plan(config, handle, folder, conversation, clientExe ?? CurrentClientExe(), out var refusal, chosen) is not { } window)
        {
            return new(Refused, refusal!, conversation, folder);
        }

        try
        {
            window.Write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(Failed, $"could not write the window's board setting {window.File}: {e.Message}", conversation, folder);
        }

        var args = window.Args;
        var line = $"claude {window.Line()} (in {folder})";

        // Nothing has been touched so far. From here: hold the agent on this device, end a headless turn, start the window.
        var wasPaused = host.IsLocallyPaused(handle);
        host.Pause(handle);
        var attached = false;
        try
        {
            if (!await host.EndHeadlessRunAsync(handle, TakeoverReason, EndRunWait, ct).ConfigureAwait(false))
            {
                return new(Failed, $"@{handle}'s running turn did not stop within {EndRunWait.TotalSeconds:0} s: no window was opened; try again", conversation, folder);
            }

            var watch = await WindowWatch.BeginAsync(processes, exe, window.File, ct).ConfigureAwait(false);
            var before = clock.GetUtcNow();
            int pid;
            try
            {
                pid = processes.StartVisible(window.Program ?? exe, args, folder, handle);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return new(Failed, $"could not open a window for @{handle}: {e.Message}. Open it by hand: {line}", conversation, folder);
            }

            for (var read = 0; read < Math.Max(1, VerifyReads); read++)
            {
                if (read > 0 && VerifyDelay > TimeSpan.Zero)
                {
                    await Task.Delay(VerifyDelay, clock, ct).ConfigureAwait(false);
                }

                if (host.AttachedFor(handle) is { } now && now.AttachedAt >= before)
                {
                    attached = true;
                    if (conversation is not null && config.Current.Project is { } project)
                    {
                        store.SaveConversation(project, handle, new AppConversation("claude-code", conversation, folder, clock.GetUtcNow()));
                    }

                    return new(Done, conversation is null
                            ? $"opened a window for @{handle} on a new conversation in {folder} (pid {pid}); it is attached to the board"
                            : $"opened a window for @{handle} on its conversation {conversation} in {folder} (pid {pid}); it is attached to the board",
                        conversation, folder, pid);
                }

                if (await watch.ClosedAsync(pid, ct).ConfigureAwait(false))
                {
                    var refused = host.AttachRefusedSince(handle, before) is { } r ? $" (the client refused its board connection: {r})" : "";
                    return new(Failed, $"a window opened (pid {pid}), but the window was closed before Claude Code joined the board{refused}. " +
                        $"The client runs @{handle} again. To run it by hand: {line}", conversation, folder, pid);
                }

                if (read == NoteAfter) await WaitsAsync(handle, progress).ConfigureAwait(false);
            }

            var why = await ClaudeWindow.WhyNotAttachedAsync(host, processes, handle, config.Current, pid, before, ct).ConfigureAwait(false);
            return new(Failed, $"a window opened (pid {pid}), but it did not attach to the board in time: {why}. The client runs @{handle} again. " +
                $"To run it by hand: {line}", conversation, folder, pid);
        }
        finally
        {
            if (!wasPaused)
            {
                // Attached: the session holds the agent, so the client won't run it. Not attached: wake it to go on headless.
                host.Unpause(handle, wake: !attached);
            }
        }
    }

    internal static string? CurrentClientExe()
    {
        var path = Environment.ProcessPath;
        return !string.IsNullOrWhiteSpace(path)
               && string.Equals(Path.GetFileNameWithoutExtension(path), "coordboard-client", StringComparison.OrdinalIgnoreCase)
            ? path
            : null;
    }

    private AgentWindowResult Antigravity(string handle, string? workDir)
    {
        if (workDir is null || !Directory.Exists(workDir))
        {
            return new(Refused, AgentFolders.NoFolderRefusal(handle, "antigravity", config.Current));
        }

        // CB-1577: the desktop app first (a GUI, opened detached on the folder); else the CLI, which a Linux install puts
        // on PATH as agy only (a terminal app: it runs in the folder in a visible terminal, like Claude Code).
        if (_find(AntigravityCli.AppCommand) is { } app)
        {
            try
            {
                // A GUI app: it needs no terminal (CB-1256), so off Windows it starts detached, not inside a terminal emulator.
                var pid = processes.StartDetached(app, [workDir], workDir);
                return new(Done, $"opened Antigravity on {workDir} (pid {pid}); @{handle} attaches when a chat in it uses the board", null, workDir, pid);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return new(Failed, $"could not open Antigravity on {workDir}: {e.Message}", null, workDir);
            }
        }

        if (_find(AntigravityCli.CliCommand) is { } cli)
        {
            try
            {
                var pid = processes.StartVisible(cli, [], workDir, handle);
                return new(Done, $"opened Antigravity ({AntigravityCli.CliCommand}) in a terminal on {workDir} (pid {pid}); @{handle} attaches when a chat in it uses the board", null, workDir, pid);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return new(Failed, $"could not open Antigravity ({AntigravityCli.CliCommand}) on {workDir}: {e.Message}", null, workDir);
            }
        }

        return new(Refused, $"Antigravity is not installed here: neither {AntigravityCli.AppCommand} nor {AntigravityCli.CliCommand} was found on PATH. " +
            $"Install Antigravity, or put the folder that holds {AntigravityCli.AppCommand} or {AntigravityCli.CliCommand} on PATH and restart the client");
    }
}
