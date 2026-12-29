using Coordboard.Client.Agents;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-434: 2026-11-28 06:09 a kilo-dev headless run (text parser) ended ok, but its prose mentioned a usage limit, and the
/// client reported a 1-hour limit: the board took kilo-dev off its card. Only a failed run can report a limit.
/// </summary>
public sealed class FalseLimitTests
{
    private const string Agent = "kilo-dev";

    private static HostHarness TextApp() => new(cfg => cfg.Adapters["fake"].Parser = "text");

    [Fact]
    public async Task A_successful_run_that_talks_about_a_usage_limit_reports_no_limit()
    {
        using var h = TextApp();
        h.AddAgent(Agent);

        var run = await h.RunOnceAsync(0, TimeSpan.FromMinutes(3), Agent,
            "Reviewed CB-425: the client now reports a usage limit only from the app's error output.",
            "Done.");

        run.Result.ShouldBe(RunResults.Ok);
        h.Api.Limits.ShouldBeEmpty();
        h.Host.Find(Agent)!.LimitUntil.ShouldBeNull();
    }

    [Fact]
    public async Task A_failed_run_that_says_usage_limit_still_reports_the_limit()
    {
        using var h = TextApp();
        h.AddAgent(Agent);

        var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), Agent, "Error: usage limit reached, try again in 2 hours");

        run.Result.ShouldBe(RunResults.Error);
        await HostHarness.Eventually(() => h.Api.Limits.Count == 1);
        h.Api.Limits.Single().Handle.ShouldBe(Agent);
        h.Host.Find(Agent)!.LimitUntil.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_limit_the_board_cleared_is_cleared_in_the_client_too()
    {
        using var h = TextApp();
        var id = h.AddAgent(Agent);
        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), Agent, "Error: usage limit reached, try again in 2 hours");
        h.Host.Find(Agent)!.LimitUntil.ShouldNotBeNull();

        // The board no longer has a limit for the agent (a project admin cleared it): the next sync clears it here.
        h.Host.SyncAgents([new AgentInfo(id, Agent, Agent, "fake", "opus", ["web"], false, false, null)]);

        h.Host.Find(Agent)!.LimitUntil.ShouldBeNull();
    }

    [Fact]
    public async Task A_limit_the_board_cleared_no_longer_holds_the_app_on_this_computer()
    {
        using var h = TextApp();
        var id = h.AddAgent(Agent);
        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), Agent, "Error: usage limit reached, try again in 2 hours");
        var until = h.Host.Find(Agent)!.LimitUntil;
        AgentInfo Info(DateTimeOffset? limit) => new(id, Agent, Agent, "fake", "opus", ["web"], false, false, limit);
        h.Host.SyncAgents([Info(until)]);
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.AtLimit);

        h.Host.SyncAgents([Info(null)]);

        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking is false);
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldNotBe(WakeOutcome.SlotsBusy);
    }

    private static AgentInfo Info(Guid id, string handle, DateTimeOffset? limit) => new(id, handle, handle, "fake", "opus", ["web"], false, false, limit);

    [Fact]
    public async Task A_limit_cleared_before_the_first_list_after_its_report_lets_the_app_run_again()
    {
        // CB-3925: reported at 13:28:11, cleared at 13:28:30; no list had shown the limit, so only a restart helped.
        using var h = TextApp();
        var id = h.AddAgent(Agent);
        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), Agent, "Error: usage limit reached, try again in 2 hours");
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.LimitTakenAt is not null);
        h.Slots.PausedUntil("fake").ShouldNotBeNull();
        h.Clock.Advance(TimeSpan.FromSeconds(19));

        h.Host.SyncAgents([Info(id, Agent, null)], h.Clock.GetUtcNow());

        h.Slots.PausedUntil("fake").ShouldBeNull();
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Waking is false);
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldNotBe(WakeOutcome.SlotsBusy);
    }

    [Fact]
    public async Task A_list_asked_for_before_the_report_lifts_nothing_and_the_next_one_does()
    {
        using var h = TextApp();
        var id = h.AddAgent(Agent);
        var before = h.Clock.GetUtcNow();
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), Agent, "Error: usage limit reached, try again in 2 hours");
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.LimitTakenAt is not null);

        h.Host.SyncAgents([Info(id, Agent, null)], before);
        h.Slots.PausedUntil("fake").ShouldNotBeNull();

        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Host.SyncAgents([Info(id, Agent, null)], h.Clock.GetUtcNow());
        h.Slots.PausedUntil("fake").ShouldBeNull();
    }

    [Fact]
    public void A_fresh_limit_is_not_lifted_by_a_list_that_ends_an_older_one()
    {
        var now = new DateTimeOffset(2026, 12, 29, 13, 0, 0, TimeSpan.Zero);
        var a = new AgentState(Agent);
        a.TakeBoardLimit(now.AddHours(1), now, now).ShouldBeFalse();
        a.FoundLimit(now.AddHours(5)); // not reported yet

        a.TakeBoardLimit(null, now.AddMinutes(1), now.AddMinutes(1)).ShouldBeFalse();

        a.LimitTakenAt = now.AddMinutes(2);
        a.TakeBoardLimit(null, now.AddMinutes(1), now.AddMinutes(3)).ShouldBeFalse();
        a.TakeBoardLimit(null, now.AddMinutes(3), now.AddMinutes(3)).ShouldBeTrue();
    }

    [Fact]
    public void The_boards_own_copy_of_the_limit_is_not_a_shorter_one()
    {
        var now = new DateTimeOffset(2026, 12, 29, 13, 0, 0, TimeSpan.Zero);
        var found = now.AddHours(2).AddTicks(1234567);
        var a = new AgentState(Agent);
        a.FoundLimit(found);
        a.LimitTakenAt = now;

        a.TakeBoardLimit(found.AddTicks(-7), now.AddSeconds(5), now.AddSeconds(5)).ShouldBeFalse(); // whole microseconds
        a.TakeBoardLimit(now.AddHours(1), now.AddSeconds(9), now.AddSeconds(9)).ShouldBeTrue();
    }

    [Fact]
    public async Task Another_agent_of_the_app_says_that_the_app_is_paused_on_this_computer()
    {
        using var h = TextApp();
        var id = h.AddAgent(Agent);
        h.AddAgent("kilo-web");
        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), Agent, "Error: usage limit reached, try again in 2 hours");
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.LimitTakenAt is not null);

        var view = h.Host.View(h.Host.Find("kilo-web")!);
        view.Status.ShouldBe("waiting");
        view.StatusDetail!.ShouldContain("fake is paused on this computer until");

        h.Host.SyncAgents([Info(id, Agent, null), Info(h.Host.Find("kilo-web")!.ParticipantId, "kilo-web", null)]);
        h.Host.View(h.Host.Find("kilo-web")!).StatusDetail.ShouldBeNull();
    }
}
