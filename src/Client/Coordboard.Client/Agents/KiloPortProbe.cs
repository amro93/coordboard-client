using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-1739: whether a Kilo session's local server still listens on its port. After a reboot or crash client.json keeps
/// <c>kiloSessionPort</c> but nothing listens there; the report then says the session is stopped instead of listening
/// until a push fails. It only ever connects to 127.0.0.1 on the configured port (plan #296 note 3). One failed probe is
/// not enough (a Kilo restart would flap): the session is stopped after two failed probes at least
/// <see cref="Confirm"/> apart, and it is back on the first good probe.
/// </summary>
public sealed class KiloPortProbe(TimeProvider clock, Func<int, bool>? listening = null)
{
    /// <summary>The least time between two probes of one port (also the span two failures must cover).</summary>
    public static readonly TimeSpan Confirm = TimeSpan.FromSeconds(5);

    /// <summary>How long one connect attempt may take.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Func<int, bool> _listening = listening ?? Listening;
    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);

    private sealed class State
    {
        public int Port;
        public DateTimeOffset CheckedAt;
        public DateTimeOffset? FirstFailAt;
        public int Failures;
    }

    /// <summary>CB-1589: a successful start/restart replaces the old server, so the next check must probe fresh.</summary>
    public void Reset(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        _states.TryRemove(handle, out _);
    }

    /// <summary>
    /// True when the agent's Kilo session server is confirmed not listening on <paramref name="port"/>; probes at most once
    /// per <see cref="Confirm"/> and otherwise answers from the last probe.
    /// </summary>
    public bool Stopped(string handle, int port)
    {
        var now = clock.GetUtcNow();
        var s = _states.GetOrAdd(handle, _ => new State { Port = port, CheckedAt = DateTimeOffset.MinValue });
        lock (s)
        {
            if (s.Port != port)
            {
                s.Port = port;
                s.Failures = 0;
                s.FirstFailAt = null;
                s.CheckedAt = DateTimeOffset.MinValue;
            }

            if (now - s.CheckedAt >= Confirm)
            {
                s.CheckedAt = now;
                if (_listening(port))
                {
                    s.Failures = 0;
                    s.FirstFailAt = null;
                }
                else
                {
                    s.Failures++;
                    s.FirstFailAt ??= now;
                }
            }

            return s.Failures >= 2 && s.FirstFailAt is { } first && now - first >= Confirm;
        }
    }

    /// <summary>The report's reason for a stopped session.</summary>
    public static string Reason(int port) => $"the Kilo session is not running: nothing listens on 127.0.0.1:{port}";

    private static bool Listening(int port)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(ConnectTimeout);
            socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cts.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            return false;
        }
    }
}
