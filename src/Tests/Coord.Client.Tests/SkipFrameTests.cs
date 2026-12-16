using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1465: the board sends a device an event it may not see (another device's agent or command) as a sequence-only
/// <c>skip</c> frame. A deployed client ignores the frame (no wake, no command) and still advances its cursor, so the
/// skipped sequence is no gap and causes no reconnect (CB-352).
/// </summary>
public sealed class SkipFrameTests
{
    [Fact]
    public async Task A_skip_frame_advances_the_cursor_without_a_wake_or_a_reconnect()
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

        live.Writer.TryWrite(new PushEvent("skip", Json.Parse("{}"), 5));
        live.Writer.TryWrite(new PushEvent("skip", Json.Parse("{}"), 6));
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 6);
        h.Runner.Started.Count.ShouldBe(0, "a skip frame wakes no agent");

        // The next visible event follows the skips with no gap: applied on the same stream.
        live.Writer.TryWrite(new PushEvent("message", Json.Parse($$"""{"participantId":"{{pid}}"}"""), 7));
        await HostHarness.Eventually(() => state.LastSeq("BIM") == 7 && h.Runner.Started.Count == 1);
        h.Api.PushConnects.ShouldBe(1, "skipped sequences are no gap: no reconnect");
        await cts.CancelAsync();
        await loop;
    }
}
