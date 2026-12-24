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
                   + "\n--\n" + string.Join("\n", HeadlessPermissions.AllDenies());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>The fingerprint the project's yes was given for: the board's yes, else the one typed in a terminal here.</summary>
    public static string? ApprovedFingerprint(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.WorkRulesFingerprint ?? TerminalFingerprint(config);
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
        if (config.WorkRulesFingerprint is { } approved && approved == Fingerprint(config.WorkRulesCommands))
        {
            return Allow(config.WorkRulesCommands);
        }

        return TerminalFingerprint(config) == Fingerprint([]) ? McpConfigWriter.ClaudeAllowedTools : null;
    }

    /// <summary>The list in the groups the board shows, in plain commands. The user's folder is shown as <c>~</c>.</summary>
    public static IReadOnlyList<WorkRuleGroup> Groups(IReadOnlyList<string> projectCommands)
    {
        var allow = Allow(projectCommands).GroupBy(AllowKey).ToDictionary(g => g.Key, g => g.AsEnumerable(), StringComparer.Ordinal);
        var deny = HeadlessPermissions.AllDenies().GroupBy(DenyKey).ToDictionary(g => g.Key, g => g.AsEnumerable(), StringComparer.Ordinal);
        allow["push"] = HeadlessPermissions.OwnBranchPush("<agent>");
        return
        [
            .. new[] { "files", "board", "git", "build", "packages", "queue", "push" }.Where(allow.ContainsKey).Select(k => new WorkRuleGroup(k, false, Plain(allow[k]))),
            .. new[] { "push_other", "queue_run", "git_programs", "own_rules" }.Where(deny.ContainsKey).Select(k => new WorkRuleGroup(k, true, Plain(deny[k]))),
        ];
    }

    private static string AllowKey(string rule)
    {
        var c = Command(rule);
        return c.StartsWith("mcp__", StringComparison.Ordinal) ? "board"
            : c.StartsWith("git ", StringComparison.Ordinal) ? "git"
            : c.Contains("gate-lock", StringComparison.Ordinal) ? "queue"
            : c is "npm ci" || c.StartsWith("npm ci ", StringComparison.Ordinal) || c.StartsWith("npm install", StringComparison.Ordinal) || c.StartsWith("dotnet restore", StringComparison.Ordinal) ? "packages"
            : !rule.Contains('(', StringComparison.Ordinal) || c.StartsWith("mkdir", StringComparison.Ordinal) || c.StartsWith("ls", StringComparison.Ordinal)
              || c.StartsWith("New-Item", StringComparison.Ordinal) || c.StartsWith("Get-ChildItem", StringComparison.Ordinal) ? "files"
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
            .. rules.Select(Command)
                .Select(c => c.Replace($"C:/Users/{user}/", "~/", StringComparison.Ordinal).Replace($"/c/Users/{user}/", "~/", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal).Take(MaxCommands).Select(c => c.Length <= MaxLength ? c : c[..MaxLength]),
        ];
    }
}
