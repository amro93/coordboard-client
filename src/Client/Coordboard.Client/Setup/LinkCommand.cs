using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Setup;

/// <summary>The <c>link</c> and <c>skills install</c> commands (SOP 05 step 5): thin argument handling over <see cref="AgentLink"/>.</summary>
public static class LinkCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, string configPath, bool configGiven, CancellationToken ct = default)
    {
        var handle = args.FirstOrDefault(a => !a.StartsWith('-') && !IsValueOf(args, a));
        var app = Option(args, "--app");
        if (handle is null || app is null)
        {
            Console.Error.WriteLine("usage: coordboard-client link <handle> --app claude|kilo|antigravity [--folder DIR] [--config client.json]");
            return 2;
        }

        var folder = Path.GetFullPath(Option(args, "--folder") ?? Directory.GetCurrentDirectory());
        var exe = Environment.ProcessPath ?? "coordboard-client";
        var normalizedApp = DefaultAdapters.NormalizeApp(app);
        if (ConfigStore.IsPackagedAppData(configPath) || ConfigStore.IsPackagedAppData(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)))
        {
            await Console.Error.WriteLineAsync($"Warning: AppData/config ({configPath}) is inside a packaged app's private LocalCache; other apps may not see it. Pass --config pointing to a shared path.").ConfigureAwait(false);
        }
        try
        {
            // CB-342: "PROJECT/handle" links an agent of another project this client serves (its own device and secrets).
            var address = AgentAddress.Parse(handle);
            var projectConfig = address.StoreIn(config);
            if (projectConfig.Current.IsConfigured && projectConfig.Current.DeviceId is { } deviceId && projectConfig.Current.Project is { } project)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                var api = new HttpServerApi(http, projectConfig);
                var creds = CredentialStoreFactory.CreateForCurrentOs();
                using var deviceTokens = new DeviceTokenSource(api, projectConfig, new DeviceKeys(creds), TimeProvider.System);
                var token = await deviceTokens.GetAsync(ct).ConfigureAwait(false);
                var error = await CheckHomeAsync(api, token, project, deviceId, projectConfig.Current.DeviceName, address.Handle, ct).ConfigureAwait(false)
                    ?? await CheckAppAsync(api, token, project, deviceId, address.Handle, app, ct).ConfigureAwait(false);
                if (error is not null)
                {
                    Console.Error.WriteLine(error);
                    return 2;
                }
            }

            string? secret = null;
            if (normalizedApp == "claude-code")
            {
                secret = await LocalAdmin.LoadOrCreateAgentMcpSecretAsync(CredentialStoreFactory.CreateForCurrentOs(), address.Handle, ct, projectConfig.Current.EnrolmentKey).ConfigureAwait(false);
            }

            var written = AgentLink.Link(app, handle, folder, exe, configGiven ? Path.GetFullPath(configPath) : null, config.Current.Port, secret);
            Console.WriteLine(normalizedApp == "claude-code"
                ? $"{handle} linked for {app}: the board server `coordboard` points at http://127.0.0.1:{config.Current.Port}{address.Prefix}/agents/{address.Handle}/mcp (per-agent secret stored in the OS credential store)."
                : $"{handle} linked for {app}: the board server `coordboard` runs `{exe} mcp {handle}` (no token is written).");
            foreach (var f in written)
            {
                Console.WriteLine($"  wrote {f}");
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
    }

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
        if (string.IsNullOrWhiteSpace(boardApp) || DefaultAdapters.NormalizeApp(boardApp) == "antigravity")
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
        return i > 0 && a[i - 1].StartsWith("--", StringComparison.Ordinal);
    }

    private static string? Option(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }
}
