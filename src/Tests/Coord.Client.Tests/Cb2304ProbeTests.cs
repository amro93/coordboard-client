using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2304 review probe, never merged.</summary>
public sealed class Cb2304ProbeTests
{
    private static string Folder(params string[] allow)
    {
        var dir = Directory.CreateTempSubdirectory("cb2304p-").FullName;
        Directory.CreateDirectory(Path.Combine(dir, ".claude"));
        File.WriteAllText(Path.Combine(dir, ".claude", "settings.local.json"), JsonSerializer.Serialize(new { permissions = new { allow } }));
        return dir;
    }

    [Fact]
    public void An_agent_set_up_by_client_1_1_still_gets_work_runs_after_the_update() =>
        HeadlessPermissions.WorkMayStart("claude-code", Folder("mcp__coordboard", "Read", "Edit", "Write", "Glob", "Grep",
            "Bash(git:*)", "Bash(mkdir:*)", "Bash(ls:*)", "PowerShell(git:*)")).ShouldBeTrue();

    [Fact]
    public void An_agent_in_a_project_without_a_gate_lock_script_gets_work_runs() =>
        HeadlessPermissions.WorkMayStart("claude-code", Folder("Edit", "Write", "Bash(git *)", "Bash(npm test *)")).ShouldBeTrue();

    [Fact]
    public async Task A_held_back_agent_takes_no_card_and_no_messages_from_the_board()
    {
        var dir = Folder();
        using var h = new HostHarness(cfg => cfg.Agents["claude-web-1"] = new AgentLocalConfig { WorkDir = dir, App = "claude-code", AutoClaim = true });
        h.AddAgent();
        h.Host.CommandRulesCheck = _ => false;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "BIM-1", 1, 2));
        var wake = await h.Host.WakeAsync("claude-web-1", "test");
        h.Api.ClaimCalls.ShouldBeEmpty($"outcome {wake.Outcome}: the board gave it work, then nothing ran");
    }
}
