using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coordboard.Client.Agents;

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
/// force, delete), the options that run a program, and the gate lock's run; the allow names the agent's own branches
/// (agent/&lt;handle&gt;-*).
/// </summary>
public static class HeadlessPermissions
{
    /// <summary>Shown on the board and in the doctor for an agent folder with no rules: it gets no cards.</summary>
    public const string NoRulesReason = "can't run commands: no permissions set";

    /// <summary>
    /// CB-2919: files may be changed in the work folder only. An Edit rule counts for every tool that changes files, and "/" is
    /// the folder the settings file belongs to (tried with Claude Code 2.1.357: a file outside, through a link, in another
    /// working copy or in the main checkout is refused).
    /// </summary>
    public const string FolderEdit = "Edit(/**)";

    /// <summary>
    /// CB-2919: the rules that let an agent change files anywhere. The bare names only: "Edit(*)" and "Edit(**)" stay in the
    /// folder the agent works in (tried with Claude Code 2.1.357).
    /// </summary>
    public static readonly string[] GeneralEdits = ["Edit", "Write", "MultiEdit", "NotebookEdit"];

    /// <summary>
    /// The refused commands, in the form Claude Code matches (a tool and a glob over its command). A push to main or HEAD,
    /// with a refspec (any colon), forced or deleting is refused whatever else is allowed.
    /// </summary>
    public static readonly string[] DenyRules =
    [
        "Bash(git push* main*)", "PowerShell(git push* main*)",
        "Bash(git push* HEAD*)", "PowerShell(git push* HEAD*)",
        // A refspec: any colon after the push. The old "git push*:*" had no effect in a real Claude Code run (CB-2304, kilo-xu-2's
        // trial), so a refspec went through; "**" at the end is not the legacy ":*" suffix.
        "Bash(git push*:**)", "PowerShell(git push*:**)",
        "Bash(git push*--force*)", "PowerShell(git push*--force*)",
        "Bash(git push* -f*)", "PowerShell(git push* -f*)",
        "Bash(git push*--delete*)", "PowerShell(git push*--delete*)",
        // A push names one ref after the branch only: any second argument (a ref, a refspec, -d, -uf) is refused.
        "Bash(git push origin * *)", "PowerShell(git push origin * *)",
        // Options that run a program: --ext-diff (diff, log, show), --exec (rebase), --upload-pack (fetch), in any abbreviation
        // git accepts. Only the commands that take the option are named, so "git add --update" or a commit message is not refused.
        "Bash(git diff*--ext*)", "PowerShell(git diff*--ext*)",
        "Bash(git log*--ext*)", "PowerShell(git log*--ext*)",
        "Bash(git show*--ext*)", "PowerShell(git show*--ext*)",
        // CB-2919: --output writes a file anywhere.
        "Bash(git diff*--output*)", "PowerShell(git diff*--output*)",
        "Bash(git log*--output*)", "PowerShell(git log*--output*)",
        "Bash(git show*--output*)", "PowerShell(git show*--output*)",
        "Bash(git rebase*--exe*)", "PowerShell(git rebase*--exe*)",
        "Bash(git fetch*--upl*)", "PowerShell(git fetch*--upl*)",
        "Bash(bash ~/gate-lock-main.sh run*)", "PowerShell(bash ~/gate-lock-main.sh run*)",
        // CB-2493: an agent never changes its own rules. An Edit rule counts for every tool that edits files (Claude Code's
        // documentation), and "/" is the folder the agent works in.
        // The star takes in the copies the yes keeps: a person puts one back as it is.
        "Edit(/.claude/settings.json)", "Edit(/.claude/settings.local.json*)",
        // New-Item is not on the list, but a person's own rule can allow it: it is kept away from the settings folder by name.
        "PowerShell(New-Item*.claude*)",
    ];

    /// <summary>
    /// The allow rules that leave a folder when the rules are written again: the broad forms earlier builds of this client
    /// wrote (CB-2304), and since CB-2919 every rule that changes files anywhere (New-Item does too), also where a person wrote
    /// it by hand (the PO's yes to plan-CB-2919). Never used for a deny: see <see cref="RetiredDenies"/>.
    /// </summary>
    public static readonly string[] RetiredRules =
    [
        "Bash(git:*)", "PowerShell(git:*)",
        "Bash(git push*:*)", "PowerShell(git push*:*)",
        "Bash(git rebase*)", "PowerShell(git rebase*)",
        "Bash(git fetch*)", "PowerShell(git fetch*)",
        "Bash(git merge*)", "PowerShell(git merge*)",
        "Bash(git rebase*--exec*)", "PowerShell(git rebase*--exec*)",
        "Bash(git fetch*--upload-pack*)", "PowerShell(git fetch*--upload-pack*)",
        "Bash(git diff*--ext-diff*)", "PowerShell(git diff*--ext-diff*)",
        .. GeneralEdits,
        "PowerShell(New-Item:*)",
    ];

