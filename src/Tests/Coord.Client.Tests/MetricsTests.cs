using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-414 (D22, D11): the client's metrics. Events are aggregated per series, agent and minute by an R3 pipeline, kept
/// 24 h in the local database, and pushed to the live stream within about a second.
/// </summary>
public sealed class MetricsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb414-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(HostHarness.Start);
    private readonly AgentStateStore _store;
    private readonly ConfigStore _config = new(null, new ClientConfig { Server = "https://board.test", Project = "BIM" });

    public MetricsTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new AgentStateStore(Path.Combine(_dir, AgentStateStore.FileName));
    }

    public void Dispose()
    {
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // the file is still closing; the temp folder is cleaned later
        }
    }

    [Fact]
    public void Events_are_aggregated_per_series_agent_and_minute_and_seconds_add_up()
    {
        using var metrics = new ClientMetrics(_config, _store, _clock);
        metrics.Record(MetricSeries.ToolCalls, "claude-web-1", 120);
        metrics.Record(MetricSeries.ToolCalls, "claude-web-1", 80);
        metrics.Record(MetricSeries.ToolCalls, "claude-api-1", 40);
        metrics.Record(MetricSeries.HubEvents);
        _clock.Advance(ClientMetrics.FlushEvery);
        metrics.Record(MetricSeries.ToolCalls, "claude-web-1", 300); // the same minute, the next second
        _clock.Advance(ClientMetrics.FlushEvery);

        var points = metrics.Read(HostHarness.Start, HostHarness.Start.AddMinutes(1));
        var web = points.Single(p => p.Series == MetricSeries.ToolCalls && p.Agent == "claude-web-1");
        web.Count.ShouldBe(3);
        web.Sum.ShouldBe(500);
        web.Min.ShouldBe(80);
        web.Max.ShouldBe(300);
        web.Average.ShouldBe(500d / 3);
        points.Single(p => p.Agent == "claude-api-1").Count.ShouldBe(1);
        points.Single(p => p.Series == MetricSeries.HubEvents).Agent.ShouldBe(MetricSeries.Client);

        _clock.Advance(TimeSpan.FromMinutes(1));
        metrics.Record(MetricSeries.ToolCalls, "claude-web-1", 10);
        _clock.Advance(ClientMetrics.FlushEvery);
        metrics.Read(HostHarness.Start, _clock.GetUtcNow(), [MetricSeries.ToolCalls])
            .Where(p => p.Agent == "claude-web-1").Select(p => p.Count).ShouldBe([3L, 1L]); // two minutes, two rows
    }

    [Fact]
    public void Minutes_older_than_24_hours_are_deleted_and_projects_are_kept_apart()
    {
        using var bim = new ClientMetrics(_config, _store, _clock);
        using var cb2 = new ClientMetrics(new ConfigStore(null, new ClientConfig { Project = "CB2" }), _store, _clock);
        bim.Record(MetricSeries.Wakes, "claude-web-1");
        cb2.Record(MetricSeries.Wakes, "claude-web-1");
        _clock.Advance(ClientMetrics.FlushEvery);
        bim.Read(HostHarness.Start.AddHours(-1), _clock.GetUtcNow()).Count.ShouldBe(1);

        _clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(2));
        bim.Record(MetricSeries.Wakes, "claude-web-1");
        _clock.Advance(ClientMetrics.FlushEvery);
        var left = bim.Read(HostHarness.Start.AddHours(-1), _clock.GetUtcNow());
        left.Count.ShouldBe(1); // the first minute is gone
        left[0].Minute.ShouldBe(ClientMetrics.MinuteOf(_clock.GetUtcNow()));
        cb2.Read(HostHarness.Start.AddHours(-1), _clock.GetUtcNow()).Count.ShouldBe(1); // CB2's rows are its own
    }

    [Fact]
    public void A_full_day_of_minute_points_for_20_agents_stays_under_20_MB()
    {
        // Every minute of 24 h, for 20 agents, the per-agent series a busy agent writes, plus 15 tools' latencies.
        string[] perAgent = [MetricSeries.ToolCalls, MetricSeries.ToolErrors, MetricSeries.Wakes, MetricSeries.WakesStarted,
            MetricSeries.Runs, MetricSeries.TokensIn, MetricSeries.TokensOut, MetricSeries.MessagesWaiting];
        var start = ClientMetrics.MinuteOf(HostHarness.Start);
        for (var minute = 0; minute < 24 * 60; minute++)
        {
            var points = new List<MetricPoint>();
            foreach (var series in perAgent)
            {
                for (var agent = 0; agent < 20; agent++)
                {
                    points.Add(new MetricPoint(series, $"claude-agent-{agent:00}", start + minute, 12, 3456.5, 12.5, 980.25));
                }
            }

            for (var tool = 0; tool < 15; tool++)
            {
                points.Add(new MetricPoint(MetricSeries.Tool($"board_tool_{tool:00}"), MetricSeries.Client, start + minute, 40, 4000, 20, 400));
            }

            _store.AddMetrics("BIM", points, start - 1);
        }

        _store.ReadMetrics("BIM", start, start + 24 * 60).Count.ShouldBe(24 * 60 * (8 * 20 + 15));
        _store.Dispose(); // checkpoints the WAL into the file
        var bytes = Directory.EnumerateFiles(_dir).Sum(f => new FileInfo(f).Length);
        bytes.ShouldBeLessThan(20L * 1024 * 1024, $"{bytes / 1024 / 1024} MB for 24 h");
    }

    [Fact]
    public void A_new_point_reaches_the_live_stream_within_2_seconds()
    {
        // CB-3662: on the test clock. In real time a busy machine alone could make it late (more than 5 s, once, on Windows).
        // The pipeline's only delay is a timer on this clock, so a point held back longer than the promise is still missing here.
        using var metrics = new ClientMetrics(_config, _store, _clock);
        var got = new List<MetricPoint>();
        using var sub = R3.ObservableSubscribeExtensions.Subscribe(metrics.Points, got.Add);
        metrics.Record(MetricSeries.Runs, "claude-web-1", 42);

        _clock.Advance(TimeSpan.FromSeconds(2));

        var point = got.ShouldHaveSingleItem();
        point.Series.ShouldBe(MetricSeries.Runs);
        point.Sum.ShouldBe(42);
    }

    [Fact]
    public void Tool_names_are_read_from_one_call_or_a_batch()
    {
        McpProxy.ToolNames("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"board_inbox"}}"""u8.ToArray()).ShouldBe(["board_inbox"]);
        McpProxy.ToolNames("""[{"method":"tools/call","params":{"name":"task_get"}},{"method":"tools/list"},{"method":"tools/call","params":{"name":"board_done"}}]"""u8.ToArray())
            .ShouldBe(["task_get", "board_done"]);
        McpProxy.ToolNames("not json"u8.ToArray()).ShouldBeEmpty();
    }

    [Fact]
    public void A_board_wait_is_counted_only_in_its_own_series_never_as_tool_latency()
    {
        using var metrics = new ClientMetrics(_config, _store, _clock);
        McpProxy.RecordToolCalls(metrics, "claude-web-1", ["board_wait"], 50_000, failed: false);
        McpProxy.RecordToolCalls(metrics, "claude-web-1", ["board_inbox"], 35, failed: true);
        _clock.Advance(ClientMetrics.FlushEvery);

        var points = metrics.Read(HostHarness.Start, HostHarness.Start.AddMinutes(1));
        points.Single(p => p.Series == MetricSeries.Tool("board_wait")).Sum.ShouldBe(50_000);
        var calls = points.Single(p => p.Series == MetricSeries.ToolCalls);
        calls.Count.ShouldBe(1); // board_inbox only
        calls.Max.ShouldBe(35);
        points.Single(p => p.Series == MetricSeries.ToolErrors).Count.ShouldBe(1);
        points.Single(p => p.Series == MetricSeries.Tool("board_inbox")).Count.ShouldBe(1);
    }

    [Fact]
    public void Tool_calls_record_latency_buckets_and_per_tool_errors_for_p50_p95_and_the_error_rate()
    {
        // CB-418: the minute rows keep no percentiles, so each call also lands in a latency bucket; the Traffic page sums them.
        using var metrics = new ClientMetrics(_config, _store, _clock);
        McpProxy.RecordToolCalls(metrics, "claude-web-1", ["task_get"], 35, failed: false);
        McpProxy.RecordToolCalls(metrics, "claude-web-1", ["task_get"], 300, failed: true);
        _clock.Advance(ClientMetrics.FlushEvery);

        var points = metrics.Read(HostHarness.Start, HostHarness.Start.AddMinutes(1));
        points.Single(p => p.Series == MetricSeries.ToolBucket("task_get", "50")).Count.ShouldBe(1);
        points.Single(p => p.Series == MetricSeries.ToolBucket("task_get", "500")).Count.ShouldBe(1);
        points.Single(p => p.Series == MetricSeries.ToolError("task_get")).Count.ShouldBe(1);
        points.Single(p => p.Series == MetricSeries.ToolCalls).Count.ShouldBe(2);
        MetricSeries.BucketOf(10).ShouldBe("10");
        MetricSeries.BucketOf(10.1).ShouldBe("25");
        MetricSeries.BucketOf(60_000).ShouldBe("inf");
    }

    [Fact]
    public async Task A_run_records_a_wake_its_messages_and_its_duration()
    {
        using var metrics = new ClientMetrics(_config, _store, _clock);
        using var h = new HostHarness(store: _store, metrics: metrics);
        h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", null, 7, 8);
        // The harness has its own clock: the metrics clock decides the minute and the flush.
        await h.RunOnceAsync(0, TimeSpan.FromSeconds(30));
        _clock.Advance(ClientMetrics.FlushEvery);

        var points = metrics.Read(HostHarness.Start, HostHarness.Start.AddMinutes(1));
        points.Single(p => p.Series == MetricSeries.Wakes).Count.ShouldBe(1);
        points.Single(p => p.Series == MetricSeries.WakesStarted).Count.ShouldBe(1);
        points.Single(p => p.Series == MetricSeries.MessagesWaiting).Sum.ShouldBe(2);
        points.Single(p => p.Series == MetricSeries.Runs).Sum.ShouldBe(30);
    }
}
