using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// Live checks against the installed Goose CLI (1.64.0) and the configured provider. Opt in with <c>COORDBOARD_LIVE=1</c>;
/// each test sends one short prompt (the HostHarness wake prompt is one sentence when the agent has no card or messages).
/// </summary>
public sealed class GooseLiveTests
{
    private static void RequireLive() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORDBOARD_LIVE") == "1", "set COORDBOARD_LIVE=1 to run live Goose tests");

    private static AcpOptions Options() => new()
    {
        HandshakeTimeout = TimeSpan.FromSeconds(60),
        SessionTimeout = TimeSpan.FromSeconds(60),
        PromptTimeout = TimeSpan.FromMinutes(3),
    };

    private static AcpSessionClient Client(AcpOptions options) =>
        new(new StdioAcpTransportFactory(options, NullLogger<StdioAcpTransport>.Instance), options, NullLogger<AcpSessionClient>.Instance);

    [Fact]
    public async Task Goose_acp_handshakes_v1_takes_HTTP_MCP_accepts_mode_approve_and_answers_one_short_turn()
    {
        RequireLive();
        var options = Options();
        var client = Client(options);
        var folder = Directory.CreateTempSubdirectory("goose-acp-live-").FullName;
        var board = new AcpMcpServer("coordboard", "http://127.0.0.1:7788/mcp?project=CB",
            new Dictionary<string, string> { ["Authorization"] = "Bearer live-test-token" });
        try
        {
            var opened = await client.OpenAsync(new AcpAgentCommand("goose", ["acp"]), folder, default, [board], null, "approve");

            opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
            await using var session = opened.Session!;
            session.Agent.ShouldNotBeNull().ShouldContain("goose", Case.Insensitive);
            session.McpPassed.ShouldBeTrue("goose 1.64 reports HTTP MCP support and takes the board server in session/new");

            var turn = await session.PromptAsync("Reply with one word: pong", default, TimeSpan.FromMinutes(2));

            turn.Ok.ShouldBeTrue(turn.Detail);
            turn.StopReason.ShouldBe("end_turn");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_wake_runs_one_turn_over_real_ACP_and_passes_the_board_MCP_server()
    {
        RequireLive();
        var options = Options();
        var folder = Directory.CreateTempSubdirectory("goose-live-").FullName;
        using var h = new HostHarness(cfg => cfg.Agents["goose-live"] = new AgentLocalConfig { WorkDir = folder });
        h.Host.AcpClient = Client(options);
        h.AddAgent("goose-live", app: "goose");

        var wake = await h.Host.WakeAsync("goose-live", "test");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        var run = await wake.Run!;

        run.Result.ShouldBe(RunResults.Ok, run.Error);
        h.Runner.Started.ShouldBeEmpty("the turn went over goose acp, not the headless CLI");
        h.Log.Snapshot(e => e.Message.Contains("wake over ACP", StringComparison.Ordinal))
            .ShouldContain(e => e.Message.Contains("mode approve", StringComparison.Ordinal)
                && e.Message.Contains("board MCP passed", StringComparison.Ordinal));
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }
}
