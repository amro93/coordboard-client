using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>CB-30: digest replay, no blanket catch-up when the board replays, and the long-poll fallback.</summary>
public sealed class DurableWakeTests
{
    [Fact]
    public async Task A_digest_lets_the_client_skip_to_its_end_without_reconnecting()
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
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":4}""")));
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 4);
        live.Writer.TryWrite(new PushEvent("digest", Json.Parse("""{"from":5,"to":60,"missed":56,"kept":1}""")));
        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 60));

        // The listener dispatches the wake, then saves the cursor; the runner records the start a moment after the
        // dispatch. Wait for both rather than assume an order between them.
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 60 && h.Runner.Started.Count == 1);
        h.Api.PushConnects.ShouldBe(1, "the gap the digest announced is not a reason to reconnect");

        // After the digest's end a gap is a gap again: the client reconnects at once for the replay.
        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 63));
        await HostHarness.Eventually(() => h.Api.PushConnects == 2);
        h.Api.PushLastSeq[1].ShouldBe(60);
        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task Gap_reconnects_are_not_cut_streams_or_a_lost_board()
    {
        // Review CB-30 r1: with several API servers an event can arrive after a later one (10 -> 12, then 11 via Redis).
        // The client reconnects for the replay; that must not count toward long-poll, raise board-lost or say the server
        // closed the stream.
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
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        var dropped = 0;
        push.Dropped += _ => Interlocked.Increment(ref dropped);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        long applied = 10;
        for (var round = 1; round <= PushListener.DropsBeforePoll + 1; round++)
        {
            await HostHarness.Eventually(() => h.Api.PushConnects == round);
            var stream = streams[round - 1];
            stream.Writer.TryWrite(new PushEvent("ready", Json.Parse($$"""{"head":{{applied}}}""")));
            if (round == 1) await HostHarness.Eventually(() => state.LastSeq("BIM") == applied);
            await HostHarness.Eventually(() => push.State == "live");
            stream.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), applied + 2)); // a gap
        }

        await HostHarness.Eventually(() => h.Api.PushConnects == PushListener.DropsBeforePoll + 2);
        push.Mode.ShouldBe("stream", "gap reconnects are not cut streams");
        push.UnreachableSince.ShouldBeNull("the board was never lost");
        dropped.ShouldBe(0);
        h.Api.PushLastSeq.Skip(1).ShouldAllBe(s => s == applied, "each reconnect resumes from the last applied event");
        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task A_reconnect_that_resumes_from_a_position_wakes_only_the_agents_the_replay_concerns()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        state.SaveLastSeq("BIM", 9);
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = n => n >= 2 ? live : null; // the first connect fails
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => push.State.StartsWith("reconnecting", StringComparison.Ordinal));
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await HostHarness.Eventually(() => h.Api.PushConnects == 2);
        live.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":10}""")));
        live.Writer.TryWrite(new PushEvent("card", Json.Parse("""{"card":"BIM-1"}"""), 10));
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 10);
        h.Runner.Started.Count.ShouldBe(0, "the board replayed what was missed: no blanket wake");

        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 11));
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task Streams_cut_three_times_in_five_minutes_switch_to_long_poll_then_back_after_ten()
    {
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
        // Only long-polling reads it: queued now so the first poll gets it.
        h.Api.PollAnswers.Enqueue(new PushPollResult(5, false, null,
            [new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 5)]));
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        for (var cut = 1; cut <= PushListener.DropsBeforePoll; cut++)
        {
            await HostHarness.Eventually(() => h.Api.PushConnects == cut);
            var stream = streams[cut - 1];
            stream.Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":4}""")));
            await HostHarness.Eventually(() => push.State == "live");
            stream.Writer.TryComplete(); // a proxy cuts it at once
            await HostHarness.Eventually(() => push.State == "reconnecting in 1s");
            push.Mode.ShouldBe(cut < PushListener.DropsBeforePoll ? "stream" : "long-poll");
            h.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        // The wake is dispatched before the cursor is saved (ApplyAsync): wait for both.
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1 && state.LastSeq("BIM") == 5);
        h.Api.PollAfter[0].ShouldBe(4, "the poll uses the same cursor as the stream");
        h.Api.PushConnects.ShouldBe(PushListener.DropsBeforePoll, "no stream while long-polling");
        push.State.ShouldBe("live");

        h.Clock.Advance(PushListener.PollFor);
        await HostHarness.Eventually(() => h.Api.PushConnects == PushListener.DropsBeforePoll + 1);
        push.Mode.ShouldBe("stream");
        await cts.CancelAsync();
        await loop;
    }
}
