using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Agents;

namespace Coordboard.Client.Setup;

/// <summary>An agent app the client knows how to wire (SOP 30 step 3).</summary>
public sealed record AgentApp(string Key, string Name, string HandlePrefix, IReadOnlyList<string> Commands, string ConfigFile);

/// <summary>A known agent app and where it was found on PATH (null = not installed).</summary>
public sealed record DetectedApp(string Key, string Name, string ConfigFile, string? Command, string? Path)
{
    public bool Found => Path is not null;

    /// <summary>CB-3387: the app's name for <c>link --app</c> when only that command connects it; null when the page can.</summary>
    public string? ByHand => McpConfigWriter.CanWrite(Key) ? null : AgentAppCatalog.Default.LinkArgument(Key);
}

/// <summary>Finds commands on PATH (tests replace it).</summary>
public interface IAppLocator
{
    string? Find(string command);
}

public sealed class PathAppLocator : IAppLocator
{
    public string? Find(string command) => CommandResolver.TryFind(command);
}

/// <summary>The agent apps of the wizard and their project-level MCP settings.</summary>
public static class AgentApps
{
    public static readonly IReadOnlyList<AgentApp> Known = [.. AgentAppCatalog.Default.All.Select(a => new AgentApp(
        a.Key,
        a.DisplayName,
        a.HandlePrefix,
        a.Commands,
        a.ProjectSettingsFile ?? (a.UserSettingsFiles.FirstOrDefault() is { Length: > 0 } rel ? "~/" + rel : "")))];

    public static AgentApp? Find(string key) =>
        Known.FirstOrDefault(a => a.Key == Config.DefaultAdapters.NormalizeApp(key ?? ""));

    /// <summary>
    /// Every known app with where it was found: the command set in <c>client.json</c> first, then its commands on PATH,
    /// then where the app really lives (the Claude desktop app's bundled Claude Code).
    /// </summary>
    public static IReadOnlyList<DetectedApp> Detect(IAppLocator locator, Config.ClientConfig? config = null) =>
        Known.Select(a =>
        {
            if (config is not null && config.Adapters.TryGetValue(a.Key, out var adapter) && !string.IsNullOrWhiteSpace(adapter.Command)
                && locator.Find(adapter.Command) is { } configured)
            {
                return new DetectedApp(a.Key, a.Name, a.ConfigFile, adapter.Command, configured);
            }

            foreach (var c in a.Commands)
            {
                if (locator.Find(c) is { } path) return new DetectedApp(a.Key, a.Name, a.ConfigFile, c, path);
            }

            return new DetectedApp(a.Key, a.Name, a.ConfigFile, null, null);
        }).ToList();
}

/// <summary>
/// Writes the app's project-level MCP setting into the repository folder. The file references the environment
/// variables the client sets when it starts the agent (<c>COORDBOARD_MCP_URL</c>, <c>COORDBOARD_AGENT_TOKEN</c>):
/// no token or secret is ever written. Existing settings of other MCP servers are kept.
/// </summary>
public static class McpConfigWriter
{
    public const string ServerName = "coordboard";

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    /// <summary>The apps whose project MCP settings this writer can produce (see <see cref="Write"/>).</summary>
    private static readonly HashSet<string> Writable = ["claude-code", "gemini-cli", "codex", "kilo-code", "opencode"];

    /// <summary>True when the setup can write this app's MCP settings into a project folder.</summary>
    public static bool CanWrite(string appKey) => Writable.Contains(appKey);

    /// <summary>
    /// Why the setup cannot write this app's MCP settings into a project folder, or null when it can. Checked before an
    /// agent is registered on the board, so an app the writer cannot wire never leaves a registered agent behind.
    /// CB-3387: <paramref name="handle"/> and <paramref name="folder"/>, when known, complete the command it names.
    /// </summary>
    public static string? SetupRefusal(AgentApp app, string? handle = null, string? folder = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (CanWrite(app.Key)) return null;
        var link = $"`coordboard-client link {(string.IsNullOrWhiteSpace(handle) ? "<handle>" : handle.Trim())} --app {app.Key}" +
                   (string.IsNullOrWhiteSpace(folder) ? "`" : $" --folder \"{folder.Trim()}\"`");
        return app.Key == "goose"
            ? "Goose's MCP settings are YAML in ~/.config/goose/config.yaml and are not rewritten by the client: run " + link +
              " for the exact manual step, or use ACP (`goose acp`), which receives the board's MCP server from the client."
            : $"{app.Name} is not set up from this page or the setup wizard yet: add the agent on the board, then run {link}{(string.IsNullOrWhiteSpace(folder) ? " in its folder" : "")}.";
    }

