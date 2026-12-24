using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2304 review items 3 and 11: a Claude agent without command rules claims nothing (the board keeps its cards and
/// messages), and the wake tests run the real rules check, not a stub that always says yes.
/// </summary>
public sealed class HeldBackAgentTests
{
    private const string Agent = "claude-xu-2";

    [Fact]
    public async Task A_claude_agent_without_rules_claims_nothing_and_starts_no_run()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            using var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = folder, App = "claude-code", AutoClaim = true });
            h.AddAgent(Agent, app: "claude-code");
            h.Host.CommandRulesCheck = (f, _, _) => HeadlessPermissions.HasRules(f, home);
            h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "BIM-1", 1, 2));

            var wake = await h.Host.WakeAsync(Agent, "test");

            wake.Outcome.ShouldBe(WakeOutcome.NothingNew);
            h.Api.ClaimCalls.ShouldBeEmpty("the board keeps the card for an agent that cannot run commands");
            h.Runner.Started.ShouldBeEmpty();
            h.Log.Snapshot(e => e.Agent == Agent && e.Kind == LogKinds.Wake && e.Message.Contains(HeadlessPermissions.NoRulesReason, StringComparison.Ordinal))
                .ShouldNotBeEmpty("the reason is in the log");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task A_claude_agent_with_rules_claims_its_card()
    {
        var folder = NewFolder();
        var home = NewFolder();
        try
        {
            HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, Agent);
            using var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = folder, App = "claude-code", AutoClaim = true });
            h.AddAgent(Agent, app: "claude-code");
            h.Host.CommandRulesCheck = (f, _, _) => HeadlessPermissions.HasRules(f, home);
            h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "BIM-1", 1, 2));

            await h.Host.WakeAsync(Agent, "test");

            h.Api.ClaimCalls.ShouldHaveSingleItem("an agent with the rules is claimed for as before");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            Directory.Delete(home, recursive: true);
        }
    }

    private static string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cb2304-held-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
