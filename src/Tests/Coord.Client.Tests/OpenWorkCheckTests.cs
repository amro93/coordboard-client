using Coordboard.Client.Agents;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-894: the Kilo auto-start's open-work check. A failed board read starts nothing and is logged at most once per agent
/// every few minutes; a bug or a cancellation is not swallowed.
/// </summary>
public sealed class OpenWorkCheckTests
{
    [Fact]
    public async Task A_failing_read_counts_as_no_work_and_is_logged_once_per_agent_every_few_minutes()
    {
        using var h = new HostHarness();
        var check = new OpenWorkCheck(h.Api, h.Log, h.Clock);
        h.Api.ReceiptsFailure = new HttpRequestException("board down");

        for (var i = 0; i < 5; i++)
        {
            (await check.HasOpenWorkAsync("t", "CB", "kilo-dev")).ShouldBeFalse();
        }

        (await check.HasOpenWorkAsync("t", "CB", "kilo-dev-2")).ShouldBeFalse();
        Lines(h).Count(l => l.Contains("kilo-dev's open work", StringComparison.Ordinal)).ShouldBe(1);
        Lines(h).Count(l => l.Contains("kilo-dev-2's open work", StringComparison.Ordinal)).ShouldBe(1);

        h.Clock.Advance(OpenWorkCheck.LogGap);
        h.Api.ReceiptsFailure = new ServerApiException(401, "token expired");
        (await check.HasOpenWorkAsync("t", "CB", "kilo-dev")).ShouldBeFalse();
        Lines(h).Count(l => l.Contains("kilo-dev's open work", StringComparison.Ordinal)).ShouldBe(2);
        Lines(h).ShouldContain(l => l.Contains("token expired", StringComparison.Ordinal) && l.Contains("no session started", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Open_receipts_are_work_and_a_bug_or_cancellation_is_not_swallowed()
    {
        using var h = new HostHarness();
        var check = new OpenWorkCheck(h.Api, h.Log, h.Clock);
        h.Api.Receipts["kilo-dev"] = [new ReceiptStateDto(1, "r-1", "PO", "normal", null, DateTimeOffset.UnixEpoch, null, null, null, null, null, null, false, false, true, false)];
        (await check.HasOpenWorkAsync("t", "CB", "kilo-dev")).ShouldBeTrue();
        (await check.HasOpenWorkAsync("t", "CB", "kilo-dev-2")).ShouldBeFalse();

        h.Api.ReceiptsFailure = new InvalidOperationException("a bug");
        await Should.ThrowAsync<InvalidOperationException>(() => check.HasOpenWorkAsync("t", "CB", "kilo-dev"));
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();
        h.Api.ReceiptsFailure = new OperationCanceledException(shutdown.Token);
        await Should.ThrowAsync<OperationCanceledException>(() => check.HasOpenWorkAsync("t", "CB", "kilo-dev", shutdown.Token));
        Lines(h).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_request_timeout_is_a_failed_read_logged_once_and_starts_nothing()
    {
        // HttpClient.Timeout throws TaskCanceledException while the caller's token is not cancelled.
        using var h = new HostHarness();
        var check = new OpenWorkCheck(h.Api, h.Log, h.Clock);
        h.Api.ReceiptsFailure = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
        (await check.HasOpenWorkAsync("t", "CB", "kilo-dev")).ShouldBeFalse();
        (await check.HasOpenWorkAsync("t", "CB", "kilo-dev")).ShouldBeFalse();
        Lines(h).ShouldHaveSingleItem().ShouldContain("HttpClient.Timeout");
    }

    private static List<string> Lines(HostHarness h) => [.. h.Log.Snapshot().Select(l => l.Message)];
}
