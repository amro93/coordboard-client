using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Coordboard.Client.Connection;

namespace Coordboard.Client.Proxy;

/// <summary>One SSE event. <paramref name="StreamId"/> is the stream it was sent on: ids are a cursor within that stream.</summary>
public sealed record McpSseEvent(long Id, string? EventType, string Data, string StreamId = McpSession.StandaloneStream);

public sealed record CachedMcpResponse(int StatusCode, string? ContentType, IReadOnlyList<(string Name, string[] Values)> Headers, byte[] Body);

/// <summary>
/// CB-404: per-session state for daemon-hosted Streamable HTTP MCP (<c>/agents/{handle}/mcp</c>):
/// <c>Mcp-Session-Id</c>, sequential SSE event ids with <c>Last-Event-ID</c> replay, live SSE subscribers,
/// and single-flight idempotent <c>tools/call</c> caching keyed by JSON-RPC request <c>id</c>.
/// </summary>
public sealed class McpSession : IDisposable
{
    private const int MaxBufferedEvents = 1000;
    private const int MaxCachedCalls = 2000;

    /// <summary>The standalone GET stream (server-initiated messages); each POST answer streamed as SSE has its own id.</summary>
    public const string StandaloneStream = "get";

    /// <summary>How long a tool call's answer is kept for a retry (a retry comes within seconds or minutes).</summary>
    public static readonly TimeSpan CallCacheLifetime = TimeSpan.FromMinutes(10);

    private readonly Lock _eventGate = new();
    private readonly List<McpSseEvent> _events = [];
    private readonly List<(string StreamId, Channel<McpSseEvent> Channel)> _subscribers = [];
    private readonly ConcurrentDictionary<string, InFlightCall> _calls = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _callOrder = new();
    private long _nextEventId;
    private int _disposed;

    public sealed class InFlightCall
    {
        public TaskCompletionSource<CachedMcpResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
    }

    public McpSession(Guid runId, string handle, string sessionId)
    {
        RunId = runId;
        Handle = handle;
        SessionId = sessionId;
    }

    public Guid RunId { get; }

    public string Handle { get; }

    public string SessionId { get; internal set; }

    public CancellationTokenSource Lifetime { get; } = new();

    /// <summary>A new stream id for one POST answer streamed as SSE.</summary>
    public static string NewStreamId() => Guid.NewGuid().ToString("N");

    /// <summary>Records an event on <paramref name="streamId"/> and sends it to that stream's live subscribers only.</summary>
    public McpSseEvent RecordEvent(string streamId, string? eventType, string data)
    {
        McpSseEvent evt;
        List<Channel<McpSseEvent>> subs;
        lock (_eventGate)
        {
            evt = new McpSseEvent(++_nextEventId, eventType, data, streamId);
            _events.Add(evt);
            if (_events.Count > MaxBufferedEvents)
            {
                _events.RemoveAt(0);
            }

            subs = [.. _subscribers.Where(s => string.Equals(s.StreamId, streamId, StringComparison.Ordinal)).Select(s => s.Channel)];
        }

        foreach (var sub in subs)
        {
            sub.Writer.TryWrite(evt);
        }

        return evt;
    }

    /// <summary>
    /// A GET on the session (MCP Streamable HTTP). Without <paramref name="lastEventId"/>: the standalone stream, live only.
    /// With it: resumes the stream that event was sent on, replaying only that stream's later events and then its live ones;
    /// messages delivered on other streams are never sent again. An id no longer buffered resumes nothing (live standalone).
    /// </summary>
    public (IReadOnlyList<McpSseEvent> Replay, ChannelReader<McpSseEvent> Live, IDisposable Subscription) Subscribe(long? lastEventId)
    {
        var ch = Channel.CreateUnbounded<McpSseEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        List<McpSseEvent> replay = [];
        var stream = StandaloneStream;
        lock (_eventGate)
        {
            if (lastEventId is { } after && _events.Find(e => e.Id == after) is { } last)
            {
                stream = last.StreamId;
                replay = _events.Where(e => e.Id > after && string.Equals(e.StreamId, stream, StringComparison.Ordinal)).ToList();
            }

            _subscribers.Add((stream, ch));
        }

        return (replay, ch.Reader, new Unsubscriber(this, stream, ch));
    }

    public (InFlightCall Call, bool IsOwner) GetOrAddCall(string requestIdKey)
    {
        var created = new InFlightCall();
        var expired = created.CreatedAt - CallCacheLifetime;
        foreach (var old in _calls.Where(kv => kv.Value.CreatedAt < expired && kv.Value.Completion.Task.IsCompleted).ToList())
        {
            _calls.TryRemove(old);
        }

        var actual = _calls.GetOrAdd(requestIdKey, created);
        if (ReferenceEquals(actual, created))
        {
            _callOrder.Enqueue(requestIdKey);
            while (_calls.Count > MaxCachedCalls && _callOrder.TryDequeue(out var oldest))
            {
                if (!string.Equals(oldest, requestIdKey, StringComparison.Ordinal))
                {
                    _calls.TryRemove(oldest, out _);
                }
            }

            return (created, true);
        }

        return (actual, false);
    }

    public void RemoveCall(string requestIdKey, InFlightCall call)
    {
        _calls.TryRemove(KeyValuePair.Create(requestIdKey, call));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Lifetime.Cancel();
        lock (_eventGate)
        {
            foreach (var (_, sub) in _subscribers)
            {
                sub.Writer.TryComplete();
            }

            _subscribers.Clear();
        }

        Lifetime.Dispose();
    }

