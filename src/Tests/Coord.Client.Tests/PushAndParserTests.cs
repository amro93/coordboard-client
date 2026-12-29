using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

public sealed class PushListenerTests
{
    [Fact]
    public void Reconnect_delay_doubles_up_to_a_minute()
    {
        Enumerable.Range(0, 8).Select(i => PushListener.ReconnectDelay(i).TotalSeconds)
            .ShouldBe([1, 2, 4, 8, 16, 32, 60, 60]);
    }

    [Fact]
    public async Task Reconnects_with_back_off_and_wakes_the_agent_on_a_message_event()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = n => n >= 4 ? live : null; // first three connects fail
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1 && push.State.StartsWith("reconnecting"));
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await HostHarness.Eventually(() => h.Api.PushConnects == 2);
        await HostHarness.Eventually(() => push.State == "reconnecting in 2s");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        h.Api.PushConnects.ShouldBe(2); // still waiting: the second delay is 2 s
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await HostHarness.Eventually(() => h.Api.PushConnects == 3);
        await HostHarness.Eventually(() => push.State == "reconnecting in 4s");
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        await HostHarness.Eventually(() => h.Api.PushConnects == 4);

        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}""")));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        push.State.ShouldBe("live");

        // The stream drops: back-off starts again from 1 s.
        live.Writer.TryComplete();
        await HostHarness.Eventually(() => push.State == "reconnecting in 1s");

        await cts.CancelAsync();
        await loop;
        push.State.ShouldBe("off");
    }

    [Fact]
    public async Task CB2871_a_pause_during_a_held_claim_starts_no_run_and_the_listener_keeps_going()
    {
        // The claim of the wake is held (a start in progress). The board's pause must still reach the agent meanwhile.
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var claim = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = _ => claim.Task;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);

        await push.DispatchAsync(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}""")), default);
        await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1);

        await push.DispatchAsync(new PushEvent("control", Json.Parse($$"""{"kind":"pause","participantId":"{{pid}}"}""")), default);
        h.Log.Snapshot(e => e.Message.Contains("paused by the board", StringComparison.Ordinal)).ShouldHaveSingleItem();

        claim.SetResult(FakeServerApi.Batch("fp-1", "BIM-1", 1));
        await push.WakesIdleAsync();
        h.Runner.Started.ShouldBeEmpty("the board paused the agent during its start: no run begins");
    }

    [Fact]
    public async Task CB2871_a_board_stop_during_a_held_claim_starts_no_run()
    {
        // The board's own agent.stop command, sent through the listener as the push stream delivers it.
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var claim = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = _ => claim.Task;
        var actions = new StopActions(h.Host);
        var commands = new BoardCommandRunner(h.Api, h.Config, actions, h.Log);
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, commands: commands);

        await push.DispatchAsync(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}""")), default);
        await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1);

        var stop = JsonSerializer.SerializeToElement(new
        {
            kind = "command", id = Guid.NewGuid(), deviceId = h.Config.Current.DeviceId!.Value,
            command = "agent.stop", agent = "claude-web-1", force = true,
        });
        await push.DispatchAsync(new PushEvent("control", stop), default);
        await actions.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));

        claim.SetResult(FakeServerApi.Batch("fp-1", "BIM-1", 1));
        await push.WakesIdleAsync();
        h.Runner.Started.ShouldBeEmpty("a STOP during the start cancels it: no run begins");
    }

    /// <summary>The board actions of a client: a STOP pauses the agent and stops its start (as BoardActions does).</summary>
    private sealed class StopActions(AgentHost host) : IBoardCommandActions
    {
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool InTurn(string handle) => false;
        public bool IsKilo(string handle) => false;
        public bool IsHandAttached(string handle) => false;
        public bool Knows(string handle) => true;
        public Task<string> StartAsync(string handle, CancellationToken ct) => Task.FromResult("started");

        public string Stop(string handle)
        {
            host.Pause(handle);
            host.StopAgent(handle, kill: false);
            Stopped.TrySetResult();
            return "stopped";
        }

        public Task<BoardCommandOutcome> RestartAsync(string handle, CancellationToken ct) => Task.FromResult(new BoardCommandOutcome("done", "restarted"));
        public Task<BoardCommandOutcome> OpenWindowAsync(string handle, Func<string, Task>? progress, CancellationToken ct) => Task.FromResult(new BoardCommandOutcome("done", "window open"));
        public string Fresh(string handle) => "fresh next wake";
        public Task<BoardCommandOutcome> FixAsync(CancellationToken ct) => Task.FromResult(new BoardCommandOutcome("done", "healthy now"));
        public void RestartClient() { }
    }

    [Fact]
    public async Task CB2871_a_poll_during_a_held_claim_asks_from_the_position_in_memory()
    {
        // The board answers a poll with the message 5; its claim is held. The next poll must ask after 5 (applied), not 4
        // (saved), and an empty answer waits on the clock instead of asking again at once.
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var streams = new List<Channel<PushEvent>>();
        h.Api.PushFactory = _ =>
        {
            var c = Channel.CreateUnbounded<PushEvent>();
            lock (streams) streams.Add(c);
            return c;
        };
        h.Api.PollAnswers.Enqueue(new PushPollResult(5, false, null,
            [new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 5)]));
        var claim = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = _ => claim.Task;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        for (var cut = 1; cut <= PushListener.DropsBeforePoll; cut++)
        {
            await HostHarness.Eventually(() => h.Api.PushConnects == cut);
            var stream = streams[cut - 1];
            stream.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":4}""")));
            await HostHarness.Eventually(() => state.LastSeq("BIM") == 4);
            stream.Writer.TryComplete(); // a proxy cuts it at once
            await HostHarness.Eventually(() => push.State == "reconnecting in 1s");
            h.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1 && h.Api.PollAfter.Count >= 2);
        h.Api.PollAfter[0].ShouldBe(4);
        h.Api.PollAfter[1].ShouldBe(5, "the poll asks after the applied event 5, its wake still runs");
        await Task.Delay(100);
        h.Api.PollAfter.Count.ShouldBe(2, "the empty answer waits on the clock: no poll goes out in a tight loop");

        claim.SetResult(FakeServerApi.Batch("fp-1", "BIM-1", 1));
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 5);
        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task CB2871_an_event_for_a_second_agent_is_handled_while_the_first_claim_is_held()
    {
        using var h = new HostHarness();
        var pid1 = h.AddAgent("claude-web-1");
        var pid2 = h.AddAgent("claude-web-2");
        var first = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Api.AsyncClaimFactory = _ => Interlocked.Increment(ref calls) == 1
            ? first.Task
            : Task.FromResult(FakeServerApi.Batch("fp-2", "BIM-2", 2));
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);

        await push.DispatchAsync(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid1}}"}""")), default);
        await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1);

        await push.DispatchAsync(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid2}}"}""")), default);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Api.ClaimCalls.Select(c => c.Handle).ShouldContain("claude-web-2");

        first.SetResult(FakeServerApi.Batch("fp-1", "BIM-1", 1));
    }

    [Fact]
    public async Task CB2871_a_wake_still_running_keeps_the_saved_cursor_behind_its_event()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var claim = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = _ => claim.Task;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":4}""")));
        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 5));
        await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1);

        // A later event is applied while the wake of 5 still runs: the saved cursor stays before 5.
        live.Writer.TryWrite(new PushEvent("card", Json.Parse("""{"key":"BIM-1"}"""), 6));
        await HostHarness.Eventually(() => h.Log.Snapshot(e => e.Message.StartsWith("card ", StringComparison.Ordinal)).Count == 1);
        state.LastSeq("BIM").ShouldBe(4);

        claim.SetResult(FakeServerApi.Batch("fp-1", "BIM-1", 1));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1 && state.LastSeq("BIM") == 6);

        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task CB2871_the_client_ending_during_a_wake_leaves_its_event_for_the_board_to_replay()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var claim = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = _ => claim.Task;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":4}""")));
        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 5));
        await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1);

        await cts.CancelAsync();
        await loop;
        state.LastSeq("BIM").ShouldBe(4); // the wake of 5 never ended: the next connect asks the board for 5 again
    }

    [Fact]
    public async Task An_agent_nudge_wakes_the_agent_for_that_participant()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
        await push.DispatchAsync(new PushEvent("agent.nudge", Json.Parse($$"""{"event":"agent.nudge","participantId":"{{pid}}","agent":"claude-web-1","type":"message","messageId":"{{Guid.NewGuid()}}"}""")), default);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
    }

    [Fact]
    public async Task A_self_flagged_message_push_does_not_wake_the_agent_but_refreshes_local_inboxes()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
        var refreshed = 0;
        push.InboxChanged += () => refreshed++;
        await push.DispatchAsync(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}","self":true}""")), default);
        await Task.Delay(100);
        h.Runner.Started.Count.ShouldBe(0);
        refreshed.ShouldBe(1);
    }

    [Fact]
    public async Task After_a_reconnect_the_client_wakes_its_agents_once_to_catch_up()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = n => n >= 2 ? live : null; // the first connect fails (the board is restarting)
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => push.State.StartsWith("reconnecting"));
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await HostHarness.Eventually(() => h.Api.PushConnects == 2);

        // Any first event after the reconnect (not a message for the agent): the agent is woken to pick up what it missed.
        live.Writer.TryWrite(new PushEvent("hello", Json.Parse("{}")));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        push.State.ShouldBe("live");

        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task Reconnect_resumes_from_the_last_sequence_applied()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        var second = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = n => n == 1 ? live : second;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("{}")));
        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 5));
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 5);

        live.Writer.TryComplete();
        await HostHarness.Eventually(() => push.State == "reconnecting in 1s");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await HostHarness.Eventually(() => h.Api.PushConnects == 2);
        h.Api.PushLastSeq[0].ShouldBeNull(); // the first connect was a new client
        h.Api.PushLastSeq[1].ShouldBe(5);    // the reconnect resumes after it

        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_gap_in_live_events_reconnects_from_the_last_sequence()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        var second = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = n => n == 1 ? live : second;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":4}""")));
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 4);
        // The channel dropped the event after 4: the client must reconnect so the board replays from 4.
        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 6));
        await HostHarness.Eventually(() => h.Api.PushConnects == 2); // CB-30: at once, no back-off
        h.Api.PushLastSeq[1].ShouldBe(4);
        h.Runner.Started.Count.ShouldBe(0); // the skipped event is not applied before the replay

        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task An_event_already_applied_is_ignored()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("{}")));
        var message = new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 7);
        live.Writer.TryWrite(message);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1 && state.LastSeq("BIM") == 7);
        live.Writer.TryWrite(message); // a duplicate delivery of the same sequence
        await Task.Delay(150);
        h.Runner.Started.Count.ShouldBe(1);

        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task CB1880_an_event_the_client_cannot_handle_is_skipped_so_push_stays_live()
    {
        // v0.2.50: a board command with a null console session id threw in the client, the cursor stayed on it, and the
        // board replayed it on every reconnect and long-poll: no later event reached the device until its state was cleared.
        using var h = new HostHarness();
        h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        push.DeviceRevoked += () => throw new InvalidOperationException("cannot handle this one");
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":4}""")));
        live.Writer.TryWrite(new PushEvent("control", Json.Parse("""{"kind":"revoke-device"}"""), 5));
        live.Writer.TryWrite(new PushEvent("card", Json.Parse("""{"key":"BIM-1"}"""), 6));

        await HostHarness.Eventually(() => state.LastSeq("BIM") == 6);
        h.Api.PushConnects.ShouldBe(1); // no reconnect: the stream stayed live past the bad event
        h.Log.Snapshot(e => e.Kind == LogKinds.Error && e.Message.Contains("push event 5 (control, revoke-device) could not be handled and is skipped: cannot handle this one", StringComparison.Ordinal))
            .ShouldHaveSingleItem();

        await cts.CancelAsync();
        await loop;
    }

    [Theory]
    [InlineData("""{"participantId":null,"kind":null}""")]
    [InlineData("""{"participantId":42,"kind":7}""")]
    [InlineData("""{"participantId":"not-a-guid"}""")]
    public void CB1880_a_null_or_odd_participant_id_reads_as_none_and_never_throws(string data)
    {
        var e = new PushEvent("message", Json.Parse(data), 9);
        e.ParticipantId.ShouldBeNull();
        e.Kind.ShouldBeNull();
    }

    [Fact]
    public async Task CB1880_a_null_head_or_digest_end_does_not_stop_the_stream()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":null}""")));
        live.Writer.TryWrite(new PushEvent("digest", Json.Parse("""{"to":null,"missed":1,"kept":1}""")));
        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 3));

        await HostHarness.Eventually(() => h.Runner.Started.Count == 1 && state.LastSeq("BIM") == 3);
        h.Api.PushConnects.ShouldBe(1);

        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_resync_reloads_the_state_and_opens_after_its_sequence()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("{}")));
        live.Writer.TryWrite(new PushEvent("resync", Json.Parse("""{"seq":40}"""), 40));
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 40);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1); // it reloads (wakes) the agents once

        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task Revoke_device_control_stops_everything()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (wake, process) = await h.StartRunAsync();
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log);
        var revoked = false;
        push.DeviceRevoked += () => revoked = true;

        await push.DispatchAsync(new PushEvent("control", Json.Parse("""{"kind":"revoke-device"}""")), default);

        (await wake.Run!).Result.ShouldBe(RunResults.Killed);
        process.Killed.ShouldBeTrue();
        h.LocalTokens.TryResolve(process.Spec.Env["COORDBOARD_AGENT_TOKEN"], out _).ShouldBeFalse();
        revoked.ShouldBeTrue();
    }

    [Fact]
    public async Task Sse_reader_parses_events_and_skips_heartbeats()
    {
        var text = ": heartbeat\n\nid: 12\nevent: message\ndata: {\"participantId\":\"x\"}\n\n: hb\nevent: control\ndata: {\"kind\":\ndata: \"pause\"}\n\ndata: plain\n\n";
        var events = new List<(string Event, string? Id, string Data)>();
        await foreach (var e in SseReader.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), default))
        {
            events.Add(e);
        }

        events.ShouldBe([("message", "12", "{\"participantId\":\"x\"}"), ("control", null, "{\"kind\":\n\"pause\"}"), ("message", null, "plain")]);
    }

    [Fact]
    public async Task Sse_reader_with_an_idle_timeout_fails_a_stream_that_goes_silent()
    {
        using var silent = new SilentStream();
        var read = async () =>
        {
            await foreach (var _ in SseReader.ReadAsync(silent, default, TimeSpan.FromMilliseconds(50)))
            {
            }
        };

        await Should.ThrowAsync<TimeoutException>(read);
    }

    /// <summary>CB-89: a push connection that never delivers another line (half-open).</summary>
    private sealed class SilentStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(WaitAsync(ct));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WaitAsync(ct);
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }

        private static async Task<int> WaitAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return 0;
        }
    }
}

