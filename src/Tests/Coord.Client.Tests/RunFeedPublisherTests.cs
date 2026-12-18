using Coordboard.Client.Agents;
using Coordboard.Client.Server;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-516: the host masks and caps before a line leaves, and Add never waits for the board.</summary>
public sealed class RunFeedPublisherTests
{
    private static (IServerApi Api, List<RunFeedLineDto> Lines) Feed()
    {
        var api = Substitute.For<IServerApi>();
        var lines = new List<RunFeedLineDto>();
        api.PostRunFeedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(),
                Arg.Any<long>(), Arg.Any<IReadOnlyList<RunFeedLineDto>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (lines) lines.AddRange(call.Arg<IReadOnlyList<RunFeedLineDto>>());
                return Task.CompletedTask;
            });
        return (api, lines);
    }

    [Fact]
    public async Task A_secret_is_masked_and_a_long_line_capped_before_posting()
    {
        var (api, lines) = Feed();
        await using var feed = new RunFeedPublisher(api, _ => Task.FromResult("device"), "BIM", "claude-web-1", "BIM-1", Guid.NewGuid(), 7,
            TimeProvider.System, TimeSpan.FromMilliseconds(10));

        feed.Add("api_key=super-secret-value and a normal note");
        feed.Add(new string('x', 1000));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (lines.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(20);

        lines.Count.ShouldBe(2);
        lines[0].Text.ShouldNotContain("super-secret-value", Case.Sensitive);
        lines[0].Text.ShouldContain("[REDACTED]");
        lines[1].Text.Length.ShouldBeLessThanOrEqualTo(RunFeedPublisher.MaxLines);
    }

    [Fact]
    public async Task Add_does_not_wait_for_a_slow_board()
    {
        var api = Substitute.For<IServerApi>();
        api.PostRunFeedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(),
                Arg.Any<long>(), Arg.Any<IReadOnlyList<RunFeedLineDto>>(), Arg.Any<CancellationToken>())
            .Returns(new TaskCompletionSource().Task); // the board never answers

        await using var feed = new RunFeedPublisher(api, _ => Task.FromResult("device"), "BIM", "claude-web-1", "BIM-1", Guid.NewGuid(), 7,
            TimeProvider.System, TimeSpan.FromMilliseconds(10));
        // CB-1102: the board never answers, so an Add that waited for it would never return. A wall-clock budget
        // (100 ms) failed under full-suite load; finishing at all, within a generous timeout, is the real check.
        var adds = Task.Run(() => { for (var i = 0; i < 1000; i++) feed.Add($"line {i}"); });
        await adds.WaitAsync(TimeSpan.FromSeconds(10));
        feed.Dropped.ShouldBeGreaterThan(0); // bounded channel dropped the oldest under the blocked board
    }
}