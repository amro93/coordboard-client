using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>How Open window opens the app (CB-1145): a conversation window, a folder window, or none (refused).</summary>
public enum AgentWindowKind
{
    None,
    ClaudeConversation,
    Folder,
}

/// <summary>How an app's own conversation is found for restart / resume (CB-370).</summary>
public enum AgentConversationKind
{
    None,
    ClaudeCode,
    KiloCode,
}

/// <summary>The shape of the app's MCP/link settings file.</summary>
public enum AgentSettingsKind
{
    None,
    ClaudeMcpJson,
    KiloJson,
    GeminiSettingsJson,
    CodexToml,
    AntigravityMcpJson,
    GooseYaml,
    OpenCodeJson,
}

/// <summary>
/// One agent app the client knows: its names and capabilities in one place (app parity, Phase 2), replacing the per-app
/// switches that were spread over reports, folders, conversations, windows, session continuity and limit watching.
/// </summary>
public sealed record AgentAppProfile(
    string Key,
    string DisplayName,
    string HandlePrefix,
    string LinkArgument,
    IReadOnlyList<string> Commands,
    AgentWindowKind Window,
    AgentConversationKind Conversations,
    IReadOnlyList<string> ConversationResumeArgs,
    AgentSettingsKind SettingsKind,
    string? ProjectSettingsFile,
    IReadOnlyList<string> LinkedFiles,
    IReadOnlyList<string> UserSettingsFiles,
    IReadOnlyList<string> SessionLogs,
    string? AcpCommand = null,
    bool WakesOverAcp = false,
    string? DefaultAcpMode = null,
    bool DefaultCanCompact = false,
    string? ReportName = null)
{
    /// <summary>
    /// The ACP command its wakes use when the agent has no <c>acp</c> of its own; null for an app whose wakes run its CLI
    /// unless it has one. <see cref="AcpCommand"/> is the one place that names an app's command (CB-4193).
    /// </summary>
    public string? DefaultAcpCommand => WakesOverAcp ? AcpCommand : null;

    public bool SupportsWindow => Window != AgentWindowKind.None;

    public bool CanResumeConversation => Conversations != AgentConversationKind.None;

    /// <summary>True when <c>link</c> writes project settings this client can snapshot and restore (Claude Code, Kilo, ...).</summary>
    public bool Linkable => LinkedFiles.Count > 0;

    /// <summary>The name reports and the local page show (Kilo for Kilo Code, Codex for Codex CLI, ...).</summary>
    public string ReportDisplayName => ReportName ?? DisplayName;
}

public interface IAgentAppCatalog
{
    IReadOnlyList<AgentAppProfile> All { get; }

    /// <summary>The profile for an app name (aliases normalized), or null when the app is not known.</summary>
    AgentAppProfile? Find(string? app);

    /// <summary>The profile for an app name, or a synthesized generic profile for an unknown app.</summary>
    AgentAppProfile For(string? app);

    /// <summary>The name reports show: the app's report name, else the board's app name, else the normalized key.</summary>
    string DisplayName(string? app, string? serverApp = null);

    /// <summary>The <c>--app</c> value of <c>link</c> for an app key (claude-code: claude).</summary>
    string LinkArgument(string? app);

    /// <summary>The files <c>link</c> writes for the app in a folder.</summary>
    IReadOnlyList<string> LinkedFiles(string? app, string folder);

    /// <summary>The app's MCP settings files on this machine, in preference order.</summary>
    IReadOnlyList<string> SettingsFiles(string? app, string? workDir, string? userProfile = null);

    /// <summary>The first of <see cref="SettingsFiles"/> that exists, or null.</summary>
    string? ExistingSettingsFile(string? app, string? workDir, string? userProfile = null);
}

