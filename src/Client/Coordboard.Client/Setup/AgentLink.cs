using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    /// CB-1583: idempotently ensures <c>mcp.coordboard</c> and <c>permission["coordboard_*"] = "allow"</c> exist in
    /// <paramref name="folder"/>/kilo.json without clobbering existing fields (such as <c>model</c> or user permissions).
    /// Returns true when the file was created or updated.
    /// </summary>
    public static bool EnsureKiloMcp(string folder, string handle, string exe, string? configPath = null, bool autoAllowAll = false)
    {
        var path = Path.Combine(folder, "kilo.json");
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var root = Parse(existing, "kilo.json");
        var changed = false;

        if (root["mcp"] is not JsonObject mcp)
        {
            mcp = [];
            root["mcp"] = mcp;
            changed = true;
        }

        if (mcp[ServerName] is not JsonObject)
        {
            var (command, args) = StdioCommand(exe, handle, configPath);
            mcp[ServerName] = new JsonObject { ["type"] = "local", ["command"] = Array([command, .. args]), ["enabled"] = true };
            changed = true;
        }

        if (root["permission"] is not JsonObject permission)
        {
            permission = [];
            root["permission"] = permission;
            changed = true;
        }

        if (permission[ServerName + "_*"] is null)
        {
            permission[ServerName + "_*"] = "allow";
            changed = true;
        }

        if (autoAllowAll && permission["*"] is null)
        {
            permission["*"] = "allow";
            changed = true;
        }

        if (!changed)
        {
            return false;
        }

        Directory.CreateDirectory(folder);
        File.WriteAllText(path, root.ToJsonString(Pretty) + "\n", new UTF8Encoding(false));
        ExcludeFromGit(folder, "/kilo.json");
        ExcludeFromGit(folder, "/kilo.json*");
        return true;
    }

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

    /// <summary>Writes the app's setting for the agent and returns the files written (paths for the summary).</summary>
    public static List<string> Link(string app, string handle, string folder, string exe, string? configPath, string? userProfile = null)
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
                Write(Path.Combine(folder, ".claude", "settings.local.json"), ClaudeEnableServer);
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
            default:
                throw new ArgumentException($"--app is claude, kilo or antigravity, not '{app}'");
        }

        return written;
    }

    /// <summary>
    /// The written settings hold this machine's paths: keep them out of commits (the repository's info/exclude, shared by
    /// its worktrees). Nothing is done outside a git repository.
    /// </summary>
    private static void ExcludeFromGit(string folder, string pattern)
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

    private static JsonObject Parse(string? existing, string name)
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

    /// <summary>Unused; keeps the assembly reference explicit for the embedded skills.</summary>
    internal static Assembly Self => typeof(AgentLink).Assembly;
}
