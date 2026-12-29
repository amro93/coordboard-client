using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>What a tool call of a run touches, as far as "can this agent work" is concerned (CB-2497).</summary>
public enum WorkToolKind
{
    /// <summary>Any other tool or command.</summary>
    Other,

    /// <summary>Edits or creates a file.</summary>
    Edit,

    /// <summary><c>git add</c> or <c>git commit</c>.</summary>
    GitCommit,
}

/// <summary>A tool call whose outcome says something about the agent's permissions: refused for a missing rule, or done.</summary>
public sealed record WorkToolOutcome(WorkToolKind Kind, string Tool, string? Target, bool Refused);

/// <summary>
/// CB-2497: whether a Claude Code agent that the client starts may do its work (edit and create files), for the board's
/// report. It reads the permission rules the way Claude Code combines them (the run folder's <c>.claude/settings.json</c> and
/// <c>settings.local.json</c>, for a git worktree also the main checkout's <c>settings.local.json</c>, and the user's own
/// settings; deny, then ask, then allow) and remembers a refusal during a run
/// until the rules change or the same kind of call goes through. It only reads: no rule is written or widened here.
/// </summary>
public sealed partial class ClaudeWorkCheck
{
    /// <summary>The longest reason the board stores.</summary>
    public const int MaxReason = 300;

    private static readonly string[] EditTools = ["Edit", "Write", "MultiEdit", "NotebookEdit"];
    private static readonly string[] FreeModes = ["acceptEdits", "bypassPermissions", "auto"];

    private readonly string _configDir;
    private readonly ConcurrentDictionary<string, AgentFacts> _agents = new(StringComparer.Ordinal);

    /// <summary>
    /// The folder of the user's Claude settings: <c>CLAUDE_CONFIG_DIR</c> when it is set, else <c>~/.claude</c>. The one place that
    /// says so, for this check and for the command rules (CB-2304, review round 3).
    /// </summary>
    public static string DefaultConfigDir =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <param name="userProfile">The user's home folder (tests replace it); null: the default folder of <see cref="DefaultConfigDir"/>.</param>
    public ClaudeWorkCheck(string? userProfile = null) =>
        _configDir = userProfile is null ? DefaultConfigDir : Path.Combine(userProfile, ".claude");

    private sealed class AgentFacts
    {
        public string? RunFolder;
        public string? Rules; // the rules as last read
        public (string Reason, WorkToolKind Kind, string? Rules)? Refusal;
    }

    /// <summary>A run starts in <paramref name="folder"/> (a card's own worktree, or the agent's work folder).</summary>
    public void RunStarts(string handle, string? folder)
    {
        var a = _agents.GetOrAdd(handle, _ => new AgentFacts());
        lock (a) a.RunFolder = string.IsNullOrWhiteSpace(folder) ? null : folder;
    }

    /// <summary>CB-3501: the folder of the agent's last run (a card's own worktree, or its work folder); null when none started.</summary>
    public string? RunFolder(string handle)
    {
        if (!_agents.TryGetValue(handle, out var a)) return null;
        lock (a) return a.RunFolder;
    }

