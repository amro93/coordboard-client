using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>CB-2304: a headless Claude agent gets its command rules only after the sponsor's one approval, and its pushes are its own branches only.</summary>
public sealed class HeadlessPermissionsTests
{
    private const string Handle = "claude-ze-4";

    /// <summary>The rules an agent with the approval holds: the builder's tools plus its own branch push.</summary>
    private static readonly string[] Allow = [.. McpConfigWriter.ClaudeAllowedTools, .. HeadlessPermissions.OwnBranchPush(Handle)];

    [Fact]
    public void Merge_keeps_other_rules_and_adds_the_refusals()
    {
        var merged = JsonNode.Parse(HeadlessPermissions.Merge(
            """{"model":"opus","permissions":{"allow":["Bash(npm:*)"],"deny":["mcp__board"]}}""",
            ["Read", "Bash(git status*)"],
            HeadlessPermissions.DenyRules))!;

        merged["model"]!.GetValue<string>().ShouldBe("opus");
        merged["permissions"]!["allow"]!.AsArray().Select(n => n!.GetValue<string>())
            .ShouldBe(["Bash(npm:*)", "Read", "Bash(git status*)"]);
        merged["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>())
            .ShouldBe(new[] { "mcp__board" }.Concat(HeadlessPermissions.DenyRules));
    }

    [Fact]
    public void Merge_is_idempotent()
    {
        var once = HeadlessPermissions.Merge(null, ["Read"], HeadlessPermissions.DenyRules);
        HeadlessPermissions.Merge(once, ["Read"], HeadlessPermissions.DenyRules).ShouldBe(once);
    }

    [Fact]
    public void The_approval_is_off_by_default_and_survives_a_copy_of_the_config()
    {
        new ClientConfig().HeadlessPermissionsApproved.ShouldBeFalse();
        new ClientConfig { HeadlessPermissionsApproved = true }.Clone().HeadlessPermissionsApproved.ShouldBeTrue();
    }

    [Fact]
    public void Apply_without_the_sponsor_approval_writes_nothing()
    {
        var folder = NewFolder();
        try
        {
            HeadlessPermissions.Apply(folder, ["Read"], sponsorApproved: false, Handle).ShouldBe(HeadlessPermissionResult.Refused);
            File.Exists(Path.Combine(folder, ".claude", "settings.local.json")).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Apply_with_the_approval_writes_the_rules_and_leaves_no_half_file()
    {
        var folder = NewFolder();
        try
        {
            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle).ShouldBe(HeadlessPermissionResult.Written);
            var path = Path.Combine(folder, ".claude", "settings.local.json");
            var written = JsonNode.Parse(File.ReadAllText(path))!;
            written["permissions"]!["allow"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldContain($"Bash(git push origin agent/{Handle}-*)");
            written["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldContain("Bash(git push* main*)");
            File.Exists(path + ".new").ShouldBeFalse();
            HeadlessPermissions.HasRules(folder).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_folder_without_the_rules_reports_no_rules()
    {
        var folder = NewFolder();
        try
        {
            HeadlessPermissions.HasRules(folder).ShouldBeFalse();
            HeadlessPermissions.NoRulesReason.ShouldBe("can't run commands: no permissions set");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // A deny beats an allow in Claude Code, so each spelling is decided by the rules the agent really gets.
    [Theory]
    [InlineData("git push origin agent/claude-ze-4-CB-2304")]
    [InlineData("git push origin agent/claude-ze-4-CB-2304-r2")]
    [InlineData("git status")]
    [InlineData("git commit -m CB-2304")]
    public void Own_branch_pushes_and_the_usual_git_commands_are_allowed(string command) =>
        Permitted(command).ShouldBeTrue(command);

    [Theory]
    [InlineData("git push origin main")]
    [InlineData("git push origin HEAD")]
    [InlineData("git push origin HEAD:refs/heads/agent/claude-ze-4-x")]
    [InlineData("git push origin :agent/claude-ze-4-x")]
    [InlineData("git push origin agent/claude-ze-4-x:main")]
    [InlineData("git push --force origin agent/claude-ze-4-x")]
    [InlineData("git push origin agent/claude-ze-4-x -f")]
    [InlineData("git push origin --delete agent/claude-ze-4-x")]
    [InlineData("bash ~/gate-lock-main.sh run claude-ze-4 CB-1 -- dotnet test")]
    public void Refused_pushes_and_the_gate_lock_run_are_denied_whatever_else_is_allowed(string command) =>
        Permitted(command).ShouldBeFalse(command);

    [Theory]
    [InlineData("git push origin agent/claude-bell-CB-2547")]
    [InlineData("git push")]
    [InlineData("git push --all origin")]
    [InlineData("git push upstream agent/claude-ze-4-x")]
    public void Pushes_to_another_agent_or_without_a_branch_are_refused_because_nothing_allows_them(string command) =>
        Permitted(command).ShouldBeFalse(command);

    private static bool Permitted(string command)
    {
        var deny = HeadlessPermissions.DenyRules;
        return !deny.Any(r => Matches(r, command)) && Allow.Any(r => Matches(r, command));
    }

    /// <summary>A Bash rule's glob over the command; PowerShell rules are checked the same way in their own tests.</summary>
    private static bool Matches(string rule, string command)
    {
        if (!rule.StartsWith("Bash(", StringComparison.Ordinal)) return false;
        var pattern = rule["Bash(".Length..^1];
        return Regex.IsMatch(command, "^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$");
    }

    private static string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cb2304-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
