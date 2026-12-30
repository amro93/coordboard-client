using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2973: the board books an agent's messages when it answers a claim. A start that breaks off after that must not leave them
/// marked as read with nobody working on them, and must not have them worked on twice.
/// </summary>
public sealed class LostClaimTests : IDisposable
{
    private const string Agent = "claude-web-1";

    private readonly string _dir = Directory.CreateTempSubdirectory("lost-claim").FullName;

    /// <summary>A state database on disk: the one in memory keeps no agents.</summary>
    private AgentStateStore Store(string name) => new(Path.Combine(_dir, name));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static readonly ClaimResponse Nothing = new([], null, "fp-open", null, false);

    private static PushEvent Message(Guid pid, long? seq = null) => new("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), seq);

    private static ReceiptStateDto Receipt(int number, DateTimeOffset? delivered, string priority = "normal", bool blocked = false, bool held = false, string? boardEvent = null) =>
        new(number, boardEvent is null ? $"Message {number}" : $"Board event: {boardEvent}", boardEvent is null ? "po" : "board", priority, null, HostHarness.Start, delivered, delivered, null, null, null, null, blocked, held, false, false);

    private static PushListener Listener(HostHarness h, AgentStateStore? state = null) =>
        new(h.Api, h.DeviceTokens, h.Host, h.Config, h.Clock, h.Log, state: state);

    /// <summary>Moves the clock on until the condition holds: a back-off's timer is set a moment after the failure.</summary>
    private static async Task AdvanceUntil(HostHarness h, Func<bool> condition, TimeSpan step)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
            h.Clock.Advance(step);
        }

