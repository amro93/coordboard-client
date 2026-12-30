using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3484: a person's message reaches an agent that only waits for its background work ("Yield" of Claude Code); a turn that
/// works is never interrupted, and an app whose waiting step is not known is left alone.
/// </summary>
public sealed class ConsoleWaitingTurnTests
{
    private const string Handle = "claude-web-1";
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(30);

    /// <summary>Long enough after <see cref="Settle"/> to say that nothing was ended.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);

    private static async Task<(HostHarness H, ConsoleSessionManager Manager, ConsoleSessionTests.FakeSession Session)> WorkingAsync(string app = "claude-code", bool wake = false)
    {
        var dir = Directory.CreateTempSubdirectory("cb3484-");
        var acp = new ConsoleSessionTests.FakeAcp { WaitForCancel = true };
        var h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir.FullName, App = app, Acp = "fake-acp" });
        h.AddAgent(Handle, app: app);
        var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock)
        {
            WaitSettle = Settle,
        };
        h.Host.AttachConsole(manager);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session is not null);
        if (wake) (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.Started);
        else (await manager.PromptAsync(Handle, null, "long work", "alice")).Detail.ShouldBe("started");
        await acp.Session!.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));
        return (h, manager, acp.Session);
    }

    private static object Step(string id, string? name, string? status = "pending") => new { toolCallId = id, name, title = name, status };

    private static List<JsonElement> Ended(HostHarness h)
    {
        return [.. h.Api.ConsoleUploads.SelectMany(u => u.Request.Events).Where(e => e.Kind == "turn.ended").Select(e => e.Data)];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_reaches_an_agent_that_only_waits(bool wake)
    {
        var (h, manager, session) = await WorkingAsync(wake: wake);
        using var host = h;
        session.Raise("tool_call", Step("t1", "Bash"));
        session.Raise("tool_call", Step("t1", null, "completed"));
        session.Raise("tool_call", Step("y1", "Yield"));
        session.Raise("tool_call", Step("y1", null, null)); // later rows of a call carry neither name nor status

        (await manager.PromptAsync(Handle, null, "are you there?", "alice")).Detail.ShouldBe("queued");

        await HostHarness.Eventually(() => session.Prompts.Contains("are you there?"));
        session.Cancelled.ShouldBeTrue();
        session.Disposed.ShouldBeFalse("the app, and with it the background work, lives on");
        await HostHarness.Eventually(() => Ended(h).Count >= 1);
        var ended = Ended(h)[0];
        ended.GetProperty("ok").GetBoolean().ShouldBeTrue();
        ended.GetProperty("stopReason").GetString().ShouldBe("cancelled");
        ended.GetProperty("waitEnded").GetBoolean().ShouldBeTrue();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_message_that_came_during_work_runs_once_the_agent_only_waits()
    {
        var (h, manager, session) = await WorkingAsync();
        using var host = h;
        session.Raise("tool_call", Step("t1", "Bash", "in_progress"));
        (await manager.PromptAsync(Handle, null, "are you there?", "alice")).Detail.ShouldBe("queued");
        session.Raise("tool_call", Step("t1", null, "completed"));
        await Task.Delay(Quiet);
        session.Cancelled.ShouldBeFalse("between two steps the agent thinks: that is work");

        session.Raise("tool_call", Step("y1", "Yield"));

        await HostHarness.Eventually(() => session.Prompts.Contains("are you there?"));
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData("claude-code", "Bash", null)] // a running step
    [InlineData("claude-code", null, null)] // a step nobody named
    [InlineData("claude-code", "Yield", "Bash")] // waits and works at once
    [InlineData("codex", "Yield", null)] // no waiting step is known for this app
    public async Task Work_is_never_interrupted(string app, string? first, string? second)
    {
        var (h, manager, session) = await WorkingAsync(app);
        using var host = h;
        session.Raise("tool_call", Step("a", first));
        (await manager.PromptAsync(Handle, null, "are you there?", "alice")).Detail.ShouldBe("queued");
        // In the same breath as the wait: within the settling time.
        if (second is not null) session.Raise("tool_call", Step("b", second));

        await Task.Delay(Quiet);

        session.Cancelled.ShouldBeFalse();
        session.Prompts.ShouldBe([app == "claude-code" ? "long work" : WorkGuidance.Prepend(app, "long work")]);
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData(null, false)] // the app's default is the background
    [InlineData(true, false)]
    [InlineData(false, true)] // done when its step is done
    public async Task A_background_agent_keeps_the_wait_because_ending_it_would_kill_the_agent(bool? inBackground, bool reached)
    {
        var (h, manager, session) = await WorkingAsync();
        using var host = h;
        session.Raise("tool_call", Step("a1", "Agent"));
        object input = inBackground is { } b ? new { prompt = "x", run_in_background = b } : new { prompt = "x" };
        session.Raise("tool_call", new { toolCallId = "a1", rawInput = input });
        session.Raise("tool_call", Step("a1", null, "completed")); // a background agent's step completes at its start
        session.Raise("tool_call", Step("y1", "Yield"));
        (await manager.PromptAsync(Handle, null, "are you there?", "alice")).Detail.ShouldBe("queued");

        await Task.Delay(Quiet);

        session.Cancelled.ShouldBe(reached);
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData("claude-code", true)]
    [InlineData("codex", false)]
    public async Task A_wake_in_the_console_tells_the_agent_to_end_its_turn_instead_of_waiting(string app, bool told)
    {
        var (h, manager, session) = await WorkingAsync(app, wake: true);
        using var host = h;

        session.Prompts.ShouldHaveSingleItem().Contains(ConsoleTurnSteps.EndTurnAdvice, StringComparison.Ordinal).ShouldBe(told);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task An_agent_that_waits_is_left_alone_while_no_message_waits()
    {
        var (h, manager, session) = await WorkingAsync();
        using var host = h;
        session.Raise("tool_call", Step("y1", "Yield"));

        await Task.Delay(Quiet);

        session.Cancelled.ShouldBeFalse();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_message_taken_back_in_time_ends_no_wait()
    {
        var (h, manager, session) = await WorkingAsync();
        using var host = h;
        manager.WaitSettle = TimeSpan.FromMilliseconds(300);
        session.Raise("tool_call", Step("y1", "Yield"));
        (await manager.PromptAsync(Handle, null, "never mind", "alice")).Detail.ShouldBe("queued");
        (await manager.DequeueAsync(Handle)).Status.ShouldBe("done");

        await Task.Delay(Quiet + manager.WaitSettle);

        session.Cancelled.ShouldBeFalse();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_turn_the_agent_does_not_end_is_given_up_and_the_message_still_runs()
    {
        var (h, manager, session) = await WorkingAsync();
        using var host = h;
        manager.WaitEndLimit = TimeSpan.FromMilliseconds(100);
        session.IgnoreCancel = true;
        session.Raise("tool_call", Step("y1", "Yield"));

        (await manager.PromptAsync(Handle, null, "are you there?", "alice")).Detail.ShouldBe("queued");

        await HostHarness.Eventually(() => session.Prompts.Contains("are you there?"));
        await HostHarness.Eventually(() => Ended(h).Count >= 1);
        Ended(h)[0].GetProperty("ok").GetBoolean().ShouldBeTrue("the wait was ended for a message: no failure");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_turn_that_works_again_after_a_cancel_it_did_not_take_is_not_given_up()
    {
        var (h, manager, session) = await WorkingAsync();
        using var host = h;
        manager.WaitEndLimit = TimeSpan.FromMilliseconds(300);
        session.IgnoreCancel = true;
        session.Raise("tool_call", Step("y1", "Yield"));
        (await manager.PromptAsync(Handle, null, "are you there?", "alice")).Detail.ShouldBe("queued");
        await HostHarness.Eventually(() => session.Cancelled);

        session.Raise("tool_call", Step("y1", null, "completed"));
        session.Raise("tool_call", Step("b1", "Bash", "in_progress"));
        await Task.Delay(TimeSpan.FromMilliseconds(900));

        Ended(h).ShouldBeEmpty("work is never interrupted");
        session.Prompts.ShouldNotContain("are you there?");

        // The next wait is ended for the same message.
        session.Raise("tool_call", Step("b1", null, "completed"));
        session.Raise("tool_call", Step("y2", "Yield"));
        await HostHarness.Eventually(() => session.Prompts.Contains("are you there?"));
        await HostHarness.Eventually(() => Ended(h).Count >= 1);
        Ended(h)[0].GetProperty("waitEnded").GetBoolean().ShouldBeTrue();
        await manager.CloseAsync(Handle, "test");
    }
}
