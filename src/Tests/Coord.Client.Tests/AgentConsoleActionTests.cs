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

        (await h.Host.SendMessageAsync(Handle, "after the build")).ShouldBeTrue();
        var (_, next) = await h.StartRunAsync();
        next.Spec.StdIn!.ShouldContain("after the build");
    }
}