        condition().ShouldBeTrue();
    }

    private static Exception Failure(int status) =>
        status == 0 ? new HttpRequestException("Connection reset by peer") : new ServerApiException(status, $"POST /claim → {status}: ");

    [Theory]
    [InlineData(0)] // the connection was cut
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task A_claim_that_fails_is_tried_again_and_the_run_starts_without_a_second_push(int status)
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var calls = 0;
        h.Api.AsyncClaimFactory = _ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<ClaimResponse>(Failure(status))
            : Task.FromResult(FakeServerApi.Batch("fp-1", "BIM-1", 5));
        var push = Listener(h);

        await push.DispatchAsync(Message(pid), default);
        await AdvanceUntil(h, () => h.Runner.Started.Count == 1, TimeSpan.FromSeconds(1));
        await push.WakesIdleAsync();

        calls.ShouldBe(2);
        h.Runner.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_claim_the_board_refuses_is_not_tried_again()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        h.Api.AsyncClaimFactory = _ => Task.FromException<ClaimResponse>(Failure(400));
        var push = Listener(h);

        await push.DispatchAsync(Message(pid), default);
        await push.WakesIdleAsync(); // would wait for the clock if it tried again

        h.Api.ClaimCalls.Count.ShouldBe(1);
        h.Host.Find(Agent)!.ClaimUnansweredSince.ShouldBeNull("a refused claim booked nothing");
    }

    [Fact]
    public async Task A_push_during_a_run_is_tried_again_when_the_claim_after_the_run_fails()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", null, 3);
        var (_, first) = await h.StartRunAsync();
        var calls = 0;
        h.Api.AsyncClaimFactory = _ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<ClaimResponse>(Failure(502))
            : Task.FromResult(FakeServerApi.Batch("fp-2", null, 5));
        var push = Listener(h);

        await push.DispatchAsync(Message(pid), default);
        await push.WakesIdleAsync(); // queued behind the run: the push loop is through with it
        calls.ShouldBe(0);
        first.ExitWith(0);
        await AdvanceUntil(h, () => h.Runner.Started.Count == 2, TimeSpan.FromSeconds(1)); // the stream never dropped

        h.Runner.Last.ExitWith(0);
        await h.EndedAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(50);
        calls.ShouldBe(2);
        h.Runner.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_wake_nobody_follows_is_tried_a_few_times_and_then_waits_for_the_board()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var down = true;
        h.Api.AsyncClaimFactory = _ => down
            ? Task.FromException<ClaimResponse>(Failure(502))
            : Task.FromResult(FakeServerApi.Batch("fp-1", null, 5));

        await h.Host.WakeAsync(Agent, "back-off over");
        await AdvanceUntil(h, () => h.Api.ClaimCalls.Count == 6, TimeSpan.FromSeconds(5)); // after 1, 2, 4, 8 s and a minute
        await h.EndedAsync();
        h.Clock.Advance(TimeSpan.FromHours(1));
        await Task.Delay(50);
        h.Api.ClaimCalls.Count.ShouldBe(6, "it does not go on for ever");

        down = false;
        h.Host.WakeMissed();
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
    }

    [Fact]
    public async Task Messages_of_a_claim_whose_answer_was_lost_go_into_one_run()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-before", null, 3);
        await h.RunOnceAsync(0, TimeSpan.FromSeconds(10)); // #3 had its run and is still open
        await h.EndedAsync();

        var lose = true;
        h.Api.AsyncClaimFactory = _ =>
        {
            if (!lose) return Task.FromResult(Nothing);
            lose = false;
            var now = h.Clock.GetUtcNow();
            h.Api.Receipts[Agent] =
            [
                Receipt(3, now), Receipt(5, now), Receipt(6, now, priority: "info"), Receipt(7, now, blocked: true), Receipt(8, now, held: true),
                Receipt(9, null), Receipt(10, now - TimeSpan.FromHours(1)),
                Receipt(11, now, boardEvent: "BIM-9 is done"), Receipt(12, now, boardEvent: "Code review waiting: BIM-9"),
            ];
            return Task.FromException<ClaimResponse>(Failure(0)); // the board has booked it, the answer is lost
        };
        var push = Listener(h);

        await push.DispatchAsync(Message(pid), default);
        await AdvanceUntil(h, () => h.Runner.Started.Count == 2, TimeSpan.FromSeconds(1));
        var prompt = h.Runner.Last.Spec.StdIn!;
        prompt.ShouldContain("These messages were meant for it and are not settled yet: #5, #12.");

        h.Runner.Last.ExitWith(0);
        await h.EndedAsync();
        (await h.Host.WakeAsync(Agent, "again")).Outcome.ShouldBe(WakeOutcome.NothingNew, "#5 is still open, but it had its run");

        lose = true; // the answer of another claim is lost a moment later
        (await h.Host.WakeAsync(Agent, "push")).TryAgain.ShouldBeTrue();
        (await h.Host.WakeAsync(Agent, "retry")).Outcome.ShouldBe(WakeOutcome.NothingNew, "the run that took #5 over remembers it");
        h.Runner.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_client_that_ends_during_the_run_that_took_a_message_over_names_it_to_the_next_run()
    {
        SavedAgents? onDisk;
        using (var store = Store("before.db"))
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            var calls = 0;
            before.Api.AsyncClaimFactory = _ =>
            {
                if (Interlocked.Increment(ref calls) > 1) return Task.FromResult(Nothing);
                before.Api.Receipts[Agent] = [Receipt(5, before.Clock.GetUtcNow())];
                return Task.FromException<ClaimResponse>(Failure(0));
            };
            (await before.Host.WakeAsync(Agent, "push")).TryAgain.ShouldBeTrue();
            await before.StartRunAsync();
            onDisk = store.Load("BIM"); // the client is killed while the run is going
        }

        await RunsOnceAfterRestart(onDisk.ShouldNotBeNull(), []);
    }

    [Fact]
    public async Task A_card_claimed_in_an_answer_that_was_lost_is_worked_on()
    {
        using var h = new HostHarness(c => c.Agents[Agent] = new() { AutoClaim = true });
        h.AddAgent();
        var calls = 0;
        h.Api.AsyncClaimFactory = _ => ++calls == 1
            ? Task.FromException<ClaimResponse>(Failure(502))
            : Task.FromResult(Nothing with { CurrentCard = new CurrentCard("BIM-35", "Card BIM-35", "doing", "Build it") });

        (await h.Host.WakeAsync(Agent, "push")).TryAgain.ShouldBeTrue();
        (await h.Host.WakeAsync(Agent, "retry")).Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.Spec.StdIn!.ShouldContain("BIM-35");
    }

    [Fact]
    public async Task A_client_that_ends_between_the_claim_and_the_run_hands_the_messages_to_the_run_after_its_next_start()
    {
        SavedAgents? onDisk = null;
        using (var store = Store("before.db"))
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            before.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", null, 5);
            before.Api.StartSessionFailure = _ =>
            {
                onDisk ??= store.Load("BIM"); // what is saved when the client is killed here
                return null;
            };
            await before.StartRunAsync();
        }

        await RunsOnceAfterRestart(onDisk.ShouldNotBeNull(), []);
    }

    [Fact]
    public async Task A_client_that_ends_during_the_claim_hands_the_messages_to_the_run_after_its_next_start()
    {
        SavedAgents? onDisk = null;
        using (var store = Store("before.db"))
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            before.Api.ClaimFactory = _ =>
            {
                onDisk ??= store.Load("BIM");
                return Nothing;
            };
            await before.Host.WakeAsync(Agent, "push");
        }

        await RunsOnceAfterRestart(onDisk.ShouldNotBeNull(), [Receipt(5, HostHarness.Start)]);
    }

    /// <summary>A client starts with the saved state; the board gives nothing new, because #5 counts as read there.</summary>
    private async Task RunsOnceAfterRestart(SavedAgents saved, IReadOnlyList<ReceiptStateDto> receipts)
    {
        using var store = Store("after.db");
        store.Save("BIM", saved);
        using var after = new HostHarness(store: store);
        after.AddAgent();
        after.Api.Receipts[Agent] = receipts;
        after.Api.ClaimFactory = _ => Nothing;

        await after.RunOnceAsync(0, TimeSpan.FromSeconds(10));
        after.Runner.Last.Spec.StdIn!.ShouldContain("#5");
        await after.EndedAsync();

        (await after.Host.WakeAsync(Agent, "again")).Outcome.ShouldBe(WakeOutcome.NothingNew);
        after.Runner.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task When_the_tries_are_used_up_the_agent_is_woken_once_when_the_stream_is_live_again()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        state.SaveLastSeq("BIM", 4);
        var streams = new List<Channel<PushEvent>>();
        h.Api.PushFactory = _ =>
        {
            var c = Channel.CreateUnbounded<PushEvent>();
            lock (streams) streams.Add(c);
            return c;
        };
        var down = true;
        h.Api.AsyncClaimFactory = _ => down
            ? Task.FromException<ClaimResponse>(Failure(502))
            : Task.FromResult(FakeServerApi.Batch("fp-1", "BIM-1", 5));
        var push = Listener(h, state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        await HostHarness.Eventually(() => h.Api.PushConnects == 1);
        streams[0].Writer.TryWrite(Message(pid, 5));
        await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1);
        streams[0].Writer.TryComplete(); // the board restarts: the stream goes too
        await HostHarness.Eventually(() => push.State.StartsWith("reconnecting", StringComparison.Ordinal));
        await AdvanceUntil(h, () => h.Api.ClaimCalls.Count == PushListener.MaxWakeAttempts, TimeSpan.FromSeconds(1));
        await push.WakesIdleAsync();
        h.Runner.Started.ShouldBeEmpty();

        down = false;
        await AdvanceUntil(h, () => h.Api.PushConnects >= 2, TimeSpan.FromSeconds(1));
        streams[^1].Writer.TryWrite(new PushEvent("ready", Json.Parse("""{"head":5}"""))); // nothing to replay
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Api.ClaimCalls.Count.ShouldBe(PushListener.MaxWakeAttempts + 1);
        await cts.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task When_the_tries_are_used_up_on_a_live_stream_the_agent_is_woken_once_more_later()
    {
        using var h = new HostHarness();
        var pid = h.AddAgent();
        var state = AgentStateStore.InMemory();
        state.SaveLastSeq("BIM", 4);
        var live = Channel.CreateUnbounded<PushEvent>();
        h.Api.PushFactory = _ => live;
        var calls = 0;
        h.Api.AsyncClaimFactory = _ => Interlocked.Increment(ref calls) <= PushListener.MaxWakeAttempts
            ? Task.FromException<ClaimResponse>(Failure(502))
            : Task.FromResult(FakeServerApi.Batch("fp-1", "BIM-1", 5));
        var push = Listener(h, state);
        using var cts = new CancellationTokenSource();
        var loop = push.RunAsync(cts.Token);

        live.Writer.TryWrite(Message(pid, 5));
        await AdvanceUntil(h, () => calls == PushListener.MaxWakeAttempts, TimeSpan.FromSeconds(1));
        await push.WakesIdleAsync();
        h.Runner.Started.ShouldBeEmpty();

        h.Clock.Advance(AgentHost.MissedWakeDelay);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        await cts.CancelAsync();
        await loop;
    }
}
