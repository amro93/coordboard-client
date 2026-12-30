using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3801: the agent's program dies in the middle of a message. The board gives a claimed message out only once, so the
/// client itself starts the run again, with the messages it had read, at most <see cref="AgentHost.MaxDiedRetries"/> times;
/// then the board is told.
/// </summary>
public sealed class DiedRunTests : IDisposable
{
    private const string Agent = "claude-web-1";
    private static readonly TimeSpan Work = TimeSpan.FromMinutes(2); // longer than a fast failure

    private readonly string _dir = Directory.CreateTempSubdirectory("cb3801-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort: the state file may still be open
        }
    }

    /// <summary>The board gives message 7 out once, like the real one; afterwards nothing is new.</summary>
    private static HostHarness Harness(string? card = null, AgentStateStore? store = null, params long[] messages)
    {
        var h = new HostHarness(store: store);
        h.AddAgent();
        if (messages.Length > 0) h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-1", card, messages));
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", card);
        return h;
    }

    private static async Task DieAsync(HostHarness h, TimeSpan after, int code = 137)
    {
        h.Clock.Advance(after);
        var run = h.Host.Find(Agent)!.RunTask!;
        h.Runner.Last.ExitWith(code);
        await run;
    }

    /// <summary>Lets the pause go by and waits for run number <paramref name="n"/>.</summary>
    private static async Task NextRunAsync(HostHarness h, int n, TimeSpan pause)
    {
        h.Clock.Advance(pause);
        await HostHarness.Eventually(() => h.Runner.Started.Count == n && h.Host.Find(Agent)!.RunTask is not null);
    }

    private static List<RunReport> Reports(HostHarness h, string result)
    {
        lock (h.Api.Runs) return [.. h.Api.Runs.Select(r => r.Report).Where(r => r.Result == result)];
    }

    [Fact]
    public async Task A_program_that_dies_in_the_middle_of_a_message_is_started_again_with_that_message()
    {
        using var h = Harness(messages: 7);
        await h.StartRunAsync();

        await DieAsync(h, Work);

        h.Clock.Advance(AgentHost.DiedRetryPause - TimeSpan.FromSeconds(1));
        h.Runner.Started.Count.ShouldBe(1, "a short pause first");
        await NextRunAsync(h, 2, TimeSpan.FromSeconds(1));
        var prompt = h.Runner.Last.Spec.StdIn!;
        prompt.ShouldContain("Your program ended with an error while you were working");
        prompt.ShouldNotContain("The coord client stopped");
        prompt.ShouldContain("#7");

        // It ends well: nothing is started any more, and the count begins anew.
        await DieAsync(h, Work, code: 0);
        h.Host.Find(Agent)!.DiedRuns.ShouldBe(0);
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        h.Runner.Started.Count.ShouldBe(2);
        Reports(h, RunResults.Stuck).ShouldBeEmpty();
    }

    [Fact]
    public async Task After_three_more_tries_the_client_stops_and_the_board_is_told_which_messages_wait()
    {
        using var h = Harness("BIM-1", messages: [7, 8]);
        await h.StartRunAsync();
        for (var n = 2; n <= AgentHost.MaxDiedRetries + 1; n++)
        {
            await DieAsync(h, Work);
            await NextRunAsync(h, n, AgentHost.DiedRetryPause);
            h.Runner.Last.Spec.StdIn!.ShouldContain("#7, #8", customMessage: $"run {n} still knows them");
        }

        await DieAsync(h, Work);

        var stuck = Reports(h, RunResults.Stuck).ShouldHaveSingleItem();
        stuck.MessageNumbers.ShouldBe([7L, 8L]);
        stuck.Error!.ShouldContain("4 times in a row");
        h.Api.ToolCalls.Where(c => c.Tool == "task_update").Select(c => JsonSerializer.Serialize(c.Args))
            .ShouldHaveSingleItem().ShouldContain("BIM-1");
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        h.Runner.Started.Count.ShouldBe(AgentHost.MaxDiedRetries + 1);

        // A new message starts the agent again, and gets its own tries.
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-2", "BIM-1", 9));
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == AgentHost.MaxDiedRetries + 2);
        await DieAsync(h, Work);
        h.Host.Find(Agent)!.InterruptedMessages.ShouldBe([9L]);
    }

    [Fact]
    public async Task A_program_that_dies_at_once_waits_for_its_back_off_and_then_has_the_message()
    {
        using var h = Harness(messages: 7);
        await h.StartRunAsync();

        await DieAsync(h, TimeSpan.FromSeconds(5), code: 1);

        h.Clock.Advance(TimeSpan.FromSeconds(50));
        h.Runner.Started.Count.ShouldBe(1, "the back-off is one minute");
        await NextRunAsync(h, 2, TimeSpan.FromSeconds(10));
        h.Runner.Last.Spec.StdIn!.ShouldContain("#7");
    }

    [Fact]
    public async Task A_run_that_a_person_stopped_or_that_had_nothing_to_do_is_not_started_again()
    {
        using (var stopped = Harness(messages: 7))
        {
            var (wake, _) = await stopped.StartRunAsync();
            stopped.Clock.Advance(Work);
            stopped.Host.StopAgent(Agent, kill: true).ShouldBeTrue();
            await wake.Run!;
            stopped.Host.Find(Agent)!.ResumeInterrupted.ShouldBeFalse();
            stopped.Host.Find(Agent)!.DiedRuns.ShouldBe(0);
        }

        using var idle = Harness();
        var run = await idle.Host.WakeByHandAsync(Agent);
        run.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => idle.Runner.Started.Count == 1);
        await DieAsync(idle, Work);
        idle.Host.Find(Agent)!.ResumeInterrupted.ShouldBeFalse();
    }

    [Fact]
    public async Task A_program_that_never_started_did_not_die_and_its_message_comes_again()
    {
        using (var never = Harness(messages: 7))
        {
            never.Runner.FailStart = true;
            await (await never.Host.WakeAsync(Agent, "push")).Run!;
            never.Host.Find(Agent)!.DiedRuns.ShouldBe(0);
            // CB-3497: the board gave the message out, but no agent has seen it.
            never.Host.Find(Agent)!.InterruptedMessages.ShouldBe([7L]);
            never.Runner.FailStart = false;
            await NextRunAsync(never, 1, TimeSpan.FromMinutes(1));
            var prompt = never.Runner.Last.Spec.StdIn!;
            prompt.ShouldContain("It could not start, so nothing was done in it");
            prompt.ShouldContain("These messages were meant for it and are not settled yet: #7");
            await DieAsync(never, Work, code: 0);
            never.Host.Find(Agent)!.ResumeInterrupted.ShouldBeFalse();
        }

        using var h = Harness(messages: 7);
        await h.StartRunAsync();
        await DieAsync(h, Work);
        h.Runner.FailStart = true;
        await (await h.Host.WakeAsync(Agent, "retry")).Run!;
        h.Host.Find(Agent)!.DiedRuns.ShouldBe(2);
        h.Host.Find(Agent)!.ResumeInterrupted.ShouldBeTrue();
        h.Host.Find(Agent)!.InterruptedMessages.ShouldBe([7L]);
    }

    [Fact]
    public async Task A_client_that_restarts_during_the_pause_still_resumes_the_run_and_keeps_the_count()
    {
        var path = Path.Combine(_dir, "state.db");
        using (var store = new AgentStateStore(path))
        using (var before = Harness(store: store, messages: 7))
        {
            await before.StartRunAsync();
            await DieAsync(before, Work);
        }

        using var store2 = new AgentStateStore(path);
        using var after = Harness(store: store2);
        after.Host.Find(Agent)!.DiedRuns.ShouldBe(1);
        (await after.Host.WakeAsync(Agent, "client start")).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => after.Runner.Started.Count == 1);
        after.Runner.Last.Spec.StdIn!.ShouldContain("#7");
    }
}