    /// <summary>
    /// CB-2919: the only denies that leave a folder: those an earlier build of this client wrote and a later one replaced by a
    /// wider form. Any other deny is a person's, and a person who forbade something meant it.
    /// </summary>
    private static readonly string[] RetiredDenies =
    [
        "Bash(git push*:*)", "PowerShell(git push*:*)",
        "Bash(git rebase*--exec*)", "PowerShell(git rebase*--exec*)",
        "Bash(git fetch*--upload-pack*)", "PowerShell(git fetch*--upload-pack*)",
        "Bash(git diff*--ext-diff*)", "PowerShell(git diff*--ext-diff*)",
    ];

    /// <summary>
    /// CB-2304 (review item 2): the spellings a device's agent shell can use for the gate lock script: the home path, the
    /// Windows and the Git-Bash forms of the user's folder, each with and without a leading "bash".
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
    public static string ListHash() => WorkRules.Fingerprint([]);

    /// <summary>The approval counts only for the list it was given for: a flag without the matching list hash is not an approval.</summary>
    public static bool IsApproved(Config.ClientConfig config) => WorkRules.IfApproved(config) is not null;

    /// <summary>
    /// The rules to write for a new or re-linked Claude agent folder: the builder's tools once the sponsor approved this list,
    /// otherwise null (nothing is written, so the agent gets no work run until the approval).
    /// </summary>
    public static IReadOnlyList<string>? RulesIfApproved(Config.ClientConfig config) => WorkRules.IfApproved(config);

    /// <summary>CB-3635: true when no settings file a run in <paramref name="folder"/> reads has any of <paramref name="rules"/>.</summary>
    public static bool HasNoneOf(string folder, IReadOnlyList<string> rules, string? claudeHome = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var allowed = ClaudeWorkCheck.Evaluate(folder, claudeHome ?? DefaultClaudeHome, [], acpMode: null).Allow;
        return !rules.Any(r => allowed.Contains(r, StringComparer.Ordinal));
    }

    /// <summary>Every refusal written for an agent folder: the fixed ones and the gate lock's run in each spelling.</summary>
    public static IReadOnlyList<string> AllDenies() => [.. DenyRules, .. GateLockDenies(Environment.UserName)];

    /// <summary>The agent may push its own branches only: agent/&lt;handle&gt;-*, nothing else.</summary>
    public static IReadOnlyList<string> OwnBranchPush(string handle) =>
    [
        $"Bash(git push origin agent/{handle}-*)", $"PowerShell(git push origin agent/{handle}-*)",
    ];

    /// <summary>
    /// The settings file with <paramref name="allow"/> and <paramref name="deny"/> added to permissions. Entries already
    /// present are kept once, other settings are kept, and no rule of a person's own is removed: only the rules earlier
    /// builds of this client wrote (<see cref="RetiredRules"/>) that the new set no longer has.
    /// </summary>
    /// <param name="existing">The settings file's text, or null.</param>
    /// <param name="allow">The rules to allow.</param>
    /// <param name="deny">The rules to refuse.</param>
    /// <param name="replaced">CB-2493: project commands of the list this one replaces; those the new list no longer has go.</param>
    public static string Merge(string? existing, IEnumerable<string> allow, IEnumerable<string> deny, IReadOnlyList<string>? replaced = null)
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

        var allowList = allow.ToList();
        var denyList = deny.ToList();
        RemoveRetired(List(permissions, "allow"), allowList, [.. RetiredRules, .. replaced ?? []]);
        RemoveRetired(List(permissions, "deny"), denyList, RetiredDenies);
        AddMissing(List(permissions, "allow"), allowList);
        AddMissing(List(permissions, "deny"), denyList);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    /// Writes the rules to <c>folder/.claude/settings.local.json</c> only when the sponsor approved; otherwise writes nothing.
    /// The file is written beside the old one and then renamed over it, so a stop in the middle leaves the old file whole.
    /// <paramref name="handle"/> names the agent whose own branches it may push; null adds no push. When a rule leaves the
    /// file, the old file is kept beside it (CB-2919) and <paramref name="copied"/> gets its path.
    /// </summary>
    public static HeadlessPermissionResult Apply(string folder, IEnumerable<string> allow, bool sponsorApproved, string? handle = null, IReadOnlyList<string>? replaced = null,
        Action<string>? copied = null)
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
        var text = Merge(existing, rules, AllDenies(), replaced);
        if (existing is not null && LosesARule(existing, text)) copied?.Invoke(KeepCopy(folder, path, existing));

