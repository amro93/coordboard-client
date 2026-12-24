using System.Globalization;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2624: Claude Code and ACP report the session's cost so far. A run's cost is the increase since the session's last run;
/// before, each run carried the whole session's cost, and sums over runs were up to 40 times too high.
/// </summary>
public sealed class SessionCostTests : IDisposable
{
    private const string Agent = "claude-web-1";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "coord-cost-" + Guid.NewGuid().ToString("N"));

    private AgentStateStore NewStore() => new(Path.Combine(_dir, AgentStateStore.FileName));

    private static string ClaudeResult(decimal total) =>
        "{\"type\":\"result\",\"subtype\":\"success\",\"session_id\":\"s1\",\"total_cost_usd\":" + total.ToString(CultureInfo.InvariantCulture)
        + ",\"usage\":{\"input_tokens\":10,\"output_tokens\":2},\"result\":\"Done\"}";

    private static Task<RunRecord> RunAsync(HostHarness h, decimal total) => h.RunOnceAsync(0, TimeSpan.FromMinutes(2), Agent, ClaudeResult(total));

    [Fact]
    public async Task Claude_codes_running_total_becomes_the_cost_of_each_run_in_the_record_the_note_and_the_report()
    {
        using var h = new HostHarness();
        h.AddAgent();

        var first = await RunAsync(h, 3.05m);
        var second = await RunAsync(h, 3.13m);
        var third = await RunAsync(h, 4.24m);

        first.FreshSession.ShouldBeTrue();
        third.SessionId.ShouldBe(first.SessionId);
        new[] { first.CostUsd, second.CostUsd, third.CostUsd }.ShouldBe([3.05m, 0.08m, 1.11m]);
        second.Summary!.ShouldContain("reported cost (API price): $0.0800");
        await HostHarness.Eventually(() => h.Api.Runs.Count == 3);
        h.Api.Runs.Sum(r => r.Report.CostUsd ?? 0m).ShouldBe(4.24m, "the runs add up to what the session cost");
    }

    [Fact]
    public async Task An_ACP_sessions_running_total_becomes_the_cost_of_each_run()
    {
        Directory.CreateDirectory(_dir);
        var total = 0m;
        using var h = new HostHarness(cfg => cfg.Agents[Agent] = new() { WorkDir = _dir });
        h.Host.AcpClient = new OneSessionClient(() => new CostSession(() => total));
        h.AddAgent(app: "goose");

        var costs = new List<decimal?>();
        foreach (var now in new[] { 0.05m, 0.20m, 0.20m })
        {
            total = now;
            var wake = await h.Host.WakeAsync(Agent, "test");
            wake.Outcome.ShouldBe(WakeOutcome.Started);
            costs.Add((await wake.Run!).CostUsd);
        }

        costs.ShouldBe([0.05m, 0.15m, 0m]);
    }

    [Fact]
    public async Task After_a_restart_the_first_run_gets_only_its_own_part()
    {
        using (var store = NewStore())
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent();
            (await RunAsync(before, 68.64m)).CostUsd.ShouldBe(68.64m);
        }

        using var store2 = NewStore();
        using var after = new HostHarness(store: store2);
        after.AddAgent();
        after.Api.ClaimFactory = _ => FakeServerApi.Batch("new-work", "BIM-1", 9);
        var run = await RunAsync(after, 69.00m);

        run.FreshSession.ShouldBeFalse();
        run.CostUsd.ShouldBe(0.36m);
    }

    [Fact]
    public async Task A_run_that_ends_without_a_figure_is_counted_with_the_next_one()
    {
        using var h = new HostHarness();
        h.AddAgent();
        await RunAsync(h, 1.00m);

        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(2), Agent, """{"type":"system","subtype":"init","session_id":"s1"}""")).CostUsd.ShouldBeNull();
        (await RunAsync(h, 1.50m)).CostUsd.ShouldBe(0.50m);
    }

    [Fact]
    public void A_lower_total_is_the_new_cost_and_never_a_negative_one()
    {
        var session = Guid.NewGuid();
        var (cost, keep) = SessionCost.OfRun(Total(0.40m), Run(session), new SessionCostMark(session, 9.00m), []);

        cost.ShouldBe(0.40m);
        keep.ShouldBe(new SessionCostMark(session, 0.40m));
    }

    [Fact]
    public void A_fresh_session_starts_at_zero_whatever_the_one_before_had_cost()
    {
        var run = Run(Guid.NewGuid(), fresh: true);

        SessionCost.OfRun(Total(0.70m), run, new SessionCostMark(Guid.NewGuid(), 0.50m), []).Cost.ShouldBe(0.70m);
    }

    [Fact]
    public void The_first_run_after_the_update_takes_the_older_clients_last_figure_as_the_total()
    {
        var session = Guid.NewGuid();
        RunRecord[] stored = [Run(Guid.NewGuid(), cost: 500m), Run(session, cost: 159.26m), Run(session, cost: 159.66m), Run(session)];

        SessionCost.OfRun(Total(160.00m), Run(session), null, stored).Cost.ShouldBe(0.34m);
    }

    [Fact]
    public void Without_anything_known_about_the_session_no_cost_is_given_and_the_total_is_kept()
    {
        var session = Guid.NewGuid();
        var (cost, keep) = SessionCost.OfRun(Total(160.00m), Run(session), null, [Run(session)]);

        cost.ShouldBeNull("the whole session's cost is not this run's");
        keep.ShouldBe(new SessionCostMark(session, 160.00m));

        // The session's first run is known and ended without a figure: everything since then is this run's.
        SessionCost.OfRun(Total(0.30m), Run(session), null, [Run(session, fresh: true)]).Cost.ShouldBe(0.30m);
    }

    [Theory]
    [InlineData("kilo")]
    [InlineData("opencode")]
    public void An_app_that_reports_each_step_keeps_the_runs_own_sum(string app)
    {
        var usage = new RunUsage();
        foreach (var cost in new[] { "0.10", "0.25" })
        {
            var line = "{\"type\":\"step_finish\",\"part\":{\"type\":\"step-finish\",\"cost\":" + cost + "}}";
            if (app == "kilo") OutputParsers.ParseKiloJson(line, usage);
            else OutputParsers.ParseOpenCodeJson(line, usage);
        }

        var session = Guid.NewGuid();
        var mark = new SessionCostMark(session, 5m);
        SessionCost.OfRun(usage, Run(session), mark, []).ShouldBe((0.35m, mark));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static RunUsage Total(decimal total)
    {
        var usage = new RunUsage();
        OutputParsers.ParseClaudeStreamJson(ClaudeResult(total), usage);
        return usage;
    }

    private static RunRecord Run(Guid session, bool fresh = false, decimal? cost = null) => new()
    {
        RunId = Guid.NewGuid(), Handle = Agent, SessionId = session, StartedAt = HostHarness.Start, FreshSession = fresh, CostUsd = cost,
    };

    private sealed class OneSessionClient(Func<IAcpSession> open) : IAcpSessionClient
    {
        public Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default,
            IReadOnlyList<AcpMcpServer>? mcpServers = null, Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null,
            string? resumeSessionId = null) => Task.FromResult(new AcpOpenResult(open(), null));

        public Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>An ACP session that reports the total twice in a turn, as agents do.</summary>
    private sealed class CostSession(Func<decimal> total) : IAcpSession
    {
        public event Action<AcpSessionEvent>? TurnEvent;

        public string SessionId => "s1";

        public string? Agent => "goose/1.64.0";

        public bool McpPassed => true;

        public Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null)
        {
            TurnEvent?.Invoke(new AcpTextEvent("done"));
            TurnEvent?.Invoke(new AcpUsageEvent(ContextTokens: 100, CostUsd: total()));
            TurnEvent?.Invoke(new AcpUsageEvent(ContextTokens: 120, CostUsd: total()));
            return Task.FromResult(AcpDelivery.Delivered("end_turn", "goose/1.64.0"));
        }

        public Task CancelAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
