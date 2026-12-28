using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-2493: the whole list a person says yes to: the standard rules, the project's own commands and the refusals. Its
/// fingerprint is made here only; a yes counts for the list with that fingerprint and for no other.
/// </summary>
public static class WorkRules
{
    public const int Version = 1;
    private const int MaxCommands = 60;
    private const int MaxLength = 200;

    /// <summary>The allow rules for one project (the agent's own branches come on top, per agent).</summary>
    public static IReadOnlyList<string> Allow(IReadOnlyList<string> projectCommands) =>
        [.. McpConfigWriter.ClaudeAllowedTools, .. ProjectCommands.Rules(projectCommands)];

    /// <summary>SHA-256 over every rule of the list, in its exact form.</summary>
    public static string Fingerprint(IReadOnlyList<string> projectCommands)
    {
        ArgumentNullException.ThrowIfNull(projectCommands);
        var text = string.Join("\n", Allow(projectCommands).Concat(HeadlessPermissions.OwnBranchPush("<agent>")))
                   + "\n--\n" + string.Join("\n", HeadlessPermissions.AllDenies())
                   + (projectCommands.Contains(ProjectCommands.Reading, StringComparer.Ordinal) ? "\n--\n" + string.Join("\n", ProjectCommands.ReadingLines) : ""); // CB-3501
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>CB-2919: what a person types for the yes, as every place shows it.</summary>
    public const string ApproveCommand = "`coordboard-client headless-rules approve`";

    /// <summary>CB-2919: why an agent without a yes gets no work, with the command to type.</summary>
    public const string WaitsReason = "waits for the yes to its command list: run " + ApproveCommand + " in a terminal on its computer";

    /// <summary>CB-3501: the same for a project with commands of its own.</summary>
    public const string WaitsForProjectReason = "waits for the yes to its command list: run `coordboard-client headless-rules approve-project` in a terminal on its computer";

    /// <summary>What the rules cannot do, said before every yes (the PO's answers to plan-CB-2919).</summary>
    public static readonly string[] Limits =
    [
        "The rules stop mistakes, not an agent that wants to get round them.",
        "Build and test commands start the project's own code, and an agent can change that code. So they can do whatever this "
        + "computer's account can do: change files elsewhere, use the network, push to any branch.",
        "An agent can read every file this account can read.",
    ];

    /// <summary>The project commands written into folders so far, as rules: a new write takes out those the list no longer has.</summary>
    public static IReadOnlyList<string> WrittenBefore(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return [.. ProjectCommands.Rules(config.WorkRulesWritten)];
    }

    /// <summary>CB-2919: whether the board's yes still fits this client's list. A client with another standard list has none.</summary>
    public static bool BoardYesStands(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.WorkRulesFingerprint is { } approved && approved == Fingerprint(config.WorkRulesCommands);
    }

    /// <summary>The fingerprint the project's yes was given for: the board's yes, else the one typed in a terminal here.</summary>
    public static string? ApprovedFingerprint(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return TerminalFingerprint(config) is { } typed && typed == Fingerprint([]) && !BoardYesStands(config)
            ? typed
            : config.WorkRulesFingerprint ?? TerminalFingerprint(config);
    }

    private static string? TerminalFingerprint(ClientConfig config) => config.HeadlessPermissionsApproved ? config.HeadlessPermissionsListHash : null;

    /// <summary>True when the yes is for exactly this list.</summary>
    public static bool IsApproved(ClientConfig config, IReadOnlyList<string> projectCommands)
    {
        ArgumentNullException.ThrowIfNull(config);
        var now = Fingerprint(projectCommands);
        return config.WorkRulesFingerprint == now || TerminalFingerprint(config) == now;
    }

    /// <summary>
    /// The rules a yes stands for right now: those of the list it was given for, project commands included. A commands file
    /// that grew since changes nothing here; a client with another standard list has no yes yet (null).
    /// </summary>
    public static IReadOnlyList<string>? IfApproved(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (BoardYesStands(config))
        {
            return Allow(config.WorkRulesCommands);
        }

        return TerminalFingerprint(config) == Fingerprint([]) ? McpConfigWriter.ClaudeAllowedTools : null;
    }

    /// <summary>CB-3501: whether the board's yes that stands here is for a list with the switch for reading.</summary>
    public static bool ReadingAllowed(ClientConfig config) =>
        BoardYesStands(config) && config.WorkRulesCommands.Contains(ProjectCommands.Reading, StringComparer.Ordinal);

    /// <summary>The list in the groups the board shows, in plain commands. The user's folder is shown as <c>~</c>.</summary>
    public static IReadOnlyList<WorkRuleGroup> Groups(IReadOnlyList<string> projectCommands)
    {
        var allow = Allow(projectCommands).GroupBy(AllowKey).ToDictionary(g => g.Key, g => g.AsEnumerable(), StringComparer.Ordinal);
        var deny = HeadlessPermissions.AllDenies().GroupBy(DenyKey).ToDictionary(g => g.Key, g => g.AsEnumerable(), StringComparer.Ordinal);
        allow["push"] = HeadlessPermissions.OwnBranchPush("<agent>");
        return
        [
            .. new[] { "files", "board", "git", "build", "packages", "queue", "push" }.Where(allow.ContainsKey).Select(k => new WorkRuleGroup(k, false,
                k == "files" && projectCommands.Contains(ProjectCommands.Reading, StringComparer.Ordinal) ? [.. Plain(allow[k]), .. ProjectCommands.ReadingLines] : Plain(allow[k]))),
            .. new[] { "push_other", "queue_run", "git_programs", "own_rules" }.Where(deny.ContainsKey).Select(k => new WorkRuleGroup(k, true, Plain(deny[k]))),
        ];
    }

    private static string AllowKey(string rule)
    {
        var c = Command(rule);
        return rule == HeadlessPermissions.FolderEdit ? "files"
            : c.StartsWith("mcp__", StringComparison.Ordinal) ? "board"
            : c.StartsWith("git ", StringComparison.Ordinal) ? "git"
            : c.Contains("gate-lock", StringComparison.Ordinal) ? "queue"
            : c is "npm ci" || c.StartsWith("npm ci ", StringComparison.Ordinal) || c.StartsWith("npm install", StringComparison.Ordinal) || c.StartsWith("dotnet restore", StringComparison.Ordinal) ? "packages"
            : !rule.Contains('(', StringComparison.Ordinal) || c.StartsWith("mkdir", StringComparison.Ordinal) || c.StartsWith("ls", StringComparison.Ordinal)
              || c.StartsWith("Get-ChildItem", StringComparison.Ordinal) ? "files"
            : "build";
    }

    private static string DenyKey(string rule)
    {
        var c = Command(rule);
        return rule.StartsWith("Edit(", StringComparison.Ordinal) || c.Contains(".claude", StringComparison.Ordinal) ? "own_rules"
            : c.Contains("gate-lock", StringComparison.Ordinal) ? "queue_run"
            : c.StartsWith("git push", StringComparison.Ordinal) ? "push_other"
            : "git_programs";
    }

    /// <summary>The command of a rule: <c>Bash(git status*)</c> is <c>git status*</c>; a tool alone is its name.</summary>
    private static string Command(string rule)
    {
        var open = rule.IndexOf('(', StringComparison.Ordinal);
        return open < 0 ? rule : rule[(open + 1)..^1];
    }

    private static List<string> Plain(IEnumerable<string> rules)
    {
        var user = Environment.UserName;
        return
        [
            .. rules.Select(r => r == HeadlessPermissions.FolderEdit ? "Edit and Write, only in the agent's work folder" : Command(r))
                .Select(c => c.Replace($"C:/Users/{user}/", "~/", StringComparison.Ordinal).Replace($"/c/Users/{user}/", "~/", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal).Take(MaxCommands).Select(c => c.Length <= MaxLength ? c : c[..MaxLength]),
        ];
    }
}
