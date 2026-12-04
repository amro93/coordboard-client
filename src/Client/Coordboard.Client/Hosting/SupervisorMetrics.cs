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
/// <para>
/// CB-710: a per-machine singleton injected from DI, not process-wide static state, so a test owns its own snapshot and
/// two hosts in one process do not mix their numbers. It timestamps the matching alert events in
/// <see cref="SupervisorAlertEvents"/>, which carries the client's clock.
/// </para>
/// </summary>
public sealed class SupervisorMetrics
{
    public const string MeterName = "CoordBoard.Supervisor";

    /// <summary>The project label of a value that belongs to the machine, not to one enrolment (CB-342).</summary>
    public const string Machine = "*";

    private readonly Meter _meter = new(MeterName);
    private readonly ActivitySource _source = new(MeterName);
    private readonly ConcurrentDictionary<string, Series> _seriesByKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> _gauges = new(StringComparer.Ordinal);

    private readonly SupervisorAlertEvents _alerts;
    private readonly Counter<long> _claims;
    private readonly Counter<long> _fenceRejections;
    private readonly Counter<long> _leaseExpirations;
    private readonly Counter<long> _nudges;
    private readonly Counter<long> _blocked;
    private readonly Counter<long> _idleKills;
    private readonly Counter<long> _verifyFailures;
    private readonly Counter<long> _tokens;
    private readonly Counter<double> _cost;
    private readonly Histogram<double> _runSeconds;
    private readonly Histogram<double> _leadTimeSeconds;
    private readonly Histogram<double> _heartbeatLatency;

    public SupervisorMetrics(SupervisorAlertEvents alerts)
    {
        _alerts = alerts;
        _claims = _meter.CreateCounter<long>("task_claims_total");
        _fenceRejections = _meter.CreateCounter<long>("fence_rejections_total");
        _leaseExpirations = _meter.CreateCounter<long>("lease_expirations_total");
        _nudges = _meter.CreateCounter<long>("nudges_total");
        _blocked = _meter.CreateCounter<long>("blocked_total");
        _idleKills = _meter.CreateCounter<long>("agent_idle_kills_total");
        _verifyFailures = _meter.CreateCounter<long>("verify_failures_total");
        _tokens = _meter.CreateCounter<long>("agent_tokens_total");
        _cost = _meter.CreateCounter<double>("agent_cost_usd_total");
        _runSeconds = _meter.CreateHistogram<double>("agent_run_seconds", "s");
        _leadTimeSeconds = _meter.CreateHistogram<double>("task_lead_time_seconds", "s");
        _heartbeatLatency = _meter.CreateHistogram<double>("heartbeat_latency_ms", "ms");
    }

    /// <summary>One supervised attempt's trace: its activity (when a collector listens) and the W3C traceparent to hand
    /// the child process, so its board calls join the attempt's trace.</summary>
    public sealed class Attempt : IDisposable
    {
        public Activity? Activity { get; init; }

        public string TraceParent { get; init; } = "";

        public void Dispose() => Activity?.Dispose();
    }

