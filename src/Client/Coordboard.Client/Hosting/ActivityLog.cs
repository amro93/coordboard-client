using System.Threading.Channels;

namespace Coordboard.Client.Hosting;

/// <summary>Kinds the local UI groups under "Loops &amp; errors".</summary>
public static class LogKinds
{
    public const string Info = "info";
    public const string Push = "push";
    public const string Claim = "claim";
    public const string Wake = "wake";
    public const string Run = "run";
    public const string Proxy = "proxy";
    public const string Loop = "loop";
    public const string Backoff = "backoff";
    public const string Stuck = "stuck";
    public const string Timeout = "timeout";
    public const string Limit = "limit";
    public const string Error = "error";

    public static bool IsIssue(string kind) => kind is Loop or Backoff or Stuck or Timeout or Limit or Error;

    /// <summary>CB-420: a kind's level on the Logs page: error (error, stuck, timeout, loop), warning (backoff, limit), else info.</summary>
    public static string LevelOf(string kind) => kind switch
    {
        Error or Stuck or Timeout or Loop => "error",
        Backoff or Limit => "warning",
        _ => "info",
    };
}

public sealed record LogEntry(long Seq, DateTimeOffset At, string Kind, string? Agent, string Message)
{
    /// <summary>CB-420: error, warning or info (from the kind).</summary>
    public string Level => LogKinds.LevelOf(Kind);
}

/// <summary>
/// In-memory ring buffer of client activity, streamed to the local UI (SSE). Never holds tokens or
/// keys: callers log tool names, handles and results only.
/// </summary>
public sealed class ActivityLog(TimeProvider clock, int capacity = 2000)
{
    private readonly Lock _gate = new();
    private readonly LinkedList<LogEntry> _entries = new();
    private readonly List<Channel<LogEntry>> _subscribers = [];
    private long _seq;

    public void Write(string kind, string? agent, string message)
    {
        LogEntry entry;
        Channel<LogEntry>[] subs;
        lock (_gate)
        {
            entry = new LogEntry(++_seq, clock.GetUtcNow(), kind, agent, message);
            _entries.AddLast(entry);
            while (_entries.Count > capacity)
            {
                _entries.RemoveFirst();
            }

            subs = [.. _subscribers];
        }

        foreach (var s in subs)
        {
            s.Writer.TryWrite(entry);
        }
    }

    public IReadOnlyList<LogEntry> Snapshot(Func<LogEntry, bool>? filter = null, int max = 500)
    {
        lock (_gate)
        {
            var list = filter is null ? _entries.ToList() : _entries.Where(filter).ToList();
            return list.Count > max ? list[^max..] : list;
        }
    }

    public async IAsyncEnumerable<LogEntry> SubscribeAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_gate)
        {
            _subscribers.Add(channel);
        }

        try
        {
            await foreach (var e in channel.Reader.ReadAllAsync(ct))
            {
                yield return e;
            }
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(channel);
            }
        }
    }
}
