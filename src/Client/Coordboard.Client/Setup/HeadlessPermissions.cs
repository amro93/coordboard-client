using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Coordboard.Client.Setup;

/// <summary>One self-test check: a tool call and whether the folder's rules let it through.</summary>
public sealed record SelfTestResult(string Name, string Command, bool Allowed);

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
        // A push names one ref after the branch only: any second argument (a ref, a refspec, -d, -uf) is refused.
        "Bash(git push origin * *)", "PowerShell(git push origin * *)",
        // Options that run a program or a push from inside another git command.
        "Bash(git rebase*--exec*)", "PowerShell(git rebase*--exec*)",
        "Bash(git fetch*--upload-pack*)", "PowerShell(git fetch*--upload-pack*)",
        "Bash(git diff*--ext-diff*)", "PowerShell(git diff*--ext-diff*)",
        "Bash(bash ~/gate-lock-main.sh run*)", "PowerShell(bash ~/gate-lock-main.sh run*)",
    ];

    /// <summary>
    /// CB-2304 (review): the spellings a device's agent shell can use for the gate lock script: the home path, the Windows
    /// and the Git-Bash forms of the user's folder, each with and without a leading "bash".
    /// </summary>
    public static IReadOnlyList<string> GateLockSpellings(string user)
    {
        var paths = new[] { "~/gate-lock-main.sh", $"C:/Users/{user}/gate-lock-main.sh", $"/c/Users/{user}/gate-lock-main.sh" };
        return [.. paths.SelectMany(p => new[] { p, "bash " + p })];
    }

    /// <summary>The gate lock's wait, release and status for every spelling: allowed. Its run is refused (see <see cref="GateLockDenies"/>).</summary>
    public static IReadOnlyList<string> GateLockAllow(string user) =>
        [.. GateLockSpellings(user).SelectMany(s => new[] { "wait", "release", "status" }.Select(v => $"Bash({s} {v}*)"))];

    /// <summary>The gate lock's run for every spelling, in both shells: refused whatever else is allowed.</summary>
    public static IReadOnlyList<string> GateLockDenies(string user) =>
        [.. GateLockSpellings(user).SelectMany(s => new[] { $"Bash({s} run*)", $"PowerShell({s} run*)" })];

    /// <summary>
    /// What the sponsor is shown and approves: the builder's tools and the refusals, all spellings included. A client that
    /// changes this list makes an older approval stale (<see cref="IsApproved"/>).
    /// </summary>
    public static string ListHash()
    {
        var text = string.Join("\n", McpConfigWriter.ClaudeAllowedTools) + "\n--\n"
                   + string.Join("\n", DenyRules.Concat(GateLockDenies(Environment.UserName)));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>The approval counts only for the list it was given for: a flag without the matching list hash is not an approval.</summary>
    public static bool IsApproved(Config.ClientConfig config) =>
        config.HeadlessPermissionsApproved && config.HeadlessPermissionsListHash == ListHash();

    /// <summary>Every refusal written for an agent folder: the fixed ones and the gate lock's run in each spelling.</summary>
    public static IReadOnlyList<string> AllDenies() => [.. DenyRules, .. GateLockDenies(Environment.UserName)];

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
        var text = Merge(existing, rules, AllDenies());

        var beside = path + ".new";
        File.WriteAllText(beside, text, new UTF8Encoding(false));
        File.Move(beside, path, overwrite: true);
        return HeadlessPermissionResult.Written;
    }

    /// <summary>
    /// CB-2304: after the approval is removed no write happens (<see cref="Apply"/> refuses); the files that still hold the
    /// rules are listed, so a person can remove them by hand. Empty when the folder has none.
    /// </summary>
    public static IReadOnlyList<string> RemainingRules(string folder)
    {
        var path = Path.Combine(folder, ".claude", "settings.local.json");
        return File.Exists(path) && HasRules(folder) ? new[] { path } : Array.Empty<string>();
    }

    /// <summary>
    /// Whether a rule set lets a tool call through: no deny matches it and an allow does. A rule is a tool name
    /// ("Edit") or a tool with a glob over its command ("Bash(git status*)"), as Claude Code reads them.
    /// </summary>
    public static bool Permits(IEnumerable<string> allow, IEnumerable<string> deny, string tool, string command) =>
        !deny.Any(r => Matches(r, tool, command)) && allow.Any(r => Matches(r, tool, command));

    /// <summary>
    /// CB-2304: the self-test after the rules are written. It asks the folder's own rules whether one edit, one git command
    /// and one gate-lock call go through. It decides from the rules and does not start an agent: a real run is the device's own check.
    /// </summary>
    public static IReadOnlyList<SelfTestResult> SelfTest(string folder)
    {
        var path = Path.Combine(folder, ".claude", "settings.local.json");
        var permissions = File.Exists(path) ? TryPermissions(File.ReadAllText(path)) : null;
        var allow = Strings(permissions?["allow"]).ToList();
        var deny = Strings(permissions?["deny"]).ToList();

        return
        [
            new("edit", "Edit", Permits(allow, deny, "Edit", "")),
            new("git", "git status", Permits(allow, deny, "Bash", "git status")),
            new("gate-lock", "bash ~/gate-lock-main.sh status", Permits(allow, deny, "Bash", "bash ~/gate-lock-main.sh status")),
        ];
    }

    private static JsonNode? TryPermissions(string text)
    {
        try
        {
            return JsonNode.Parse(text)?["permissions"];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a rule (a tool name, or a tool with a glob over its command) matches a tool call.</summary>
    private static bool Matches(string rule, string tool, string command)
    {
        var open = rule.IndexOf('(', StringComparison.Ordinal);
        if (open < 0)
        {
            return rule == tool;
        }

        if (rule[..open] != tool)
        {
            return false;
        }

        var pattern = rule[(open + 1)..^1];
        return Regex.IsMatch(command, "^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$");
    }

    /// <summary>
    /// CB-2304 (review item 6): whether a work run may start. A headless Claude agent whose folder has no command rules gets
    /// no run: every command of that run would be refused. Other apps, and agents with no folder, are not held back here.
    /// </summary>
    public static bool WorkMayStart(string? app, string? workDir, Func<string, bool>? hasRules = null) =>
        !string.Equals(app, "claude-code", StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrWhiteSpace(workDir)
        || (hasRules ?? HasRules)(workDir);

    /// <summary>
    /// True when the folder's own rules let an edit, a git command and the gate-lock status call through. It asks what the
    /// agent may do, not whether the file is the one this client wrote (a hand-written set counts too).
    /// </summary>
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
            return Permits(allow, deny, "Edit", "")
                && Permits(allow, deny, "Bash", "git status")
                && Permits(allow, deny, "Bash", "bash ~/gate-lock-main.sh status");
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