    /// <summary>
    /// A tool call of the agent's run was refused, or went through. Returns true when a refusal takes the agent off work: a
    /// file inside the run folder, <c>git add</c> or <c>git commit</c>. Any other refusal changes nothing.
    /// </summary>
    public bool Saw(string handle, string? folder, WorkToolOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Kind == WorkToolKind.Other) return false;
        var a = _agents.GetOrAdd(handle, _ => new AgentFacts());
        lock (a)
        {
            // A file elsewhere says nothing about the agent's own work, refused or not.
            if (outcome.Kind == WorkToolKind.Edit && !IsOwnWork(outcome.Target, folder)) return false;
            if (!outcome.Refused)
            {
                // It got through after all (another wording of the same command): the agent can do this.
                if (a.Refusal?.Kind == outcome.Kind) a.Refusal = null;
                return false;
            }

            a.Refusal = (Cut("Claude Code refused " + Describe(outcome) + ", because no rule allows it"), outcome.Kind, a.Rules);
            return true;
        }
    }

    /// <summary>The refused call in words, secrets masked.</summary>
    public static string Describe(WorkToolOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return ReportRedactor.Redact(outcome.Target) is { } target ? $"{outcome.Tool} ({Shorten(target, 200)})" : outcome.Tool;
    }

    /// <summary>
    /// Whether the agent may work now, and if not why (the end of the sentence "It can't work yet: ..."). Null: not known (no
    /// work folder). <paramref name="args"/> are the arguments of its configured command, <paramref name="acpMode"/> its ACP
    /// mode: both can allow edits without a rule.
    /// </summary>
    public (bool? CanWork, string? Reason) Check(string handle, string? workDir, IReadOnlyList<string> args, string? acpMode = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        var a = _agents.GetOrAdd(handle, _ => new AgentFacts());
        lock (a)
        {
            var folder = a.RunFolder is { } run && Directory.Exists(run) ? run : workDir;
            if (string.IsNullOrWhiteSpace(folder)) return (null, null);
            var files = Files(folder).Select(f => (f.Name, f.Level, Text: Read(f.Path))).ToList();
            a.Rules = string.Join('\n', files.Select(f => $"{f.Name}:{f.Text.Text ?? f.Text.Error}")) + '\n' + string.Join(' ', args) + acpMode;
            if (a.Refusal is { } r)
            {
                if (r.Rules is null) a.Refusal = r with { Rules = a.Rules }; // refused before the rules were first read
                else if (r.Rules != a.Rules) a.Refusal = null; // the rules changed: try again
            }

            var view = Rules(files, folder, args, acpMode);
            return view.EditRefusal is { } why ? (false, Cut(why)) : a.Refusal is { } refused ? (false, refused.Reason) : (true, null);
        }
    }

    /// <summary>CB-3615: whether a file on this computer puts the agent into bypass mode by itself (its settings files, or its start arguments).</summary>
    public bool BypassByHand(string? folder, IReadOnlyList<string> args) =>
        Rules(Files(string.IsNullOrWhiteSpace(folder) ? _configDir : folder).Select(f => (f.Name, f.Level, Text: Read(f.Path))).ToList(), folder ?? "", args, acpMode: null).Mode
            == Claude.ClaudeStartArgs.BypassMode;

    private enum Level
    {
        User,
        Project,
        Local,
    }

    private IEnumerable<(string Name, Level Level, string Path)> Files(string folder) => FilesIn(folder, _configDir);

    private static IEnumerable<(string Name, Level Level, string Path)> FilesIn(string folder, string configDir)
    {
        yield return ("the user's Claude settings.json", Level.User, Path.Combine(configDir, "settings.json"));
        yield return (".claude/settings.json", Level.Project, Path.Combine(folder, ".claude", "settings.json"));
        // Tried with Claude Code 2.1.356: in a worktree the main checkout's local file counts in full (allow, deny, ask and
        // mode), its settings.json does not.
        if (MainCheckout(folder) is { } main)
            yield return ("the main checkout's .claude/settings.local.json", Level.Local, Path.Combine(main, ".claude", "settings.local.json"));
        yield return (".claude/settings.local.json", Level.Local, Path.Combine(folder, ".claude", "settings.local.json"));
    }

    /// <summary>
    /// CB-2304 (review round 2): the rules one run folder gets, read the way Claude Code reads them. Every reader of the rules
    /// (the hold on claims, the agent report, the doctor) uses this, so they give the same answer.
    /// </summary>
    internal static RuleView Evaluate(string folder, string configDir, IReadOnlyList<string> args, string? acpMode) =>
        Rules(FilesIn(folder, configDir).Select(f => (f.Name, f.Level, Text: Read(f.Path))).ToList(), folder, args, acpMode);

    /// <summary>
    /// CB-2919: what lets an agent change files outside its work folder although the client's list doesn't: a general rule in
    /// a settings file or in its start options, or a mode that asks for no permission. Null: nothing. Before the yes the bare
    /// names in the agent's own settings.local.json are left out: the yes takes them out, and the agent is shown as waiting.
    /// </summary>
    internal static string? WiderThanFolder(string folder, string configDir, IReadOnlyList<string> args, string? acpMode, bool approved)
    {
        var own = Path.Combine(folder, ".claude", "settings.local.json");
        var mode = Evaluate(folder, configDir, args, acpMode).Mode;
        if (new[] { mode, acpMode }.FirstOrDefault(m => m is "bypassPermissions" or "auto") is { } free) return $"its permission mode ({free}) asks nobody";
        foreach (var (name, _, path) in FilesIn(folder, configDir))
        {
            var leaves = path == own && !approved ? Setup.HeadlessPermissions.GeneralEdits : [];
            if (Rules([(name, Level.User, Read(path))], folder, [], acpMode: null).Allow.FirstOrDefault(r => ReachesOut(r, folder) && !leaves.Contains(r, StringComparer.Ordinal)) is { } rule)
                return $"the rule {rule} in {name}";
        }

        return Values(args, many: true, "--allowedTools", "--allowed-tools").SelectMany(SplitTools).FirstOrDefault(r => ReachesOut(r, folder)) is { } given
            ? $"the rule {given} in its start options" : null;
    }

    /// <summary>
    /// A bare edit rule, or one for a folder that holds the work folder ("//home/**", "C:\Users\**"), or for a whole drive.
    /// </summary>
    internal static bool ReachesOut(string rule, string folder)
    {
        if (Setup.HeadlessPermissions.GeneralEdits.Contains(rule, StringComparer.Ordinal)) return true;
        if (Specifier(rule, "Edit") is not { } s || Root(s) is not { } root) return false;
        string at = Portable(folder), above = Portable(root);
        // "/c" is a drive when the rule or the work folder is written with one; elsewhere it is a folder like any other.
        if (above.Length == 2 && (HasDrive(s) || HasDrive(folder))) return true;
        return above.Length == 0 || at.StartsWith(above + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The folder a path rule names, up to its first wildcard; null for a rule that belongs to the run folder. Claude Code takes
    /// "~/" (the home folder), "//" (the root of the file system) and on Windows a drive with either slash (CB-3400, tried).
    /// </summary>
    private static string? Root(string specifier)
    {
        var s = specifier.Replace('\\', '/');
        return s.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Fixed(s[2..]))
            : s.StartsWith("//", StringComparison.Ordinal) ? Fixed(s[1..])
            : HasDrive(s) ? Fixed(s) : null;
    }

    private static bool HasDrive(string path) => path.Length > 1 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    /// <summary>
    /// The main checkout of a linked git worktree, or null: the worktree's <c>.git</c> is a file that names its git folder,
    /// and that folder's <c>commondir</c> leads to the repository's own <c>.git</c>. A bare repository has no main checkout.
    /// </summary>
    internal static string? MainCheckout(string folder)
    {
        try
        {
            var link = Path.Combine(folder, ".git");
            if (!File.Exists(link) || File.ReadAllText(link).Trim() is not { } text || !text.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
            var gitDir = Path.GetFullPath(text["gitdir:".Length..].Trim(), Path.GetFullPath(folder));
            var pointer = Path.Combine(gitDir, "commondir");
            if (!File.Exists(pointer)) return null; // a submodule, not a worktree
            var common = Path.TrimEndingDirectorySeparator(Path.GetFullPath(File.ReadAllText(pointer).Trim(), gitDir));
            return Path.GetFileName(common) == ".git" ? Path.GetDirectoryName(common) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static (string? Text, string? Error) Read(string path)
    {
        try
        {
            return (File.Exists(path) ? File.ReadAllText(path) : "", null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, "no access");
        }
    }

    /// <summary>
    /// The rules of a run folder: why an edit is refused (null when it is allowed), the permission mode in force, and the allow
    /// and deny rules. A file that can't be read or parsed is named in the refusal, and the other files are still read.
    /// CB-3958: Ask, the rules for which a person wants to be asked; Unreadable, a file is missing from all three lists.
    /// </summary>
    internal sealed record RuleView(string? EditRefusal, string? Mode, IReadOnlyList<string> Allow, IReadOnlyList<string> Deny, IReadOnlyList<string> Ask, bool Unreadable);

    private static RuleView Rules(IEnumerable<(string Name, Level Level, (string? Text, string? Error) Text)> files, string folder, IReadOnlyList<string> args, string? acpMode)
    {
        var allow = Values(args, many: true, "--allowedTools", "--allowed-tools").SelectMany(SplitTools).ToList();
        var deny = Values(args, many: true, "--disallowedTools", "--disallowed-tools").SelectMany(SplitTools).Select(r => (Rule: r, File: "its command")).ToList();
        var ask = new List<(string Rule, string File)>();
        string? mode = null;
        string? unreadable = null;
        foreach (var (name, level, text) in files)
        {
            if (text.Error is not null)
            {
                unreadable ??= $"{name} can't be read ({text.Error})";
                continue;
            }

            if (string.IsNullOrWhiteSpace(text.Text)) continue;
            try
            {
                using var doc = JsonDocument.Parse(text.Text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    unreadable ??= $"{name} can't be read (not a JSON object)";
                    continue;
                }

                if (!doc.RootElement.TryGetProperty("permissions", out var p) || p.ValueKind != JsonValueKind.Object) continue;
                allow.AddRange(List(p, "allow"));
                deny.AddRange(List(p, "deny").Select(r => (r, name)));
                ask.AddRange(List(p, "ask").Select(r => (r, name)));
                // The later file wins. A project can't give itself the two widest modes: Claude Code ignores them there.
                if (p.TryGetProperty("defaultMode", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } value
                    && (level == Level.User || value is not ("bypassPermissions" or "auto")))
                    mode = value;
            }
            catch (JsonException)
            {
                unreadable ??= $"{name} can't be read (not valid JSON)";
            }
        }

        mode = args.Contains("--dangerously-skip-permissions") ? "bypassPermissions" : Values(args, many: false, "--permission-mode").LastOrDefault() ?? mode;
        var allowed = allow.ToList();
        var denied = deny.Select(d => d.Rule).ToList();
        var asks = ask.Select(a => a.Rule).ToList();
        if (unreadable is not null) return new RuleView(unreadable, mode, allowed, denied, asks, Unreadable: true);
        if (deny.Find(r => CoversAll(r.Rule, "Edit") || CoversAll(r.Rule, "Write")) is { Rule: not null } hit)
            return new RuleView($"a deny rule ({hit.Rule}) in {hit.File} forbids changing files", mode, allowed, denied, asks, Unreadable: false);
        if (mode == "plan") return new RuleView("its permission mode is plan, which doesn't change files", mode, allowed, denied, asks, Unreadable: false);
        if (FreeModes.Contains(mode, StringComparer.Ordinal) || FreeModes.Contains(acpMode, StringComparer.Ordinal)) return new RuleView(null, mode, allowed, denied, asks, Unreadable: false);
        if (ask.Find(r => CoversAll(r.Rule, "Edit") || CoversAll(r.Rule, "Write")) is { Rule: not null } asked)
            return new RuleView($"a rule ({asked.Rule}) in {asked.File} asks a person before every change", mode, allowed, denied, asks, Unreadable: false);
        // An Edit rule covers every tool that changes files, so creating too. A rule for some folders counts: a refusal elsewhere shows.
        if (allow.Exists(r => Allows(r, "Edit", folder))) return new RuleView(null, mode, allowed, denied, asks, Unreadable: false);
        var why = allow.Exists(r => Allows(r, "Write", folder))
            ? "Claude Code may create files but not edit them (no allow rule for Edit)"
            : "Claude Code may not edit or create files (no allow rule for Edit)";
        return new RuleView(why, mode, allowed, denied, asks, Unreadable: false);
    }

    private static bool CoversAll(string rule, string tool) =>
        rule == tool || (Specifier(rule, tool) is { } s && s is "*" or "**" or "/**" or "./**" or "**/*");

    private static bool Allows(string rule, string tool, string folder)
    {
        if (CoversAll(rule, tool)) return true;
        if (Specifier(rule, tool) is not { Length: > 0 } s) return false;
        return Root(s) is not { } root || Under(folder, root);
    }

    private static string? Specifier(string rule, string tool) =>
        rule.StartsWith(tool + "(", StringComparison.Ordinal) && rule.EndsWith(')') ? rule[(tool.Length + 1)..^1].Trim() : null;

    /// <summary>The part of a path rule before its first wildcard.</summary>
    private static string Fixed(string pattern)
    {
        var star = pattern.IndexOf('*', StringComparison.Ordinal);
        return (star < 0 ? pattern : pattern[..star]).TrimEnd('/');
    }

    /// <summary>One of the two folders holds the other (<c>D:\x</c> and <c>/d/x</c> are the same).</summary>
    private static bool Under(string folder, string root)
    {
        string a = Portable(folder), b = Portable(root);
        return b.Length == 0 || a == b || a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase) || b.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string Portable(string path)
    {
        var p = path.Replace('\\', '/').TrimEnd('/');
        return p.Length > 1 && p[1] == ':' ? "/" + char.ToLowerInvariant(p[0]) + p[2..] : p;
    }

    /// <summary>A file in the run folder, except the settings folders Claude Code always protects: only those are the agent's work.</summary>
    private static bool IsOwnWork(string? target, string? folder)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(folder)) return false;
        string file = Portable(target), root = Portable(folder);
        var absolute = file.StartsWith('/');
        if (absolute && !file.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) return false;
        var inside = absolute ? file[(root.Length + 1)..] : file;
        return !inside.StartsWith("../", StringComparison.Ordinal) && !inside.StartsWith(".claude/", StringComparison.Ordinal) && !inside.StartsWith(".git/", StringComparison.Ordinal);
    }

    private static IEnumerable<string> List(JsonElement permissions, string name) =>
        permissions.TryGetProperty(name, out var l) && l.ValueKind == JsonValueKind.Array
            ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).ToList()
            : [];

    /// <summary>The values after these options; <paramref name="many"/>: up to the next option (<c>--allowedTools Read Edit</c>).</summary>
    private static IEnumerable<string> Values(IReadOnlyList<string> args, bool many, params string[] names)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (names.Contains(args[i], StringComparer.Ordinal))
            {
                for (var n = i + 1; n < args.Count && !args[n].StartsWith('-') && (many || n == i + 1); n++) yield return args[n];
            }
            else if (names.FirstOrDefault(n => args[i].StartsWith(n + "=", StringComparison.Ordinal)) is { } n) yield return args[i][(n.Length + 1)..];
        }
    }

    /// <summary>"Edit Bash(git add:*),Write": rules separated by spaces or commas, but not inside their brackets.</summary>
    private static IEnumerable<string> SplitTools(string value) => ToolRule().Matches(value).Select(m => m.Value);

    /// <summary>What a tool call is, by its name and command.</summary>
    public static WorkToolKind KindOf(string tool, string? target) =>
        EditTools.Contains(tool, StringComparer.Ordinal) ? WorkToolKind.Edit
        : tool is "Bash" or "PowerShell" && target is not null && GitWrite().IsMatch(target) ? WorkToolKind.GitCommit
        : WorkToolKind.Other;

    /// <summary>
    /// Claude Code's words for a call that no rule allows and nobody was asked about. A deny rule ("... has been denied") and
    /// a person's or the board's answer read differently, and don't count.
    /// </summary>
    public static bool IsMissingRule(string? message)
    {
        var m = message?.TrimStart() ?? "";
        if (m.StartsWith("Error: ", StringComparison.Ordinal)) m = m[7..];
        return (m.StartsWith("Claude requested permissions", StringComparison.OrdinalIgnoreCase) && m.Contains("haven't granted", StringComparison.OrdinalIgnoreCase))
            || m.StartsWith("This command requires approval", StringComparison.OrdinalIgnoreCase)
            || (m.StartsWith("This Bash command ", StringComparison.OrdinalIgnoreCase)
                && (m.Contains("requires approval", StringComparison.OrdinalIgnoreCase) || m.Contains("require approval", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// CB-2685: the parts of a refusal that Claude Code names ("... The following part requires approval: gh pr list -R x", or
    /// "... The following parts require approval: head -4, git commit -m x"), or none when it names none. Only those parts were
    /// refused; the rest of the command line was not.
    /// </summary>
    public static IReadOnlyList<string> RefusedParts(string? message)
    {
        var m = message?.TrimStart() ?? "";
        if (m.StartsWith("Error: ", StringComparison.Ordinal)) m = m[7..];
        var named = NamedParts().Match(m);
        return named.Success
            ? named.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList()
            : new List<string>();
    }

    /// <summary>
    /// CB-2685: what a refused call was, judged by the parts that were refused when the refusal names them (a part that is git
    /// add or git commit makes it a git refusal), otherwise by the whole command line as before.
    /// </summary>
    public static WorkToolKind KindOfRefusal(string tool, string? target, string? message)
    {
        var parts = RefusedParts(message);
        return parts.Count == 0
            ? KindOf(tool, target)
            : parts.Select(p => KindOf(tool, p)).FirstOrDefault(k => k != WorkToolKind.Other, WorkToolKind.Other);
    }

    private static string Cut(string s) => Shorten(s, MaxReason);

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    [GeneratedRegex(@"(?:^|[;&|(\n]\s*)git(?:\s+-[Cc]\s+(?:""[^""]*""|\S+)|\s+--?[\w-]+(?:=\S+)?)*\s+(?:add|commit)\b")]
    private static partial Regex GitWrite();

    [GeneratedRegex(@"\brequires? approval:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex NamedParts();

    [GeneratedRegex(@"[^\s,(]+(?:\([^)]*\))?")]
    private static partial Regex ToolRule();
}