        var beside = path + ".new";
        File.WriteAllText(beside, text, new UTF8Encoding(false));
        File.Move(beside, path, overwrite: true);
        return HeadlessPermissionResult.Written;
    }

    /// <summary>What a kept copy of a settings file is called: its name, this, and the time.</summary>
    public const string CopySuffix = ".before-";

    /// <summary>The old file under a new name beside it, out of git. An older copy is never replaced.</summary>
    private static string KeepCopy(string folder, string path, string text)
    {
        AgentLink.ExcludeFromGit(folder, "/.claude/settings.local.json" + CopySuffix + "*");
        var stem = path + CopySuffix + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var copy = stem;
        for (var n = 2; File.Exists(copy); n++) copy = $"{stem}-{n}";
        File.WriteAllText(copy, text, new UTF8Encoding(false));
        return copy;
    }

    private static bool LosesARule(string before, string after)
    {
        JsonNode? old = JsonNode.Parse(string.IsNullOrWhiteSpace(before) ? "{}" : before)?["permissions"], now = JsonNode.Parse(after)?["permissions"];
        return new[] { "allow", "deny" }.Any(name => !Strings(old?[name]).IsSubsetOf(Strings(now?[name])));
    }

    /// <summary>
    /// CB-2304: after the approval is removed no write happens (<see cref="Apply"/> refuses); the file that still holds the
    /// rules is listed, so a person can remove them by hand. The file is listed when it has one of this client's rules (the
    /// standard set, the own-branch push, or a retired one), whatever else it holds. Empty when it has none.
    /// </summary>
    public static IReadOnlyList<string> RemainingRules(string folder, string? claudeHome = null)
    {
        var path = Path.Combine(folder, ".claude", "settings.local.json");
        if (!File.Exists(path)) return Array.Empty<string>();
        var ours = McpConfigWriter.ClaudeAllowedTools.Concat(AllDenies()).Concat(RetiredDenies).ToHashSet(StringComparer.Ordinal);
        var permissions = ReadPermissions(path);
        var allowed = Strings(permissions?["allow"]);
        var rules = allowed.Concat(Strings(permissions?["deny"]));
        var has = allowed.Any(r => RetiredRules.Contains(r, StringComparer.Ordinal)) || rules.Any(r => ours.Contains(r)
                                 || r.StartsWith("Bash(git push origin agent/", StringComparison.Ordinal)
                                 || r.StartsWith("PowerShell(git push origin agent/", StringComparison.Ordinal));
        return has ? new[] { path } : Array.Empty<string>();
    }

    /// <summary>
    /// Whether a rule set lets a tool call through: no deny matches it and an allow does. A rule is a tool name
    /// ("Edit") or a tool with a glob over its command ("Bash(git status*)"), as Claude Code reads them.
    /// </summary>
    public static bool Permits(IEnumerable<string> allow, IEnumerable<string> deny, string tool, string command) =>
        !deny.Any(r => Matches(r, tool, command)) && allow.Any(r => Matches(r, tool, command));

    /// <summary>
    /// CB-2304: the self-test after the rules are written. It asks the folder's rules whether one edit, one git command and
    /// one gate-lock status call go through. It decides from the rules and does not start an agent: a real run is the
    /// device's own check.
    /// </summary>
    public static IReadOnlyList<SelfTestResult> SelfTest(string folder, string? claudeHome = null)
    {
        var (allow, deny) = RulesFor(folder, claudeHome);
        return
        [
            new("edit", "Edit", Permits(allow, deny, "Edit", "")),
            new("git", "git status", Permits(allow, deny, "Bash", "git status")),
            new("gate-lock", "bash ~/gate-lock-main.sh status", Permits(allow, deny, "Bash", "bash ~/gate-lock-main.sh status")),
        ];
    }

    /// <summary>
    /// CB-2304 (review item 6): whether a work run may start. A headless Claude agent whose folder has no command rules gets
    /// no run: every command of that run would be refused. Other apps, and agents with no folder, are not held back here.
    /// </summary>
    public static bool WorkMayStart(string? app, string? workDir, Func<string, bool>? hasRules = null)
    {
        if (!string.Equals(app, "claude-code", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(workDir))
        {
            return true;
        }

        Func<string, bool> check = hasRules ?? (folder => HasRules(folder));
        return check(workDir);
    }

    /// <summary>
    /// CB-2304 (review round 2): the one answer to "may this headless Claude run work in this folder": an edit and a git commit
    /// must get through the rules the run reads (the user's settings, the folder's settings, a worktree's main checkout, its
    /// local settings, the start options' tools, and its permission mode). The hold on claims, the agent report and the doctor
    /// all ask this, so they give the same answer. The reason is what the board and the doctor show.
    /// </summary>
    public static (bool Allowed, string? Reason) Assess(string folder, IReadOnlyList<string>? args = null, string? claudeHome = null, string? acpMode = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var home = claudeHome ?? DefaultClaudeHome;
        var view = ClaudeWorkCheck.Evaluate(folder, home, args ?? Array.Empty<string>(), acpMode);
        // A deny for an edit or an unreadable settings file refuses first, in every mode (the same order as ClaudeWorkCheck).
        if (view.EditRefusal is { } why)
        {
            // No rule in any settings file (the start options' own tools do not count): the plain "no permissions set" reason.
            var files = ClaudeWorkCheck.Evaluate(folder, home, [], acpMode: null);
            return (false, files.Allow.Count == 0 && files.Mode is not "acceptEdits" ? NoRulesReason : why);
        }

        // Claude Code commits without a rule in these modes (kilo-xu-2's trial on a50428dc, real Claude Code), from the settings
        // or from the ACP mode the agent starts in.
        if (view.Mode is "bypassPermissions" or "auto" || acpMode is "bypassPermissions" or "auto") return (true, null);

        // The work is an edit and a commit: git status needs no rule in Claude Code, so it proves nothing here.
        if (!Permits(view.Allow, view.Deny, "Bash", "git commit -m check"))
            return (false, "Claude Code may not commit: no allow rule for git commit");
        return (true, null);
    }

    /// <summary>True when <see cref="Assess"/> allows the headless run in this folder (with no start options of its own).</summary>
    public static bool HasRules(string folder, string? claudeHome = null) => Assess(folder, null, claudeHome).Allowed;

    /// <summary>
    /// True when the folder's rules allow an edit or a git status at all: a folder with only some rules is not "no rules".
    /// (<see cref="HasRules"/> needs both.)
    /// </summary>
    public static bool HasAnyRules(string folder, string? claudeHome = null)
    {
        var (allow, deny) = RulesFor(folder, claudeHome);
        return Permits(allow, deny, "Edit", "") || Permits(allow, deny, "Bash", "git status");
    }

    /// <summary>The user's default Claude settings folder (~/.claude), where the user's own settings.json lives.</summary>
    public static string DefaultClaudeHome => ClaudeWorkCheck.DefaultConfigDir;

    /// <summary>
    /// The allow and deny rules Claude Code reads for an agent folder: the user's settings.json, the folder's settings.json and
    /// its settings.local.json. A file that is missing or not valid JSON adds nothing.
    /// </summary>
    private static (HashSet<string> Allow, HashSet<string> Deny) RulesFor(string folder, string? claudeHome)
    {
        // CB-2304 (review round 2): the same reader as the hold, so a worktree's main checkout counts here too.
        var view = ClaudeWorkCheck.Evaluate(folder, claudeHome ?? DefaultClaudeHome, [], acpMode: null);
        return (view.Allow.ToHashSet(StringComparer.Ordinal), view.Deny.ToHashSet(StringComparer.Ordinal));
    }

    private static JsonNode? ReadPermissions(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(path))?["permissions"];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>CB-2493: whether one rule names this tool call.</summary>
    internal static bool Covers(string rule, string tool, string command) => Matches(rule, tool, command);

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
        // CB-2919: an edit is asked without a path here: "somewhere in the work folder".
        if (tool == "Edit" && command.Length == 0) return pattern is "/**" or "**" or "*" or "./**" or "**/*";
        // The legacy "prefix:*" suffix means the same as "prefix *" (Claude Code's documentation).
        if (pattern.EndsWith(":*", StringComparison.Ordinal))
        {
            pattern = pattern[..^2] + " *";
        }

        // A trailing " *" that is the only star also matches the bare command: "git *" matches "git" and "git status".
        if (pattern.EndsWith(" *", StringComparison.Ordinal) && pattern.Count(c => c == '*') == 1)
        {
            return Regex.IsMatch(command, "^" + Glob(pattern[..^2]) + "( .*)?$");
        }

        return Regex.IsMatch(command, "^" + Glob(pattern) + "$");
    }

    private static string Glob(string text) => Regex.Escape(text).Replace(@"\*", ".*");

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

    /// <summary>Removes the retired rules this client wrote earlier, unless the new set writes them again.</summary>
    private static void RemoveRetired(JsonArray list, IEnumerable<string> keep, IReadOnlyList<string> retired)
    {
        var kept = keep.ToHashSet(StringComparer.Ordinal);
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var value = list[i]?.GetValueKind() == JsonValueKind.String ? list[i]!.GetValue<string>() : null;
            if (value is not null && retired.Contains(value, StringComparer.Ordinal) && !kept.Contains(value))
            {
                list.RemoveAt(i);
            }
        }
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
