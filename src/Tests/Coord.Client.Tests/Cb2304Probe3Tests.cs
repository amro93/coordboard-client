using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>CB-2304 review, never to be merged as a branch: two settings that <see cref="ClaudeWorkCheck"/> knows and the hold does not.</summary>
public sealed class Cb2304Probe3Tests : IDisposable
{
    private const string Agent = "claude-xu-2";
    private readonly string _root = Directory.CreateTempSubdirectory("cb2304-probe3-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("bypassPermissions")]
    [InlineData("auto")]
    public async Task An_agent_whose_ACP_mode_needs_no_rules_still_gets_work(string mode)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        new ClaudeWorkCheck(home).Check(Agent, folder, [], mode).CanWork.ShouldBe(true, "today's check says this agent can work");

        using var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = folder, App = "claude-code", AutoClaim = true, AcpMode = mode });
        h.AddAgent(Agent, app: "claude-code");
        h.Host.CommandRulesCheck = (f, args, m) => HeadlessPermissions.Assess(f, args, Path.Combine(home, ".claude"), m).Allowed;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "BIM-1", 1, 2));

        await h.Host.WakeAsync(Agent, "test");

        h.Api.ClaimCalls.ShouldHaveSingleItem("the agent works today, so the update must not take its work away");
    }

    [Fact]
    public void The_users_settings_are_read_where_CLAUDE_CONFIG_DIR_says()
    {
        var before = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", _root);
            HeadlessPermissions.DefaultClaudeHome.ShouldBe(_root);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", before);
        }
    }
}