    /// <summary>Writes (or updates) the setting and returns its path relative to the folder.</summary>
    public static string Write(AgentApp app, string folder, string localMcpUrl, bool headlessPermissionsApproved = false, string? handle = null,
        IReadOnlyList<string>? headlessRules = null, IReadOnlyList<string>? replacedRules = null, string? clientConfig = null)
    {
        if (SetupRefusal(app) is { } refusal && app.Key != "goose") throw new InvalidOperationException(refusal);
        if (app.Key == "goose")
        {
            // No safe YAML merge: goose configure is interactive and the client has no YAML library. Link prints the step.
            throw new InvalidOperationException(
                "Goose's MCP settings are YAML in ~/.config/goose/config.yaml and are not rewritten by the client: run " +
                "`coordboard-client link <handle> --app goose` for the exact manual step, or use ACP (`goose acp`), which " +
                "receives the board's MCP server from the client in session/new.");
        }

        if (app.Key == "opencode")
        {
            // CB-3387: the verified OpenCode 2 setting of `link`; inside a run of the client its server uses the run's own token.
            AgentLink.Link(app.Key, handle ?? throw new ArgumentNullException(nameof(handle)), folder, Environment.ProcessPath ?? "coordboard-client", clientConfig);
            return app.ConfigFile;
        }

        var path = System.IO.Path.Combine(folder, app.ConfigFile.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var text = app.Key switch
        {
            "codex" => CodexToml(existing ?? "", localMcpUrl),
            "kilo-code" => KiloJson(existing),
            _ => Json(app.Key, existing),
        };
        File.WriteAllText(path, text, new UTF8Encoding(false));
        if (app.Key == "claude-code")
        {
            // Claude Code asks before it uses a project's .mcp.json server; headless runs cannot answer, so approve it locally.
            var local = System.IO.Path.Combine(folder, ".claude", "settings.local.json");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(local)!);
            File.WriteAllText(local, ClaudeLocalSettings(File.Exists(local) ? File.ReadAllText(local) : null), new UTF8Encoding(false));
            // CB-2304: the builder's tools and the git push deny, only after the device sponsor's approval; without it nothing is written.
            HeadlessPermissions.Apply(folder, headlessRules ?? ClaudeAllowedTools, headlessPermissionsApproved, handle, replacedRules);
        }

        return app.ConfigFile;
    }

    /// <summary>
    /// The tools a headless builder needs: the board's MCP tools, the file tools and git. Headless Claude Code cannot
    /// ask for permission, so without these every board call is refused and the agent ends its run doing nothing.
    /// </summary>
    /// <summary>
    /// CB-2304: the git commands an agent needs, in the exact forms it uses. There is no push here: the agent's own branches
    /// are allowed through <see cref="HeadlessPermissions.OwnBranchPush"/> alone. fetch and rebase take only the forms the
    /// agents use, because an option of either can run a program (--exec, --upload-pack, -x). No merge: an agent rebases onto
    /// origin/main.
    /// </summary>
    private static readonly string[] GitAllowed =
    [
        "Bash(git status*)", "Bash(git add*)", "Bash(git commit*)", "Bash(git diff*)", "Bash(git log*)", "Bash(git show*)",
        "Bash(git switch*)", "Bash(git checkout*)",
        "Bash(git fetch origin)", "Bash(git fetch)",
        "Bash(git rebase origin/main)", "Bash(git rebase --continue)", "Bash(git rebase --abort)",
    ];

    public static readonly string[] ClaudeAllowedTools =
    [
        "mcp__" + ServerName, "Read", HeadlessPermissions.FolderEdit, "Glob", "Grep",
        .. GitAllowed,
        .. GitAllowed.Select(r => r.Replace("Bash(", "PowerShell(", StringComparison.Ordinal)),
        "Bash(mkdir:*)", "Bash(ls:*)",
        // CB-2304: the gate lock's wait, release and status in every spelling the agent's shell can use; its run is refused.
        .. HeadlessPermissions.GateLockAllow(Environment.UserName),
        // CB-2304 (review item 5): the project's build and test commands.
        "Bash(dotnet build*)", "Bash(dotnet test*)", "Bash(npm test*)", "Bash(npm run build*)", "Bash(npm run test*)",
        "PowerShell(dotnet build*)", "PowerShell(dotnet test*)", "PowerShell(npm test*)", "PowerShell(npm run build*)", "PowerShell(npm run test*)",
        "PowerShell(mkdir:*)", "PowerShell(Get-ChildItem:*)",
    ];