    private sealed class Unsubscriber(McpSession owner, string stream, Channel<McpSseEvent> channel) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._eventGate)
            {
                owner._subscribers.Remove((stream, channel));
            }

            channel.Writer.TryComplete();
        }
    }

    public static string? ExtractToolCallId(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String || m.GetString() != "tools/call"
                || !root.TryGetProperty("id", out var id) || id.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return null;
            }

            // The request id plus a hash of the body: a client that reuses an id for a different call gets a fresh run,
            // never another call's cached answer.
            return id.GetRawText() + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body), 0, 8);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string FormatSseEvent(McpSseEvent evt)
    {
        var sb = new StringBuilder();
        sb.Append("id: ").Append(evt.Id).Append('\n');
        if (!string.IsNullOrEmpty(evt.EventType))
        {
            sb.Append("event: ").Append(evt.EventType).Append('\n');
        }

        foreach (var line in evt.Data.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            sb.Append("data: ").Append(line).Append('\n');
        }

        sb.Append('\n');
        return sb.ToString();
    }
}

/// <summary>The MCP sessions by run and by id. CB-1969: a run that has ended gets none (<see cref="SessionEndedException"/>).</summary>
public sealed class McpSessionStore(ISessionRegistry? sessions = null)
{
    private readonly ConcurrentDictionary<Guid, McpSession> _byRunId = new();
    private readonly ConcurrentDictionary<(string Handle, string SessionId), McpSession> _bySessionId = new();
    private readonly Lock _endedGate = new();
    private readonly RecentIds<(string Handle, string SessionId)> _ended = new(SessionRegistry.EndedKept);

    public McpSession GetOrCreate(Guid runId, string handle, string? requestedSessionId)
    {
        if (_byRunId.TryGetValue(runId, out var existing))
        {
            return existing;
        }

        RefuseEnded(runId);
        var sid = string.IsNullOrWhiteSpace(requestedSessionId) ? Guid.NewGuid().ToString("N") : requestedSessionId;
        var session = new McpSession(runId, handle, sid);
        if (_byRunId.TryAdd(runId, session))
        {
            _bySessionId[(handle, sid)] = session;
            RefuseEnded(runId, session);
            return session;
        }

        session.Dispose(); // another request was first
        return _byRunId.TryGetValue(runId, out var first) ? first : GetOrCreate(runId, handle, requestedSessionId);
    }

    /// <summary>
    /// A new MCP client in the run (an initialize with no known Mcp-Session-Id: an app reload or a restarted server process):
    /// the run's old session ends and a new one starts with a daemon-minted id and an empty call cache, so the new client's
    /// request ids (which start again at 0/1) never get the old client's answers (CB-404 review r1, claude-main).
    /// </summary>
    public McpSession StartNew(Guid runId, string handle)
    {
        RefuseEnded(runId);
        End(runId);
        var session = new McpSession(runId, handle, Guid.NewGuid().ToString("N"));
        _byRunId[runId] = session;
        _bySessionId[(handle, session.SessionId)] = session;
        RefuseEnded(runId, session);
        return session;
    }

    internal int Count => Math.Max(_byRunId.Count, _bySessionId.Count);

    /// <summary>
    /// Asked before a session is made, and again with <paramref name="added"/> once it is in the lists: a run that ended in
    /// between has dropped its sessions already, so this one is taken out here.
    /// </summary>
    private void RefuseEnded(Guid runId, McpSession? added = null)
    {
        if (sessions?.HasEnded(runId) != true)
        {
            return;
        }

        if (added is not null)
        {
            _byRunId.TryRemove(KeyValuePair.Create(runId, added));
            Drop(added);
        }

        throw new SessionEndedException(runId);
    }

    private void Drop(McpSession session)
    {
        foreach (var kv in _bySessionId.Where(kv => ReferenceEquals(kv.Value, session)).ToList())
        {
            lock (_endedGate)
            {
                _ended.TryAdd(kv.Key); // before it leaves the list: at no moment is the id merely unknown
            }

            _bySessionId.TryRemove(kv);
        }

        session.Dispose();
    }

    /// <summary>
    /// CB-1969: whether this session id ended while the client was running (the last ones are remembered). An id that is only
    /// unknown, as after a client restart, has not ended: its app goes on with it.
    /// </summary>
    public bool HasEnded(string handle, string sessionId)
    {
        lock (_endedGate)
        {
            return _ended.Contains((handle, sessionId)) && !_bySessionId.ContainsKey((handle, sessionId));
        }
    }

    public McpSession? FindBySessionId(string handle, string sessionId) =>
        _bySessionId.TryGetValue((handle, sessionId), out var session) ? session : null;

    public void UpdateSessionId(McpSession session, string? serverSessionId)
    {
        if (string.IsNullOrWhiteSpace(serverSessionId) || string.Equals(session.SessionId, serverSessionId, StringComparison.Ordinal))
        {
            return;
        }

        session.SessionId = serverSessionId;
        _bySessionId[(session.Handle, serverSessionId)] = session;
        if (!_byRunId.TryGetValue(session.RunId, out var current) || !ReferenceEquals(current, session))
        {
            _bySessionId.TryRemove(KeyValuePair.Create((session.Handle, serverSessionId), session)); // it ended or was replaced meanwhile
        }
    }

    public void End(Guid runId)
    {
        if (_byRunId.TryRemove(runId, out var session))
        {
            Drop(session);
        }
    }
}