    /// <summary>Starts one trace per supervised attempt (<c>task.id</c>, <c>task.fence</c> as attributes).</summary>
    public Attempt BeginAttempt(string project, string? card, long? fence)
    {
        var activity = _source.StartActivity("attempt", ActivityKind.Internal);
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
    public void Claimed(string project, string cli, bool supervised)
    {
        _claims.Add(1, new KeyValuePair<string, object?>("project", project), new("cli", cli));
        Add("task_claims_total", project, 1, ("cli", cli), ("supervised", supervised ? "true" : "false"));
        _alerts.Claimed();
    }

    /// <summary>The board refused a stale fence (a zombie write): should stay at zero.</summary>
    public void FenceRejected(string project, string operation)
    {
        _fenceRejections.Add(1, new("project", project), new("operation", operation));
        Add("fence_rejections_total", project, 1, ("operation", operation));
        _alerts.FenceRejected();
    }

    /// <summary>The reaper took a claim whose lease ran out.</summary>
    public void LeaseExpired(string project)
    {
        _leaseExpirations.Add(1, new[] { new KeyValuePair<string, object?>("project", project) });
        Add("lease_expirations_total", project, 1);
        _alerts.LeaseExpired();
    }

    /// <summary>An agent was nudged (reason: no_ack, stalled, crashed, verify_failed).</summary>
    public void Nudged(string project, string cli, string reason)
    {
        _nudges.Add(1, new("project", project), new("cli", cli), new("reason", reason));
        Add("nudges_total", project, 1, ("cli", cli), ("reason", reason));
    }

    /// <summary>A card was blocked (reason: max_nudges, no_progress, agent, secrets, rebase).</summary>
    public void CardBlocked(string project, string cli, string reason)
    {
        _blocked.Add(1, new("project", project), new("cli", cli), new("reason", reason));
        Add("blocked_total", project, 1, ("cli", cli), ("reason", reason));
    }

    /// <summary>The idle timeout killed a run. A machine value: it is not one project's.</summary>
    public void IdleKilled(string cli)
    {
        _idleKills.Add(1, new("project", Machine), new("cli", cli));
        Add("agent_idle_kills_total", Machine, 1, ("cli", cli));
    }

    /// <summary>A deterministic verification gate failed.</summary>
    public void VerifyFailed(string project, string gate)
    {
        _verifyFailures.Add(1, new("project", project), new("gate", gate));
        Add("verify_failures_total", project, 1, ("gate", gate));
    }

    /// <summary>A run ended: its duration and outcome, and the tokens/cost it reported.</summary>
    public void RunEnded(string project, string cli, string outcome, double seconds, long tokensIn = 0, long tokensOut = 0, decimal? costUsd = null)
    {
        _runSeconds.Record(seconds, new("project", project), new("cli", cli), new("outcome", outcome));
        Add("agent_run_seconds_count", project, 1, ("cli", cli), ("outcome", outcome));
        Add("agent_run_seconds_sum", project, seconds, ("cli", cli), ("outcome", outcome));
        if (tokensIn + tokensOut > 0)
        {
            _tokens.Add(tokensIn + tokensOut, new("project", project), new("cli", cli));
            Add("agent_tokens_total", project, tokensIn + tokensOut, ("cli", cli));
        }

        if (costUsd is { } cost)
        {
            _cost.Add((double)cost, new("project", project), new("cli", cli));
            Add("agent_cost_usd_total", project, (double)cost, ("cli", cli));
        }
    }

    /// <summary>A card was done: created-to-done seconds.</summary>
    public void LeadTime(string project, double seconds)
    {
        _leadTimeSeconds.Record(seconds, new[] { new KeyValuePair<string, object?>("project", project) });
        Add("task_lead_time_seconds_count", project, 1);
        Add("task_lead_time_seconds_sum", project, seconds);
    }

    /// <summary>A lease beat's round trip to the board.</summary>
    public void Heartbeat(string project, double ms)
    {
        _heartbeatLatency.Record(ms, new[] { new KeyValuePair<string, object?>("project", project) });
        Add("heartbeat_latency_ms_count", project, 1);
        Add("heartbeat_latency_ms_sum", project, ms);
    }

    /// <summary>Machine gauge: run slots in use per provider (reported once per machine).</summary>
    public void SlotsInUse(string provider, long value) => Gauge("provider_slots_in_use", provider, value);

    /// <summary>Machine gauge: 1 while this provider's breaker is paused (0 when it is not).</summary>
    public void ProviderPaused(string provider, bool paused) => Gauge("provider_paused", provider, paused ? 1 : 0);

    /// <summary>Machine gauge: worktrees on disk and their bytes (the janitor's health).</summary>
    public void WorktreesOnDisk(long count, long bytes)
    {
        Gauge("worktrees_on_disk", "host", count);
        Gauge("worktree_disk_bytes", "host", bytes);
    }

    /// <summary>One counter or histogram aggregate of the snapshot, labelled by project.</summary>
    public sealed record MetricSample(string Name, string Project, string Labels, long Count, double Sum);

    /// <summary>One machine gauge value (label: provider, or host).</summary>
    public sealed record GaugeSample(string Name, string Label, double Value);

    /// <summary>The counters and histograms recorded so far, per project and label.</summary>
    public IReadOnlyList<MetricSample> Samples() =>
        [.. _seriesByKey.Values
            .Select(s => new MetricSample(s.Name, s.Project, s.Labels, s.Count, s.Sum))
            .OrderBy(s => s.Project, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Labels, StringComparer.Ordinal)];

    /// <summary>The machine gauges (slots in use, provider paused, worktrees), latest value per label.</summary>
    public IReadOnlyList<GaugeSample> GaugeSamples()
    {
        var list = new List<GaugeSample>();
        foreach (var (key, value) in _gauges)
        {
            var i = key.IndexOf('|', StringComparison.Ordinal);
            list.Add(new GaugeSample(key[..i], key[(i + 1)..], value));
        }

        return [.. list.OrderBy(g => g.Name, StringComparer.Ordinal).ThenBy(g => g.Label, StringComparer.Ordinal)];
    }

    /// <summary>The meters' current values for the console: per-project counters and histograms, machine gauges.</summary>
    public object Snapshot()
    {
        var projects = Samples()
            .GroupBy(s => s.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        return new { meter = MeterName, gauges = GaugeSamples(), projects };
    }

    private void Add(string name, string project, double value, params (string Key, string Value)[] labels)
    {
        var encoded = string.Join(",", labels.Select(l => l.Key + "=" + l.Value));
        var key = name + "|" + project + "|" + encoded;
        _seriesByKey.AddOrUpdate(
            key,
            _ => new Series(name, project, encoded, 1, value),
            (_, s) => s with { Count = s.Count + 1, Sum = s.Sum + value });
    }

    private void Gauge(string name, string label, double value) => _gauges[name + "|" + label] = value;

    private sealed record Series(string Name, string Project, string Labels, long Count, double Sum);
}