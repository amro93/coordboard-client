using System.Globalization;

namespace Coordboard.Client.Doctor;

/// <summary>
/// The process-tree walks shared by the doctor and by <c>coordboard-client mcp</c> at runtime (CB-697): which app started
/// an <c>mcp</c> server, through any shell or board helper between them.
/// </summary>
public static class ProcessTree
{
    /// <summary>Shells an app may put between itself and its MCP server (Windows .exe names and their bare names elsewhere).</summary>
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "cmd", "powershell", "pwsh", "bash", "sh", "zsh", "dash", "fish" };

    /// <summary>Windows processes a console launch adds under any parent (not agent apps).</summary>
    private static readonly HashSet<string> OsHelpers = new(StringComparer.OrdinalIgnoreCase) { "conhost.exe", "OpenConsole.exe", "WerFault.exe" };

    /// <summary>
    /// The app above an <c>mcp</c> server: its nearest ancestor that is not a shell or a board helper. Review r1 (CB-397):
    /// a parent counts only when it started before its child (a dead app's pid can be reused by an unrelated process); with
    /// an unknown start time on either side it doesn't count.
    /// </summary>
    public static ProcessInfo? AppAbove(SystemSnapshot system, ProcessInfo server)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(server);
        var child = server;
        var current = system.Find(server.ParentPid);
        for (var depth = 0; current is not null && depth < 4; depth++)
        {
            if (!StartedBefore(current, child))
            {
                return null;
            }

            if (!IsBoardHelper(current) && !IsShell(current))
            {
                return current;
            }

            child = current;
            current = current.ParentPid == current.Pid ? null : system.Find(current.ParentPid);
        }

        return null;
    }

    /// <summary>The app a <c>run</c> wrapper runs: its first child that is not a board helper, through any shell between (review r1).</summary>
    public static ProcessInfo? AppBelow(SystemSnapshot system, ProcessInfo wrapper)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(wrapper);
        var current = system.ChildrenOf(wrapper.Pid).FirstOrDefault(p => !IsBoardHelper(p) && StartedBefore(wrapper, p));
        for (var depth = 0; current is not null && IsShell(current) && depth < 4; depth++)
        {
            var parent = current;
            current = system.ChildrenOf(parent.Pid).FirstOrDefault(p => !IsBoardHelper(p) && StartedBefore(parent, p));
        }

        return current;
    }

    public static bool StartedBefore(ProcessInfo parent, ProcessInfo child) =>
        parent.StartedAt is { } p && child.StartedAt is { } ch && p <= ch;

    public static bool IsShell(ProcessInfo p) =>
        Shells.Contains(p.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p.Name[..^4] : p.Name);

    /// <summary>A process that is part of the board connection (bridge, cbagent helper, another coordboard-client), not an agent app.</summary>
    public static bool IsBoardHelper(ProcessInfo p) =>
        ClientProcess.From(p) is not null
        || OsHelpers.Contains(p.Name)
        || CommandLine.Split(p.CommandLine ?? "").Any(a =>
            a.EndsWith("bridge.py", StringComparison.OrdinalIgnoreCase) || a.EndsWith("cbagent.py", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// CB-697: the agent app a process is, from its name. Only the apps that start board servers themselves are named;
/// anything else (node, shells, IDEs) is unknown, and an unknown launcher is never refused.
/// </summary>
public static class LauncherApps
{
    private static readonly Dictionary<string, string> ByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["agy"] = "antigravity",
        ["antigravity"] = "antigravity",
        ["kilo"] = "kilo-code",
        ["claude"] = "claude-code",
    };

    /// <summary>The app key (antigravity, kilo-code, claude-code) for a process name, with or without .exe; null when unknown.</summary>
    public static string? FromProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var bare = name.Trim();
        bare = bare.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? bare[..^4] : bare;
        return ByName.GetValueOrDefault(bare);
    }

    /// <summary>The app above an <c>mcp</c> server and its app key (null key when the process is not a known app).</summary>
    public static (ProcessInfo Process, string? App)? Above(SystemSnapshot system, int pid)
    {
        ArgumentNullException.ThrowIfNull(system);
        return system.Find(pid) is { } self && ProcessTree.AppAbove(system, self) is { } app ? (app, FromProcessName(app.Name)) : null;
    }

    /// <summary>"agy.exe (Antigravity)" or just the process name when it is not a known app.</summary>
    public static string Describe(ProcessInfo app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return FromProcessName(app.Name) is { } key ? $"{app.Name} ({DisplayName(key)})" : app.Name;
    }

    /// <summary>The person-facing name of an app key.</summary>
    public static string DisplayName(string app) => Config.DefaultAdapters.NormalizeApp(app) switch
    {
        "antigravity" => "Antigravity",
        "kilo-code" => "Kilo Code",
        "claude-code" => "Claude Code",
        "codex" => "Codex",
        "gemini-cli" => "Gemini CLI",
        var other => other,
    };

    /// <summary>The board apps a launcher check can compare (anything else, e.g. generic or attached-session, is unknown).</summary>
    private static readonly HashSet<string> KnownBoardApps = new(StringComparer.Ordinal) { "antigravity", "kilo-code", "claude-code", "codex", "gemini-cli" };

    /// <summary>
    /// CB-697: why an <c>mcp</c> attach is refused, or null to attach. Refused only when both the launching app and the
    /// agent's app on the board are known and differ: a stray app (an Antigravity window whose global MCP config still lists
    /// a Kilo agent) never takes another agent's session.
    /// </summary>
    public static string? Refusal(string handle, string? boardApp, string? launcherApp, string? launcherProcess, int? launcherPid, IReadOnlyList<string> antigravityConfigs)
    {
        ArgumentNullException.ThrowIfNull(antigravityConfigs);
        if (string.IsNullOrWhiteSpace(boardApp) || string.IsNullOrWhiteSpace(launcherApp))
        {
            return null;
        }

        var board = Config.DefaultAdapters.NormalizeApp(boardApp);
        var launcher = Config.DefaultAdapters.NormalizeApp(launcherApp);
        if (!KnownBoardApps.Contains(board) || board == launcher)
        {
            return null;
        }

        var by = launcherProcess is null
            ? DisplayName(launcher)
            : $"{DisplayName(launcher)} ({launcherProcess}{(launcherPid is { } pid ? " pid " + pid.ToString(CultureInfo.InvariantCulture) : "")})";
        var remove = launcher == "antigravity"
            ? $"Remove coordboard-{handle.Replace('/', '-')} from {(antigravityConfigs.Count == 0 ? "Antigravity's mcp_config.json" : string.Join(" and ", antigravityConfigs))} (`coordboard-client doctor --fix --yes` does it)."
            : $"Remove the coordboard server for {handle} from {DisplayName(launcher)}'s MCP settings.";
        return $"{handle} is {Article(DisplayName(board))} {DisplayName(board)} agent; this board server was started by {by}, so it is not attached. {remove}";
    }

    private static string Article(string word) => word.Length > 0 && "AEIOUaeiou".Contains(word[0], StringComparison.Ordinal) ? "an" : "a";
}
