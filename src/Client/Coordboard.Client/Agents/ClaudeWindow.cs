using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-3389: how a Claude Code window (Open window, Restart) joins the board as its agent, for every kind of folder: it is given
/// <c>coordboard-client mcp &lt;handle&gt;</c> with <c>--mcp-config</c>, which Claude Code takes over the folder's server of the same
/// name. The folder's own setting may read its address and key from variables a window hasn't got (the setup page's), name
/// another agent, or be missing (a card's worktree). CB-3461: also when the folder is linked the right way: Claude Code asks
/// the person to approve a folder's server, and it ignores the client's yes (<see cref="AgentLink.ClaudeEnableServer"/>) until the
/// folder is trusted; a server given on the command line needs no approval. Neither the file nor the command line holds a key.
/// </summary>
/// <param name="Args">The arguments of <c>claude</c>.</param>
/// <param name="File">The setting <see cref="Write"/> makes for the window; null when this client can't name its own program and the folder's own link serves it.</param>
/// <param name="Content">What that file holds.</param>
/// <param name="Program">CB-3616: the program to start instead of a <c>claude.cmd</c>, when the agent has start options of its own.</param>
public sealed record ClaudeWindow(IReadOnlyList<string> Args, string? File, string? Content, string? Program = null)
{
    /// <summary>CB-3615: the settings file with the git lock's environment (a window gets no environment of its own); null: none.</summary>
    public (string Path, string Content)? Settings { get; init; }

    /// <summary>
    /// The window's plan; nothing is written yet. Null, with the reason, when the window could never join the board: this
    /// client can't name its own program and the folder has no link that works in a window, or when one of the agent's own start
    /// options (<paramref name="chosen"/>, CB-3616) or the model set on the board (CB-4311) is wrong.
    /// </summary>
    public static ClaudeWindow? Plan(ConfigStore config, string handle, string folder, string? conversation, string? clientExe, out string? refusal,
        Claude.ClaudeStartArgs? chosen = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        refusal = chosen?.Error is { } wrong ? $"a start option of @{handle} is wrong. {wrong}" : null;
        // A run gives any text on; a window may start through a shell or claude.cmd, which would read some of it as commands.
        var model = string.IsNullOrWhiteSpace(chosen?.BoardModel) ? null : chosen.BoardModel.Trim();
        if (refusal is null && model is not null && !Claude.ClaudeStartArgs.IsModelName(model))
        {
            refusal = $"the model set on the board for @{handle} ('{Claude.ClaudeStartArgs.Short(model)}') is not a model name. Expected for example opus. Change it on the board.";
        }

        if (refusal is not null) return null;
        List<string> args = conversation is null ? [] : [.. AppConversationLocator.ResumeArgs("claude-code", conversation)];
        string? file = null;
        string? content = null;
        var cfg = config.Current;
        if (clientExe is not null || chosen?.StrictMcp == true || !AgentLink.FolderLinksWindow(folder) || !FolderOwner.ClaudeJoinsAs(handle, folder, cfg.Project)
            || FolderOwner.LacksProject(handle, "claude-code", folder, config))
        {
            // CB-342: an agent of a further project is named PROJECT/handle, or it would attach in the first project.
            var address = FolderOwner.Address(handle, cfg);
            if (clientExe is null)
            {
                refusal = $"a Claude Code window can't join the board from {folder}: the folder has no board link that works in a window, and this client " +
                    $"does not run as coordboard-client, so it can't give the window one. Link the folder: coordboard-client link {address} --app claude --folder \"{folder}\"";
                return null;
            }

            // A file, not the JSON inline: the JSON is indented (newlines) and quoted, and a shell-executed claude.cmd
            // (npm) would cut the command line at the first newline (CB-1145 review).
            file = Path.Combine(SettingsFolder(config), $"{address.Replace('/', '-')}.mcp.json");
            content = AgentLink.ClaudeMcpJson(null, clientExe, address, config.FilePath);
            args.AddRange(["--mcp-config", file]);
        }

        // CB-4311: the board's model wins over the one chosen on this computer, so it has to be given, the way a run gets it.
        if (model is not null)
        {
            args.AddRange(DefaultAdapters.Resolve(cfg, "claude-code").ModelArgs.Select(a => a.Replace("{model}", model, StringComparison.Ordinal)));
        }

        args.AddRange(["--allowedTools", TemplateAdapter.BoardToolsAllow]);
        (string, string)? settings = null;
        if (chosen is { Env.Count: > 0 })
        {
            var path = Path.Combine(SettingsFolder(config), $"{new AgentAddress(cfg.Project, handle).ToString().Replace('/', '-')}.settings.json");
            settings = (path, Claude.GitLock.Settings(chosen.Env, chosen.Auto ? Claude.AutoMode.Settings() : null));
            args.AddRange([Claude.ClaudeStartArgs.SettingsOption, path]);
        }

        return new(chosen?.Before(args) ?? args, file, content, chosen?.Program) { Settings = settings };
    }

