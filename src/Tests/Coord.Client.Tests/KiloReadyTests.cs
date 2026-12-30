using System.Net;
using Coordboard.Client.Agents;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>CB-2893: one wait for a <c>kilo serve</c> that was just started, for the command and the running client.</summary>
public sealed class KiloReadyTests
{
    /// <summary>The running client once gave up after 30 s where the command waited 60.</summary>
    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task A_server_that_answers_after_45_seconds_is_ready(HttpStatusCode status)
    {
        using var server = new SlowServer(upAfter: 45, status);

        (await WaitAsync(server)).ShouldBeTrue();

        server.Asked.ShouldBe(46);
    }

    [Fact]
    public async Task A_server_that_never_answers_is_given_up_after_60_tries()
    {
        using var server = new SlowServer(upAfter: int.MaxValue, HttpStatusCode.OK);

        (await WaitAsync(server)).ShouldBeFalse();

        server.Asked.ShouldBe(60);
    }

    private static async Task<bool> WaitAsync(SlowServer server)
    {
        var clock = new FakeTimeProvider();
        var wait = KiloHttp.WaitReadyAsync(47800, TestContext.Current.CancellationToken, server, clock);
        while (!wait.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        return await wait;
    }

    private sealed class SlowServer(int upAfter, HttpStatusCode status) : HttpMessageHandler
    {
        public int Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.AbsoluteUri.ShouldBe("http://127.0.0.1:47800/session/status");
            return ++Asked > upAfter
                ? Task.FromResult(new HttpResponseMessage(status))
                : throw new HttpRequestException("connection refused");
        }
    }
}
