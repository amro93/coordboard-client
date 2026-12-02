using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using R3;
using System.Globalization;

namespace Coordboard.Client.Hosting;

/// <summary>The metric series the client records (CB-414). Values: 1 per event unless said otherwise.</summary>
public static class MetricSeries
{
    /// <summary>A board tool call through the local MCP proxy; value = latency in ms.</summary>
    public const string ToolCalls = "tool_calls";

    /// <summary>A tool call that failed (an error answer or no answer).</summary>
    public const string ToolErrors = "tool_errors";

    /// <summary>Tools that wait on purpose (a long-poll): counted only in their own tool series, never as latency (review r1).</summary>
    public static bool IsLongPoll(string tool) => string.Equals(tool, "board_wait", StringComparison.Ordinal);

    /// <summary>One tool's calls ("tool:board_inbox"), for the whole client; value = latency in ms.</summary>
    public static string Tool(string name) => "tool:" + name;

    /// <summary>CB-418: one tool's failed calls; value = 1.</summary>
    public static string ToolError(string name) => "toolerror:" + name;

    /// <summary>
    /// CB-418: the upper bounds (ms) of the tool latency histogram. A call goes to the first bound it is at or below,
    /// or to <c>inf</c>; the Traffic page sums the buckets into p50/p95 (the minute rows keep count/sum/min/max only).
    /// </summary>
    public static readonly int[] LatencyBounds = [10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000];

    /// <summary>The bucket of a latency, as the Traffic page names it: "50" or "inf".</summary>
    public static string BucketOf(double ms)
    {
        var i = Array.FindIndex(LatencyBounds, b => ms <= b);
        return i >= 0 ? LatencyBounds[i].ToString(CultureInfo.InvariantCulture) : "inf";
    }

    /// <summary>One bucket of a tool's latency histogram (count only), e.g. <c>toolbucket:board_inbox:50</c>.</summary>
    public static string ToolBucket(string name, string bucket) => "toolbucket:" + name + ":" + bucket;

    /// <summary>A wake of an agent (any outcome).</summary>
    public const string Wakes = "wakes";

    /// <summary>A wake that started a run.</summary>
    public const string WakesStarted = "wakes_started";

    /// <summary>A wake that waited for a machine run slot or a provider pause (CB-342).</summary>
    public const string SlotRefusals = "slot_refusals";

    /// <summary>A run that ended; value = its duration in seconds.</summary>
    public const string Runs = "runs";

    /// <summary>A run that ended with an error, a loop or a timeout.</summary>
    public const string RunErrors = "run_errors";

    /// <summary>Input tokens of an ended run (value = tokens).</summary>
    public const string TokensIn = "tokens_in";

    /// <summary>Output tokens of an ended run (value = tokens).</summary>
    public const string TokensOut = "tokens_out";

    /// <summary>Messages waiting for an agent when it was claimed for (a gauge: value = count).</summary>
    public const string MessagesWaiting = "messages_waiting";

    /// <summary>A push event from the board (the hub).</summary>
    public const string HubEvents = "hub_events";

    /// <summary>A reconnect of the push stream.</summary>
    public const string Reconnects = "reconnects";

    /// <summary>A doctor run; value = its number of findings.</summary>
    public const string DoctorFindings = "doctor_findings";

    /// <summary>"*": a metric of the whole client, not of one agent.</summary>
    public const string Client = "*";
}

/// <summary>
/// CB-414 (D22, D11): the client's metrics. Anything records an event (<see cref="Record"/>); an R3 pipeline gathers the
/// events of each second, aggregates them per series, agent and minute (count, sum, min, max), adds them to the minute's
/// row in the local database (a 24 h ring buffer: older minutes are deleted), and pushes the minute's updated point to the
/// live stream (<see cref="Points"/>), so an open page sees a new data point within about a second, with no polling.
/// One per project (the database rows are keyed by project).
/// </summary>
public sealed class ClientMetrics : IDisposable
{
    /// <summary>How long the minutes are kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    /// <summary>How often the gathered events are written and pushed.</summary>
    public static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(1);

    private readonly ConfigStore _config;
    private readonly AgentStateStore _store;
    private readonly TimeProvider _clock;
    private readonly Subject<MetricEvent> _events = new();
    private readonly Subject<MetricPoint> _points = new();
    private readonly IDisposable _pipeline;
    private readonly Lock _gate = new();
    private bool _disposed;

    private sealed record MetricEvent(string Series, string Agent, double Value, long Minute);

    public ClientMetrics(ConfigStore config, AgentStateStore store, TimeProvider clock)
    {
        _config = config;
        _store = store;
        _clock = clock;
        // Synchronize: events come from any thread (proxy calls, runs, the push listener).
        _pipeline = _events.Synchronize()
            .Chunk(FlushEvery, clock)
            .Where(batch => batch.Length > 0)
            .Subscribe(Flush);
    }

    /// <summary>The minute points as they change (each one the minute's whole aggregate so far).</summary>
    public Observable<MetricPoint> Points => _points;

    /// <summary>Records one event of <paramref name="series"/> for an agent (or the whole client) with a value.</summary>
    public void Record(string series, string? agent = null, double value = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(series);
        // Under the gate, so a call racing Dispose never reaches a disposed subject (review r1).
        lock (_gate)
        {
            if (_disposed) return;
            _events.OnNext(new MetricEvent(series, string.IsNullOrWhiteSpace(agent) ? MetricSeries.Client : agent, value, MinuteOf(_clock.GetUtcNow())));
        }
    }

    /// <summary>The stored minutes of this project between two times, optionally of some series only.</summary>
    public List<MetricPoint> Read(DateTimeOffset from, DateTimeOffset to, IReadOnlyCollection<string>? series = null) =>
        _store.ReadMetrics(Project, MinuteOf(from), MinuteOf(to), series);

    /// <summary>Unix minutes.</summary>
    public static long MinuteOf(DateTimeOffset at) => at.ToUnixTimeSeconds() / 60;

    private string Project => _config.Current.Project ?? "-";

    private void Flush(MetricEvent[] batch)
    {
        var points = batch.GroupBy(e => (e.Series, e.Agent, e.Minute))
            .Select(g => new MetricPoint(g.Key.Series, g.Key.Agent, g.Key.Minute, g.LongCount(), g.Sum(e => e.Value), g.Min(e => e.Value), g.Max(e => e.Value)))
            .ToList();
        IReadOnlyList<MetricPoint> merged;
        try
        {
            merged = _store.AddMetrics(Project, points, MinuteOf(_clock.GetUtcNow() - Retention));
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ObjectDisposedException)
        {
            merged = points; // the live stream still shows them; this second's points are not stored (review r1: said plainly)
        }

        foreach (var p in merged)
        {
            _points.OnNext(p);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _pipeline.Dispose();
        _events.Dispose();
        _points.Dispose();
    }
}
