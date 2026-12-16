using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coord.Client.Tests;

/// <summary>CB-680 (sop-v2/09 §1-2): the supervisor meters, the machine gauges and the attempt's traceparent.
/// CB-710: each test owns its meter instance, so no static state is shared or reset.</summary>
public sealed class SupervisorMetricsTests
{
    private static RunContext Context(bool supervised, string? traceParent) =>
        new("kilo-dev", "CB-680", "x/y", Guid.NewGuid(), true, "do work", @"D:\repo", "tok", "http://127.0.0.1:7788/mcp",
            IsSupervised: supervised, TraceParent: traceParent);

    private static SupervisorMetrics NewMetrics() =>
        new(new SupervisorAlertEvents(TimeProvider.System));

    [Fact]
    public void A_supervised_child_gets_a_w3c_traceparent()
    {
        var traceParent = SupervisorMetrics.NewTraceParent();
        var spec = new TemplateAdapter("kilo-code", DefaultAdapters.All["kilo-code"]).Build(Context(true, traceParent));

        spec.Env["TRACEPARENT"].ShouldBe(traceParent);
        spec.Env["TRACEPARENT"].ShouldMatch("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$");
    }

    [Fact]
    public void An_assist_run_gets_no_traceparent()
    {
        var spec = new TemplateAdapter("kilo-code", DefaultAdapters.All["kilo-code"])
            .Build(Context(false, SupervisorMetrics.NewTraceParent()));

        spec.Env.ContainsKey("TRACEPARENT").ShouldBeFalse();
    }

    [Fact]
    public void A_supervised_claim_and_a_fence_rejection_move_their_meters()
    {
        const string project = "CB-680-claims";
        var metrics = NewMetrics();
        var trace = metrics.BeginAttempt(project, "CB-680", 3);
        trace.TraceParent.ShouldMatch("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$");
        trace.Dispose();

        metrics.Claimed(project, "kilo-code", supervised: true);
        metrics.FenceRejected(project, "check");

        var claims = metrics.Samples().Where(s => s.Project == project && s.Name == "task_claims_total").Sum(s => s.Count);
        var fences = metrics.Samples().Where(s => s.Project == project && s.Name == "fence_rejections_total").Sum(s => s.Count);
        claims.ShouldBe(1);
        fences.ShouldBe(1);
    }

    [Fact]
    public void An_ended_run_records_its_seconds_and_outcome()
    {
        const string project = "CB-680-runs";
        var metrics = NewMetrics();
        metrics.RunEnded(project, "kilo-code", "ok", 12.5, 100, 50, 0.25m);

        var seconds = metrics.Samples().Where(s => s.Project == project && s.Name == "agent_run_seconds_sum").Sum(s => s.Sum);
        var count = metrics.Samples().Where(s => s.Project == project && s.Name == "agent_run_seconds_count").Sum(s => s.Count);
        var tokens = metrics.Samples().Where(s => s.Project == project && s.Name == "agent_tokens_total").Sum(s => s.Sum);
        seconds.ShouldBe(12.5);
        count.ShouldBe(1);
        tokens.ShouldBe(150);
    }

    [Fact]
    public void Machine_gauges_are_reported_once_per_machine()
    {
        var metrics = NewMetrics();
        metrics.SlotsInUse("kilo-code", 2);
        metrics.ProviderPaused("kilo-code", true);
        metrics.WorktreesOnDisk(4, 1024);

        var gauges = metrics.GaugeSamples();
        gauges.Single(g => g.Name == "provider_slots_in_use" && g.Label == "kilo-code").Value.ShouldBe(2);
        gauges.Single(g => g.Name == "provider_paused" && g.Label == "kilo-code").Value.ShouldBe(1);
        gauges.Single(g => g.Name == "worktrees_on_disk").Value.ShouldBe(4);
        gauges.Single(g => g.Name == "worktree_disk_bytes").Value.ShouldBe(1024);
    }
}