using System.Text.Json.Nodes;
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
    [InlineData("git push origin agent/claude-ze-4-x refs/heads/main")]
    [InlineData("git push origin agent/claude-ze-4-x agent/other-2")]
    [InlineData("git push origin agent/claude-ze-4-x +agent/other-2")]
    [InlineData("git push origin agent/claude-ze-4-x -d")]
    [InlineData("git push origin agent/claude-ze-4-x -uf")]
    [InlineData("git rebase --exec curl HEAD~1")]
    [InlineData("git fetch --upload-pack 'curl x' origin")]
    [InlineData("git diff --ext-diff")]
    public void Refused_pushes_and_the_gate_lock_run_are_denied_whatever_else_is_allowed(string command) =>
        Permitted(command).ShouldBeFalse(command);

    [Theory]
    [InlineData("git push origin agent/claude-bell-CB-2547")]
    [InlineData("git push")]
    [InlineData("git push --all origin")]
    [InlineData("git push upstream agent/claude-ze-4-x")]
    public void Pushes_to_another_agent_or_without_a_branch_are_refused_because_nothing_allows_them(string command) =>
        Permitted(command).ShouldBeFalse(command);

    [Fact]
    public void Every_spelling_of_the_gate_lock_status_is_allowed_and_its_run_refused()
    {
        var allow = McpConfigWriter.ClaudeAllowedTools;
        var deny = HeadlessPermissions.AllDenies();
        foreach (var spelling in HeadlessPermissions.GateLockSpellings(Environment.UserName))
        {
            HeadlessPermissions.Permits(allow, deny, "Bash", spelling + " status").ShouldBeTrue(spelling);
            HeadlessPermissions.Permits(allow, deny, "Bash", spelling + " run claude-ze-4 CB-1 -- dotnet test").ShouldBeFalse(spelling);
        }
    }

    [Theory]
    [InlineData("dotnet build src/FSH.Starter.slnx")]
    [InlineData("dotnet test src/Tests/Coord.Tests --filter Delivery")]
    [InlineData("npm test")]
    public void The_project_build_and_test_commands_are_allowed(string command) =>
        HeadlessPermissions.Permits(McpConfigWriter.ClaudeAllowedTools, HeadlessPermissions.AllDenies(), "Bash", command).ShouldBeTrue(command);

    [Fact]
    public void A_claude_agent_without_rules_gets_no_work_run_and_other_apps_are_not_held_back()
    {
        var folder = NewFolder();
        try
        {
            HeadlessPermissions.WorkMayStart("claude-code", folder).ShouldBeFalse();
            HeadlessPermissions.WorkMayStart("kilo-code", folder).ShouldBeTrue();
            HeadlessPermissions.WorkMayStart("claude-code", null).ShouldBeTrue();

            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle);
            HeadlessPermissions.WorkMayStart("claude-code", folder).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool Permitted(string command) =>
        HeadlessPermissions.Permits(Allow, HeadlessPermissions.DenyRules, "Bash", command);

    [Theory]
    [InlineData("bash ~/gate-lock-main.sh wait claude-ze-4 CB-2304")]
    [InlineData("bash ~/gate-lock-main.sh release")]
    [InlineData("bash ~/gate-lock-main.sh status")]
    public void The_gate_lock_wait_release_and_status_are_allowed(string command) =>
        Permitted(command).ShouldBeTrue(command);

    [Fact]
    public void The_self_test_passes_one_edit_one_git_command_and_one_gate_call_after_the_approval()
    {
        var folder = NewFolder();
        try
        {
            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle);

            var results = HeadlessPermissions.SelfTest(folder);

            results.Select(r => r.Name).ShouldBe(["edit", "git", "gate-lock"]);
            results.All(r => r.Allowed).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Removing_the_approval_stops_further_writes_and_says_which_files_remain()
    {
        var folder = NewFolder();
        try
        {
            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle);
            var path = Path.Combine(folder, ".claude", "settings.local.json");
            var before = File.ReadAllText(path);

            HeadlessPermissions.Apply(folder, ["Read", "Write"], sponsorApproved: false, Handle).ShouldBe(HeadlessPermissionResult.Refused);

            File.ReadAllText(path).ShouldBe(before);
            HeadlessPermissions.RemainingRules(folder).ShouldBe([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_self_test_fails_every_check_in_a_folder_without_rules()
    {
        var folder = NewFolder();
        try
        {
            HeadlessPermissions.SelfTest(folder).All(r => !r.Allowed).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cb2304-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
