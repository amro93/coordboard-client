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

    private const string NotFound = "Error: MCP tool mcp__coordboard__approval_request (passed via --permission-prompt-tool) not found. Available MCP tools: ";
    private const string TooLate = "the board's tools did not come in the time Claude Code waits for them at the start";

    [Theory]
    [InlineData(NotFound + "none", TooLate)]
    [InlineData(NotFound + "mcp__claude_ai_Docs__read", TooLate)]
    [InlineData(NotFound + "mcp__coordboard__board_inbox, mcp__coordboard__board_done", "the board's tool list has no approval_request, the tool Claude Code asks for permissions with (check the agent's roles and access rules on the board)")]
    [InlineData("Error: MCP tool mcp__other__ask (passed via --permission-prompt-tool) not found.", null)]
    [InlineData("{\"type\":\"user\",\"text\":\"" + NotFound + "\"}", null)] // an agent that reads about it
    public void A_run_that_ended_without_its_permission_tool_says_why(string line, string? missing)
    {
        var usage = new RunUsage();
        OutputParsers.ParseClaudeStreamJson(Init("""[{"name":"coordboard","status":"pending"}]"""), usage);
        OutputParsers.ParseClaudeStreamJson(line, usage);
        usage.BoardToolsMissing.ShouldBe(missing);
    }

    [Fact]
    public async Task CB1259_tools_that_come_too_late_wait_for_the_next_try_and_are_reported_also_after_a_minute()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(95), Agent, Init("""[{"name":"coordboard","status":"pending"}]"""), NotFound + "none");

        run.Result.ShouldBe(RunResults.Error);
        run.Error.ShouldBe($"{AgentHost.NoBoardToolsReason}: {TooLate}");
        h.Host.Find(Agent)!.BackoffUntil.ShouldBe(h.Clock.GetUtcNow().AddMinutes(1));
        Posts(h).Single().ShouldContain("did not come in the time");
    }

    [Theory] // the board gives a message out once, so the client keeps it itself
    [InlineData(true)]
    [InlineData(false)]
    public async Task CB1259_the_message_of_a_run_without_the_board_tools_is_tried_again_after_each_pause_until_it_works(bool tooLate)
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-1", null, 7));
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", null);
        await h.StartRunAsync(Agent);
        var agent = h.Host.Find(Agent)!;

        // More often than a program that died is started again (CB-3801): nothing is given up.
        for (var n = 1; n <= AgentHost.MaxDiedRetries + 2; n++)
        {
            var run = agent.RunTask!;
            if (tooLate)
            {
                h.Clock.Advance(TimeSpan.FromSeconds(95));
                h.Runner.Last.Emit(NotFound + "none");
            }
            else
            {
                h.Runner.Last.Emit(Failed);
            }

            await run;
            h.Clock.Advance(agent.BackoffUntil!.Value - h.Clock.GetUtcNow());
            await HostHarness.Eventually(() => h.Runner.Started.Count == n + 1 && agent.RunTask is not null);
            var prompt = h.Runner.Last.Spec.StdIn!;
            prompt.ShouldContain("It started without the board's tools");
            prompt.ShouldContain("#7");
        }

        Posts(h).Count.ShouldBe(1);
        lock (h.Api.Runs) h.Api.Runs.ShouldNotContain(r => r.Report.Result == RunResults.Stuck);
        var last = agent.RunTask!;
        h.Runner.Last.Emit(Init("""[{"name":"coordboard","status":"connected"}]""", """["mcp__coordboard__board_inbox"]"""));
        h.Runner.Last.ExitWith(0);
        await last;
        agent.ResumeInterrupted.ShouldBeFalse();
    }

    [Fact] // the computer's own token has no right to any board tool
    public async Task CB1259_the_report_goes_out_with_the_agents_own_token()
    {
        using var h = new HostHarness();
        h.AddAgent();
        await RunWithoutToolsAsync(h);

        lock (h.Api.ToolCalls)
        {
            var calls = h.Api.ToolCallsWithAuth.Where(c => c.Tool is "agents" or "board_post").ToList();
            calls.Select(c => c.Tool).ShouldBe(["agents", "board_post"]);
            calls.ShouldAllBe(c => c.Bearer.StartsWith($"agent-jwt-{Agent}-", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task CB3130_a_notice_that_times_out_is_told_at_the_next_such_run()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.ToolAnswer = (_, _) => throw new TaskCanceledException("timed out");
        (await RunWithoutToolsAsync(h)).Result.ShouldBe(RunResults.Error);
        var agent = h.Host.Find(Agent)!;
        agent.BoardToolsReported.ShouldBeFalse();

        h.Api.ToolAnswer = null;
        agent.BackoffUntil = null;
        await RunWithoutToolsAsync(h);
        agent.BoardToolsReported.ShouldBeTrue();
        Posts(h).Count.ShouldBe(2); // the one that got no answer, and this one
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
