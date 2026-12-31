using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;

namespace Coordboard.Client.Setup;

/// <summary>
/// <c>coordboard-client link &lt;handle&gt; --app claude|kilo|antigravity</c> and <c>skills install</c> (SOP 05 step 5): connect an
/// agent app the PO runs interactively to the board. The app's MCP setting gets one server whose command is
/// <c>coordboard-client mcp &lt;handle&gt;</c> (a stdio server that attaches through the running client), so no token is ever
/// written. Other settings and servers in the file are kept.
/// </summary>
public static class AgentLink
{
    public const string ServerName = "coordboard";

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    /// <summary>The command and arguments the app runs to start the board server for this agent.</summary>
    public static (string Command, string[] Args) StdioCommand(string exe, string handle, string? configPath, string? workspace = null)
    {
        List<string> args = ["mcp", handle];
        if (configPath is not null)
        {
            args.AddRange(["--config", configPath]);
        }

        if (workspace is not null)
        {
            args.AddRange(["--workspace", workspace]); // CB-412: global MCP config, attach only in this window
        }

        return (exe, [.. args]);
    }

    /// <summary>
    /// Claude Code's project <c>.mcp.json</c>: a stdio server, <c>coordboard-client mcp &lt;handle&gt;</c>, like Kilo and
    /// Antigravity. CB-905: it replaced the HTTP form (CB-334, the client's <c>/agents/{handle}/mcp</c> with a per-agent
    /// secret). Claude Code connects an HTTP server once, when the session starts, and never retries it, so a session that
    /// started while the client was down kept no board tools. A stdio server is started by the app itself and re-attaches
    /// through the client whenever the client comes back (CB-331). The file holds no secret: an older link's HTTP entry,
    /// with its Authorization header, is replaced whole.
    /// </summary>
    public static string ClaudeMcpJson(string? existing, string exe, string handle, string? configPath)
    {
        var root = Parse(existing, ".mcp.json");
        var servers = root["mcpServers"] as JsonObject ?? [];
        root["mcpServers"] = servers;
        var (command, args) = StdioCommand(exe, handle, configPath);
        servers[ServerName] = new JsonObject { ["type"] = "stdio", ["command"] = command, ["args"] = Array(args) };
        return root.ToJsonString(Pretty) + "\n";
    }

    /// <summary><c>.claude/settings.local.json</c> with the project server enabled (Claude Code asks otherwise).</summary>
    public static string ClaudeEnableServer(string? existing)
    {
        var root = Parse(existing, ".claude/settings.local.json");
        var enabled = root["enabledMcpjsonServers"] as JsonArray ?? [];
        root["enabledMcpjsonServers"] = enabled;
        if (!enabled.Any(n => n?.GetValue<string>() == ServerName))
        {
            enabled.Add(ServerName);
        }

        return root.ToJsonString(Pretty) + "\n";
    }

    /// <summary>Kilo Code's project <c>kilo.json</c>: a local (stdio) server, its tools allowed.</summary>
    public static string KiloJson(string? existing, string exe, string handle, string? configPath)
    {
        var root = Parse(existing, "kilo.json");
        var mcp = root["mcp"] as JsonObject ?? [];
        root["mcp"] = mcp;
        var (command, args) = StdioCommand(exe, handle, configPath);
        mcp[ServerName] = new JsonObject { ["type"] = "local", ["command"] = Array([command, .. args]), ["enabled"] = true };
        var permission = root["permission"] as JsonObject ?? [];
        root["permission"] = permission;
        permission[ServerName + "_*"] = "allow";
        return root.ToJsonString(Pretty) + "\n";
    }

