using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-582: the console's per-agent actions. Interrupt ends the turn as *interrupted* and the next turn starts with the
/// operator's message; stop/kill use the same graceful stop; a message sent while idle waits for the next turn.
/// </summary>
public sealed class AgentConsoleActionTests
{
    private const string Handle = "claude-web-1";

    [Fact]
    public async Task Interrupt_stops_the_turn_as_interrupted_and_the_next_prompt_starts_with_the_message()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (wake, process) = await h.StartRunAsync();

        h.Host.Interrupt(Handle, "use the other file").ShouldBeTrue();
        await HostHarness.Eventually(() => process.Killed);

        (await wake.Run!).Result.ShouldBe(RunResults.Interrupted);
        var (_, next) = await h.StartRunAsync();
        next.Spec.StdIn!.ShouldContain("Message from the operator");
        next.Spec.StdIn!.ShouldContain("use the other file");
    }

    [Fact]
    public async Task Stop_and_kill_use_the_graceful_stop_and_a_queued_message_waits_for_the_next_turn()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (wake, process) = await h.StartRunAsync();
        h.Host.StopAgent(Handle, kill: true).ShouldBeTrue();
        await HostHarness.Eventually(() => process.Killed);
        (await wake.Run!).Result.ShouldBe(RunResults.Killed);

        h.Host.SendMessage(Handle, "after the build").ShouldBeTrue();
        var (_, next) = await h.StartRunAsync();
        next.Spec.StdIn!.ShouldContain("after the build");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CB3279_every_message_sent_before_the_next_turn_is_in_its_prompt_in_order(bool interrupt)
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Config.Update(c => c.Agents[Handle] = new AgentLocalConfig { Supervised = true });
        var (wake, process) = await h.StartRunAsync();

        h.Host.SendMessage(Handle, "first: read the log").ShouldBeTrue();
        if (interrupt)
        {
            h.Host.Interrupt(Handle, "second: use the other file").ShouldBeTrue();
        }
        else
        {
            h.Host.SendMessage(Handle, "second: use the other file").ShouldBeTrue();
            h.Host.StopAgent(Handle, kill: true).ShouldBeTrue();
        }

        await HostHarness.Eventually(() => process.Killed);
        await wake.Run!;
        var (_, next) = await h.StartRunAsync();

        var first = next.Spec.StdIn!.IndexOf("first: read the log", StringComparison.Ordinal);
        first.ShouldBeGreaterThanOrEqualTo(0);
        next.Spec.StdIn!.IndexOf("second: use the other file", StringComparison.Ordinal).ShouldBeGreaterThan(first);
        h.Host.Find(Handle)!.OperatorNotes.ShouldBeEmpty("both were in the prompt, so both are cleared");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // it used to be posted with the computer's own token, which the board refuses (CB-4169)
    public void CB4169_the_operators_message_starts_the_next_turn_and_no_board_tool_is_called_for_it(bool supervised)
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Config.Update(c => c.Agents[Handle] = new AgentLocalConfig { Supervised = supervised });

        h.Host.SendMessage(Handle, "after the build").ShouldBeTrue();

        h.Host.Find(Handle)!.OperatorNotes.ShouldBe(["after the build"]);
        h.Api.RefusedToolCalls.ShouldBeEmpty();
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "board_post");
    }
}


