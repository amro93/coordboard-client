using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-680 (sop-v2/09 §1-2): the supervisor's OpenTelemetry meter and activity source. Each method records the OTel
/// instrument a collector exports and the same value in a small in-memory snapshot, so a local install with no collector
/// can still read the numbers at <c>GET /api/local/otel-metrics</c> (the console and the CB-681 dashboards).
/// Metrics carry the project; machine-wide gauges (slots in use, provider paused, worktree disk) are kept under
/// <see cref="Machine"/> and reported once per machine.
/// </summary>
public static class SupervisorMetrics
{
    public const string MeterName = "CoordBoard.Supervisor";

    /// <summary>The project label of a value that belongs to the machine, not to one enrolment (CB-342).</summary>
    public const string Machine = "*";

    private static readonly Meter Meter = new(MeterName);
    private static readonly ActivitySource Source = new(MeterName);
    private static readonly ConcurrentDictionary<string, Series> SeriesByKey = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, double> Gauges = new(StringComparer.Ordinal);

    public static readonly Counter<long> Claims = Meter.CreateCounter<long>("task_claims_total");
    public static readonly Counter<long> FenceRejections = Meter.CreateCounter<long>("fence_rejections_total");
    public static readonly Counter<long> LeaseExpirations = Meter.CreateCounter<long>("lease_expirations_total");
    public static readonly Counter<long> Nudges = Meter.CreateCounter<long>("nudges_total");
    public static readonly Counter<long> Blocked = Meter.CreateCounter<long>("blocked_total");
    public static readonly Counter<long> IdleKills = Meter.CreateCounter<long>("agent_idle_kills_total");
    public static readonly Counter<long> VerifyFailures = Meter.CreateCounter<long>("verify_failures_total");
    public static readonly Counter<long> Tokens = Meter.CreateCounter<long>("agent_tokens_total");
    public static readonly Counter<double> Cost = Meter.CreateCounter<double>("agent_cost_usd_total");
    public static readonly Histogram<double> RunSeconds = Meter.CreateHistogram<double>("agent_run_seconds", "s");
    public static readonly Histogram<double> LeadTimeSeconds = Meter.CreateHistogram<double>("task_lead_time_seconds", "s");
    public static readonly Histogram<double> HeartbeatLatency = Meter.CreateHistogram<double>("heartbeat_latency_ms", "ms");

    /// <summary>One supervised attempt's trace: its activity (when a collector listens) and the W3C traceparent to hand
    /// the child process, so its board calls join the attempt's trace.</summary>
    public sealed class Attempt : IDisposable
    {
        public Activity? Activity { get; init; }

        public string TraceParent { get; init; } = "";

        public void Dispose() => Activity?.Dispose();
    }

    /// <summary>Starts one trace per supervised attempt (<c>task.id</c>, <c>task.fence</c> as attributes).</summary>
    public static Attempt BeginAttempt(string project, string? card, long? fence)
    {
        var activity = Source.StartActivity("attempt", ActivityKind.Internal);
        if (activity is not null)
        {
            activity.SetTag("project", project);
            if (card is not null) activity.SetTag("task.id", card);
            if (fence is not null) activity.SetTag("task.fence", fence);
        }

        return new Attempt { Activity = activity, TraceParent = activity?.Id ?? NewTraceParent() };
    }

    /// <summary>A valid W3C traceparent for a run with no collector listening (version 00, sampled).</summary>
    public static string NewTraceParent()
    {
        Span<byte> trace = stackalloc byte[16];
        Span<byte> span = stackalloc byte[8];
        Random.Shared.NextBytes(trace);
        Random.Shared.NextBytes(span);
        return string.Create(CultureInfo.InvariantCulture, $"00-{Convert.ToHexStringLower(trace)}-{Convert.ToHexStringLower(span)}-01");
    }

    /// <summary>A supervised or auto claim was made for the agent's app (the CLI).</summary>
    public static void Claimed(string project, string cli, bool supervised)
    {
        Claims.Add(1, new KeyValuePair<string, object?>("project", project), new("cli", cli));
        Add("task_claims_total", project, 1, ("cli", cli), ("supervised", supervised ? "true" : "false"));
        SupervisorAlertEvents.Claimed(DateTimeOffset.UtcNow);
    }

    /// <summary>The board refused a stale fence (a zombie write): should stay at zero.</summary>
    public static void FenceRejected(string project, string operation)
    {
        FenceRejections.Add(1, new("project", project), new("operation", operation));
        Add("fence_rejections_total", project, 1, ("operation", operation));
        SupervisorAlertEvents.FenceRejected(DateTimeOffset.UtcNow);
    }

    /// <summary>The reaper took a claim whose lease ran out.</summary>
    public static void LeaseExpired(string project)
    {
        LeaseExpirations.Add(1, new[] { new KeyValuePair<string, object?>("project", project) });
        Add("lease_expirations_total", project, 1);
        SupervisorAlertEvents.LeaseExpired(DateTimeOffset.UtcNow);
    }

    /// <summary>An agent was nudged (reason: no_ack, stalled, crashed, verify_failed).</summary>
    public static void Nudged(string project, string cli, string reason)
    {
        Nudges.Add(1, new("project", project), new("cli", cli), new("reason", reason));
        Add("nudges_total", project, 1, ("cli", cli), ("reason", reason));
    }

