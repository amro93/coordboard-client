using System.Net.Sockets;

namespace Coordboard.Client.Server;

/// <summary>
/// CB-1101: the connection settings for every call to the board. The shared HttpClient has no overall timeout (push
/// streams stay open), so the connections themselves must fail when the board stops answering: a connect is bounded,
/// and TCP keepalive finds a half-open connection (a network change, a NAT that dropped it) in about a minute instead
/// of the system default of two hours. Without these the client once waited 36 minutes with no reconnect.
/// </summary>
public static class BoardHttp
{
    /// <summary>The longest a TCP (and TLS) connect to the board may take.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Idle time before the first keepalive probe, in seconds.</summary>
    public const int KeepAliveIdleSeconds = 30;

    /// <summary>Time between keepalive probes, in seconds.</summary>
    public const int KeepAliveIntervalSeconds = 10;

    /// <summary>Unanswered probes before the connection is dropped.</summary>
    public const int KeepAliveProbes = 3;

    /// <summary>The handler for the shared board HttpClient.</summary>
    public static SocketsHttpHandler Handler() => new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = ConnectTimeout,
        ConnectCallback = ConnectAsync,
    };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            KeepAlive(socket);
            await socket.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Turns on TCP keepalive with the short timings above.</summary>
    public static void KeepAlive(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, KeepAliveIdleSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveIntervalSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveProbes);
    }
}
