using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-4282: a supervised agent's wake claims messages and a card in one call, and the board counts the messages as read then.
/// When the card can't start (it is fenced, one of its commands is not allowed here, it needs a plan first), the messages go
/// into a run without the card, once. A claim with the card alone still starts nothing.
/// </summary>
public sealed class CardThatCannotStartTests
{
    private const string Handle = "claude-web-1";
    private const string Card = "BIM-1";

    public enum Why { Fenced, TokenRefused, CommandNotAllowed, NeedsPlan }

    /// <summary>The board hands out the messages in the first claim only, and the card in every one: it could loop.</summary>
    private static HostHarness Board(Why why, params long[] messages)
    {
        var h = new HostHarness(c =>
        {
            c.DeviceName = "Office PC";
            c.Agents[Handle] = new AgentLocalConfig { Supervised = true };
        });
        h.AddAgent();
        var device = h.Config.Current.DeviceId!.Value.ToString();
        var claims = 0;
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), Card, Interlocked.Increment(ref claims) == 1 ? messages : []) with
        {
            CurrentCard = new CurrentCard(Card, "Add migration", "In progress", "Prompt of the card", 4, "claimed", true, device, PlanRequired: why == Why.NeedsPlan),
            CardClaimed = true,
        };
        var stale = new ServerApiException(409, "fenced: stale fence");
        if (why == Why.Fenced) h.Api.RunStepFailure = _ => stale;
        if (why == Why.TokenRefused) h.AgentTokens.MintFailure = stale;
        if (why == Why.CommandNotAllowed)
        {
            var spec = JsonSerializer.Serialize(new { verify = new { build = "make all" } });
            h.Api.CardRuns = key => key == Card ? new CardRunDto(Card, "doing", "active", 4, "claimed", device, 0, 3, null, spec) : null;
        }

        return h;
    }

    private static WakeOutcome Ends(Why why) => why switch
    {
        Why.CommandNotAllowed => WakeOutcome.CommandsNotAllowed,
        Why.NeedsPlan => WakeOutcome.NeedsPlan,
        _ => WakeOutcome.Fenced,
    };

    [Theory]
    [InlineData(Why.Fenced)]
    [InlineData(Why.TokenRefused)]
    [InlineData(Why.CommandNotAllowed)]
    [InlineData(Why.NeedsPlan)]
    public async Task Messages_claimed_with_a_card_that_cannot_start_reach_one_run_without_the_card(Why why)
    {
        using var h = Board(why, 7, 8);

        var (wake, process) = await h.StartRunAsync();

        var prompt = process.Spec.StdIn!;
        prompt.ShouldContain("Body 7");
        prompt.ShouldContain("Body 8");
        prompt.ShouldNotContain("## Current card");
        prompt.ShouldNotContain("Prompt of the card");
        prompt.ShouldNotContain("Current card: BIM-1"); // the hand-over note of a first session
        prompt.ShouldNotContain("Your last run was interrupted");
        h.Host.Find(Handle)!.Card.ShouldBeNull();
        process.ExitWith(0);
        var run = await wake.Run!;
        run.Card.ShouldBeNull();
        run.MessageNumbers.ShouldBe([7, 8]);

        // The board gives out the card again, now alone: no run, and nothing of the first messages comes back.
        await h.EndedAsync();
        (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(Ends(why));
        h.Runner.Started.Count.ShouldBe(1);
        var agent = h.Host.Find(Handle)!;
        (agent.ResumeInterrupted, agent.InterruptedMessages.Count, agent.ClaimedMessages.Count).ShouldBe((false, 0, 0));
    }

    [Theory]
    [InlineData(Why.Fenced)]
    [InlineData(Why.TokenRefused)]
    [InlineData(Why.CommandNotAllowed)]
    [InlineData(Why.NeedsPlan)]
    public async Task The_card_alone_starts_nothing_and_is_claimed_once(Why why)
    {
        using var h = Board(why);

        (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(Ends(why));

        h.Runner.Started.ShouldBeEmpty();
        h.Api.ClaimCalls.Count.ShouldBe(1);
        h.Host.Find(Handle)!.Card.ShouldBeNull();
    }

    [Fact]
    public async Task Messages_an_earlier_start_left_behind_go_into_that_run_too()
    {
        using var h = Board(Why.NeedsPlan);
        var agent = h.Host.Find(Handle)!;
        agent.ResumeInterrupted = true;
        agent.InterruptedUnseen = true;
        agent.InterruptedCard = Card;
        agent.InterruptedMessages = [5];

        var (wake, process) = await h.StartRunAsync();

        process.Spec.StdIn!.ShouldContain("#5");
        process.Spec.StdIn!.ShouldNotContain(Card);
        process.ExitWith(0);
        (await wake.Run!).TookOver.ShouldBe([5]);
        agent.InterruptedMessages.ShouldBeEmpty();
    }
}