    /// <summary>
    /// .claude/settings.local.json with the coordboard server in enabledMcpjsonServers and the builder's tools in
    /// permissions.allow (other settings and entries kept).
    /// </summary>
    public static string ClaudeLocalSettings(string? existing)
    {
        JsonObject root;
        try
        {
            root = string.IsNullOrWhiteSpace(existing) ? [] : JsonNode.Parse(existing) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The existing .claude/settings.local.json is not valid JSON: fix or remove it, then run the setup again.");
        }

        if (root["enabledMcpjsonServers"] is not JsonArray enabled)
        {
            enabled = [];
            root["enabledMcpjsonServers"] = enabled;
        }

        AddMissing(enabled, [ServerName]);

        // CB-2304: the builder's tools (permissions) are not written here: HeadlessPermissions writes them after the sponsor's approval.
        return root.ToJsonString(Pretty) + "\n";
    }

    private static void AddMissing(JsonArray list, IEnumerable<string> values)
    {
        foreach (var v in values)
        {
            if (!list.Any(n => n?.GetValueKind() == JsonValueKind.String && n.GetValue<string>() == v))
            {
                list.Add(v);
            }
        }
    }

    /// <summary>The JSON settings (Claude Code, Gemini CLI, Kilo Code) with the coordboard server merged in.</summary>
    public static string Json(string appKey, string? existing)
    {
        if (appKey == "goose")
        {
            throw new InvalidOperationException("Goose's MCP settings are YAML in ~/.config/goose/config.yaml: no JSON writer applies.");
        }

        JsonObject root;
        try
        {
            root = string.IsNullOrWhiteSpace(existing) ? [] : JsonNode.Parse(existing) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The existing MCP settings file is not valid JSON: fix or remove it, then run the setup again.");
        }

        var servers = root["mcpServers"] as JsonObject ?? [];
        root["mcpServers"] = servers;
        servers[ServerName] = appKey switch
        {
            // Claude Code expands ${VAR} in .mcp.json.
            "claude-code" => new JsonObject
            {
                ["type"] = "http",
                ["url"] = "${COORDBOARD_MCP_URL}",
                ["headers"] = new JsonObject { ["Authorization"] = "Bearer ${COORDBOARD_AGENT_TOKEN}" },
            },
            // Gemini CLI expands $VAR / ${VAR} in settings.json.
            "gemini-cli" => new JsonObject
            {
                ["httpUrl"] = "${COORDBOARD_MCP_URL}",
                ["headers"] = new JsonObject { ["Authorization"] = "Bearer ${COORDBOARD_AGENT_TOKEN}" },
            },
            _ => throw new InvalidOperationException($"No MCP settings format for {appKey}."),
        };
        return root.ToJsonString(Pretty) + "\n";
    }

    /// <summary>
    /// kilo.json for the Kilo CLI (`kilo run`): a remote MCP server under "mcp", values from the environment via
    /// {env:VAR}, and a permission entry that allows the coordboard tools (headless runs cannot answer prompts).
    /// Other settings in the file are kept.
    /// </summary>
    public static string KiloJson(string? existing)
    {
        JsonObject root;
        try
        {
            root = string.IsNullOrWhiteSpace(existing) ? [] : JsonNode.Parse(existing) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The existing kilo.json is not valid JSON: fix or remove it, then run the setup again.");
        }

        var mcp = root["mcp"] as JsonObject ?? [];
        root["mcp"] = mcp;
        mcp[ServerName] = new JsonObject
        {
            ["type"] = "remote",
            ["url"] = "{env:COORDBOARD_MCP_URL}",
            ["headers"] = new JsonObject { ["Authorization"] = "Bearer {env:COORDBOARD_AGENT_TOKEN}" },
            ["enabled"] = true,
        };
        var permission = root["permission"] as JsonObject ?? [];
        root["permission"] = permission;
        permission[ServerName + "_*"] = "allow";
        return root.ToJsonString(Pretty) + "\n";
    }

    /// <summary>
    /// Codex reads TOML and takes the bearer token from an environment variable by name; it does not expand variables
    /// in the URL, so the (secret-free) local proxy URL is written as is.
    /// </summary>
    public static string CodexToml(string existing, string localMcpUrl)
    {
        var section = $"[mcp_servers.{ServerName}]\nurl = \"{localMcpUrl}\"\nbearer_token_env_var = \"COORDBOARD_AGENT_TOKEN\"\n";
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();
        var start = lines.FindIndex(l => l.Trim() == $"[mcp_servers.{ServerName}]");
        if (start < 0)
        {
            var body = existing.TrimEnd();
            return (body.Length == 0 ? "" : body + "\n\n") + section;
        }

        var end = lines.FindIndex(start + 1, l => l.TrimStart().StartsWith('['));
        if (end < 0)
        {
            end = lines.Count;
        }

        lines.RemoveRange(start, end - start);
        lines.InsertRange(start, section.TrimEnd('\n').Split('\n').Append(""));
        return string.Join('\n', lines).TrimEnd() + "\n";
    }
}
