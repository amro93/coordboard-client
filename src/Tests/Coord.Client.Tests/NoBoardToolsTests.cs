using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1261 (sprint-23 retro): a headless run that starts without the board's tools (Claude Code's init line shows the
/// coordboard MCP server failed, or not there at all) is stopped at once, backs off, and the board is told once, instead of
/// the client restarting it into the same failure (CB-1259: 12 starts an hour).
/// </summary>
public sealed class NoBoardToolsTests
{
    private const string Agent = "claude-web-1";

    private static string Init(string servers, string tools = """["Bash","Read"]""") =>
        $$"""{"type":"system","subtype":"init","session_id":"s-1","mcp_servers":{{servers}},"tools":{{tools}}}""";

    private static readonly string Failed = Init("""[{"name":"coordboard","status":"failed"}]""");

    [Theory]
    [InlineData("""[{"name":"coordboard","status":"failed"}]""", """["Bash"]""", "the coordboard MCP server failed")]
    [InlineData("""[{"name":"coordboard","status":"needs-auth"}]""", """["Bash"]""", "the coordboard MCP server needs sign-in")]
    [InlineData("""[{"name":"other","status":"connected"}]""", """["Bash"]""", "the coordboard MCP server is not in the run's MCP config")]
    [InlineData("""[]""", """["Bash"]""", "the coordboard MCP server is not in the run's MCP config")]
    [InlineData("""[{"name":"coordboard","status":"connected"}]""", """["mcp__coordboard__board_inbox"]""", null)]
    [InlineData("""[{"name":"coordboard","status":"pending"}]""", """["Bash"]""", null)]
    [InlineData("""[]""", """["Bash","mcp__coordboard__board_done"]""", null)]
    public void The_init_line_says_whether_the_board_tools_are_there(string servers, string tools, string? missing)
    {
        var usage = new RunUsage();
        OutputParsers.ParseClaudeStreamJson(Init(servers, tools), usage);
        usage.BoardToolsMissing.ShouldBe(missing);
    }

    [Fact]
    public void An_init_line_without_mcp_servers_says_nothing()
    {
        using var doc = JsonDocument.Parse("""{"type":"system","subtype":"init","tools":["Bash"]}""");
        OutputParsers.ClaudeBoardToolsMissing(doc.RootElement).ShouldBeNull();
    }

    [Fact]
    public async Task A_run_without_the_board_tools_is_stopped_at_once_backs_off_and_the_board_is_told_once()
    {
        using var h = new HostHarness();
        h.AddAgent();

        var first = await RunWithoutToolsAsync(h);
        first.Result.ShouldBe(RunResults.Error);
        first.Error.ShouldBe($"{AgentHost.NoBoardToolsReason}: the coordboard MCP server failed");
        h.Runner.Last.GracefulStops.ShouldBe(1); // stopped by the client, not left to fail every call
        var agent = h.Host.Find(Agent)!;
        agent.BackoffUntil.ShouldBe(h.Clock.GetUtcNow().AddMinutes(1));
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.BackingOff);
        var posts = Posts(h);
        posts.Count.ShouldBe(1);
        posts[0].ShouldContain("role:project_manager"); // nobody holds scrum_master on this board
        posts[0].ShouldContain("the coordboard MCP server failed");

        // The same failure again: a longer wait, and the board is not told twice.
        agent.BackoffUntil = null;
        await RunWithoutToolsAsync(h);
        agent.BackoffUntil.ShouldBe(h.Clock.GetUtcNow().AddMinutes(2));
        Posts(h).Count.ShouldBe(1);

        // A run that works clears both; the next failure is told again.
        agent.BackoffUntil = null;
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Agent,
            Init("""[{"name":"coordboard","status":"connected"}]""", """["mcp__coordboard__board_inbox"]"""))).Result.ShouldBe(RunResults.Ok);
        agent.BackoffLevel.ShouldBe(0);
        agent.BoardToolsReported.ShouldBeFalse();
        await RunWithoutToolsAsync(h);
        Posts(h).Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_run_with_the_board_tools_is_not_stopped()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var run = await h.RunOnceAsync(0, TimeSpan.FromSeconds(10), Agent,
            Init("""[{"name":"coordboard","status":"connected"}]""", """["mcp__coordboard__board_inbox"]"""));
        run.Result.ShouldBe(RunResults.Ok);
        h.Runner.Last.GracefulStops.ShouldBe(0);
        Posts(h).ShouldBeEmpty();
    }

    private static async Task<RunRecord> RunWithoutToolsAsync(HostHarness h)
    {
        var (wake, process) = await h.StartRunAsync(Agent);
        process.Emit(Failed); // the client stops the run itself: no ExitWith here
        return await wake.Run!;
    }

    private static List<string> Posts(HostHarness h)
    {
        lock (h.Api.ToolCalls)
        {
            return [.. h.Api.ToolCalls.Where(c => c.Tool == "board_post").Select(c => JsonSerializer.Serialize(c.Args))];
        }
    }
}
