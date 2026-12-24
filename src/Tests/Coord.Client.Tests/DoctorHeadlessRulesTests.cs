using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>CB-2304: the doctor says why a Claude agent with no command rules can't run commands.</summary>
public sealed class DoctorHeadlessRulesTests
{
    [Fact]
    public void A_claude_agent_folder_without_rules_is_reported_with_the_reason_and_one_with_rules_is_not()
    {
        var bare = NewFolder();
        var ruled = NewFolder();
        try
        {
            HeadlessPermissions.Apply(ruled, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, "claude-ruled").ShouldBe(HeadlessPermissionResult.Written);

            var cfg = new ClientConfig();
            cfg.Agents["claude-bare"] = new AgentLocalConfig { App = "claude-code", WorkDir = bare };
            cfg.Agents["claude-ruled"] = new AgentLocalConfig { App = "claude-code", WorkDir = ruled };
            var context = new DoctorContext(DateTimeOffset.UnixEpoch, cfg, null, [], [], [], "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null);

            var finding = DoctorChecks.HeadlessRules(context).ShouldHaveSingleItem();
            finding.Agent.ShouldBe("claude-bare");
            finding.Check.ShouldBe("headless-rules");
            finding.Title.ShouldContain(HeadlessPermissions.NoRulesReason);
            finding.FixKind.ShouldBe(FixKinds.Manual);
        }
        finally
        {
            Directory.Delete(bare, recursive: true);
            Directory.Delete(ruled, recursive: true);
        }
    }

    private static string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cb2304-doctor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
