using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>CB-2493: the command list, the project's own commands in it, and the yes that counts for one exact list.</summary>
public sealed class WorkRulesTests
{
    [Theory]
    [InlineData("npm ci")]
    [InlineData("bash .github/scripts/card-gate.sh *")]
    [InlineData("dotnet format --verify-no-changes")]
    [InlineData("node tools/check.mjs")]
    public void A_plain_command_can_be_on_the_list(string command) => ProjectCommands.Refusal(command).ShouldBeNull();

    [Theory]
    [InlineData("")]
    [InlineData("npm")]
    [InlineData("*")]
    [InlineData("npm *")]
    [InlineData("npm ci; whoami")]
    [InlineData("npm ci && whoami")]
    [InlineData("npm ci | tee x")]
    [InlineData("npm ci > x")]
    [InlineData("npm $(whoami)")]
    [InlineData("npm `whoami`")]
    [InlineData("npm ci\nwhoami")]
    [InlineData("npm ru* build")]
    [InlineData("npm run:*")]
    [InlineData("npm  ci")]
    [InlineData("git push origin main")]
    [InlineData("git status")]
    [InlineData("git.exe push")]
    [InlineData("FOO=1 npm ci")]
    [InlineData("/usr/bin/git push")]
    [InlineData("bash -c whoami")]
    [InlineData("bash ../other/run.sh")]
    [InlineData("bash /tmp/run.sh")]
    [InlineData("bash ~/gate-lock-main.sh run x")]
    [InlineData("bash tools/gate-lock.sh run")]
    [InlineData("node -e 1")]
    [InlineData("python -c 1")]
    [InlineData("pwsh -File x.ps1")]
    [InlineData("env npm ci")]
    [InlineData("npm ci) Bash(rm")]
    [InlineData("npm exec *")]
    [InlineData("npm x *")]
    [InlineData("npm init something")]
    [InlineData("npm create something")]
    [InlineData("pnpm create something")]
    [InlineData("yarn create something")]
    [InlineData("go run example.com/x@latest")]
    [InlineData("npm --yes exec *")]
    [InlineData("pnpm dlx *")]
    [InlineData("py -c *")]
    [InlineData("perl -e *")]
    [InlineData("busybox sh *")]
    [InlineData("dotnet exec *")]
    [InlineData("node --eval *")]
    public void Anything_else_is_left_out(string command) => ProjectCommands.Refusal(command).ShouldNotBeNull();

