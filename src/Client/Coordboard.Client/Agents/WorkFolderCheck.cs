using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>How a recorded folder is linked to the board: not at all, to this project, or to another one.</summary>
/// <param name="Linked">The app's setting in the folder has the <c>coordboard</c> server.</param>
/// <param name="OtherProject">The project the link serves when it is not this client's project (null: this one, or unknown).</param>
/// <param name="Agent">CB-3461: the agent the link starts the board connection for (null: not linked, or the link names none).</param>
public sealed record FolderLink(bool Linked, string? OtherProject, string? Agent = null);

/// <summary>
/// CB-1576: the checks a recorded work folder must pass on a device before an agent runs there (the folder exists; the
/// trunk and shared-folder checks of CB-1304/CB-1327 are <see cref="AgentFolders"/>'). Each check returns null or the one
/// reason it fails, worded so the finding and the link command can show it as it is. The client never changes a folder
/// that fails one of them; a folder that only lacks the board link is linked (<see cref="AgentFolders"/>).
/// </summary>
public static class WorkFolderCheck
{
    /// <summary>
    /// The files and folders the client itself writes into a folder when it links it, for every app it can link (CB-3386:
    /// OpenCode's was missing, so its own file made the folder a foreign one): an otherwise empty folder is still empty.
    /// </summary>
    private static readonly HashSet<string> ClientFiles =
        AgentAppCatalog.Default.All.SelectMany(a => a.LinkedFiles).Select(f => f.Split('/')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 1. Why <paramref name="folder"/> is no work folder when it is not a git repository or worktree; null when it is one. An
    /// empty folder (nothing but the client's own link files) passes: CB-1254 makes one for the first agent of a device with
    /// no repository yet, and a new project starts there. CB-3608: <see cref="AgentFolders"/> makes such a folder a worktree
    /// before the first run, or the agent's own first file would make it a refused one. On a computer without git the client
    /// hands out a plain folder, so there it passes with the agent's files in it too.
    /// </summary>
    public static string? NotARepository(IGitCommands git, string folder)
    {
        ArgumentNullException.ThrowIfNull(git);
        if (git.Run(folder, "rev-parse", "--show-toplevel") is { Length: > 0 } || HoldsOnlyClientFiles(folder))
        {
            return null;
        }

        if (!HasGit(git, folder))
        {
            return Path.Exists(Path.Combine(folder, ".git"))
                ? $"{folder} is a git checkout, but git can't be run on this computer, so the client can't check it and the agent can't commit. Install git, or put it on the client's PATH."
                : null;
        }

        return $"{folder} is not a git repository or worktree, so the agent's commits have nowhere to go. Give it a worktree of the project's repository.";
    }

    /// <summary>CB-3608: the folder has no git and only the client's own link files, and git is there to change that.</summary>
    public static bool CanBecomeAWorktree(IGitCommands git, string folder)
    {
        ArgumentNullException.ThrowIfNull(git);
        return HoldsOnlyClientFiles(folder) && git.Run(folder, "rev-parse", "--show-toplevel") is not { Length: > 0 } && HasGit(git, folder);
    }

    private static bool HoldsOnlyClientFiles(string folder) =>
        Directory.EnumerateFileSystemEntries(folder).All(e => ClientFiles.Contains(Path.GetFileName(e)));

    private static bool HasGit(IGitCommands git, string folder) => git.Run(folder, "--version") is not null;

    /// <summary>
    /// 2. Why <paramref name="folder"/> is no work folder when its <c>origin</c> is none of the repositories the device's other
    /// agents (and the merge worker) work in. The client is not sent the project's repository (Project.Repos stays on the
    /// board), so those folders are the reference; a
    /// folder with no remote yet, or a device with no other folder to compare with, is not judged.
    /// </summary>
    public static string? OtherRepository(IGitCommands git, string folder, IEnumerable<string> references)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(references);
        if (Origin(git, folder) is not { } found)
        {
            return null;
        }

        var expected = references
            .Where(r => !GitCheckout.SamePath(r, folder) && Directory.Exists(r))
            .Select(r => Origin(git, r))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (expected.Count == 0 || expected.Any(e => NormalizeRemote(e) == NormalizeRemote(found)))
        {
            return null;
        }

        return $"{folder} is a checkout of {found}, not of the project's repository ({string.Join(" or ", expected)}, the repository the other agents on this device work in). " +
               "Give the agent a worktree of the project's repository.";
    }

