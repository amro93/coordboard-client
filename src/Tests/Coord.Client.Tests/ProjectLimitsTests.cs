using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-3244: the project's run limits come with the board's agent list, and the computer's owner may set lower ones.</summary>
public sealed class ProjectLimitsTests
{
    private const string Agent = "claude-web-1";

    /// <summary>The board's agent list as the client syncs it, with the project's limits (none: an older board).</summary>
    private static void Sync(HostHarness h, int? minutes = null, int? repeats = null, int? tokens = null)
    {
        var a = h.Host.Find(Agent);
        h.Host.SyncAgents([new AgentInfo(a?.ParticipantId ?? Guid.NewGuid(), Agent, Agent, "fake", "opus", ["web"], false, false, null,
            ContextTokenLimit: tokens, MaxRunMinutes: minutes, UnreadRepeatLimit: repeats)]);
    }

    [Theory]
    [InlineData(null, 60, 60)] // an older board: client.json
    [InlineData(null, 30, 30)]
    [InlineData(5, 60, 5)]
    [InlineData(60, 30, 30)] // the owner's lower number counts
    [InlineData(90, 60, 90)] // 60 is what the client writes itself: no choice of the owner
    [InlineData(90, 120, 90)]
    [InlineData(480, 59, 59)]
    [InlineData(0, 45, 45)] // no limit a board sends
    public void The_lower_of_the_projects_and_the_computers_minutes_counts(int? project, int own, int counts) =>
        new ProjectLimits(RunMinutes: project).RunMinutesOn(new ClientConfig { MaxRunMinutes = own }).ShouldBe(counts);

    [Theory]
    [InlineData(null, 150_000, 150_000)]
    [InlineData(300_000, 150_000, 300_000)]
    [InlineData(300_000, 100_000, 100_000)]
    [InlineData(50_000, 100_000, 50_000)]
    public void The_same_for_the_context_tokens(int? project, int own, int counts) =>
        new ProjectLimits(ContextTokens: project).ContextTokensOn(new ClientConfig { ContextLimitTokens = own }).ShouldBe(counts);

    [Theory]
    [InlineData(5, 60, 5)] // nothing changed on the computer
    [InlineData(60, 30, 30)]
    [InlineData(null, 40, 40)] // an older board
    public async Task A_run_ends_at_the_limit_that_counts(int? project, int own, int minutes)
    {
        using var h = new HostHarness(c => c.MaxRunMinutes = own);
        Sync(h, minutes: project);
        var (wake, process) = await h.StartRunAsync();

        var worked = 0;
        for (; worked < 200 && !wake.Run!.IsCompleted; worked++)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        var run = await wake.Run!;
        process.Killed.ShouldBeTrue();
        (run.Result, run.Error).ShouldBe((RunResults.Timeout, $"run exceeded {minutes} min of work"));
        worked.ShouldBeGreaterThanOrEqualTo(minutes);
    }

    [Fact]
    public async Task The_projects_number_of_repeats_makes_an_agent_stuck()
    {
        using var h = new HostHarness();
        Sync(h, repeats: 5);
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-same", "BIM-1", 7);
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(3));

        for (var i = 1; i <= 4; i++) (await h.Host.WakeAsync(Agent, "push", TestContext.Current.CancellationToken)).Outcome.ShouldBe(WakeOutcome.SameUnread, $"repeat {i}");
        (await h.Host.WakeAsync(Agent, "push", TestContext.Current.CancellationToken)).Outcome.ShouldBe(WakeOutcome.Stuck);
        h.Api.Runs.Single(r => r.Report.Result == RunResults.Stuck).Report.Error.ShouldBe("same unread 5 times"); // the board's STUCK names it
    }

    [Fact]
    public async Task The_projects_context_limit_starts_a_fresh_session()
    {
        using var h = new HostHarness();
        Sync(h, tokens: 50_000);
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Agent,
            """{"type":"assistant","message":{"usage":{"input_tokens":60000,"output_tokens":100}}}""");

        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1))).FreshSession.ShouldBeTrue();
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain("> 50000 tokens");
    }

    [Fact]
    public void A_changed_limit_counts_from_the_next_list_and_an_empty_list_changes_nothing()
    {
        using var h = new HostHarness();
        Sync(h, minutes: 90, repeats: 5);
        h.Host.Limits.RunMinutesOn(h.Config.Current).ShouldBe(90);
        Sync(h, minutes: 20, repeats: 4);
        (h.Host.Limits.RunMinutesOn(h.Config.Current), h.Host.Limits.StuckAfter).ShouldBe((20, 4));
        h.Host.SyncAgents([]);
        h.Host.Limits.StuckAfter.ShouldBe(4);
        Sync(h);
        (h.Host.Limits.RunMinutesOn(h.Config.Current), h.Host.Limits.StuckAfter).ShouldBe((60, 3), "the board was put back to an older version");
    }
}
