using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-1101: the client never waits forever on a board that accepted the connection but does not answer.</summary>
public sealed class BoardHttpTests
{
    [Fact]
    public async Task A_push_request_the_board_never_answers_fails_within_the_headers_timeout()
    {
        // A board that accepts the TCP connection and then says nothing (a stalled proxy, a half-open connection).
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = new List<Socket>();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true) accepted.Add(await listener.AcceptSocketAsync());
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        });

        using var http = new HttpClient(BoardHttp.Handler()) { Timeout = Timeout.InfiniteTimeSpan };
        var config = new ConfigStore(null, new ClientConfig { Server = $"http://127.0.0.1:{port}", Project = "BIM", DeviceId = Guid.NewGuid() });
        var api = new HttpServerApi(http, config, pushHeadersTimeout: TimeSpan.FromMilliseconds(500));

        var watch = Stopwatch.StartNew();
        var ex = await Should.ThrowAsync<TimeoutException>(async () =>
        {
            await foreach (var _ in api.PushAsync("device-token", "BIM", 7, CancellationToken.None))
            {
            }
        });
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "the push request must not hang");
        ex.Message.ShouldContain("did not answer the push request");

        listener.Stop();
        foreach (var s in accepted) s.Dispose();
    }

    [Fact]
    public async Task Stopping_the_client_during_the_wait_is_a_cancel_not_a_timeout()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var http = new HttpClient(BoardHttp.Handler()) { Timeout = Timeout.InfiniteTimeSpan };
        var config = new ConfigStore(null, new ClientConfig { Server = $"http://127.0.0.1:{port}", Project = "BIM", DeviceId = Guid.NewGuid() });
        var api = new HttpServerApi(http, config, pushHeadersTimeout: TimeSpan.FromSeconds(30));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in api.PushAsync("device-token", "BIM", null, stop.Token))
            {
            }
        });
        listener.Stop();
    }

    [Fact]
    public void The_board_handler_bounds_connects_and_turns_on_keepalive()
    {
        using var handler = BoardHttp.Handler();
        handler.ConnectTimeout.ShouldBe(BoardHttp.ConnectTimeout);
        handler.ConnectCallback.ShouldNotBeNull();

        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        BoardHttp.KeepAlive(socket);
        ((int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!).ShouldNotBe(0);
        ((int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!).ShouldBe(BoardHttp.KeepAliveIdleSeconds);
        ((int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval)!).ShouldBe(BoardHttp.KeepAliveIntervalSeconds);
    }
}