    /// <summary>The arguments as one line for a person or the board: secrets hidden, added instructions left out.</summary>
    public string Line() => AppProcesses.JoinArgs([.. Args.Select(a => Claude.ClaudeStartArgs.Show(a))]);

    /// <summary>Writes the window's settings, when it needs any; a file that holds them already is left alone (CB-4195: the page writes them too).</summary>
    public void Write()
    {
        foreach (var (path, text) in new[] { (File, Content), (Settings?.Path, Settings?.Content) })
        {
            if (path is null || (System.IO.File.Exists(path) && System.IO.File.ReadAllText(path) == text)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
        }
    }

    /// <summary>
    /// Why the window opened at <paramref name="since"/> is not on the board, from what this device can see: the client refused
    /// its board connection, the connection runs but did not attach, the window closed, or Claude Code waits in it.
    /// </summary>
    public static async Task<string> WhyNotAttachedAsync(AgentHost host, IAppProcesses processes, string handle, ClientConfig config, int windowPid, DateTimeOffset since,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(processes);
        if (host.AttachRefusedSince(handle, since) is { } refused)
        {
            return $"the client refused its board connection: {refused}";
        }

        SystemSnapshot snapshot;
        try
        {
            snapshot = await processes.SnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return $"the reason is not known (the processes of this device could not be read: {e.Message})";
        }

        if (snapshot.Error is { } error)
        {
            return $"the reason is not known (the processes of this device could not be read: {error})";
        }

        // Process start times are rounded on some systems: a little slack.
        var connection = snapshot.Processes.FirstOrDefault(p => (p.StartedAt is not { } at || at >= since.AddSeconds(-2))
            && ClientProcess.From(p) is { Mode: "mcp", Address: { } agent } && agent.Means(handle, config));
        if (connection is not null)
        {
            return $"its board connection runs (coordboard-client mcp, pid {connection.Pid}) but did not reach the client; /mcp in that window shows its state";
        }

        const string Waits = "waits for an answer in that window (sign in, or trust the folder)";
        if (snapshot.Find(windowPid) is not null)
        {
            return $"Claude Code has not started its board connection: it {Waits}";
        }

        // On Windows the process is the window. Elsewhere some terminals hand the window to another process and end.
        return OperatingSystem.IsWindows()
            ? "the window closed before Claude Code joined the board"
            : $"Claude Code has not started its board connection: the window closed, or Claude Code {Waits}";
    }

    /// <summary>
    /// <c>windows</c> next to the client's config. CB-1178: without a config file the folder is per process: a shared temp path
    /// made concurrent runs write the same file at once, and Windows refused the second writer.
    /// </summary>
    private static string SettingsFolder(ConfigStore config) =>
        config.FilePath is { Length: > 0 } f && Path.GetDirectoryName(f) is { Length: > 0 } d
            ? Path.Combine(d, "windows")
            : Path.Combine(Path.GetTempPath(), $"coordboard-windows-{Environment.ProcessId}");
}