public sealed class AdapterTests
{
    private static readonly DateTimeOffset Now = HostHarness.Start;

    [Fact]
    public void Claude_code_template_builds_fresh_and_resume_commands_with_the_prompt_on_stdin()
    {
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);
        var session = Guid.NewGuid();
        // CB-1254: a folder linked to the board (its .mcp.json has the server); one without gets --mcp-config as well.
        var repo = Path.Combine(Path.GetTempPath(), "cb1254-linked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        Coordboard.Client.Setup.AgentLink.Link("claude", "claude-web-1", repo, "/opt/coordboard-client", null);
        var ctx = new RunContext("claude-web-1", "BIM", "opus", session, true, "PROMPT", repo, "cbl_x", "http://127.0.0.1:7788/mcp?project=BIM");

        var fresh = adapter.Build(ctx);
        fresh.FileName.ShouldBe("claude");
        fresh.Args.ShouldBe(["-p", "--output-format", "stream-json", "--verbose", "--session-id", session.ToString(),
            "--permission-prompt-tool", "mcp__coordboard__approval_request", "--allowedTools", "mcp__coordboard", "--model", "opus", "--input-format", "stream-json"]);
        fresh.StdIn.ShouldBe(TemplateAdapter.ClaudeMessage("PROMPT")); // CB-2351: streamed input, open for more messages
        fresh.WorkDir.ShouldBe(repo);
        fresh.Env["COORDBOARD_AGENT_TOKEN"].ShouldBe("cbl_x");
        fresh.Env["COORDBOARD_MCP_URL"].ShouldBe("http://127.0.0.1:7788/mcp?project=BIM");

        var resume = adapter.Build(ctx with { FreshSession = false, Model = null });
        resume.Args.ShouldBe(["-p", "--output-format", "stream-json", "--verbose", "--resume", session.ToString(),
            "--permission-prompt-tool", "mcp__coordboard__approval_request", "--allowedTools", "mcp__coordboard", "--input-format", "stream-json"]);
        Directory.Delete(repo, recursive: true);
    }

