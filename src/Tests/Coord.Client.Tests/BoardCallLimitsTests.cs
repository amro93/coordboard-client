using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2375: a headless agent's approval call must outlast the board's wait for the PO.</summary>
public class BoardCallLimitsTests
{
    private static RunContext Ctx(bool fresh) => new("claude-web-1", "BIM", null, Guid.NewGuid(), fresh, "PROMPT",
        Path.Combine(Path.GetTempPath(), "cb2375-none"), "cbl_x", "http://127.0.0.1:7788/mcp?project=BIM");

    [Fact]
    public void Every_step_waits_longer_than_the_step_behind_it()
    {
        // 600 s is the longest Approval wait the board accepts; a test in the coordboard repository holds it to that.
        BoardCallLimits.BoardWait.ShouldBe(TimeSpan.FromSeconds(600));
        BoardCallLimits.Proxy.ShouldBeGreaterThanOrEqualTo(BoardCallLimits.BoardWait + TimeSpan.FromSeconds(30));
        BoardCallLimits.Bridge.ShouldBeGreaterThanOrEqualTo(BoardCallLimits.Proxy + TimeSpan.FromSeconds(30));
        BoardCallLimits.App.ShouldBeGreaterThanOrEqualTo(BoardCallLimits.Bridge + TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(null, "780000")]
    [InlineData("", "780000")]
    [InlineData("60000", "780000")] // what a cloud environment sets
    [InlineData("not a number", "780000")]
    [InlineData("-5", "780000")]
    [InlineData("3600000", "3600000")] // a longer limit stays
    public void Claude_code_gets_the_longer_of_its_environments_limit_and_ours(string? inherited, string expected) =>
        BoardCallLimits.ClaudeToolTimeout(inherited).ShouldBe(expected);

    [Theory] // CB-1259: Claude Code's own 30 s was too short over a slow line
    [InlineData(null, "90000")]
    [InlineData("30000", "90000")]
    [InlineData("120000", "120000")]
    public void Claude_code_waits_long_enough_for_the_boards_tools_at_the_start(string? inherited, string expected)
    {
        BoardCallLimits.ClaudeStartTimeout(inherited).ShouldBe(expected);
        var spec = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]).Build(Ctx(true));
        long.Parse(spec.Env[BoardCallLimits.ClaudeStartVariable], System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThanOrEqualTo(90_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_claude_code_run_starts_with_a_call_limit_above_the_boards_wait(bool fresh)
    {
        var spec = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]).Build(Ctx(fresh));

        long.Parse(spec.Env[BoardCallLimits.ClaudeVariable], System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBeGreaterThan((long)BoardCallLimits.BoardWait.TotalMilliseconds);
    }

    [Fact]
    public void A_limit_in_client_json_wins_and_other_apps_get_none()
    {
        var own = DefaultAdapters.All["claude-code"];
        var custom = new AdapterConfig
        {
            Command = own.Command, FreshArgs = own.FreshArgs, ResumeArgs = own.ResumeArgs, PromptVia = own.PromptVia, Parser = own.Parser,
            Env = new() { [BoardCallLimits.ClaudeVariable] = "90000" },
        };

        new TemplateAdapter("claude-code", custom).Build(Ctx(true)).Env[BoardCallLimits.ClaudeVariable].ShouldBe("90000");
        new TemplateAdapter("kilo-code", DefaultAdapters.All["kilo-code"]).Build(Ctx(true)).Env.ShouldNotContainKey(BoardCallLimits.ClaudeVariable);
    }
}