    /// <summary>
    /// CB-1583: ensures a <c>kilo.json</c> has the board MCP server and its tool permission, keeping every other setting
    /// (and an existing <c>coordboard</c> server). Returns true when the file was created or changed; the next Kilo session
    /// started there has the board tools. Throws when the existing file is not a JSON object.
    /// </summary>
    public static bool EnsureKiloBoardServer(string path, string exe, string handle, string? configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(exe);
        ArgumentNullException.ThrowIfNull(handle);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var root = string.IsNullOrWhiteSpace(existing)
            ? []
            : JsonNode.Parse(existing, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
              ?? throw new InvalidOperationException("kilo.json is not a JSON object");
        var changed = false;
        if (root["mcp"] is not JsonObject mcp)
        {
            mcp = [];
            root["mcp"] = mcp;
        }

        if (mcp[ServerName] is null)
        {
            var (command, args) = StdioCommand(exe, handle, configPath);
            mcp[ServerName] = new JsonObject { ["type"] = "local", ["command"] = Array([command, .. args]), ["enabled"] = true };
            changed = true;
        }

        if (root["permission"] is not JsonObject permission)
        {
            permission = [];
            root["permission"] = permission;
        }

        if (permission[ServerName + "_*"] is null)
        {
            permission[ServerName + "_*"] = "allow";
            changed = true;
        }

        if (!changed)
        {
            return false;
        }

        File.WriteAllText(path, root.ToJsonString(Pretty) + "\n", new UTF8Encoding(false));
        return true;
    }

    /// <summary>CB-1583: true when <paramref name="existing"/> is a kilo.json that names the board MCP server.</summary>
    public static bool KiloJsonHasServer(string? existing)
    {
        if (string.IsNullOrWhiteSpace(existing))
        {
            return false;
        }

        try
        {
            return JsonNode.Parse(existing, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject root
                && root["mcp"] is JsonObject mcp
                && mcp[ServerName] is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// OpenCode 2's project <c>opencode.json</c>: a local server under <c>mcp.servers.coordboard</c> (the verified 2.6 shape;
    /// V2 does not put server names directly under <c>mcp</c>) and an allow permission for <c>coordboard_*</c>. Existing
    /// servers and permissions are kept; a file that is not valid JSON is refused by <see cref="Parse"/>.
    /// </summary>
    public static string OpenCodeJson(string? existing, string exe, string handle, string? configPath)
    {
        var root = Parse(existing, "opencode.json");
        var mcp = root["mcp"] as JsonObject ?? [];
        root["mcp"] = mcp;
        var servers = mcp["servers"] as JsonObject ?? [];
        mcp["servers"] = servers;
        var (command, args) = StdioCommand(exe, handle, configPath);
        servers[ServerName] = new JsonObject { ["type"] = "local", ["command"] = Array([command, .. args]) };
        var permissions = root["permissions"] as JsonArray ?? [];
        root["permissions"] = permissions;
        var action = ServerName + "_*";
        var allowed = permissions.Any(p => p is JsonObject o
            && StringOf(o["action"]) == action && StringOf(o["resource"]) == "*"
            && string.Equals(StringOf(o["effect"]), "allow", StringComparison.OrdinalIgnoreCase));
        if (!allowed)
        {
            permissions.Add(new JsonObject { ["action"] = action, ["resource"] = "*", ["effect"] = "allow" });
        }

        return root.ToJsonString(Pretty) + "\n";
    }

    /// <summary>
    /// Codex CLI's user-level <c>~/.codex/config.toml</c>: a stdio server under <c>[mcp_servers.coordboard-&lt;handle&gt;]</c>
    /// (command and args). Verified with codex-cli 0.179.0: a project-level <c>.codex/config.toml</c> is only read when the
    /// project is trusted (<c>--trust</c>); the user-level file is read in every session, so link writes it per handle as
    /// Antigravity does. Other settings and servers are kept.
    /// </summary>
    public static string CodexConfigToml(string? existing, string exe, string handle, string? configPath) =>
        CodexTomlSection(existing, $"{ServerName}-{handle.Replace('/', '-')}", exe, handle, configPath);

    /// <summary>
    /// Codex CLI's project-level <c>.codex/config.toml</c> writer (server <c>coordboard</c>): kept for a trusted project;
    /// link writes the user-level file instead because Codex 0.179.0 disables untrusted project configuration.
    /// </summary>
    public static string CodexProjectToml(string? existing, string exe, string handle, string? configPath) =>
        CodexTomlSection(existing, ServerName, exe, handle, configPath);

    private static string CodexTomlSection(string? existing, string server, string exe, string handle, string? configPath)
    {
        var (command, args) = StdioCommand(exe, handle, configPath);
        var header = $"[mcp_servers.{TomlKey(server)}]";
        var section = new StringBuilder()
            .Append(header).Append('\n')
            .Append("command = ").Append(TomlString(command)).Append('\n')
            .Append("args = [").Append(string.Join(", ", args.Select(TomlString))).Append("]\n")
            .ToString();
        var text = (existing ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return section;
        }

        var lines = text.Split('\n').ToList();
        var start = lines.FindIndex(l => string.Equals(l.Trim(), header, StringComparison.Ordinal));
        if (start < 0)
        {
            return text.TrimEnd('\n') + "\n\n" + section;
        }

        var end = start + 1;
        while (end < lines.Count && !lines[end].TrimStart().StartsWith('['))
        {
            end++;
        }

        lines.RemoveRange(start, end - start);
        lines.InsertRange(start, section.TrimEnd('\n').Split('\n'));
        return string.Join('\n', lines).TrimEnd('\n') + "\n";
    }

    private static string TomlKey(string key) =>
        key.Length > 0 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? key : TomlString(key);

    private static string TomlString(string value) => JsonSerializer.Serialize(value);

    /// <summary>Antigravity's user-level <c>mcp_config.json</c>: server <c>coordboard-&lt;handle&gt;</c>.</summary>
    public static string AntigravityMcpConfig(string? existing, string exe, string handle, string? configPath, string? workspace = null)
    {
        var root = Parse(existing, "mcp_config.json");
        var servers = root["mcpServers"] as JsonObject ?? [];
        root["mcpServers"] = servers;
        var (command, args) = StdioCommand(exe, handle, configPath, workspace);
        servers[$"{ServerName}-{handle.Replace('/', '-')}"] = new JsonObject { ["command"] = command, ["args"] = Array(args) };
        return root.ToJsonString(Pretty) + "\n";
    }

    /// <summary>Where Antigravity keeps its user-level settings (MCP servers, skills, workflows).</summary>
    public static string AntigravityHome() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity");

    /// <summary>
    /// CB-412: every Antigravity settings folder the MCP setting must go to. The Antigravity agent hub (2.36) reads
    /// <c>~/.gemini/config/mcp_config.json</c>, the IDE <c>~/.gemini/antigravity-ide/</c>, older builds
    /// <c>~/.gemini/antigravity/</c>: write each one that exists, and the classic one when none does.
    /// </summary>
    public static IReadOnlyList<string> AntigravityHomes(string? userProfile = null)
    {
        var gemini = Path.Combine(userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
        var homes = new[] { "config", "antigravity", "antigravity-ide" }.Select(n => Path.Combine(gemini, n)).Where(Directory.Exists).ToList();
        return homes.Count > 0 ? homes : [Path.Combine(gemini, "antigravity")];
    }

    /// <summary>True when the folder's .mcp.json has the board server (CB-1145; CB-1254: headless runs check it too).</summary>
    public static bool FolderLinksBoard(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        try
        {
            var path = Path.Combine(folder, ".mcp.json");
            return File.Exists(path) && File.ReadAllText(path).Contains($"\"{ServerName}\"", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// CB-3389: true when the folder's <c>.mcp.json</c> has a board server that also works in a window: one Claude Code starts
    /// itself (<see cref="ClaudeMcpJson"/>). The setup page's (<see cref="McpConfigWriter"/>) needs variables a window hasn't got.
    /// </summary>
    public static bool FolderLinksWindow(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        try
        {
            var path = Path.Combine(folder, ".mcp.json");
            return File.Exists(path)
                && JsonNode.Parse(File.ReadAllText(path)) is JsonObject root
                && root["mcpServers"] is JsonObject servers
                && servers[ServerName] is JsonObject server
                && !string.IsNullOrWhiteSpace(StringOf(server["command"]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>Writes the app's setting for the agent and returns the files written (paths for the summary).</summary>
    /// <remarks>
    /// CB-2304 (review item 4): <paramref name="headlessRules"/> are the command rules to write for a Claude agent's folder
    /// (from <see cref="HeadlessPermissions.RulesIfApproved"/>); null writes none. CB-2919: <paramref name="replacedRules"/> are
    /// project commands written before (<see cref="WorkRules.WrittenBefore"/>): those the list no longer has leave the folder.
    /// </remarks>
    public static List<string> Link(string app, string handle, string folder, string exe, string? configPath, string? userProfile = null,
        IReadOnlyList<string>? headlessRules = null, IReadOnlyList<string>? replacedRules = null)
    {
        var written = new List<string>();
        void Write(string path, Func<string?, string> make)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, make(File.Exists(path) ? File.ReadAllText(path) : null), new UTF8Encoding(false));
            written.Add(path);
        }

        switch (DefaultAdapters.NormalizeApp(app))
        {
            case "claude-code":
                Write(Path.Combine(folder, ".mcp.json"), e => ClaudeMcpJson(e, exe, handle, configPath));
                KeepRulesOutOfGit(folder);
                Write(Path.Combine(folder, ".claude", "settings.local.json"), ClaudeEnableServer);
                if (headlessRules is not null)
                {
                    // CB-4040: its push rule names its branch, agent/<handle>-…, never the project.
                    HeadlessPermissions.Apply(folder, headlessRules, sponsorApproved: true, AgentAddress.Parse(handle).Handle, replacedRules);
                }

                ExcludeFromGit(folder, "/.mcp.json");
                ExcludeFromGit(folder, "/.mcp.json*"); // CB-453: and every backup or copy of it (an older link's held the agent's secret)
                break;
            case "kilo-code":
                Write(Path.Combine(folder, "kilo.json"), e => KiloJson(e, exe, handle, configPath));
                ExcludeFromGit(folder, "/kilo.json");
                ExcludeFromGit(folder, "/kilo.json*"); // CB-453: and its backups
                break;
            case "antigravity":
                foreach (var home in AntigravityHomes(userProfile))
                {
                    Write(Path.Combine(home, "mcp_config.json"), e => AntigravityMcpConfig(e, exe, handle, configPath, folder));
                }

                break;
            case "opencode":
                Write(Path.Combine(folder, "opencode.json"), e => OpenCodeJson(e, exe, handle, configPath));
                ExcludeFromGit(folder, "/opencode.json");
                ExcludeFromGit(folder, "/opencode.json*");
                break;
            case "codex":
                Write(Path.Combine(userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml"),
                    e => CodexConfigToml(e, exe, handle, configPath));
                break;
            case "goose":
                // Goose has no non-interactive way to add an MCP server and its config is YAML (no YAML library here):
                // refuse rather than risk a broken merge, and print the exact manual step.
                throw new InvalidOperationException(GooseManualStep(exe, handle, configPath));
            default:
                throw new ArgumentException($"--app is claude, kilo, antigravity, codex, opencode or goose, not '{app}'");
        }

        return written;
    }

    /// <summary>
    /// The exact manual step for Goose (<c>link</c> refuses): its extensions are YAML in <c>~/.config/goose/config.yaml</c>
    /// and <c>goose configure</c> is interactive, so the client hands over the stdio server entry instead of editing it.
    /// </summary>
    public static string GooseManualStep(string exe, string handle, string? configPath)
    {
        var (command, args) = StdioCommand(exe, handle, configPath);
        var argsYaml = string.Join("\n", args.Select(a => $"      - {a}"));
        return "Goose's MCP settings are YAML in ~/.config/goose/config.yaml and `goose configure` is interactive, so link does not edit it.\n" +
            "Add the board server by hand: run `goose configure` -> Add Extension -> Command-line Extension, name `coordboard`, command:\n" +
            $"    {command} {string.Join(' ', args)}\n" +
            "or add this under `extensions:` in ~/.config/goose/config.yaml:\n" +
            "  coordboard:\n" +
            "    enabled: true\n" +
            "    type: stdio\n" +
            "    name: coordboard\n" +
            "    display_name: Coordboard\n" +
            // CB-2893: Goose (read in 1.64.0) ends a tool call after this many seconds, whatever progress the server reports.
            $"    timeout: {BoardCallLimits.App.TotalSeconds:0}\n" +
            "    bundled: null\n" +
            "    available_tools: []\n" +
            $"    cmd: {command}\n" +
            "    args:\n" + argsYaml;
    }

    /// <summary>
    /// CB-4490: Claude Code's rules file of this folder and its copies, out of git before the agent's first "git add -A": once a commit
    /// has it, Claude Code ignores every allowed command in it for good.
    /// CB-4511: a precaution, so it never stops what it goes with (the owner's yes, a start). Answers why it couldn't be done, or null.
    /// </summary>
    public static string? KeepRulesOutOfGit(string folder)
    {
        try
        {
            ExcludeFromGit(folder, "/.claude/settings.local.json*");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// The written settings hold this machine's paths: keep them out of commits (the repository's info/exclude, shared by
    /// its worktrees). Nothing is done outside a git repository.
    /// </summary>
    internal static void ExcludeFromGit(string folder, string pattern)
    {
        var gitPath = Path.Combine(folder, ".git");
        string? common = null;
        if (Directory.Exists(gitPath))
        {
            common = gitPath;
        }
        else if (File.Exists(gitPath))
        {
            // A worktree: ".git" names its gitdir; that folder's "commondir" leads to the shared repository.
            var line = File.ReadAllText(gitPath).Trim();
            if (line.StartsWith("gitdir:", StringComparison.Ordinal))
            {
                var gitDir = Path.GetFullPath(Path.Combine(folder, line[7..].Trim()));
                var commonFile = Path.Combine(gitDir, "commondir");
                common = File.Exists(commonFile) ? Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonFile).Trim())) : gitDir;
            }
        }

        if (common is null)
        {
            return;
        }

        var exclude = Path.Combine(common, "info", "exclude");
        Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        var lines = File.Exists(exclude) ? File.ReadAllLines(exclude) : [];
        if (!lines.Contains(pattern))
        {
            File.AppendAllText(exclude, (lines.Length > 0 && !File.ReadAllText(exclude).EndsWith('\n') ? "\n" : "") + pattern + "\n");
        }
    }

    // ── skills install ──────────────────────────────────────────────────────────

    /// <summary>The skill files shipped in the client (deploy/skills, embedded), by relative path.</summary>
    public static Dictionary<string, string> SkillFiles()
    {
        var asm = typeof(AgentLink).Assembly;
        const string prefix = "skills/";
        return asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
            // RecursiveDir uses the build machine's separator: normalise to '/'.
            .ToDictionary(n => n[prefix.Length..].Replace('\\', '/'), n =>
            {
                using var s = asm.GetManifestResourceStream(n)!;
                using var r = new StreamReader(s, Encoding.UTF8);
                // LF whatever the checkout did (a Windows clone may have CRLF): skills are installed as written.
                return r.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
            }, StringComparer.Ordinal);
    }

    /// <summary>
    /// Installs the board-connect skill for Claude Code (~/.claude/skills), Kilo Code (~/.kilo/skills) and Antigravity
    /// (~/.gemini/antigravity/skills and the /board-connect workflow). Returns the files written.
    /// </summary>
    public static List<string> InstallSkills(string home)
    {
        var files = SkillFiles();
        var written = new List<string>();
        void Put(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            written.Add(path);
        }

        foreach (var root in new[] { Path.Combine(home, ".claude", "skills"), Path.Combine(home, ".kilo", "skills"), Path.Combine(home, ".gemini", "antigravity", "skills") })
        {
            foreach (var (rel, text) in files.Where(f => f.Key.StartsWith("board-connect/", StringComparison.Ordinal)))
            {
                Put(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)), text);
            }
        }

        if (files.TryGetValue("antigravity-workflow-board-connect.md", out var workflow))
        {
            Put(Path.Combine(home, ".gemini", "antigravity", "global_workflows", "board-connect.md"), workflow);
        }

        return written;
    }

    internal static JsonObject Parse(string? existing, string name)
    {
        try
        {
            return string.IsNullOrWhiteSpace(existing) ? [] : JsonNode.Parse(existing, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"The existing {name} is not valid JSON: fix or remove it, then run link again.");
        }
    }

    private static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)JsonValue.Create(i))]);

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Unused; keeps the assembly reference explicit for the embedded skills.</summary>
    internal static Assembly Self => typeof(AgentLink).Assembly;
}
