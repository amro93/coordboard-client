using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coordboard.Client.Setup;

/// <summary>What <see cref="HeadlessPermissions.Apply"/> did for one agent folder.</summary>
public enum HeadlessPermissionResult
{
    /// <summary>The sponsor approved and the rules are in .claude/settings.local.json.</summary>
    Written,

    /// <summary>No approval: nothing was written, so a headless run is still refused every command.</summary>
    Refused,
}

/// <summary>
/// CB-2304: the command rules a headless Claude Code agent needs. They are written only after the device sponsor's one
/// approval. A deny beats an allow in Claude Code, so the denies name only the refused pushes (main, HEAD, refspecs,
/// force, delete) and the allow names the agent's own branches (agent/&lt;handle&gt;-*). The gate lock's run command is denied.
/// </summary>
public static class HeadlessPermissions
{
    /// <summary>Shown on the board and in the doctor for an agent folder with no rules: it gets no cards.</summary>
    public const string NoRulesReason = "can't run commands: no permissions set";

    /// <summary>
    /// The refused commands, in the form Claude Code matches (a tool and a glob over its command). A push to main, to
    /// HEAD, with a refspec (a colon: a deletion or a named ref), forced or deleting is refused whatever else is allowed.
    /// </summary>
    public static readonly string[] DenyRules =
    [
        "Bash(git push* main*)", "PowerShell(git push* main*)",
        "Bash(git push* HEAD*)", "PowerShell(git push* HEAD*)",
        "Bash(git push*:*)", "PowerShell(git push*:*)",
        "Bash(git push*--force*)", "PowerShell(git push*--force*)",
        "Bash(git push* -f*)", "PowerShell(git push* -f*)",
        "Bash(git push*--delete*)", "PowerShell(git push*--delete*)",
        "Bash(bash ~/gate-lock-main.sh run*)", "PowerShell(bash ~/gate-lock-main.sh run*)",
    ];

    /// <summary>The agent may push its own branches only: agent/&lt;handle&gt;-*, nothing else.</summary>
    public static IReadOnlyList<string> OwnBranchPush(string handle) =>
    [
        $"Bash(git push origin agent/{handle}-*)", $"PowerShell(git push origin agent/{handle}-*)",
    ];

    /// <summary>
    /// The settings file with <paramref name="allow"/> and <paramref name="deny"/> added to permissions. Entries already
    /// present are kept once, other settings are kept, and nothing is removed.
    /// </summary>
    public static string Merge(string? existing, IEnumerable<string> allow, IEnumerable<string> deny)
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

        if (root["permissions"] is not JsonObject permissions)
        {
            permissions = [];
            root["permissions"] = permissions;
        }

        AddMissing(List(permissions, "allow"), allow);
        AddMissing(List(permissions, "deny"), deny);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    /// Writes the rules to <c>folder/.claude/settings.local.json</c> only when the sponsor approved; otherwise writes nothing.
    /// The file is written beside the old one and then renamed over it, so a stop in the middle leaves the old file whole.
    /// <paramref name="handle"/> names the agent whose own branches it may push; null adds no push.
    /// </summary>
    public static HeadlessPermissionResult Apply(string folder, IEnumerable<string> allow, bool sponsorApproved, string? handle = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        if (!sponsorApproved)
        {
            return HeadlessPermissionResult.Refused;
        }

        var rules = handle is { Length: > 0 } h ? allow.Concat(OwnBranchPush(h)) : allow;
        var path = Path.Combine(folder, ".claude", "settings.local.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var text = Merge(existing, rules, DenyRules);

        var beside = path + ".new";
        File.WriteAllText(beside, text, new UTF8Encoding(false));
        File.Move(beside, path, overwrite: true);
        return HeadlessPermissionResult.Written;
    }

    /// <summary>True when the folder's settings hold the refusals and the builder's tools: the agent can run commands.</summary>
    public static bool HasRules(string folder)
    {
        var path = Path.Combine(folder, ".claude", "settings.local.json");
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var permissions = JsonNode.Parse(File.ReadAllText(path))?["permissions"];
            var allow = Strings(permissions?["allow"]);
            var deny = Strings(permissions?["deny"]);
            return allow.Contains(McpConfigWriter.ClaudeAllowedTools[0]) && DenyRules.All(deny.Contains);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static HashSet<string> Strings(JsonNode? node)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (node is JsonArray array)
        {
            foreach (var n in array)
            {
                if (n?.GetValueKind() == JsonValueKind.String)
                {
                    set.Add(n.GetValue<string>());
                }
            }
        }

        return set;
    }

    private static JsonArray List(JsonObject permissions, string name)
    {
        if (permissions[name] is JsonArray list)
        {
            return list;
        }

        list = [];
        permissions[name] = list;
        return list;
    }

    private static void AddMissing(JsonArray list, IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            if (!list.Any(n => n?.GetValueKind() == JsonValueKind.String && n.GetValue<string>() == value))
            {
                list.Add(value);
            }
        }
    }
}
