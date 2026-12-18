using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-512 (sop-v2/07 §5-6; chaos C10, C11): error classifier and fleet-wide provider breakers.
/// </summary>
public sealed class ProviderBreakerTests
{
    private const string Handle = "claude-web-1";
    private const string Card = "BIM-1";
    private const long Fence = 4;

    private static HostHarness Supervised()
    {
        var h = new HostHarness(c => c.Agents[Handle] = new AgentLocalConfig { Supervised = true, App = "claude-code" });
        h.AddAgent();
        var device = h.Config.Current.DeviceId!.Value.ToString();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), Card) with
        {
            CurrentCard = new CurrentCard(Card, "Card", "In progress", null, Fence, "running", true, device),
            CardClaimed = true,
        };
        return h;
    }

    [Fact]
    public async Task C10_usage_limit_trips_breaker_pauses_provider_on_machine_and_releases_card_without_nudge()
    {
        using var h = Supervised();
        await h.RunOnceAsync(1, TimeSpan.FromMinutes(1), Handle,
            "Error: You've hit your limit · resets in 2 hours");

        h.Api.BreakerTrips.Count.ShouldBe(1);
        h.Api.BreakerTrips[0].Provider.ShouldBe("claude-code");
        h.Api.BreakerTrips[0].Kind.ShouldBe("usage_limit");
        h.Api.Releases.Count.ShouldBe(1);
        h.Api.Releases[0].Card.ShouldBe(Card);
        h.Api.Releases[0].Fence.ShouldBe(Fence);
        h.Api.Releases[0].Kind.ShouldBe("usage_limit");
        h.Api.Blocks.ShouldBeEmpty();
        h.Slots.PausedUntil("claude-code").ShouldNotBeNull();
        h.Host.Find(Handle)!.Card.ShouldBeNull();
    }

    [Fact]
    public async Task C11_rate_limit_releases_card_with_short_not_before_and_no_nudge()
    {
        using var h = Supervised();
        await h.RunOnceAsync(1, TimeSpan.FromMinutes(1), Handle,
            "Error: provider returned 429 Too Many Requests");

        h.Api.BreakerTrips.ShouldBeEmpty();
        h.Api.Releases.Count.ShouldBe(1);
        h.Api.Releases[0].Kind.ShouldBe("rate_limited");
        h.Api.Releases[0].NotBefore.ShouldNotBeNull();
        (h.Api.Releases[0].NotBefore!.Value - h.Clock.GetUtcNow()).ShouldBe(TimeSpan.FromMinutes(2));
        h.Api.Blocks.ShouldBeEmpty();
        h.Host.Find(Handle)!.Card.ShouldBeNull();
    }

    [Fact]
    public void Idle_timeout_during_rate_limit_wait_is_classified_rate_limited_not_hung()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var facts = new TurnFacts(Looped: false, ToolCalls: 0, HeadBefore: null, HeadAfter: null, ExitCode: null, TimedOut: true,
            ErrorTail: "run exceeded 20 min | Error: 429 rate limit exceeded, retrying");
        var classified = ErrorClassifier.Classify(facts, new RunUsage(), now);

        classified.Kind.ShouldBe(RunErrorKind.RateLimited);
        classified.RetryAt.ShouldBe(now.AddMinutes(2));
    }

    [Fact]
    public async Task Auth_failure_trips_24h_breaker_and_releases_card()
    {
        using var h = Supervised();
        await h.RunOnceAsync(1, TimeSpan.FromMinutes(1), Handle,
            "Error: 401 Unauthorized - invalid api key");

        h.Api.BreakerTrips.Count.ShouldBe(1);
        h.Api.BreakerTrips[0].Kind.ShouldBe("auth");
        (h.Api.BreakerTrips[0].PausedUntil - h.Clock.GetUtcNow()).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromHours(23));
        h.Api.Releases.Count.ShouldBe(1);
        h.Api.Releases[0].Kind.ShouldBe("auth");
        h.Slots.PausedUntil("claude-code").ShouldNotBeNull();
    }
}
