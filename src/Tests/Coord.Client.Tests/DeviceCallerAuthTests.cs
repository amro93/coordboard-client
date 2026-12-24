using System.Net;
using System.Text;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1964: the device's own board calls (the ones its callers make with the device token) send that token through
/// <see cref="AuthHandler"/>. One 401 is sent once more with a fresh token; a second 401 reaches the caller.
/// </summary>
public sealed class DeviceCallerAuthTests
{
    private sealed record Sent(string Method, string Path, string? Bearer);

    /// <summary>Answers each request from a script and records what was sent.</summary>
    private sealed class Board(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Sent(request.Method.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.Parameter));
            return Task.FromResult(answer(Requests.Count - 1));
        }
    }

    /// <summary>A device token source that issues a new token after each invalidation.</summary>
    private sealed class CountingDeviceTokens : IDeviceTokenSource
    {
        public int Invalidations;

        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult($"device-{Invalidations + 1}");

        public void Invalidate() => Invalidations++;
    }

    private static readonly Guid Device = Guid.NewGuid();

    private static HttpServerApi Api(Board board, IDeviceTokenSource device) =>
        new(new HttpClient(board),
            new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Device }),
            TimeSpan.FromMilliseconds(1),
            tokens: new TokenProvider(device, new FakeAgentTokens()));

    /// <summary>A successful answer with the body the call reads (a JSON null where the call does not read one).</summary>
    private static HttpResponseMessage Ok(string body = "null") => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Unauthorized() => new(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"detail":"refused"}""") };

    /// <summary>Each device-token call a caller of the connection makes, by the caller it serves.</summary>
    /// <summary>Each device-token call a caller of the connection makes, with the body a successful answer carries.</summary>
    private static IReadOnlyList<(string Caller, Func<HttpServerApi, Task> Call, string Body)> DeviceCalls { get; } =
    [
        ("DeviceService.StatusOf", api => api.GetDeviceAsync(BoardBearer.Device, "BIM", Device, default), "null"),
        ("DeviceService.RotateKey", api => api.RotateKeyAsync(BoardBearer.Device, Device, "spki", "proof", default), """{"fingerprint":"fp"}"""),
        ("MergeBoardApi.GetMergeQueue", api => api.GetMergeQueueAsync(BoardBearer.Device, "BIM", default), "null"),
        ("MergeBoardApi.ClaimMerge", api => api.ClaimMergeAsync(BoardBearer.Device, "BIM", "claude-ze-7", default), "null"),
        ("MergeBoardApi.ReportMergeRelease", api => api.ReportMergeReleaseAsync(BoardBearer.Device, "BIM", "BIM-1", "reason", default), "null"),
        ("ConsoleSessionManager.UploadAsync", api => api.UploadConsoleEventsAsync(BoardBearer.Device, "BIM", "claude-web-1", Guid.NewGuid(), new ConsoleUploadRequest([]), default), "null"),
        ("ConsoleSessionManager.Watchers", api => api.GetConsoleWatchersAsync(BoardBearer.Device, "BIM", "claude-web-1", default), "null"),
        ("SupervisedDriver.GetCardRun", api => api.GetCardRunAsync(BoardBearer.Device, "BIM", "claude-web-1", "BIM-1", default), "null"),
        ("SupervisedDriver.RenewCardLease", api => api.RenewCardLeaseAsync(BoardBearer.Device, "BIM", "claude-web-1", "BIM-1", 7, null, default), "null"),
        ("SupervisedDriver.BlockCard", api => api.BlockCardAsync(BoardBearer.Device, "BIM", "claude-web-1", "BIM-1", 7, "reason", default), """{"result":"blocked"}"""),
        ("BoardCommandRunner.ReportDeviceCommand", api => api.ReportDeviceCommandAsync(BoardBearer.Device, "BIM", Device, Guid.NewGuid(), "received", null, default), "null"),
    ];

    [Fact]
    public async Task A_401_is_sent_once_more_with_a_fresh_device_token_for_every_device_call()
    {
        foreach (var (caller, call, body) in DeviceCalls)
        {
            var board = new Board(i => i == 0 ? Unauthorized() : Ok(body));
            var device = new CountingDeviceTokens();

            await call(Api(board, device));

            board.Requests.Count.ShouldBe(2, caller);
            board.Requests.Select(r => r.Bearer).ToArray().ShouldBe(["device-1", "device-2"], caller);
            board.Requests[1].Method.ShouldBe(board.Requests[0].Method, caller);
            board.Requests[1].Path.ShouldBe(board.Requests[0].Path, caller);
            device.Invalidations.ShouldBe(1, caller);
        }
    }

    [Fact]
    public async Task A_second_401_reaches_the_caller_for_every_device_call_without_a_third_send()
    {
        foreach (var (caller, call, _) in DeviceCalls)
        {
            var board = new Board(_ => Unauthorized());
            var device = new CountingDeviceTokens();

            var e = await Should.ThrowAsync<ServerApiException>(() => call(Api(board, device)));

            e.IsUnauthorized.ShouldBeTrue(caller);
            board.Requests.Count.ShouldBe(2, caller);
            device.Invalidations.ShouldBe(1, caller);
        }
    }

    [Fact]
    public async Task A_token_that_expires_between_two_heartbeats_does_not_fail_the_second_one()
    {
        // CB-1964 (SupervisedDriver): the first beat is fine, the token expires, the next beat is renewed by the connection.
        var board = new Board(i => i == 1 ? Unauthorized() : Ok());
        var device = new CountingDeviceTokens();
        var api = Api(board, device);

        await api.RenewCardLeaseAsync(BoardBearer.Device, "BIM", "claude-web-1", "BIM-1", 7, null, default);
        var second = await api.RenewCardLeaseAsync(BoardBearer.Device, "BIM", "claude-web-1", "BIM-1", 7, null, default);

        second.ShouldBeNull();
        board.Requests.Select(r => r.Bearer).ToArray().ShouldBe(["device-1", "device-1", "device-2"]);
        device.Invalidations.ShouldBe(1);
    }
}
