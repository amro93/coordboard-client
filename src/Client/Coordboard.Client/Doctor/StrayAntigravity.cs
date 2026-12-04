using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coordboard.Client.Doctor;

/// <summary>A board server in Antigravity's mcp_config.json: <c>coordboard-client mcp &lt;handle&gt;</c>.</summary>
public sealed record AntigravityBoardEntry(string Name, string Handle, string? ConfigPath);

/// <summary>
/// CB-697: reads and cleans the board servers in Antigravity's global MCP config. Only Antigravity agents homed on this
/// device belong there; any other <c>coordboard-&lt;handle&gt;</c> entry is stray.
/// </summary>
public static class StrayAntigravity
{
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    /// <summary>
    /// The board servers in an mcp_config.json (empty when the file is missing or unreadable). Agents of another project
    /// (<c>PROJECT/handle</c>) are left out: this client's project can't judge them.
    /// </summary>
    public static IReadOnlyList<AntigravityBoardEntry> Entries(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        JsonObject? servers;
        try
        {
            servers = (JsonNode.Parse(json, documentOptions: Lenient) as JsonObject)?["mcpServers"] as JsonObject;
        }
        catch (JsonException)
        {
            return [];
        }

        var found = new List<AntigravityBoardEntry>();
        foreach (var (name, node) in servers ?? [])
        {
            if (node is not JsonObject server || server["args"] is not JsonArray args)
            {
                continue;
            }

            var command = server["command"] is JsonValue c && c.TryGetValue<string>(out var cmd) ? cmd : "";
            var words = args.Select(a => a is JsonValue v && v.TryGetValue<string>(out var w) ? w : null).ToList();
            var mcp = words.IndexOf("mcp");
            var isBoard = name.StartsWith(Setup.AgentLink.ServerName, StringComparison.OrdinalIgnoreCase)
                || command.Contains("coordboard-client", StringComparison.OrdinalIgnoreCase);
            if (!isBoard || mcp < 0 || mcp + 1 >= words.Count || words[mcp + 1] is not { Length: > 0 } handle || handle.StartsWith('-') || handle.Contains('/', StringComparison.Ordinal))
            {
                continue;
            }

            var config = words.IndexOf("--config") is var i && i >= 0 && i + 1 < words.Count ? words[i + 1] : null;
            found.Add(new AntigravityBoardEntry(name, handle.ToLowerInvariant(), config));
        }

        return found;
    }

    /// <summary>
    /// The agent belongs in Antigravity's config: it is homed here and the board names it an Antigravity agent. An agent
    /// homed here whose app the board doesn't name is given the benefit of the doubt.
    /// </summary>
    public static bool Belongs(string handle, IReadOnlySet<string> homed, IReadOnlyList<Agents.AgentState> agents)
    {
        ArgumentNullException.ThrowIfNull(homed);
        ArgumentNullException.ThrowIfNull(agents);
        if (!homed.Contains(handle))
        {
            return false;
        }

        var app = agents.FirstOrDefault(a => string.Equals(a.Handle, handle, StringComparison.OrdinalIgnoreCase))?.App;
        return string.IsNullOrWhiteSpace(app) || Config.DefaultAdapters.NormalizeApp(app) == "antigravity";
    }

    /// <summary>The file without the named servers; every other server and setting is kept. Null when nothing changed.</summary>
    public static string? Without(string json, IReadOnlyCollection<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var root = JsonNode.Parse(json, documentOptions: Lenient) as JsonObject;
        if (root?["mcpServers"] is not JsonObject servers)
        {
            return null;
        }

        var removed = false;
        foreach (var name in names)
        {
            removed |= servers.Remove(name);
        }

        return removed ? root.ToJsonString(Pretty) + "\n" : null;
    }
}

/// <summary>
/// CB-697: stray-antigravity-entry. A confirm fix (it edits another app's settings): it runs only on
/// <c>doctor --fix --yes</c>. It removes the agent's <c>coordboard-*</c> entries from each Antigravity mcp_config.json
/// that the check judges stray, keeps a .bak copy of each file first, and writes UTF-8 without a BOM.
/// </summary>
public sealed class StrayAntigravityEntryFix(Func<IReadOnlyList<string>> homes, Func<string?> configPath, Func<int> port, TimeProvider? clock = null) : IDoctorFix
{
    /// <summary>
    /// One fix runs per agent, so one <c>doctor --fix --yes</c> may edit a file several times: the .bak copy taken by the
    /// first edit (the file as the person had it) is kept for this long instead of being overwritten by the next one.
    /// </summary>
    private static readonly TimeSpan KeepBackup = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, DateTimeOffset> _backedUp = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Check => "stray-antigravity-entry";

    public Task<bool> ApplyAsync(DoctorFinding finding, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (finding.Agent is not { Length: > 0 } handle)
        {
            return Task.FromResult(false);
        }

        var changed = false;
        foreach (var file in homes().Select(h => Path.Combine(h, "mcp_config.json")).Where(File.Exists))
        {
            var text = File.ReadAllText(file);
            var names = StrayAntigravity.Entries(text)
                .Where(e => string.Equals(e.Handle, handle, StringComparison.OrdinalIgnoreCase)
                    && DoctorChecks.ConfigIsMine(e.ConfigPath, configPath(), port(), ReadFile))
                .Select(e => e.Name)
                .ToList();
            if (names.Count == 0 || StrayAntigravity.Without(text, names) is not { } cleaned)
            {
                continue;
            }

            var now = _clock.GetUtcNow();
            lock (_backedUp)
            {
                if (!_backedUp.TryGetValue(file, out var at) || now - at > KeepBackup)
                {
                    File.Copy(file, file + ".bak", overwrite: true);
                    _backedUp[file] = now;
                }
            }


            File.WriteAllText(file, cleaned, new UTF8Encoding(false));
            changed = true;
        }

        return Task.FromResult(changed);
    }

    private static string? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