public sealed class AgentAppCatalog : IAgentAppCatalog
{
    private static readonly IReadOnlyList<AgentAppProfile> BuiltIn =
    [
        new("claude-code", "Claude Code", "claude", "claude", ["claude"],
            AgentWindowKind.ClaudeConversation, AgentConversationKind.ClaudeCode, ["--resume", "{conversation}"],
            AgentSettingsKind.ClaudeMcpJson, ".mcp.json", [".mcp.json", ".claude/settings.local.json"], [],
            ["{home}/.claude/projects/{workdirSlug}/*.jsonl"],
            AcpCommand: Acp.AcpRegistry.ClaudeAdapter, DefaultCanCompact: true),
        new("gemini-cli", "Gemini CLI", "gemini", "gemini", ["gemini"],
            AgentWindowKind.None, AgentConversationKind.None, [],
            AgentSettingsKind.GeminiSettingsJson, ".gemini/settings.json", [], [], []),
        // Verified codex 0.179.0: project-level .codex/config.toml is ignored unless the project is trusted (--trust), so
        // link writes the user-level ~/.codex/config.toml with a per-handle server name (as Antigravity does).
        new("codex", "Codex CLI", "codex", "codex", ["codex"],
            AgentWindowKind.None, AgentConversationKind.None, [],
            AgentSettingsKind.CodexToml, ".codex/config.toml", [], [".codex/config.toml"], [],
            ReportName: "Codex"),
        new("kilo-code", "Kilo Code", "kilo", "kilo", ["kilo", "kilocode"],
            AgentWindowKind.None, AgentConversationKind.KiloCode, ["--session", "{conversation}"],
            AgentSettingsKind.KiloJson, "kilo.json", ["kilo.json"], [], [],
            AcpCommand: "kilo acp", ReportName: "Kilo"),
        new("antigravity", "Antigravity", "antigravity", "antigravity", ["antigravity", "agy"],
            AgentWindowKind.Folder, AgentConversationKind.None, [],
            AgentSettingsKind.AntigravityMcpJson, null, [], [".gemini/antigravity/mcp_config.json"],
            ["{appdata}/Antigravity/logs/*.log", "{home}/.gemini/antigravity-cli/log/*.log", "{home}/.gemini/antigravity-cli/cli.log"],
            AcpCommand: "agy acp"),
        // No AcpCommand: `opencode acp` is used only when the agent says so (its headless run detects a denied shell tool, ACP does not).
        new("opencode", "OpenCode", "opencode", "opencode", ["opencode"],
            AgentWindowKind.None, AgentConversationKind.None, [],
            AgentSettingsKind.OpenCodeJson, "opencode.json", ["opencode.json"], [], []),
        new("goose", "Goose", "goose", "goose", ["goose"],
            AgentWindowKind.None, AgentConversationKind.None, [],
            AgentSettingsKind.GooseYaml, null, [], [".config/goose/config.yaml"], [],
            AcpCommand: "goose acp", WakesOverAcp: true, DefaultAcpMode: "approve"),
    ];

    /// <summary>The built-in catalog, for code paths and tests constructed without DI.</summary>
    public static AgentAppCatalog Default { get; } = new();

    private readonly IReadOnlyList<AgentAppProfile> _all;
    private readonly Dictionary<string, AgentAppProfile> _byKey;

    public AgentAppCatalog()
        : this(BuiltIn)
    {
    }

    public AgentAppCatalog(IEnumerable<AgentAppProfile> profiles)
    {
        _all = [.. profiles];
        _byKey = _all.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<AgentAppProfile> All => _all;

    public AgentAppProfile? Find(string? app)
    {
        if (string.IsNullOrWhiteSpace(app))
        {
            return null;
        }

        return _byKey.GetValueOrDefault(DefaultAdapters.NormalizeApp(app));
    }

    public AgentAppProfile For(string? app)
    {
        if (Find(app) is { } found)
        {
            return found;
        }

        var key = string.IsNullOrWhiteSpace(app) ? "generic" : DefaultAdapters.NormalizeApp(app);
        return new AgentAppProfile(key, key, key, key, [], AgentWindowKind.None, AgentConversationKind.None, [],
            AgentSettingsKind.None, null, [], [], []);
    }

    public string DisplayName(string? app, string? serverApp = null) =>
        Find(app)?.ReportDisplayName ?? serverApp ?? (string.IsNullOrWhiteSpace(app) ? "generic" : DefaultAdapters.NormalizeApp(app));

    public string LinkArgument(string? app) =>
        Find(string.IsNullOrWhiteSpace(app) ? "claude-code" : app)?.LinkArgument
        ?? DefaultAdapters.NormalizeApp(string.IsNullOrWhiteSpace(app) ? "claude-code" : app);

    public IReadOnlyList<string> LinkedFiles(string? app, string folder)
    {
        var profile = Find(app);
        if (profile is null || profile.LinkedFiles.Count == 0)
        {
            return [];
        }

        return [.. profile.LinkedFiles.Select(rel => Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar)))];
    }

    public IReadOnlyList<string> SettingsFiles(string? app, string? workDir, string? userProfile = null)
    {
        var profile = Find(app);
        if (profile is null)
        {
            return [];
        }

        var files = new List<string>();
        if (profile.SettingsKind == AgentSettingsKind.AntigravityMcpJson)
        {
            files.AddRange(AgentLink.AntigravityHomes(userProfile).Select(home => Path.Combine(home, "mcp_config.json")));
            return files;
        }

        var home = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var rel in profile.UserSettingsFiles)
        {
            files.Add(Path.Combine(home, rel.Replace('/', Path.DirectorySeparatorChar)));
        }

        if (workDir is not null && profile.ProjectSettingsFile is { Length: > 0 } project)
        {
            files.Add(Path.Combine(workDir, project.Replace('/', Path.DirectorySeparatorChar)));
        }

        return files;
    }

    public string? ExistingSettingsFile(string? app, string? workDir, string? userProfile = null) =>
        SettingsFiles(app, workDir, userProfile).FirstOrDefault(File.Exists);
}
