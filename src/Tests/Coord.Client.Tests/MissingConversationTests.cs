using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3497: Claude Code has no conversation with the id it is told to resume: the client starts a new one at once with the same
/// messages, and never asks for the id of a session that began in a window.
/// </summary>
public sealed class MissingConversationTests : IDisposable
{
    private const string Agent = "claude-web-1";

    private static readonly TimeSpan Work = TimeSpan.FromMinutes(5);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "coord-missingconversation-" + Guid.NewGuid().ToString("N"));

    /// <summary>What Claude Code 2.1.358 answers (exit code 1), with the fields the client reads.</summary>
    private const string Missing =
        """{"type":"result","subtype":"error_during_execution","is_error":true,"num_turns":0,"session_id":"f26de1bf-f2df-414a-a0e7-a93862ef6d93","total_cost_usd":0,"usage":{"input_tokens":0,"output_tokens":0},"errors":["No conversation found with session ID: f26de1bf-f2df-414a-a0e7-a93862ef6d93"],"startup_failure_reason":"resume_target_not_found"}""";

    private const string MissingText = "No conversation found with session ID: f26de1bf-f2df-414a-a0e7-a93862ef6d93";

    /// <summary>The agent has a session; then the board gives each queued message out once, like the real one.</summary>
    private static async Task<(HostHarness Harness, RunRecord First)> WithSessionAsync(AgentStateStore? store = null)
    {
        var h = new HostHarness(store: store);
        h.AddAgent();
        var first = await h.RunOnceAsync(0, Work);
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-none", "BIM-1");
        return (h, first);
    }

    private static List<string> StatusLines(HostHarness h)
    {
        lock (h.Api.ToolCalls) return [.. h.Api.ToolCalls.Where(c => c.Tool == "board_status").Select(c => JsonSerializer.Serialize(c.Args))];
    }

    private static async Task<RunRecord> NotFoundAsync(HostHarness h, params string[] output)
    {
        var (wake, process) = await h.StartRunAsync();
        foreach (var line in output) process.Emit(line);
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        process.ExitWith(1);
        return await wake.Run!;
    }

    [Theory]
    [InlineData(Missing)]
    [InlineData(MissingText)] // an older Claude Code, and the error output
    public async Task A_missing_conversation_starts_a_new_one_at_once_with_the_same_messages(string answer)
    {
        var (h, first) = await WithSessionAsync();
        using var _ = h;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-7", "BIM-1", 7, 8));

        var failed = await NotFoundAsync(h, answer);

        failed.FreshSession.ShouldBeFalse();
        failed.SessionId.ShouldBe(first.SessionId);
        failed.Error!.ShouldStartWith(SessionContinuity.ConversationGone);
        // The clock stands still: no pause, and no second message was needed.
        await HostHarness.Eventually(() => h.Runner.Started.Count == 3 && h.Host.Find(Agent)!.RunTask is not null);
        var spec = h.Runner.Last.Spec;
        spec.Args.ShouldNotContain("--resume");
        spec.StdIn!.ShouldContain("It could not start, so nothing was done in it on BIM-1");
        spec.StdIn!.ShouldContain("These messages were meant for it and are not settled yet: #7, #8");
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain(SessionContinuity.ConversationGone);
        var a = h.Host.Find(Agent)!;
        (a.StartFailures, a.DiedRuns, a.BackoffLevel, a.BackoffUntil).ShouldBe((0, 0, 0, null));
        await HostHarness.Eventually(() => StatusLines(h).Count == 1);
        StatusLines(h).Single().ShouldContain("started a new conversation on BIM-1: ");

        // The new conversation goes on from here.
        var task = a.RunTask!;
        h.Clock.Advance(Work);
        h.Runner.Last.ExitWith(0);
        await task;
        a.ResumeInterrupted.ShouldBeFalse();
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-9", "BIM-1", 9));
        var next = await h.RunOnceAsync(0, Work);
        next.FreshSession.ShouldBeFalse();
        next.SessionId.ShouldNotBe(first.SessionId);
        h.Runner.Last.Spec.Args.ShouldBe(["--resume", next.SessionId.ToString()]);
        StatusLines(h).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_message_that_comes_meanwhile_is_in_the_new_conversation_too()
    {
        var (h, _) = await WithSessionAsync();
        using var __ = h;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-7", "BIM-1", 7));
        var (wake, process) = await h.StartRunAsync();
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-8", "BIM-1", 8));
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Queued);

        process.Emit(Missing);
        process.ExitWith(1);
        await wake.Run!;

        await HostHarness.Eventually(() => h.Runner.Started.Count == 3);
        var prompt = h.Runner.Last.Spec.StdIn!;
        prompt.ShouldContain("are not settled yet: #7");
        prompt.ShouldContain("## New messages (1)");
        prompt.ShouldContain("#8");
    }

    [Fact]
    public async Task An_agent_that_was_paused_meanwhile_gets_its_message_in_the_new_conversation_later_also_after_a_client_restart()
    {
        var path = Path.Combine(_dir, AgentStateStore.FileName);
        using (var store = new AgentStateStore(path))
        {
            var (before, _) = await WithSessionAsync(store);
            using var __ = before;
            before.Api.Claims.Enqueue(FakeServerApi.Batch("fp-7", "BIM-1", 7));
            var (wake, process) = await before.StartRunAsync();
            before.Host.Pause(Agent).ShouldBeTrue();
            process.Emit(Missing);
            process.ExitWith(1);
            await wake.Run!;
            before.Runner.Started.Count.ShouldBe(2);
        }

        using var store2 = new AgentStateStore(path);
        using var after = new HostHarness(store: store2);
        after.AddAgent();
        after.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-none", "BIM-1");
        after.Host.Resume(Agent);

        await HostHarness.Eventually(() => after.Runner.Started.Count == 1);
        after.Runner.Last.Spec.Args.ShouldNotContain("--resume");
        after.Runner.Last.Spec.StdIn!.ShouldContain("These messages were meant for it and are not settled yet: #7");
    }

    [Fact]
    public async Task A_run_that_worked_and_only_mentions_the_words_keeps_its_conversation()
    {
        var (h, first) = await WithSessionAsync();
        using var _ = h;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-7", "BIM-1", 7));

        await NotFoundAsync(h, $$"""{"type":"system","subtype":"init","session_id":"{{first.SessionId}}"}""", MissingText);

        h.Host.Find(Agent)!.NewConversationBecause.ShouldBeNull();
        h.Host.Find(Agent)!.BackoffUntil.ShouldNotBeNull();
        h.Runner.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Another_failed_resume_keeps_the_rule_of_one_more_try_after_a_pause()
    {
        var (h, first) = await WithSessionAsync();
        using var _ = h;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-7", "BIM-1", 7));

        await NotFoundAsync(h, "Error: something else");

        var a = h.Host.Find(Agent)!;
        a.StartFailures.ShouldBe(1);
        a.BackoffUntil.ShouldNotBeNull();
        h.Runner.Started.Count.ShouldBe(2);
        a.BackoffUntil = null;
        var retry = await h.RunOnceAsync(0, Work);
        retry.FreshSession.ShouldBeFalse();
        h.Runner.Last.Spec.Args.ShouldBe(["--resume", first.SessionId.ToString()]);
    }

    /// <summary>The cause seen on 29 Dec: the client asked for the id it had made up when the window attached.</summary>
    [Fact]
    public async Task A_session_that_began_in_a_window_is_not_resumed_by_the_clients_own_id()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (_, window, runId) = await h.Host.AttachAsync(Agent, ownerPid: Environment.ProcessId);
        await h.Host.DetachAsync(runId, 0);

        var run = await h.RunOnceAsync(0, Work);

        run.FreshSession.ShouldBeTrue();
        run.SessionId.ShouldNotBe(window);
        h.Runner.Last.Spec.Args.ShouldBe(["--session-id", run.SessionId.ToString()]);
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain(SessionContinuity.BegunInWindow);
        (await h.RunOnceAsync(0, Work)).SessionId.ShouldBe(run.SessionId);
    }

    [Fact]
    public async Task A_window_on_a_session_the_client_began_changes_nothing()
    {
        var (h, first) = await WithSessionAsync();
        using var _ = h;
        var (_, window, runId) = await h.Host.AttachAsync(Agent, ownerPid: Environment.ProcessId);
        window.ShouldBe(first.SessionId);
        await h.Host.DetachAsync(runId, 0);
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-7", "BIM-1", 7));

        await h.RunOnceAsync(0, Work);

        h.Runner.Last.Spec.Args.ShouldBe(["--resume", first.SessionId.ToString()]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // a leftover in the temp folder does no harm
        }
    }
}
