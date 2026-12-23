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

    private sealed class Recorder(string body) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task The_stream_and_the_poll_say_that_the_client_sends_its_own_heartbeats()
    {
        // CB-2361: without beat=1 the board takes the open connection for a living client, also when the client is frozen.
        var stream = new Recorder("event: ready\ndata: {}\n\n");
        await foreach (var _ in Api(stream).PushAsync("device-token", "BIM", null, CancellationToken.None)) { }
        await foreach (var _ in Api(stream).PushAsync("device-token", "BIM", 7, CancellationToken.None)) { }
        stream.Asked.ShouldBe(["/api/v1/coord/projects/BIM/push?digest=1&beat=1", "/api/v1/coord/projects/BIM/push?lastSeq=7&digest=1&beat=1"]);

        var poll = new Recorder("""{"head":7,"resync":false,"events":[]}""");
        await Api(poll).PollEventsAsync("device-token", "BIM", 7, 30, CancellationToken.None);
        poll.Asked.ShouldBe(["/api/v1/coord/projects/BIM/events?after=7&wait=30&digest=1&beat=1"]);
    }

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