    [Fact]
    public void Generic_adapter_without_a_command_refuses_to_start()
    {
        // An app with no built-in adapter (Antigravity had none until CB-504) gets the generic one, which needs a command.
        var adapter = new TemplateAdapter("some-new-app", DefaultAdapters.Resolve(new ClientConfig(), "Some New App"));
        Should.Throw<InvalidOperationException>(() => adapter.Build(new RunContext("a", "BIM", null, Guid.NewGuid(), true, "p", null, "t", "u")))
            .Message.ShouldContain("adapters.some-new-app.command");
    }

    [Theory]
    [InlineData("Claude Code", "claude-code")]
    [InlineData("claude", "claude-code")]
    [InlineData("Kilo Code", "kilo-code")]
    [InlineData("codex", "codex")]
    [InlineData("Gemini CLI", "gemini-cli")]
    [InlineData("Antigravity", "antigravity")]
    public void App_names_map_to_adapters(string app, string key) => DefaultAdapters.NormalizeApp(app).ShouldBe(key);

    [Fact]
    public void Configured_adapter_overrides_the_default()
    {
        var cfg = new ClientConfig();
        cfg.Adapters["codex"] = new AdapterConfig { Command = "my-codex" };
        DefaultAdapters.Resolve(cfg, "Codex").Command.ShouldBe("my-codex");
    }

