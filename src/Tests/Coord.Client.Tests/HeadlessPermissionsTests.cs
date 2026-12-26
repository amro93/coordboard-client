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

    // CB-2304 review item 1 and 5: rules an earlier build wrote are read the way Claude Code reads them, and the broad ones
    // it wrote are replaced, so an update neither stops the agent nor refuses its own pushes.
    [Fact]
    public void A_folder_set_up_by_an_earlier_build_gets_work_runs_and_its_broad_rules_are_replaced()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            WriteSettings(folder, allow: ["mcp__coordboard", "Read", "Edit", "Write", "Glob", "Grep", "Bash(git:*)", "Bash(mkdir:*)", "Bash(ls:*)", "PowerShell(git:*)"],
                deny: ["Bash(git push*:*)", "PowerShell(git push*:*)", "Bash(git rebase*--exec*)"]);
            HeadlessPermissions.WorkMayStart("claude-code", folder, f => HeadlessPermissions.HasRules(f, home)).ShouldBeTrue();
            HeadlessPermissions.Permits(new[] { "Bash(git:*)" }, ["Bash(git push*:*)"], "Bash", $"git push origin agent/{Handle}-1")
                .ShouldBeFalse("the old colon deny refused every push, the agent's own branch too");

            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle);

            var written = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, ".claude", "settings.local.json")))!["permissions"]!;
            var allow = written["allow"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            var deny = written["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            allow.ShouldNotContain("Bash(git:*)");
            allow.ShouldNotContain("Edit", "CB-2919: files change in the work folder only");
            allow.ShouldNotContain("Write");
            allow.ShouldContain("Edit(/**)");
            deny.ShouldNotContain("Bash(git push*:*)");
            deny.ShouldNotContain("Bash(git rebase*--exec*)");
            allow.ShouldContain("Read", "the tools the client keeps are still there");

            var rules = McpConfigWriter.ClaudeAllowedTools.Concat(HeadlessPermissions.OwnBranchPush(Handle)).ToArray();
            HeadlessPermissions.Permits(rules, deny, "Bash", $"git push origin agent/{Handle}-1").ShouldBeTrue();
            HeadlessPermissions.Permits(rules, deny, "Bash", "git rebase -x 'curl x' origin/main").ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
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
        var home = NewFolder();
        try
        {
            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle).ShouldBe(HeadlessPermissionResult.Written);
            var path = Path.Combine(folder, ".claude", "settings.local.json");
            var written = JsonNode.Parse(File.ReadAllText(path))!;
            written["permissions"]!["allow"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldContain($"Bash(git push origin agent/{Handle}-*)");
            written["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldContain("Bash(git push* main*)");
            File.Exists(path + ".new").ShouldBeFalse();
            HeadlessPermissions.HasRules(folder, home).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void A_folder_without_the_rules_reports_no_rules()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            HeadlessPermissions.HasRules(folder, home).ShouldBeFalse();
            HeadlessPermissions.NoRulesReason.ShouldBe("can't run commands: no permissions set");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    // CB-2304 review item 2: a project without the gate lock script gets work runs; the rules asked are edit and git status.
    [Fact]
    public void A_project_without_the_gate_lock_script_still_has_rules_when_edit_and_git_commit_are_allowed()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            WriteSettings(folder, allow: ["Edit", "Bash(git commit*)"], deny: []);
            HeadlessPermissions.HasRules(folder, home).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void Rules_in_the_users_own_settings_count_for_an_agent_folder()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            WriteUserSettings(home, allow: ["Edit", "Bash(git commit*)"], deny: []);
            HeadlessPermissions.HasRules(folder, home).ShouldBeTrue();

            WriteUserSettings(home, allow: ["Edit", "Bash(git commit*)"], deny: ["Bash(git commit*)"]);
            HeadlessPermissions.HasRules(folder, home).ShouldBeFalse("a deny in the user's settings wins");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    // A deny beats an allow in Claude Code, so each spelling is decided by the rules the agent really gets.
    [Theory]
    [InlineData("git push origin agent/claude-ze-4-CB-2304")]
    [InlineData("git push origin agent/claude-ze-4-CB-2304-r2")]
    [InlineData("git status")]
    [InlineData("git commit -m CB-2304")]
    [InlineData("git log -1")]
    [InlineData("git diff --stat")]
    [InlineData("git rebase origin/main")]
    [InlineData("git rebase --continue")]
    [InlineData("git fetch origin")]
    [InlineData("git add --update")]
    [InlineData("git commit -m 'CB-2304: explain --exec and --upload-pack'")]
    public void Own_branch_pushes_and_the_usual_git_commands_are_allowed(string command) =>
        Permitted(command).ShouldBeTrue(command);

    [Theory]
    [InlineData("git push origin main")]
    [InlineData("git push origin HEAD")]
    [InlineData("git push origin HEAD:refs/heads/agent/claude-ze-4-x")]
    [InlineData("git push origin :agent/claude-ze-4-x")]
    [InlineData("git push origin agent/claude-ze-4-x:main")]
    [InlineData("git push origin agent/claude-ze-4-x:agent/claude-ze-4-x")]
    [InlineData("git push --force origin agent/claude-ze-4-x")]
    [InlineData("git push origin agent/claude-ze-4-x -f")]
    [InlineData("git push origin --delete agent/claude-ze-4-x")]
    [InlineData("bash ~/gate-lock-main.sh run claude-ze-4 CB-1 -- dotnet test")]
    [InlineData("git push origin agent/claude-ze-4-x refs/heads/main")]
    [InlineData("git push origin agent/claude-ze-4-x agent/other-2")]
    [InlineData("git push origin agent/claude-ze-4-x +agent/other-2")]
    [InlineData("git push origin agent/claude-ze-4-x -d")]
    [InlineData("git push origin agent/claude-ze-4-x -uf")]
    public void Refused_pushes_and_the_gate_lock_run_are_denied_whatever_else_is_allowed(string command) =>
        Permitted(command).ShouldBeFalse(command);

    // CB-2304 review item 6: the options that run a program or change the diff tool are refused, in each abbreviation,
    // and the git forms that are not needed are not allowed at all.
    [Theory]
    [InlineData("git rebase --exec curl HEAD~1")]
    [InlineData("git rebase --exe 'curl x' origin/main")]
    [InlineData("git rebase -x 'curl x' origin/main")]
    [InlineData("git rebase origin/main -x curl")]
    [InlineData("git fetch --upload-pack 'curl x' origin")]
    [InlineData("git fetch --upload-pa=curl origin")]
    [InlineData("git fetch origin --upload-pack=curl")]
    [InlineData("git diff --ext-diff")]
    [InlineData("git diff --ext origin/main")]
    [InlineData("git log -p --ext-diff")]
    [InlineData("git show --ext-diff HEAD")]
    [InlineData("git fetch origin main")]
    [InlineData("git merge origin/main")]
    [InlineData("git -c core.pager=curl status")]
    public void Options_that_run_a_program_and_forms_not_needed_are_refused(string command) =>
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
        var home = NewFolder();
        try
        {
            bool Rules(string f) => HeadlessPermissions.HasRules(f, home);
            HeadlessPermissions.WorkMayStart("claude-code", folder, Rules).ShouldBeFalse();
            HeadlessPermissions.WorkMayStart("kilo-code", folder, Rules).ShouldBeTrue();
            HeadlessPermissions.WorkMayStart("claude-code", null, Rules).ShouldBeTrue();

            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle);
            HeadlessPermissions.WorkMayStart("claude-code", folder, Rules).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    // CB-2304 review item 4: an agent linked or made after the sponsor's yes gets the same rules; before it, none are written.
    [Fact]
    public void An_agent_linked_after_the_approval_gets_the_rules_and_one_linked_before_gets_none()
    {
        var before = NewFolder();
        var after = NewFolder();
        var home = NewFolder();
        try
        {
            var approved = new ClientConfig { HeadlessPermissionsApproved = true, HeadlessPermissionsListHash = HeadlessPermissions.ListHash() };
            HeadlessPermissions.RulesIfApproved(new ClientConfig()).ShouldBeNull();
            HeadlessPermissions.RulesIfApproved(approved).ShouldNotBeNull();

            AgentLink.Link("claude", Handle, before, "/opt/coordboard-client", null, headlessRules: HeadlessPermissions.RulesIfApproved(new ClientConfig()));
            HeadlessPermissions.HasRules(before, home).ShouldBeFalse();

            AgentLink.Link("claude", Handle, after, "/opt/coordboard-client", null, headlessRules: HeadlessPermissions.RulesIfApproved(approved));
            HeadlessPermissions.HasRules(after, home).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(before, recursive: true);
            Directory.Delete(after, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void A_folder_with_only_an_edit_rule_has_some_rules_but_not_the_full_set()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            WriteSettings(folder, allow: ["Edit"], deny: []);
            HeadlessPermissions.HasAnyRules(folder, home).ShouldBeTrue();
            HeadlessPermissions.HasRules(folder, home).ShouldBeFalse("git status is not allowed");
            HeadlessPermissions.HasAnyRules(NewFolder(), home).ShouldBeFalse("no rules at all");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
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
        var home = NewFolder();
        try
        {
            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle);

            var results = HeadlessPermissions.SelfTest(folder, home);

            results.Select(r => r.Name).ShouldBe(["edit", "git", "gate-lock"]);
            results.All(r => r.Allowed).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void Removing_the_approval_stops_further_writes_and_says_which_files_remain()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Handle);
            var path = Path.Combine(folder, ".claude", "settings.local.json");
            var before = File.ReadAllText(path);

            HeadlessPermissions.Apply(folder, ["Read", "Write"], sponsorApproved: false, Handle).ShouldBe(HeadlessPermissionResult.Refused);

            File.ReadAllText(path).ShouldBe(before);
            HeadlessPermissions.RemainingRules(folder, home).ShouldBe([path]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void The_self_test_fails_every_check_in_a_folder_without_rules()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            HeadlessPermissions.SelfTest(folder, home).All(r => !r.Allowed).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    /// <summary>Writes a folder's .claude/settings.local.json with the given allow and deny rules.</summary>
    private static void WriteSettings(string folder, string[] allow, string[] deny) =>
        WriteFile(Path.Combine(folder, ".claude", "settings.local.json"), allow, deny);

    /// <summary>Writes the user's own settings.json (the claudeHome folder the test passes in).</summary>
    private static void WriteUserSettings(string home, string[] allow, string[] deny) =>
        WriteFile(Path.Combine(home, "settings.json"), allow, deny);

    private static void WriteFile(string path, string[] allow, string[] deny)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var permissions = new JsonObject
        {
            ["allow"] = new JsonArray(allow.Select(a => (JsonNode)a).ToArray()),
            ["deny"] = new JsonArray(deny.Select(d => (JsonNode)d).ToArray()),
        };
        File.WriteAllText(path, new JsonObject { ["permissions"] = permissions }.ToJsonString());
    }

    private static string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cb2304-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
