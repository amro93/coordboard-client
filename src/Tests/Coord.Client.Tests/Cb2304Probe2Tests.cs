using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2304 review, never to be merged as a branch: three Claude agents that may work (<see cref="ClaudeWorkCheck"/>, CB-2497,
/// says so) must still get their work runs after the update.
/// </summary>
public sealed class Cb2304Probe2Tests : IDisposable
{
    private const string Agent = "claude-xu-2";
    private readonly string _root = Directory.CreateTempSubdirectory("cb2304-probe2-").FullName;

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
        await StillGetsWork(Folder("work"), []);
    }

    [Fact]
    public async Task An_agent_whose_start_options_allow_its_tools_still_gets_work() =>
        await StillGetsWork(Folder("work"), ["--allowedTools", "mcp__coordboard Edit Write Bash(git *)"]);

    private async Task StillGetsWork(string folder, string[] args)
    {
        var home = Folder("home");
        new ClaudeWorkCheck(home).Check(Agent, folder, args).CanWork.ShouldBe(true, "today's check says this agent can work");

        using var h = new HostHarness(cfg =>
        {
            cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = folder, App = "claude-code", AutoClaim = true };
            if (args.Length > 0) cfg.Adapters["claude-code"] = new AdapterConfig { Command = "claude", FreshArgs = [.. args], ResumeArgs = [.. args], PromptVia = "stdin", Parser = "claude-stream-json" };
        });
        h.AddAgent(Agent, app: "claude-code");
        h.Host.CommandRulesCheck = f => HeadlessPermissions.HasRules(f, Path.Combine(home, ".claude"));
        h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "BIM-1", 1, 2));

        await h.Host.WakeAsync(Agent, "test");

        h.Api.ClaimCalls.ShouldHaveSingleItem("the agent works today, so the update must not take its work away");
    }
}