    [Fact]
    public void Claude_stream_json_usage_is_read()
    {
        var u = new RunUsage();
        OutputParsers.ParseClaudeStreamJson("""{"type":"system","subtype":"init"}""", u);
        OutputParsers.ParseClaudeStreamJson("""{"type":"assistant","message":{"usage":{"input_tokens":3,"cache_read_input_tokens":40000,"cache_creation_input_tokens":2000,"output_tokens":500},"content":[{"type":"text","text":"Working on it"}]}}""", u);
        OutputParsers.ParseClaudeStreamJson("""{"type":"result","result":"All done","usage":{"input_tokens":10,"cache_read_input_tokens":90000,"cache_creation_input_tokens":5000,"output_tokens":1200}}""", u);
        u.ContextTokens.ShouldBe(42503);
        u.TokensIn.ShouldBe(95010);
        u.TokensOut.ShouldBe(1200);
        u.LastText.ShouldBe("All done");
    }

    [Fact]
    public void Codex_json_usage_is_read()
    {
        var u = new RunUsage();
        OutputParsers.ParseCodexJson("""{"type":"item.completed","item":{"type":"agent_message","text":"Fixed"}}""", u);
        OutputParsers.ParseCodexJson("""{"type":"turn.completed","usage":{"input_tokens":1200,"cached_input_tokens":800,"output_tokens":300}}""", u);
        u.TokensIn.ShouldBe(1200);
        u.TokensOut.ShouldBe(300);
        u.LastText.ShouldBe("Fixed");
    }

