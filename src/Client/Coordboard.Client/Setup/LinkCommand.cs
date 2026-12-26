using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Setup;

/// <summary>The <c>link</c> and <c>skills install</c> commands (SOP 05 step 5): thin argument handling over <see cref="AgentLink"/>.</summary>
public static class LinkCommand
{
    /// <summary>
    /// Writes the app's MCP setting for the agent in the folder and records the folder (CB-1254). CB-1304: a repository's
    /// main checkout is refused for Claude Code and Kilo Code when it has worktrees (<see cref="TrunkCheck"/>); the
    /// <c>git</c> argument is the git that check runs (tests pass a fake), the real git CLI by default. CB-1638: an enrolled
    /// device asks the board first; without an answer nothing is written, and the board's address is named.
    /// </summary>
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, string configPath, bool configGiven, CancellationToken ct = default, IGitCommands? git = null, ICredentialVault? credentials = null)
    {
        var handle = args.FirstOrDefault(a => !a.StartsWith('-') && !IsValueOf(args, a));
        var app = Option(args, "--app");
        if (handle is null || app is null)
        {
            Console.Error.WriteLine("usage: coordboard-client link <handle> --app claude|kilo|antigravity|codex|opencode|goose [--folder DIR] [--force] [--config client.json]");
            Console.Error.WriteLine("  --force  record DIR as the agent's work folder even when another one is recorded, and link a repository's main checkout (CB-1304)");
            return 2;
        }

        var folder = Path.GetFullPath(Option(args, "--folder") ?? Directory.GetCurrentDirectory());
        var force = args.Contains("--force", StringComparer.Ordinal);
        var exe = Environment.ProcessPath ?? "coordboard-client";
        var normalizedApp = DefaultAdapters.NormalizeApp(app);
        if (ConfigStore.IsPackagedAppData(configPath) || ConfigStore.IsPackagedAppData(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)))
        {
            await Console.Error.WriteLineAsync($"Warning: AppData/config ({configPath}) is inside a packaged app's private LocalCache; other apps may not see it. Pass --config pointing to a shared path.").ConfigureAwait(false);
        }
        HttpClient? http = null;
        try
        {
            Func<Task<(string? Line, string? Error)>>? applyApp = null; // CB-2364: tells the board the app, once the folder is linked
            // CB-342: "PROJECT/handle" links an agent of another project this client serves (its own device and secrets).
            var address = AgentAddress.Parse(handle);
            var projectConfig = address.StoreIn(config);
            if (projectConfig.Current.IsConfigured && projectConfig.Current.DeviceId is { } deviceId && projectConfig.Current.Project is { } project)
            {
                // CB-1966: the board client of this project: its tenant header on every request, the same connection settings.
                http = new HttpClient(new Connection.TenantHandler(() => Connection.BoardAddress.From(projectConfig.Current.Server, projectConfig.Current.Project, projectConfig.Current.Tenant)) { InnerHandler = Coordboard.Client.Server.BoardHttp.Handler() })
                {
                    Timeout = TimeSpan.FromSeconds(15),
                };
                var api = new HttpServerApi(http, projectConfig);
                var creds = credentials ?? CredentialVault.ForCurrentOs();
                var deviceTokens = new DeviceTokenSource(api, projectConfig, new DeviceKeys(creds), TimeProvider.System);
                var token = await deviceTokens.GetAsync(ct).ConfigureAwait(false);
                var error = await CheckHomeAsync(api, token, project, deviceId, projectConfig.Current.DeviceName, address.Handle, ct).ConfigureAwait(false)
                    ?? await CheckAppAsync(api, token, project, deviceId, address.Handle, app, ct).ConfigureAwait(false);
                if (error is not null)
                {
                    Console.Error.WriteLine(error);
                    return 2;
                }

                applyApp = () => SetAppAsync(api, token, project, projectConfig, address.Handle, normalizedApp, ct);
            }

            // CB-1304: the stdio server attaches with takeover, so a link in the trunk made every session opened there take
            // the agent over. Claude Code and Kilo Code read the folder's config; Antigravity's is global (CB-697/CB-412).
            var linkedHandle = address.Handle;
            if (normalizedApp is "claude-code" or "kilo-code")
            {
                var (refusal, warning) = TrunkCheck(git ?? new GitCli(), folder, linkedHandle, projectConfig.Current.Agents, force);
                if (refusal is not null)
                {
                    Console.Error.WriteLine(refusal);
                    return 2;
                }

                if (warning is not null)
                {
                    Console.Error.WriteLine(warning);
                }
            }

            // CB-1576: the same checks a recorded work folder passes before a run, shown before anything is written.
            if (FolderCheck(git ?? new GitCli(), folder, linkedHandle, projectConfig.Current) is { } wrong)
            {
                Console.Error.WriteLine(wrong);
                return 2;
            }

            // CB-905: every app gets the stdio server, Claude Code too: the app starts it itself, and it re-attaches when the
            // client restarts, so an open session keeps its board tools (an HTTP server is connected once and never retried).
            var written = AgentLink.Link(app, handle, folder, exe, configGiven ? Path.GetFullPath(configPath) : null,
                // CB-2919: the yes and the commands of the agent's own project, not of the client's first one.
                headlessRules: Setup.HeadlessPermissions.RulesIfApproved(projectConfig.Current), replacedRules: Setup.WorkRules.WrittenBefore(projectConfig.Current));
            // CB-1254: the linked folder is the agent's work folder when client.json names none, so Open window and headless
            // runs use it. A different folder already recorded is kept unless --force replaces it.
            var (recorded, kept) = RecordFolder(projectConfig, linkedHandle, folder, normalizedApp, force);
            Console.WriteLine($"{handle} linked for {app}: the board server `coordboard` runs `{exe} mcp {handle}` (no token is written).");
            foreach (var f in written)
            {
                Console.WriteLine($"  wrote {f}");
            }

            if (applyApp is not null)
            {
                var (line, problem) = await applyApp().ConfigureAwait(false);
                if (line is not null) Console.WriteLine($"  {line}");
                if (problem is not null) await Console.Error.WriteLineAsync($"  {problem}").ConfigureAwait(false);
            }

            if (recorded)
            {
                Console.WriteLine($"  recorded {folder} as {linkedHandle}'s work folder on this device (agents.{linkedHandle}.workDir)");
            }
            else if (kept is not null)
            {
                Console.WriteLine($"  kept {kept} as {linkedHandle}'s work folder on this device: it is not {folder}. Pass --force to record {folder} instead.");
            }

            Console.WriteLine("Reload the app's MCP servers (Claude Code: /mcp or a new session; Kilo Code and Antigravity: a new chat or restart), then call board_inbox.");
            // CB-528: an agent the client also runs headless does its board work in runs this chat doesn't see.
            var attachedOnly = config.Current.Agents.TryGetValue(handle, out var local) && local.IsAttachedOnly;
            if (Coordboard.Client.Local.LocalApiNotices.ForAgent(attachedOnly, config.Current.Project, handle) is { } notice)
            {
                Console.WriteLine(notice);
            }

            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
        catch (Exception e) when (e is ServerApiException || LocalClientMessage.IsNoAnswer(e, ct))
        {
            // CB-1638: only the checks before the first write get here (telling the board the app reports its own problem).
            var server = AgentAddress.Parse(handle).StoreIn(config).Current.Server;
            Console.Error.WriteLine(e is ServerApiException
                ? $"The board at {server} refused the check of {handle}: {e.Message} Nothing was linked or written."
                : $"The board at {server} can't be reached: {(e is TaskCanceledException ? "no answer in time" : e.Message)}. Nothing was linked or written: check that the board runs and this computer is online, then run link again.");
            return LocalClientMessage.ExitCode;
        }
        finally
        {
            http?.Dispose();
        }
    }

    /// <summary>
    /// CB-2364: makes the linked app the agent's app, on the board and then in client.json, also when it had another one. When
    /// the board does not take it, client.json keeps what it has (the two must not disagree) and the person is told.
    /// </summary>
    public static async Task<(string? Line, string? Error)> SetAppAsync(
        IServerApi api, string deviceToken, string project, ConfigStore config, string handle, string app, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(config);
        try
        {
            var changed = await api.SetAgentAppAsync(deviceToken, project, handle, app, ct).ConfigureAwait(false);
            SignInAgentApp.Record(config, handle, app);
            return (changed ? $"{handle}'s app is now {app} on the board" : null, null);
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (null, $"The board did not change {handle}'s app to {app}: {e.Message} Change it on the agent's page if it is not {app}.");
        }
    }

    /// <summary>
    /// CB-1254: records the folder as <c>agents.&lt;handle&gt;.workDir</c> (and the app, when none is recorded). A different
    /// folder already recorded is kept (returned as <c>Kept</c>) unless <paramref name="force"/>.
    /// </summary>
    public static (bool Recorded, string? Kept) RecordFolder(ConfigStore config, string handle, string folder, string app, bool force)
    {
        ArgumentNullException.ThrowIfNull(config);
        var recorded = false;
        string? kept = null;
        config.Update(c =>
        {
            var entry = c.Agents.GetValueOrDefault(handle) ?? new AgentLocalConfig();
            if (string.IsNullOrWhiteSpace(entry.WorkDir) || force || SameFolder(entry.WorkDir, folder))
            {
                recorded = !SameFolder(entry.WorkDir, folder);
                entry.SetWorkDir(folder);
            }
            else
            {
                kept = entry.WorkDir;
            }

            if (string.IsNullOrWhiteSpace(entry.App))
            {
                entry.App = app;
            }

            c.Agents[handle] = entry;
        });
        return (recorded, kept);
    }

    /// <summary>
    /// CB-1576: why <paramref name="folder"/> cannot be the agent's work folder (not a repository, inside another agent's
    /// folder, another repository than the device's other agents', no write access); null when it can. A folder that does
    /// not exist yet is not judged (link makes it). <c>--force</c> does not skip these.
    /// </summary>
    public static string? FolderCheck(IGitCommands git, string folder, string handle, ClientConfig cfg, Func<string, bool>? canWrite = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(cfg);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        var references = WorkFolderCheck.References(handle, cfg);
        return WorkFolderCheck.NotARepository(git, folder)
               ?? WorkFolderCheck.Nested(handle, folder, cfg)
               ?? WorkFolderCheck.OtherRepository(git, folder, references)
               ?? WorkFolderCheck.NotWritable(folder, canWrite);
    }

    /// <summary>
    /// CB-1304: a link in a repository's main checkout makes every Claude Code or Kilo Code session opened there attach as
    /// the agent (with takeover). It is refused (unless <paramref name="force"/>) when the repository has worktrees or
    /// another agent's recorded work folder is in it; a repository with only the one checkout is linked with a warning.
    /// No git, a bare repository, or a worktree: nothing to say.
    /// </summary>
    public static (string? Refusal, string? Warning) TrunkCheck(IGitCommands git, string folder, string handle, IReadOnlyDictionary<string, AgentLocalConfig> agents, bool force)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(agents);
        var checkout = GitCheckout.Classify(git, folder);
        if (!checkout.Repo || !checkout.Main)
        {
            return (null, null);
        }

        var repo = GitCheckout.RepoName(checkout);
        var others = agents
            .Where(a => !string.Equals(a.Key, handle, StringComparison.OrdinalIgnoreCase) && a.Value.WorkDir is { Length: > 0 } w && Directory.Exists(w))
            .Any(a => GitCheckout.Classify(git, a.Value.WorkDir!).SameRepo(checkout));
        if (checkout.Worktrees == 0 && !others)
        {
            return (null, $"Warning: {folder} is the main checkout of {repo}. Once it has worktrees, link each agent from its own worktree: " +
                $"every session opened in the main checkout attaches as {handle} (CB-1304).");
        }

        if (force)
        {
            return (null, $"Warning: {folder} is the main checkout of {repo}; linked anyway (--force): every session opened there attaches as {handle} and takes it over (CB-1304).");
        }

        var own = agents.GetValueOrDefault(handle)?.WorkDir is { Length: > 0 } recorded && !SameFolder(recorded, folder) && Directory.Exists(recorded)
            && !GitCheckout.Classify(git, recorded).Main
                ? $" ({recorded})"
                : "";
        return ($"{folder} is the main checkout of {repo}, not an agent's worktree: every session opened there would attach as {handle} and take it over (CB-1304). " +
            $"Run link from {handle}'s own worktree{own}, or pass --force to link the trunk anyway.", null);
    }

    private static bool SameFolder(string? a, string b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            b.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static int InstallSkills(string[] args)
    {
        if (args.FirstOrDefault() != "install")
        {
            Console.Error.WriteLine("usage: coordboard-client skills install");
            return 2;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var f in AgentLink.InstallSkills(home))
        {
            Console.WriteLine($"  wrote {f}");
        }

        Console.WriteLine("board-connect is installed for Claude Code, Kilo Code and Antigravity (/board-connect in Antigravity).");
        return 0;
    }

    public static async Task<string?> CheckHomeAsync(
        IServerApi api, string bearer, string project, Guid deviceId, string? deviceName, string handle, CancellationToken ct = default)
    {
        var info = await api.GetAgentHomeAsync(bearer, project, handle, ct).ConfigureAwait(false);
        if (!info.Exists)
        {
            return $"Agent '{handle}' does not exist on project {project}. Create it first or run `coordboard-client setup`.";
        }

        if (info.HomeDeviceId != deviceId)
        {
            var current = info.HomeDeviceName is not null
                ? $"'{info.HomeDeviceName}' ({info.HomeDeviceId})"
                : "no device (none)";
            var target = deviceName is not null ? $"'{deviceName}' ({deviceId})" : deviceId.ToString();
            return $"Agent '{handle}' is homed on {current}, not this device {target}. Move its home first: run `agent_save handle={handle} home_device={deviceId}` or click 'Home on this device' on the agent's page.";
        }

        return null;
    }

    /// <summary>
    /// CB-697: Antigravity's MCP config is global to the machine (every agy window starts its servers), so only an agent the
    /// board names an Antigravity agent may be linked there. An agent the board names no app for is allowed.
    /// </summary>
    public static async Task<string?> CheckAppAsync(
        IServerApi api, string deviceToken, string project, Guid deviceId, string handle, string app, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        if (DefaultAdapters.NormalizeApp(app) != "antigravity")
        {
            return null;
        }

        var agents = await api.GetAgentsAsync(deviceToken, project, deviceId, ct).ConfigureAwait(false);
        var boardApp = agents.FirstOrDefault(a => string.Equals(a.Handle, handle, StringComparison.OrdinalIgnoreCase))?.App;
        if (SignInAgentApp.IsUnset(boardApp) || DefaultAdapters.NormalizeApp(boardApp) == "antigravity")
        {
            return null;
        }

        var key = DefaultAdapters.NormalizeApp(boardApp);
        var use = key switch
        {
            "kilo-code" => " Use --app kilo.",
            "claude-code" => " Use --app claude.",
            _ => "",
        };
        return $"{handle} is a {key} agent; Antigravity's MCP config is global (every agy window on this machine starts it), "
            + $"so only Antigravity agents belong there.{use}";
    }

    private static bool IsValueOf(string[] a, string value)
    {
        var i = Array.IndexOf(a, value);
        return i > 0 && a[i - 1].StartsWith("--", StringComparison.Ordinal) && a[i - 1] != "--force"; // --force takes no value
    }

    private static string? Option(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }
}
