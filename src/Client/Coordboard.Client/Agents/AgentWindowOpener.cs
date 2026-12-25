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
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>How long a running headless turn gets to end after the stop.</summary>
    public TimeSpan EndRunWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often, and how far apart, the window's board connection is looked for.</summary>
    public int VerifyReads { get; init; } = 30;

    public TimeSpan VerifyDelay { get; init; } = TimeSpan.FromSeconds(2);

    public async Task<AgentWindowResult> OpenAsync(string handle, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await OpenCoreAsync(handle, ct).ConfigureAwait(false);
            log.Write(result.Status == Done ? LogKinds.Info : LogKinds.Error, handle, $"open window: {result.Status}: {result.Detail}");
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AgentWindowResult> OpenCoreAsync(string handle, CancellationToken ct)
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
            AgentWindowKind.ClaudeConversation => await ClaudeAsync(handle, workDir, ct).ConfigureAwait(false),
            AgentWindowKind.Folder => Antigravity(handle, workDir),
            _ => new(Refused, $"@{handle} runs {app}, which has no window to open; Restart starts it again on its conversation"),
        };
    }

    private async Task<AgentWindowResult> ClaudeAsync(string handle, string? workDir, CancellationToken ct)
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

        if (folder is null || !Directory.Exists(folder))
        {
            return new(Refused, AgentFolders.NoFolderRefusal(handle, "claude-code"));
        }

        var args = WindowArgs(handle, folder, conversation, out var line);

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

            var before = clock.GetUtcNow();
            int pid;
            try
            {
                pid = processes.StartVisible(exe, args, folder, handle);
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
            }

            return new(Failed, $"a window opened (pid {pid}), but it did not attach to the board in time; the client runs @{handle} again. " +
                $"Check Claude Code's MCP approval in that window, or run by hand: {line}", conversation, folder, pid);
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

    /// <summary>
    /// <c>claude [--resume &lt;id&gt;]</c> with the board server for the agent, unless the folder's <c>.mcp.json</c> already
    /// has it (a card worktree has none), and the board tools allowed. Public for tests.
    /// </summary>
    public IReadOnlyList<string> WindowArgs(string handle, string folder, string? conversation, out string line)
    {
        List<string> args = conversation is null ? [] : [.. AppConversationLocator.ResumeArgs("claude-code", conversation)];
        if (!AgentLink.FolderLinksBoard(folder) && (clientExe ?? CurrentClientExe()) is { } client)
        {
            // A file, not the JSON inline: the JSON is indented (newlines) and quoted, and a shell-executed claude.cmd
            // (npm) would cut the command line at the first newline (CB-1145 review).
            args.Add("--mcp-config");
            args.Add(WriteMcpConfig(handle, client));
        }

        args.Add("--allowedTools");
        args.Add(TemplateAdapter.BoardToolsAllow);
        line = $"claude {AppProcesses.JoinArgs(args)} (in {folder})";
        return args;
    }

    /// <summary>
    /// The window's board server, <c>coordboard-client mcp &lt;handle&gt;</c>, in a file next to the client's config
    /// (<c>windows/&lt;handle&gt;.mcp.json</c>; a folder of its own in temp, per process, when the client has no config file). It holds no secret.
    /// </summary>
    private string WriteMcpConfig(string handle, string client)
    {
        // CB-1178: without a config file the folder is per process: a shared temp path made concurrent runs (tests, or
        // two clients without a config) write the same file at once, and Windows refused the second writer.
        var dir = config.FilePath is { Length: > 0 } f && Path.GetDirectoryName(f) is { Length: > 0 } d
            ? Path.Combine(d, "windows")
            : Path.Combine(Path.GetTempPath(), $"coordboard-windows-{Environment.ProcessId}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{handle}.mcp.json");
        File.WriteAllText(path, AgentLink.ClaudeMcpJson(null, client, handle, config.FilePath));
        return path;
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
            return new(Refused, AgentFolders.NoFolderRefusal(handle, "antigravity"));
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