    [Fact]
    public void Limit_with_epoch_reset_is_detected()
    {
        var u = new RunUsage();
        var reset = Now.AddHours(2);
        OutputParsers.DetectLimit($"Claude AI usage limit reached|{reset.ToUnixTimeSeconds()}", u, Now);
        u.LimitHit.ShouldBeTrue();
        u.LimitUntil.ShouldBe(reset);
        u.LimitWindow.ShouldBe("5h");
    }

    [Fact]
    public void Weekly_limit_with_relative_reset_is_detected()
    {
        var u = new RunUsage();
        OutputParsers.DetectLimit("You have reached your weekly limit. Try again in 30 hours.", u, Now);
        u.LimitUntil.ShouldBe(Now.AddHours(30));
        u.LimitWindow.ShouldBe("weekly");
    }

    [Fact]
    public void Limit_without_a_reset_time_holds_for_an_hour()
    {
        var u = new RunUsage();
        OutputParsers.DetectLimit("Error: quota exceeded", u, Now);
        u.LimitUntil.ShouldBe(Now.AddHours(1));
    }

    [Fact]
    public void An_agent_writing_about_limits_is_not_a_usage_limit()
    {
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);
        var u = new RunUsage();
        adapter.ParseLine("""{"type":"assistant","message":{"content":[{"type":"text","text":"The usage limit field is now validated."}]}}""", u, Now);
        u.LimitHit.ShouldBeFalse();
        adapter.ParseLine("""{"type":"result","is_error":true,"result":"Claude AI usage limit reached|1900000000"}""", u, Now);
        u.LimitHit.ShouldBeTrue();
    }

    [Fact]
    public void Handover_note_is_capped_at_2000_characters()
    {
        var note = HandoverNote.Build("context too large", Guid.NewGuid(), "BIM-1", new CurrentCard("BIM-1", "Title", "doing", null), null, new string('y', 5000));
        note.Length.ShouldBe(2000);
        note.ShouldStartWith("Fresh session (context too large).");
    }

    [Fact]
    public void Prompt_has_brief_handover_card_batch_and_notices()
    {
        var claim = FakeServerApi.Batch("fp", "BIM-9", 345) with { Notices = "3 notices: sprint started" };
        var prompt = PromptBuilder.Build("qa-kilo-2", "BIM", "BRIEF", "NOTE", claim);
        var order = new[] { "BRIEF", "NOTE", "BIM-9", "#345", "Notices: 3 notices", "end your turn" }.Select(s => prompt.IndexOf(s, StringComparison.Ordinal)).ToList();
        order.ShouldAllBe(i => i >= 0);
        order.ShouldBeInOrder();
        // CB-1599: headless wakes say the same rule: work the claimed card, never a Backlog card before planning.
        prompt.ShouldContain("Work only on your current card (or the card task_claim hands you).");
        prompt.ShouldContain("Backlog cards are not built until the project manager plans them into a sprint.");
    }
}
