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
/// approval; the merge keeps a person's own entries and never removes a deny rule. The git push deny stays in place.
/// </summary>
public static class HeadlessPermissions
{
    /// <summary>Pushing is never allowed to an agent by the default list; a push is a person's decision.</summary>
    public static readonly string[] DenyRules = ["Bash(git push:*)", "PowerShell(git push:*)"];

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
    /// </summary>
    public static HeadlessPermissionResult Apply(string folder, IEnumerable<string> allow, bool sponsorApproved)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        if (!sponsorApproved)
        {
            return HeadlessPermissionResult.Refused;
        }

        var path = Path.Combine(folder, ".claude", "settings.local.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        File.WriteAllText(path, Merge(existing, allow, DenyRules), new UTF8Encoding(false));
        return HeadlessPermissionResult.Written;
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