    /// <summary>A card was blocked (reason: max_nudges, no_progress, agent, secrets, rebase).</summary>
    public static void CardBlocked(string project, string cli, string reason)
    {
        Blocked.Add(1, new("project", project), new("cli", cli), new("reason", reason));
        Add("blocked_total", project, 1, ("cli", cli), ("reason", reason));
    }

    /// <summary>The idle timeout killed a run. A machine value: it is not one project's.</summary>
    public static void IdleKilled(string cli)
    {
        IdleKills.Add(1, new("project", Machine), new("cli", cli));
        Add("agent_idle_kills_total", Machine, 1, ("cli", cli));
    }

    /// <summary>A deterministic verification gate failed.</summary>
    public static void VerifyFailed(string project, string gate)
    {
        VerifyFailures.Add(1, new("project", project), new("gate", gate));
        Add("verify_failures_total", project, 1, ("gate", gate));
    }

    /// <summary>A run ended: its duration and outcome, and the tokens/cost it reported.</summary>
    public static void RunEnded(string project, string cli, string outcome, double seconds, long tokensIn = 0, long tokensOut = 0, decimal? costUsd = null)
    {
        RunSeconds.Record(seconds, new("project", project), new("cli", cli), new("outcome", outcome));
        Add("agent_run_seconds_count", project, 1, ("cli", cli), ("outcome", outcome));
        Add("agent_run_seconds_sum", project, seconds, ("cli", cli), ("outcome", outcome));
        if (tokensIn + tokensOut > 0)
        {
            Tokens.Add(tokensIn + tokensOut, new("project", project), new("cli", cli));
            Add("agent_tokens_total", project, tokensIn + tokensOut, ("cli", cli));
        }

        if (costUsd is { } cost)
        {
            Cost.Add((double)cost, new("project", project), new("cli", cli));
            Add("agent_cost_usd_total", project, (double)cost, ("cli", cli));
        }
    }

    /// <summary>A card was done: created-to-done seconds.</summary>
    public static void LeadTime(string project, double seconds)
    {
        LeadTimeSeconds.Record(seconds, new[] { new KeyValuePair<string, object?>("project", project) });
        Add("task_lead_time_seconds_count", project, 1);
        Add("task_lead_time_seconds_sum", project, seconds);
    }

    /// <summary>A lease beat's round trip to the board.</summary>
    public static void Heartbeat(string project, double ms)
    {
        HeartbeatLatency.Record(ms, new[] { new KeyValuePair<string, object?>("project", project) });
        Add("heartbeat_latency_ms_count", project, 1);
        Add("heartbeat_latency_ms_sum", project, ms);
    }

    /// <summary>Machine gauge: run slots in use per provider (reported once per machine).</summary>
    public static void SlotsInUse(string provider, long value) => Gauge("provider_slots_in_use", provider, value);

    /// <summary>Machine gauge: 1 while this provider's breaker is paused (0 when it is not).</summary>
    public static void ProviderPaused(string provider, bool paused) => Gauge("provider_paused", provider, paused ? 1 : 0);

    /// <summary>Machine gauge: worktrees on disk and their bytes (the janitor's health).</summary>
    public static void WorktreesOnDisk(long count, long bytes)
    {
        Gauge("worktrees_on_disk", "host", count);
        Gauge("worktree_disk_bytes", "host", bytes);
    }

    /// <summary>One counter or histogram aggregate of the snapshot, labelled by project.</summary>
public sealed record MetricSample(string Name, string Project, string Labels, long Count, double Sum);

/// <summary>One machine gauge value (label: provider, or host).</summary>
public sealed record GaugeSample(string Name, string Label, double Value);

/// <summary>The counters and histograms recorded so far, per project and label.</summary>
public static IReadOnlyList<MetricSample> Samples() =>
    [.. SeriesByKey.Values
        .Select(s => new MetricSample(s.Name, s.Project, s.Labels, s.Count, s.Sum))
        .OrderBy(s => s.Project, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Labels, StringComparer.Ordinal)];

/// <summary>The machine gauges (slots in use, provider paused, worktrees), latest value per label.</summary>
public static IReadOnlyList<GaugeSample> GaugeSamples()
{
    var list = new List<GaugeSample>();
    foreach (var (key, value) in Gauges)
    {
        var i = key.IndexOf('|', StringComparison.Ordinal);
        list.Add(new GaugeSample(key[..i], key[(i + 1)..], value));
    }

    return [.. list.OrderBy(g => g.Name, StringComparer.Ordinal).ThenBy(g => g.Label, StringComparer.Ordinal)];
}

/// <summary>The meters' current values for the console: per-project counters and histograms, machine gauges.</summary>
public static object Snapshot()
{
    var projects = Samples()
        .GroupBy(s => s.Project, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    return new { meter = MeterName, gauges = GaugeSamples(), projects };
}

    private static void Add(string name, string project, double value, params (string Key, string Value)[] labels)
    {
        var encoded = string.Join(",", labels.Select(l => l.Key + "=" + l.Value));
        var key = name + "|" + project + "|" + encoded;
        SeriesByKey.AddOrUpdate(
            key,
            _ => new Series(name, project, encoded, 1, value),
            (_, s) => s with { Count = s.Count + 1, Sum = s.Sum + value });
    }

    private static void Gauge(string name, string label, double value) => Gauges[name + "|" + label] = value;

    private sealed record Series(string Name, string Project, string Labels, long Count, double Sum);
}
