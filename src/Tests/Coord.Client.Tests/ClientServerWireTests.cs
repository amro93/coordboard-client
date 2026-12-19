using Coordboard.Client.Agents;
using Coordboard.Client.Proxy;
using ClientRunResults = Coordboard.Client.Server.RunResults;

namespace Coord.Client.Tests;

/// <summary>
/// The board's side of the wire, as the client last synced with it (coordboard, Modules.Coord: <c>AgentRunResults</c>
/// and <c>CallMcpEndpoint.ReplayableHeader</c>). The client and the board are deployed apart and share no code, so the
/// strings one sends and the other reads are pinned on both sides.
/// </summary>
internal static class BoardWire
{
    public const string ReplayableHeader = "Mcp-Replayable";

    public const string Ok = "ok";
    public const string Error = "error";
    public const string Killed = "killed";
    public const string Cancelled = "cancelled";
    public const string Loop = "loop";
    public const string Timeout = "timeout";
    public const string Stalled = "stalled";
    public const string Interrupted = "interrupted";
    public const string Stuck = "stuck";
    public const string Limit = "limit";
    public const string TakenOver = "taken_over";
    public const string LegacyTakeoverPrefix = "stopped by takeover";

    public static readonly string[] All = [Ok, Error, Killed, Cancelled, Loop, Timeout, Stalled, Interrupted, Stuck, Limit, TakenOver];

    public static bool IsTakenOver(string? result, string? error) =>
        result == TakenOver
        || (result == Killed && error is { } e && e.StartsWith(LegacyTakeoverPrefix, StringComparison.Ordinal));
}

/// <summary>
/// CB-1100: the strings the client sends are checked against the board's pinned copy (<see cref="BoardWire"/>): a rename
/// on the client's side fails this test instead of silently breaking the board (CB-1084 counted takeovers by the
/// client's error text; CB-1094 declared the replay header twice). A rename on the board's side is caught by the
/// board's own copy of this test.
/// </summary>
public sealed class ClientServerWireTests
{
    [Fact]
    public void The_replay_header_has_one_name_on_both_sides() =>
        McpProxy.ReplayableHeader.ShouldBe(BoardWire.ReplayableHeader);

    [Fact]
    public void Every_run_result_the_client_sends_is_one_the_board_accepts()
    {
        var sent = typeof(ClientRunResults).GetFields()
            .Where(f => f is { IsLiteral: true, FieldType: var t } && t == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();
        sent.ShouldNotBeEmpty();
        sent.Where(r => !BoardWire.All.Contains(r)).ShouldBeEmpty();
        sent.ShouldContain(BoardWire.TakenOver);
        ClientRunResults.TakenOver.ShouldBe(BoardWire.TakenOver);
        ClientRunResults.Killed.ShouldBe(BoardWire.Killed);
    }

    [Fact]
    public void A_takeover_is_read_from_its_result_and_old_clients_still_count()
    {
        // The new client: its own result, whatever the text says.
        BoardWire.IsTakenOver(ClientRunResults.TakenOver, AgentHost.TakeoverReason).ShouldBeTrue();
        BoardWire.IsTakenOver(ClientRunResults.TakenOver, "a reworded reason").ShouldBeTrue();
        // An old client (killed + the text) during the release clients update; its text is today's TakeoverReason.
        AgentHost.TakeoverReason.ShouldStartWith(BoardWire.LegacyTakeoverPrefix);
        BoardWire.IsTakenOver(ClientRunResults.Killed, AgentHost.TakeoverReason).ShouldBeTrue();
        // A run killed for another reason is not a takeover.
        BoardWire.IsTakenOver(ClientRunResults.Killed, "killed from the console").ShouldBeFalse();
        BoardWire.IsTakenOver(ClientRunResults.Error, AgentHost.TakeoverReason).ShouldBeFalse();
    }
}