    /// <summary>
    /// Check 2's reference folders: the other agents' folders of this enrolment, and the merge worker's only for the project
    /// it serves. The merge worker is machine-wide and works for the first enrolment; a second project's view (CB-342)
    /// carries it too, and counting it there would refuse that project's first agent in a right worktree (review of CB-1576).
    /// </summary>
    public static IEnumerable<string> References(string? handle, ClientConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        var agents = cfg.Agents
            .Where(a => !string.Equals(a.Key, handle, StringComparison.OrdinalIgnoreCase) && a.Value.WorkDir is { Length: > 0 })
            .Select(a => a.Value.WorkDir!);
        return cfg.EnrolmentKey is null && cfg.MergeWorker.WorkDir is { Length: > 0 } m ? agents.Append(m) : agents;
    }

    /// <summary>4. Why the client cannot use <paramref name="folder"/>: it cannot write there (the link or a commit would fail later).</summary>
    public static string? NotWritable(string folder, Func<string, bool>? canWrite = null) =>
        (canWrite ?? CanWrite)(folder)
            ? null
            : $"the client cannot write to {folder} (permission denied), so linking it or committing there fails. Give the client's user write access, or choose a folder it owns.";

    /// <summary>
    /// CB-3432: whether the app's link files (<see cref="IAgentAppCatalog.LinkedFiles"/>) could be written now; nothing is changed.
    /// It knows the usual obstacles (a folder where the file belongs, a file or folder without write access, a file that is not
    /// valid JSON), not every one: a yes is no promise that the link succeeds.
    /// </summary>
    public static bool CanWriteLink(IEnumerable<string> files, Func<string, bool>? canWrite = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        return files.All(file =>
        {
            if (Directory.Exists(file)) return false;
            var parent = Path.GetDirectoryName(file);
            while (parent is not null && !Directory.Exists(parent))
            {
                if (File.Exists(parent)) return false;
                parent = Path.GetDirectoryName(parent); // link makes the folders in between
            }

            if (parent is null || NotWritable(parent, canWrite) is not null) return false;
            if (!File.Exists(file)) return true;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                AgentLink.Parse(reader.ReadToEnd(), Path.GetFileName(file));
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return false;
            }
        });
    }

    /// <summary>
    /// 5. Why <paramref name="folder"/> is no work folder when it sits inside another agent's folder or the merge worker's
    /// (the same folder is CB-1327's shared-folder check).
    /// </summary>
    public static string? Nested(string handle, string folder, ClientConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        var owners = cfg.Agents
            .Where(a => !string.Equals(a.Key, handle, StringComparison.OrdinalIgnoreCase) && a.Value.WorkDir is { Length: > 0 } w && Inside(folder, w))
            .Select(a => ($"@{a.Key}", a.Value.WorkDir!))
            .OrderBy(o => o.Item1, StringComparer.Ordinal)
            .ToList();
        if (cfg.MergeWorker.WorkDir is { Length: > 0 } m && Inside(folder, m))
        {
            owners.Add(("the merge worker", m));
        }

        if (owners.Count == 0)
        {
            return null;
        }

        var (who, where) = owners[0];
        return $"{folder} is inside {where}, the work folder of {who} on this device: the two agents' runs and git state get in each other's way. " +
               "Give the agent a folder of its own, next to the others.";
    }

    /// <summary>
    /// 3. How the folder is linked for the app: Claude Code's <c>.mcp.json</c> or Kilo Code's <c>kilo.json</c> (Antigravity's
    /// setting is one for the whole computer, so it is not judged per folder and counts as linked). A link serves another
    /// project when its handle is written <c>PROJECT/handle</c> (CB-342) for another project, or its <c>--config</c> names a
    /// client.json of another project.
    /// </summary>
    public static FolderLink BoardLink(string? app, string folder, string? project, string? configPath = null, IAgentAppCatalog? apps = null)
    {
        var profile = (apps ?? AgentAppCatalog.Default).For(string.IsNullOrWhiteSpace(app) ? "claude-code" : app);
        var args = LinkArgs(profile, folder);
        if (args is null)
        {
            return new(false, null);
        }

        return new(true, LinkedProject(args, project, configPath), LinkedAgent(args) ?? (profile.SettingsKind == AgentSettingsKind.ClaudeMcpJson ? HttpAgent(folder) : null));
    }

    /// <summary>
    /// CB-4040: the agent the folder's link names without its project, and the client.json it names (null: the default one).
    /// Null when it names a project, no agent, or there is no link. Such an agent is one of that client's first project.
    /// </summary>
    public static (string Handle, string? Config)? BareLink(string? app, string folder, IAgentAppCatalog? apps = null)
    {
        var args = LinkArgs((apps ?? AgentAppCatalog.Default).For(string.IsNullOrWhiteSpace(app) ? "claude-code" : app), folder);
        if (args is null || LinkedAgent(args) is not { } handle || AgentAddress.Parse(args[Array.IndexOf(args, "mcp") + 1]).Project is not null)
        {
            return null;
        }

        var c = Array.IndexOf(args, "--config");
        return (handle, c >= 0 && c + 1 < args.Length && args[c + 1].Length > 0 ? args[c + 1] : null);
    }

    /// <summary>What the folder's link starts the board server with (empty: nothing to judge); null when the folder has no link.</summary>
    private static string[]? LinkArgs(AgentAppProfile profile, string folder) =>
        profile.SettingsKind switch
        {
            AgentSettingsKind.ClaudeMcpJson => ServerArgs(Path.Combine(folder, ".mcp.json"), root => root["mcpServers"]?[AgentLink.ServerName]?["args"]),
            AgentSettingsKind.KiloJson => ServerArgs(Path.Combine(folder, "kilo.json"), root => root["mcp"]?[AgentLink.ServerName]?["command"], skip: 1),
            AgentSettingsKind.OpenCodeJson => ServerArgs(Path.Combine(folder, "opencode.json"),
                root => root["mcp"]?["servers"]?[AgentLink.ServerName]?["command"], skip: 1),
            _ => [],
        };

    private static string? LinkedAgent(string[] args)
    {
        var i = Array.IndexOf(args, "mcp");
        return i >= 0 && i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith('-') ? AgentAddress.Parse(args[i + 1]).Handle : null;
    }

    /// <summary>The agent in the address of an old link (CB-334: <c>…/agents/&lt;handle&gt;/mcp</c>, with that agent's own key).</summary>
    private static string? HttpAgent(string folder)
    {
        try
        {
            var url = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, ".mcp.json")))?["mcpServers"]?[AgentLink.ServerName]?["url"]?.GetValue<string>();
            var parts = url?.Split('?')[0].Split('/') ?? [];
            var i = Array.IndexOf(parts, "agents");
            return i >= 0 && i + 2 < parts.Length && parts[i + 2] == "mcp" && parts[i + 1].Length > 0 ? Uri.UnescapeDataString(parts[i + 1]) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Why a folder linked to another project is no work folder here (the client never rewrites it).</summary>
    public static string OtherProjectLink(string folder, string other, string? project) =>
        $"{folder} is linked to the board for project {other}, not {project}: an agent started there works on the other project. " +
        "Link it again for this project, or give the agent a folder of its own.";

    /// <summary>Remote addresses compared as one repository: scheme, user, <c>.git</c> and a trailing slash dropped, ssh's <c>host:path</c> as <c>host/path</c>, lower case.</summary>
    public static string NormalizeRemote(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var s = url.Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            s = s[(scheme + 3)..];
            // ssh://git@host:22/owner/repo is host/owner/repo, like the scp form git@host:owner/repo.
            var slash = s.IndexOf('/');
            var host = slash < 0 ? s : s[..slash];
            if (host.LastIndexOf(':') is var port and > 0 && host[(port + 1)..].All(char.IsAsciiDigit))
            {
                s = host[..port] + s[host.Length..];
            }
        }
        else if (s.IndexOf(':') is var colon and > 0 && !(colon == 1 && char.IsLetter(s[0])))
        {
            s = s[..colon] + "/" + s[(colon + 1)..]; // git@host:owner/repo (not a C:\ path)
        }

        if (s.IndexOf('@') is var at and >= 0 && at < s.IndexOf('/'))
        {
            s = s[(at + 1)..];
        }

        s = s.Replace('\\', '/').TrimEnd('/');
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            s = s[..^4];
        }

        return s.ToLowerInvariant();
    }

    private static string? Origin(IGitCommands git, string folder) =>
        git.Run(folder, "remote", "get-url", "origin") is { Length: > 0 } url ? url.Trim() : null;

    private static bool Inside(string folder, string owner)
    {
        if (GitCheckout.SamePath(folder, owner))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var outer = Path.GetFullPath(owner).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(folder).StartsWith(outer, comparison);
    }

    private static bool CanWrite(string folder)
    {
        var probe = Path.Combine(folder, $".coordboard-write-check-{Guid.NewGuid():N}.tmp");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The board server's arguments in an app setting file: null when the file or the server is not there.</summary>
    private static string[]? ServerArgs(string file, Func<JsonNode, JsonNode?> find, int skip = 0)
    {
        try
        {
            if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not { } root)
            {
                return null;
            }

            return find(root) switch
            {
                JsonArray array => [.. array.Skip(skip).Select(n => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : "")],
                null => root is JsonObject o && Found(o, file) ? [] : null,
                _ => [],
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A board server with no argument list (the HTTP kind an older link wrote) is still a link.</summary>
    private static bool Found(JsonObject root, string file) =>
        Path.GetFileName(file) == ".mcp.json"
            ? root["mcpServers"]?[AgentLink.ServerName] is not null
            : root["mcp"]?[AgentLink.ServerName] is not null;

    private static string? LinkedProject(string[] args, string? project, string? configPath)
    {
        var i = Array.IndexOf(args, "mcp");
        if (i >= 0 && i + 1 < args.Length && args[i + 1].IndexOf('/') is var slash and > 0)
        {
            var prefix = args[i + 1][..slash];
            if (!string.Equals(prefix, project, StringComparison.OrdinalIgnoreCase))
            {
                return prefix;
            }

            return null; // CB-4040: it names this project, whatever the first project of its client.json is
        }

        var c = Array.IndexOf(args, "--config");
        if (c < 0 || c + 1 >= args.Length || args[c + 1] is not { Length: > 0 } other
            || (configPath is not null && GitCheckout.SamePath(Path.GetFullPath(configPath), Path.GetFullPath(other))))
        {
            return null;
        }

        try
        {
            if (!File.Exists(other))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(other));
            var named = doc.RootElement.EnumerateObject()
                .FirstOrDefault(p => p.Name.Equals("project", StringComparison.OrdinalIgnoreCase));
            return named.Value.ValueKind == JsonValueKind.String && named.Value.GetString() is { Length: > 0 } theirs
                   && !string.Equals(theirs, project, StringComparison.OrdinalIgnoreCase)
                ? theirs
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
