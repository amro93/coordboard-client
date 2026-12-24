using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2871 review: one PushListener lives as long as the client and is started again on the same object.</summary>
public sealed class Review2871Tests
{
    private static PushEvent Message(Guid pid, long seq) => new("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), seq);
    private static PushEvent Ready(long head) => new("ready", Json.Parse($$"""{"head":{{head}}}"""));

    [Fact]
    public async Task After_a_switch_to_another_project_its_lower_events_are_applied()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);

        using (var first = new CancellationTokenSource())
        {
            var loop = push.RunAsync(first.Token);
            live.Writer.TryWrite(Ready(499));
            live.Writer.TryWrite(new PushEvent("card", Json.Parse("""{"key":"BIM-1"}"""), 500));
            await HostHarness.Eventually(() => state.LastSeq("BIM") == 500);
            await first.CancelAsync();
            await loop;
        }

        h.Config.Update(c => c.Project = "OTHER"); // PUT /settings; the worker then starts the same listener again
        live = Channel.CreateUnbounded<PushEvent>();
        using var second = new CancellationTokenSource();
        var again = push.RunAsync(second.Token);
        live.Writer.TryWrite(Ready(3));
        live.Writer.TryWrite(new PushEvent("card", Json.Parse("""{"key":"OTHER-1"}"""), 4));
        await Task.Delay(700);
        await second.CancelAsync();
        await again;
        h.Log.Snapshot(e => e.Message.Contains("OTHER-1", StringComparison.Ordinal)).Count.ShouldBe(1, "event 4 of the other project was not applied");
        state.LastSeq("OTHER").ShouldBe(4);
    }

    [Fact]
    public async Task An_event_whose_wake_was_cut_off_is_applied_when_the_same_listener_starts_again()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);

        using (var first = new CancellationTokenSource())
        {
            var held = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cut = first.Token.Register(() => held.TrySetCanceled(first.Token)); // as the HTTP call ends
            h.Api.AsyncClaimFactory = _ => held.Task;
            var loop = push.RunAsync(first.Token);
            live.Writer.TryWrite(Ready(4));
            live.Writer.TryWrite(Message(pid, 5));
            await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1);
            await first.CancelAsync();
            await loop;
        }

        state.LastSeq("BIM").ShouldBe(4);
        h.Api.AsyncClaimFactory = _ => Task.FromResult(FakeServerApi.Batch("fp-1", "BIM-1", 1));
        live = Channel.CreateUnbounded<PushEvent>();
        using var second = new CancellationTokenSource();
        var again = push.RunAsync(second.Token);
        live.Writer.TryWrite(Message(pid, 5)); // the board replays what was not saved
        await Task.Delay(700);
        await second.CancelAsync();
        await again;
        h.Api.ClaimCalls.Count.ShouldBe(2, "the replayed event 5 was thrown away");
        state.LastSeq("BIM").ShouldBe(5);
    }

    [Fact]
    public async Task A_claim_that_ran_into_the_time_limit_is_tried_again_by_the_replay()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        var connects = 0;
        // Every connect asks from the saved number: the board replays 5 as long as it isn't saved.
        h.Api.PushFactory = _ =>
        {
            var c = Channel.CreateUnbounded<PushEvent>();
            if (Interlocked.Increment(ref connects) == 1) c.Writer.TryWrite(Ready(4));
            if (state.LastSeq("BIM") < 5) c.Writer.TryWrite(Message(pid, 5));
            c.Writer.TryWrite(new PushEvent("card", Json.Parse("""{"key":"BIM-1"}"""), 6));
            return c;
        };
        var calls = 0;
        h.Api.AsyncClaimFactory = _ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<ClaimResponse>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"))
            : Task.FromResult(FakeServerApi.Batch("fp-1", "BIM-1", 1));
        var push = new PushListener(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);
        for (var i = 0; i < 20 && calls < 2; i++) { await Task.Delay(100); h.Clock.Advance(TimeSpan.FromSeconds(2)); }
        await cts.CancelAsync();
        await loop;
        calls.ShouldBe(2, "the message event was ticked off although its claim never got an answer");
    }
}