    [Fact]
    public void The_fingerprint_stands_for_the_allowed_commands_and_the_refusals()
    {
        // A client with fewer refusals must not keep an old yes: every rule of both lists is in it.
        string[] commands = ["npm ci"];
        var text = string.Join("\n", WorkRules.Allow(commands).Concat(HeadlessPermissions.OwnBranchPush("<agent>")))
                   + "\n--\n" + string.Join("\n", HeadlessPermissions.AllDenies());
        WorkRules.Fingerprint(commands).ShouldBe(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))));
    }

    [Fact]
    public void A_bad_entry_is_left_out_and_said_and_the_good_ones_stay()
    {
        var said = new List<string>();
        ProjectCommands.Parse("""{"version":1,"commands":["npm ci","git push origin main",7,"npm ci"]}""", said.Add).ShouldBe(["npm ci"]);
        said.Count.ShouldBe(2);
        ProjectCommands.Parse("""{"version":2,"commands":["npm ci"]}""").ShouldBeEmpty();
        ProjectCommands.Parse("""["npm ci"]""").ShouldBeEmpty();
        ProjectCommands.Parse("not json").ShouldBeEmpty();
        ProjectCommands.ParseTrial("not json", []).ShouldBeNull();
    }

    [Theory]
    [InlineData("bash scripts/test.sh --show", true)]
    [InlineData("bash scripts/test.sh *", false)]
    [InlineData("bash scripts/other.sh --show", false)] // no command of the list covers it
    [InlineData("npm ci", false)] // on the list, but no script
    [InlineData("bash scripts/test.sh && whoami", false)]
    [InlineData("git push origin main", false)]
    public void The_check_tries_only_a_script_the_list_covers(string check, bool tried)
    {
        string[] commands = ["bash scripts/test.sh *", "npm ci"];
        var said = new List<string>();
        var text = System.Text.Json.JsonSerializer.Serialize(new { version = 1, commands, check });
        ProjectCommands.ParseTrial(text, commands, said.Add).ShouldBe(tried ? check : null);
        said.Count.ShouldBe(tried ? 0 : 1);
        ProjectCommands.Parse(text).ShouldBe(commands, "the check's command is no part of the list that is allowed");
    }

    [Fact]
    public void The_fingerprint_names_the_exact_list()
    {
        WorkRules.Fingerprint(["npm ci"]).ShouldBe(WorkRules.Fingerprint(["npm ci"]));
        WorkRules.Fingerprint(["npm ci"]).ShouldNotBe(WorkRules.Fingerprint([]));
        WorkRules.Fingerprint(["npm ci"]).ShouldNotBe(WorkRules.Fingerprint(["npm ci", "npm audit fix"]));
        HeadlessPermissions.ListHash().ShouldBe(WorkRules.Fingerprint([]));
    }

    [Fact]
    public void A_wider_list_needs_a_new_yes_and_until_then_only_the_allowed_list_is_written()
    {
        var cfg = new ClientConfig { WorkRulesFingerprint = WorkRules.Fingerprint(["npm ci"]), WorkRulesCommands = ["npm ci"] };
        WorkRules.IsApproved(cfg, ["npm ci"]).ShouldBeTrue();
        WorkRules.IsApproved(cfg, ["npm ci", "npm audit fix"]).ShouldBeFalse();
        var rules = WorkRules.IfApproved(cfg).ShouldNotBeNull();
        rules.ShouldContain("Bash(npm ci)");
        rules.ShouldNotContain("Bash(npm audit fix)");
    }

    [Fact]
    public void Commands_added_to_the_settings_file_without_a_yes_give_no_rules()
    {
        var cfg = new ClientConfig { WorkRulesFingerprint = WorkRules.Fingerprint(["npm ci"]), WorkRulesCommands = ["npm ci", "npm audit fix"] };
        WorkRules.IfApproved(cfg).ShouldBeNull();
    }

    [Fact]
    public void A_yes_for_one_project_is_not_a_yes_for_another()
    {
        var machine = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test", Project = "ONE",
            Projects = [new EnrolmentConfig { Server = "https://board.test", Project = "TWO" }, new EnrolmentConfig { Server = "https://board.test", Project = "THREE" }],
        });
        var two = machine.ForEnrolment(machine.Current.Projects[0].Key);
        var three = machine.ForEnrolment(machine.Current.Projects[1].Key);

        two.Update(c =>
        {
            c.WorkRulesFingerprint = WorkRules.Fingerprint([]);
            c.WorkRulesCommands = [];
        });

        WorkRules.IfApproved(two.Current).ShouldNotBeNull();
        WorkRules.IfApproved(three.Current).ShouldBeNull();
        WorkRules.IfApproved(machine.Current).ShouldBeNull();
    }

    [Fact]
    public void The_groups_name_every_rule_once_and_show_no_user_name()
    {
        var groups = WorkRules.Groups(["npm ci", "bash .github/scripts/card-gate.sh *"]);
        groups.Select(g => g.Key).ShouldBe(["files", "board", "git", "build", "packages", "queue", "push", "push_other", "queue_run", "git_programs", "own_rules"]);
        groups.Where(g => g.Refused).Select(g => g.Key).ShouldBe(["push_other", "queue_run", "git_programs", "own_rules"]);
        groups.Single(g => g.Key == "packages").Commands.ShouldBe(["npm ci"]);
        groups.Single(g => g.Key == "build").Commands.ShouldContain("bash .github/scripts/card-gate.sh *");
        groups.Single(g => g.Key == "push").Commands.ShouldBe(["git push origin agent/<agent>-*"]);
        groups.SelectMany(g => g.Commands).ShouldNotContain(c => c.Contains($"Users/{Environment.UserName}/", StringComparison.Ordinal));
        groups.ShouldAllBe(g => g.Commands.Count > 0 && g.Commands.Count <= 60 && g.Commands.All(c => c.Length <= 200));
    }

    [Fact]
    public void An_agent_may_not_change_its_own_rules()
    {
        HeadlessPermissions.AllDenies().ShouldContain("Edit(/.claude/settings.json)");
        HeadlessPermissions.AllDenies().ShouldContain("Edit(/.claude/settings.local.json*)", "the copies the yes keeps too");
        HeadlessPermissions.Permits(McpConfigWriter.ClaudeAllowedTools, HeadlessPermissions.AllDenies(), "PowerShell", "New-Item -Force .claude/settings.local.json -Value x").ShouldBeFalse();
        HeadlessPermissions.Permits(McpConfigWriter.ClaudeAllowedTools, HeadlessPermissions.AllDenies(), "PowerShell", "New-Item notes.txt").ShouldBeFalse("New-Item writes anywhere, so it is not on the list");
        // The refusal names those two files only: an edit elsewhere still goes through.
        HeadlessPermissions.Permits(McpConfigWriter.ClaudeAllowedTools, HeadlessPermissions.AllDenies(), "Edit", "").ShouldBeTrue();
    }

    [Fact]
    public void A_replaced_project_command_goes_and_a_hand_written_rule_stays()
    {
        var before = HeadlessPermissions.Merge("""{"permissions":{"allow":["Bash(make all)"],"deny":["Bash(make clean)"]}}""", WorkRules.Allow(["npm ci"]), HeadlessPermissions.AllDenies());
        var after = HeadlessPermissions.Merge(before, WorkRules.Allow(["npm audit fix"]), HeadlessPermissions.AllDenies(), [.. ProjectCommands.Rules(["npm ci"])]);
        after.ShouldNotContain("Bash(npm ci)");
        after.ShouldContain("Bash(npm audit fix)");
        after.ShouldContain("Bash(make all)");
        after.ShouldContain("Bash(make clean)");
    }
}
