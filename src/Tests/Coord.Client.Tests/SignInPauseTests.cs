using System.Collections.Concurrent;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2892: after a failed sign-in an app rests until somebody has signed in to it again, not for a whole day.</summary>
public sealed class SignInPauseTests
{
    private const string Handle = "claude-web-1";
    private const string Yes = """{ "loggedIn": true, "authMethod": "claude.ai" }""";
    private const string No = """{ "loggedIn": false, "authMethod": "none" }""";

    /// <summary>The app's own sign-in command: answers at once with what the test says.</summary>
    private sealed class SignInCommand : IProcessRunner
    {
        public string Says { get; set; } = No;

        public int Code { get; set; }

        public ConcurrentQueue<string> Asked { get; } = new();

        public IAgentProcess Start(ProcessSpec spec)
        {
            Asked.Enqueue($"{spec.FileName} {string.Join(' ', spec.Args)}");
            var process = new FakeProcess(spec);
            process.Emit(Says);
            process.ExitWith(Code);
            return process;
        }
    }

    private sealed class Computer : IDisposable
    {
        public Computer()
        {
            Host = new HostHarness(c => c.Agents[Handle] = new AgentLocalConfig { Supervised = true, App = "claude-code" });
            Host.AddAgent();
            var device = Host.Config.Current.DeviceId!.Value.ToString();
            Host.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), "BIM-1") with
            {
                CurrentCard = new CurrentCard("BIM-1", "Card", "In progress", null, 4, "running", true, device),
                CardClaimed = true,
            };
            Watch = new SignInWatch(Host.Slots, new AppSignIn(Command, _ => LoginChangedAt), Host.Clock, Host.Log);
        }

        public HostHarness Host { get; }

        public SignInCommand Command { get; } = new();

        public DateTimeOffset? LoginChangedAt { get; set; } = HostHarness.Start.AddDays(-3);

        public SignInWatch Watch { get; }

        /// <summary>A run ends because the sign-in failed; the next wake is turned away.</summary>
        public async Task SignInFailsAsync()
        {
            await Host.RunOnceAsync(1, TimeSpan.FromMinutes(1), Handle, "Error: 401 Unauthorized - invalid api key");
            (await Host.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.SlotsBusy);
        }

        public async Task CheckAsync()
        {
            Host.Clock.Advance(SignInWatch.Interval);
            await Watch.TickAsync(CancellationToken.None);
        }

        public void Dispose()
        {
            Watch.Dispose();
            Host.Dispose();
        }
    }

    [Fact]
    public async Task After_a_new_sign_in_the_pause_ends_here_and_on_the_board_and_the_waiting_agent_starts()
    {
        using var pc = new Computer();
        await pc.SignInFailsAsync();
        await pc.CheckAsync(); // still signed out
        pc.Host.Slots.PausedUntil("claude-code").ShouldNotBeNull();
        var runs = pc.Host.Runner.Started.Count;

        pc.Command.Says = Yes;
        await pc.CheckAsync();

        pc.Host.Slots.PausedUntil("claude-code").ShouldBeNull();
        await HostHarness.Eventually(() => pc.Host.Runner.Started.Count == runs + 1);
        pc.Host.Api.EndedSignInPauses.ShouldBe([(Handle, "claude-code")]);
        pc.Host.Api.ActiveBreakers.ShouldBeEmpty();
        pc.Command.Asked.ShouldAllBe(c => c == "claude auth status");
    }

    [Fact]
    public async Task Without_a_new_sign_in_the_app_goes_on_resting()
    {
        using var pc = new Computer();
        await pc.SignInFailsAsync();
        var runs = pc.Host.Runner.Started.Count;

        for (var i = 0; i < 3; i++) await pc.CheckAsync();

        pc.Host.Slots.PausedUntil("claude-code").ShouldNotBeNull();
        pc.Host.Api.EndedSignInPauses.ShouldBeEmpty();
        pc.Host.Runner.Started.Count.ShouldBe(runs);
    }

    [Fact]
    public async Task An_app_that_believes_in_its_refused_sign_in_rests_until_the_saved_sign_in_changes()
    {
        using var pc = new Computer();
        pc.Command.Says = Yes; // the provider refuses it all the same
        await pc.SignInFailsAsync();
        await pc.CheckAsync();
        pc.Host.Slots.PausedUntil("claude-code").ShouldNotBeNull();

        pc.LoginChangedAt = pc.Host.Clock.GetUtcNow();
        await pc.CheckAsync();

        pc.Host.Slots.PausedUntil("claude-code").ShouldBeNull();
    }

    [Theory]
    [InlineData("codex", "Logged in using ChatGPT", 0, true)]
    [InlineData("codex", "Not logged in", 1, false)]
    [InlineData("codex", "error: something else", 1, null)]
    [InlineData("claude-code", Yes, 0, true)]
    [InlineData("claude-code", No, 1, false)]
    [InlineData("claude-code", "error: unknown command", 1, null)]
    [InlineData("kilo-code", "anything", 0, null)] // it has no such command: never asked
    public async Task The_answer_of_the_app_is_read(string app, string says, int code, bool? expected)
    {
        var command = new SignInCommand { Says = says, Code = code };

        (await new AppSignIn(command).AskAsync(app, CancellationToken.None)).ShouldBe(expected);

        command.Asked.IsEmpty.ShouldBe(!AppSignIn.CanAsk(app));
    }

    [Fact]
    public void A_usage_limit_rests_until_its_own_time_also_when_the_sign_in_is_back()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var slots = new MachineSlots(new ConfigStore(null, new ClientConfig()), clock);
        slots.Pause("claude-code", clock.GetUtcNow().AddHours(2));
        slots.SignedOut().ShouldBeEmpty();
        slots.EndSignInPause("claude-code").ShouldBeFalse();
        slots.WhyPaused("claude-code")!.ShouldContain("(a usage limit)");

        slots.PauseForSignIn("claude-code", clock.GetUtcNow().AddHours(24));
        slots.PausedUntil("claude-code").ShouldBe(clock.GetUtcNow().AddHours(24));
        slots.EndSignInPause("claude-code").ShouldBeTrue();

        slots.PausedUntil("claude-code").ShouldBe(clock.GetUtcNow().AddHours(2));
        slots.TryAcquire("claude-code", out var retryAt, out _).ShouldBeFalse();
        retryAt.ShouldBe(clock.GetUtcNow().AddHours(2));
        clock.Advance(TimeSpan.FromHours(3));
        slots.TryAcquire("claude-code", out _, out _).ShouldBeTrue();
    }

    [Fact]
    public void The_reason_says_that_the_sign_in_is_missing_and_what_to_do()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var slots = new MachineSlots(new ConfigStore(null, new ClientConfig()), clock);
        slots.PauseForSignIn("claude-code", clock.GetUtcNow().AddHours(24));
        slots.PauseForSignIn("kilo-code", clock.GetUtcNow().AddHours(24));

        slots.TryAcquire("claude-code", out _, out var why).ShouldBeFalse();
        why.ShouldContain("its sign-in failed: run `claude auth login` there, the client looks every few minutes and goes on by itself");
        why.ShouldNotContain("usage limit");
        slots.WhyPaused("kilo-code")!.ShouldContain("run `kilo auth login` there, then restart the client and clear the pause on the board's Team page");
    }

    [Fact]
    public void A_second_failure_keeps_the_beginning_so_a_sign_in_between_the_two_counts()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var slots = new MachineSlots(new ConfigStore(null, new ClientConfig()), clock);
        slots.PauseForSignIn("claude-code", clock.GetUtcNow().AddHours(24));
        clock.Advance(TimeSpan.FromMinutes(3));
        slots.PauseForSignIn("claude-code", clock.GetUtcNow().AddHours(24));

        slots.SignedOut().ShouldBe([("claude-code", HostHarness.Start)]);
    }
}
