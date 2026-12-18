using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-514 (C8, sop-v2/07 §8 and 03 §2): board calls retry five times with jittered back-off from 500 ms; a 409 fenced
/// and a 422 are never retried.
/// </summary>
public sealed class HttpServerApiTests
{
    private sealed class Stub(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var status = statuses[Math.Min(Calls, statuses.Length - 1)];
            Calls++;
            var response = new HttpResponseMessage(status);
            response.Content = status == HttpStatusCode.OK
                ? JsonContent.Create(new
                {
                    authorization_endpoint = "https://board.test/authorize",
                    token_endpoint = "https://board.test/token",
                })
                : new StringContent("""{"detail":"board down"}""");
            return Task.FromResult(response);
        }
    }

    private sealed class Scripted(Func<int, HttpResponseMessage> next) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Calls++;
            var response = next(index);
            return Task.FromResult(response);
        }
    }

    private static HttpServerApi Api(HttpMessageHandler handler) => new(
        new HttpClient(handler),
        new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
        TimeSpan.FromMilliseconds(10));

    [Fact]
    public async Task A_5xx_is_retried_five_times_and_a_later_success_is_returned()
    {
        var handler = new Stub(HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        var discovery = await Api(handler).DiscoverAsync(CancellationToken.None);

        handler.Calls.ShouldBe(3);
        discovery.TokenEndpoint.AbsoluteUri.ShouldBe("https://board.test/token");
    }

    [Fact]
    public async Task A_get_is_retried_five_times_then_the_last_5xx_is_reported()
    {
        var handler = new Stub(HttpStatusCode.InternalServerError);

        var error = await Should.ThrowAsync<ServerApiException>(() => Api(handler).DiscoverAsync(CancellationToken.None));

        error.Status.ShouldBe(500);
        handler.Calls.ShouldBe(6); // the call plus five retries
    }

    [Fact]
    public async Task A_post_5xx_is_not_retried()
    {
        var handler = new Stub(HttpStatusCode.InternalServerError);

        var error = await Should.ThrowAsync<ServerApiException>(() => Api(handler).CallToolAsync("token", "BIM", "board_inbox", new { }, CancellationToken.None));

        error.Status.ShouldBe(500);
        handler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_post_timeout_is_not_retried()
    {
        var handler = new Scripted(_ => throw new TaskCanceledException());

        await Should.ThrowAsync<TaskCanceledException>(() => Api(handler).CallToolAsync("token", "BIM", "task_update", new { }, CancellationToken.None));
        handler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_post_refused_at_connect_is_retried()
    {
        var handler = new Scripted(i => i == 0
            ? throw new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused))
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });

        await Api(handler).CallToolAsync("token", "BIM", "task_claim", new { }, CancellationToken.None);
        handler.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_409_fenced_is_never_retried()
    {
        var handler = new Stub(HttpStatusCode.Conflict);

        var error = await Should.ThrowAsync<ServerApiException>(() => Api(handler).CallToolAsync("token", "BIM", "task_claim", new { }, CancellationToken.None));

        error.Status.ShouldBe(409);
        handler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_422_is_never_retried()
    {
        var handler = new Stub(HttpStatusCode.UnprocessableEntity);

        var error = await Should.ThrowAsync<ServerApiException>(() => Api(handler).CallToolAsync("token", "BIM", "task_update", new { }, CancellationToken.None));

        error.Status.ShouldBe(422);
        handler.Calls.ShouldBe(1);
    }
}