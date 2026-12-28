using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2304 (review round 2): a Claude agent that may work today (<see cref="ClaudeWorkCheck"/>, CB-2497, says so) still gets its
/// work runs after the update, whichever place its rules are in: a worktree's main checkout, the user's permission mode, or the
/// start options. An agent whose rules refuse an edit or a git commit gets no work, and the report and the doctor say why.
/// </summary>
public sealed class HeadlessWorkRulesTests : IDisposable
{
    private const string Agent = "claude-xu-2";
    private readonly string _root = Directory.CreateTempSubdirectory("cb2304-rules-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static void Settings(string claudeFolder, string file, object permissions)
    {
        Directory.CreateDirectory(claudeFolder);
        File.WriteAllText(Path.Combine(claudeFolder, file), JsonSerializer.Serialize(new { permissions }));
    }

    private static readonly string[] Works = ["Edit", "Write", "Bash(git *)"];

    [Fact]
    public async Task A_git_worktree_whose_rules_are_in_the_main_checkout_still_gets_work()
    {
        var main = Folder("main");
        var gitDir = Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "wt")).FullName;
        File.WriteAllText(Path.Combine(gitDir, "commondir"), "../..\n");
        var worktree = Folder("wt");
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: " + gitDir.Replace('\\', '/') + "\n");
        Settings(Path.Combine(main, ".claude"), "settings.local.json", new { allow = Works });
        await StillGetsWork(worktree, []);
    }

    [Fact]
    public async Task An_agent_whose_user_settings_need_no_questions_still_gets_work()
    {
        Settings(Path.Combine(_root, "home", ".claude"), "settings.json", new { defaultMode = "bypassPermissions" });
        // CB-3615: the board keeps such an agent going where the project allows bypass mode; the file alone does nothing.
        await StillGetsWork(Folder("work"), [], startMode: "bypass");
    }

    [Fact]
    public async Task An_agent_whose_start_options_allow_its_tools_still_gets_work() =>
        await StillGetsWork(Folder("work"), ["--allowedTools", "mcp__coordboard Edit Write Bash(git *)"]);

    [Fact]
    public async Task An_agent_with_only_an_edit_rule_gets_no_work_and_the_reason_is_given()
    {
        var folder = Folder("work");
        Settings(Path.Combine(folder, ".claude"), "settings.local.json", new { allow = new[] { "Edit" } });
        var home = Path.Combine(Folder("home"), ".claude");

        // The hold, the report and the doctor all read this one answer.
        var (allowed, reason) = HeadlessPermissions.Assess(folder, [], home);
        allowed.ShouldBeFalse("git commit has no rule");
        reason.ShouldNotBeNull();
        reason!.ShouldContain("git commit");

        using var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = folder, App = "claude-code", AutoClaim = true });
        h.AddAgent(Agent, app: "claude-code");
        h.Host.CommandRulesCheck = (f, args, mode) => HeadlessPermissions.Assess(f, args, home, mode).Allowed;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "BIM-1", 1, 2));

        await h.Host.WakeAsync(Agent, "test");

        h.Api.ClaimCalls.ShouldBeEmpty("an agent the rules refuse gets no card");
    }

    [Fact]
    public void An_edit_and_a_git_commit_rule_are_enough_and_git_status_needs_no_rule()
    {
        var folder = Folder("work");
        Settings(Path.Combine(folder, ".claude"), "settings.local.json", new { allow = new[] { "Edit", "Bash(git commit*)" } });
        HeadlessPermissions.Assess(folder, [], Path.Combine(Folder("home"), ".claude")).Allowed.ShouldBeTrue();
    }

    [Fact]
    public void Auto_mode_in_the_user_settings_commits_without_any_rule()
    {
        Settings(Path.Combine(_root, "home", ".claude"), "settings.json", new { defaultMode = "auto" });
        HeadlessPermissions.Assess(Folder("work"), [], Path.Combine(_root, "home", ".claude")).Allowed.ShouldBeTrue();
    }

    [Fact]
    public void An_acp_bypass_mode_needs_no_rules_and_a_deny_for_edits_refuses_in_bypass_mode_too()
    {
        var home = Path.Combine(Folder("home"), ".claude");
        HeadlessPermissions.Assess(Folder("work"), [], home, acpMode: "bypassPermissions").Allowed.ShouldBeTrue();

        var folder = Folder("denied");
        Settings(Path.Combine(folder, ".claude"), "settings.local.json", new { allow = new[] { "Edit" }, deny = new[] { "Edit" } });
        Settings(home, "settings.json", new { defaultMode = "bypassPermissions" });
        HeadlessPermissions.Assess(folder, [], home).Allowed.ShouldBeFalse("a deny for edits refuses first, in every mode");
    }

    private async Task StillGetsWork(string folder, string[] args, string? startMode = null)
    {
        var home = Folder("home");
        new ClaudeWorkCheck(home).Check(Agent, folder, args).CanWork.ShouldBe(true, "today's check says this agent can work");

        using var h = new HostHarness(cfg =>
        {
            cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = folder, App = "claude-code", AutoClaim = true };
            if (args.Length > 0) cfg.Adapters["claude-code"] = new AdapterConfig { Command = "claude", FreshArgs = [.. args], ResumeArgs = [.. args], PromptVia = "stdin", Parser = "claude-stream-json" };
        });
        h.AddAgent(Agent, app: "claude-code");
        h.Host.Find(Agent)!.StartMode = startMode;
        h.Host.CommandRulesCheck = (f, a, mode) => HeadlessPermissions.Assess(f, a, Path.Combine(home, ".claude"), mode).Allowed;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "BIM-1", 1, 2));

        await h.Host.WakeAsync(Agent, "test");

        h.Api.ClaimCalls.ShouldHaveSingleItem("the agent works today, so the update must not take its work away");
    }
}
