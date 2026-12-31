using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-3187: a used-up quota rests the agents on this computer that spend the same account, not every agent of the app.</summary>
public sealed class LimitedAccountTests
{
    private const string Spent = "kilo-1", Same = "kilo-2", Other = "kilo-3";

    [Theory]
    [InlineData("kilo", "deepseek/chat", "deepseek")]
    [InlineData("kilo-code", "alibaba/glm/5.3", "alibaba")]
    [InlineData("kilo-code", "glm-5.3", null)]
    [InlineData("kilo-code", null, null)]
    [InlineData("claude-code", "anthropic/opus", null)] // one sign-in per computer
    [InlineData("codex", "openai/gpt", null)]
    [InlineData("antigravity", "google/gemini", null)]
    [InlineData("gemini-cli", "google/gemini", null)]
    public void The_account_is_the_models_provider_only_where_an_app_has_several(string app, string? model, string? account) =>
        MachineSlots.AccountOf(app, model).ShouldBe(account);

    [Fact]
    public void A_pause_holds_its_account_and_whoever_has_no_known_one()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var slots = new MachineSlots(new ConfigStore(null, new ClientConfig()), clock);
        slots.Pause("kilo", HostHarness.Start.AddHours(1), "alibaba");
        slots.Pause("kilo", HostHarness.Start.AddHours(3), "moonshot");

        slots.TryAcquire("kilo", out _, out _, "deepseek").ShouldBeTrue();
        slots.TryAcquire("kilo", out var retry, out var why, "Alibaba").ShouldBeFalse();
        retry.ShouldBe(HostHarness.Start.AddHours(1));
        why.ShouldContain("kilo-code (alibaba) is paused on this computer until");
        slots.TryAcquire("kilo", out retry, out _).ShouldBeFalse(); // not known: held by the one that ends last
        retry.ShouldBe(HostHarness.Start.AddHours(3));
        slots.Paused().Select(p => p.Provider).ShouldBe(["kilo-code (alibaba)", "kilo-code (moonshot)"]);

        slots.Shorten("kilo", null, "alibaba");
        slots.PausedUntil("kilo", "alibaba").ShouldBeNull();
        slots.PausedUntil("kilo", "moonshot").ShouldNotBeNull();

        // A limit whose account isn't known holds everyone, as before.
        slots.Pause("kilo", HostHarness.Start.AddHours(2));
        slots.PausedUntil("kilo", "deepseek").ShouldBe(HostHarness.Start.AddHours(2));
        clock.Advance(TimeSpan.FromHours(3));
        slots.TryAcquire("kilo", out _, out _).ShouldBeTrue();
        slots.Paused().ShouldBeEmpty();
    }

    [Fact]
    public async Task After_a_limit_the_agent_with_another_model_provider_still_runs()
    {
        using var h = new HostHarness(cfg => cfg.Adapters["fake"].Parser = "text");
        AgentInfo Info(string handle, string model) => new(Guid.NewGuid(), handle, handle, "fake", model, ["web"], false, false, null);
        h.Host.SyncAgents([Info(Spent, "alibaba/glm-5.3"), Info(Same, "alibaba/qwen-max"), Info(Other, "deepseek/chat")]);

        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), Spent, "Error: usage limit reached, try again in 2 hours");

        (await h.Host.WakeAsync(Same, "push message")).Outcome.ShouldBe(WakeOutcome.SlotsBusy);
        await h.StartRunAsync(Other);
    }
}
