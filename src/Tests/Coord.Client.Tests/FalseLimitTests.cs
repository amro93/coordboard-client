using Coordboard.Client.Agents;
using Coordboard.Client.Config;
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

    private const string Other = "kilo-web";

    /// <summary>CB-4101: one agent's limit pauses the app, and a message for the other one is turned away.</summary>
    private static async Task<Guid> TurnedAwayAsync(HostHarness h)
    {
        var id = h.AddAgent(Agent);
        h.AddAgent(Other);
        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), Agent, "Error: usage limit reached, try again in 2 hours");
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.LimitTakenAt is not null);
        (await h.Host.WakeAsync(Other, "push message")).Outcome.ShouldBe(WakeOutcome.SlotsBusy);
        h.Host.View(h.Host.Find(Other)!).StatusDetail!.ShouldContain("work is waiting for this agent");
        h.Clock.Advance(TimeSpan.FromSeconds(15));
        return id;
    }

    [Fact]
    public async Task An_agent_the_pause_turned_away_runs_at_once_when_the_board_clears_the_other_ones_limit()
    {
        using var h = TextApp();
        var id = await TurnedAwayAsync(h);

        h.Host.SyncAgents([Info(id, Agent, null), Info(h.Host.Find(Other)!.ParticipantId, Other, null)]);

        await HostHarness.Eventually(() => h.Host.Find(Other)!.Running); // the clock stands still: not its timer
        h.Host.Find(Other)!.NextWakeAt.ShouldBeNull();
        h.Host.View(h.Host.Find(Other)!).Status.ShouldBe("working");
    }

    [Fact]
    public async Task An_agent_the_pause_turned_away_waits_for_the_new_end_when_the_board_shortens_the_limit()
    {
        using var h = TextApp();
        var id = await TurnedAwayAsync(h);
        var end = h.Clock.GetUtcNow().AddMinutes(30);

        h.Host.SyncAgents([Info(id, Agent, end), Info(h.Host.Find(Other)!.ParticipantId, Other, null)]);

        await HostHarness.Eventually(() => h.Host.Find(Other)!.NextWakeAt == end);
        var view = h.Host.View(h.Host.Find(Other)!);
        view.Status.ShouldBe("waiting");
        view.StatusDetail!.ShouldContain($"until {end:u}");
        h.Clock.Advance(TimeSpan.FromMinutes(30));
        await HostHarness.Eventually(() => h.Host.Find(Other)!.Running);
    }

    [Fact]
    public async Task An_agent_nothing_waits_for_is_not_started_when_the_pause_ends()
    {
        using var h = TextApp();
        var id = await TurnedAwayAsync(h);
        h.AddAgent("kilo-free");

        h.Host.SyncAgents([Info(id, Agent, null), Info(h.Host.Find(Other)!.ParticipantId, Other, null), Info(h.Host.Find("kilo-free")!.ParticipantId, "kilo-free", null)]);

        await HostHarness.Eventually(() => h.Host.Find(Other)!.Running);
        h.Host.Find("kilo-free")!.LastWakeAt.ShouldBeNull();
        h.Host.View(h.Host.Find("kilo-free")!).Status.ShouldBe("idle");
    }

    [Fact]
    public async Task An_agent_of_another_project_on_this_computer_runs_too_when_the_limit_is_cleared()
    {
        var shared = new MachineSlots(new ConfigStore(null, new ClientConfig()), new Microsoft.Extensions.Time.Testing.FakeTimeProvider(HostHarness.Start));
        using var bim = new HostHarness(cfg => cfg.Adapters["fake"].Parser = "text", slots: shared);
        using var cb2 = new HostHarness(cfg => cfg.Project = "CB2", slots: shared);
        var id = bim.AddAgent(Agent);
        cb2.AddAgent(Other);
        await bim.RunOnceAsync(1, TimeSpan.FromSeconds(5), Agent, "Error: usage limit reached, try again in 2 hours");
        await HostHarness.Eventually(() => bim.Host.Find(Agent)!.LimitTakenAt is not null);
        (await cb2.Host.WakeAsync(Other, "push message")).Outcome.ShouldBe(WakeOutcome.SlotsBusy);

        bim.Host.SyncAgents([Info(id, Agent, null)]);

        await HostHarness.Eventually(() => cb2.Host.Find(Other)!.Running);
    }

    [Fact]
    public async Task An_agent_whose_work_waits_for_a_run_slot_is_not_shown_as_idle()
    {
        using var h = new HostHarness(cfg => cfg.RunSlots["fake"] = 1);
        h.AddAgent(Agent);
        h.AddAgent(Other);
        var (_, running) = await h.StartRunAsync(Agent);
        h.Host.View(h.Host.Find(Other)!).Status.ShouldBe("idle");
        (await h.Host.WakeAsync(Other, "push message")).Outcome.ShouldBe(WakeOutcome.SlotsBusy);

        var view = h.Host.View(h.Host.Find(Other)!);
        view.Status.ShouldBe("waiting");
        view.StatusDetail!.ShouldContain("run slots of this machine are taken");
        var report = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, Path.GetTempPath()).Build(h.Host.Find(Other)!);
        report.Status.ShouldBe("waiting"); // the board says so too
        report.StatusReason!.ShouldContain("work is waiting for this agent");

        running.ExitWith(0);
        await HostHarness.Eventually(() => h.Slots.Running().Count == 0);
        h.Clock.Advance(MachineSlots.Retry);
        await HostHarness.Eventually(() => h.Host.Find(Other)!.Running);
    }
}
