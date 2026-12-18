using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-369 (D13, D17 v2): doctor --fix changes only what the client owns (its attached runs, its loop counters, its own
/// re-sync), verifies each fix, never retries a fix that failed twice, and runs at most one fix per agent per minute.
/// </summary>
public sealed class DoctorFixTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    /// <summary>The real checks over the harness's agent host and a fixed process list (what DoctorService does).</summary>
    private static Func<CancellationToken, Task<DoctorReport>> RealDoctor(HostHarness h, params ProcessInfo[] processes) => _ =>
    {
        var c = new DoctorContext(h.Clock.GetUtcNow(), h.Config.Current, null,
            [.. h.Host.Agents.Select(a => a.Handle)], [.. h.Host.Agents], h.Host.AttachedRuns(), DeviceStatuses.Approved, "live",
            new SystemSnapshot(processes, new Dictionary<int, IReadOnlyList<int>>()), cmd => cmd, _ => null);
        return Task.FromResult(new DoctorReport(c.Now, processes.Length, [.. DoctorChecks.All.SelectMany(check => check.Run(c))]));
    };

    [Fact]
    public async Task Fix_never_ends_a_process_outside_the_job_object_even_when_a_check_flags_it()
    {
        using var h = new HostHarness();
        h.AddAgent("kilo-dev");
        h.Host.IsOwnerAlive = (_, _) => true;
        var (_, _, runId) = await h.Host.AttachAsync("kilo-dev", 4242);
        var attachedAt = h.Host.Runs("kilo-dev").Single(r => r.RunId == runId).StartedAt;
        h.Host.IsOwnerAlive = (_, _) => false; // the run wrapper 4242 is gone
        var killed = new List<int>();
        h.Host.KillTree = killed.Add;
        var processes = new[]
        {
            new ProcessInfo(1, 0, "System", null),
            // What the gone wrapper started (the 30 s sweep would end it) and an orphaned bridge of another wrapper: both are
            // read from the process list, not the client's own job object.
            new ProcessInfo(5001, 4242, "python.exe", "python -I bridge.py 7806", attachedAt.AddSeconds(1)),
            new ProcessInfo(9, 777, "python.exe", "python -I bridge.py 7807", attachedAt.AddMinutes(-5)),
        };
        var fixer = new DoctorFixer(RealDoctor(h, processes), [new LostRunFix(h.Host), new LoopStoppedFix(h.Loops)], h.Clock) { VerifyDelay = TimeSpan.Zero };

        var report = await fixer.FixAsync();

        killed.ShouldBeEmpty();
        report.Results.ShouldContain(r => r.Id == $"lost-run:{runId}" && r.Outcome == FixOutcomes.Fixed);
        h.Host.AttachedRuns().ShouldBeEmpty(); // released: the agent can attach again
        report.Results.Where(r => r.Check == "orphaned-bridge").ShouldAllBe(r => r.Outcome == FixOutcomes.NotAuto && r.Detail.StartsWith(FixKinds.Confirm, StringComparison.Ordinal));
        report.Results.Count(r => r.Check == "orphaned-bridge").ShouldBe(2);
        report.After.Findings.ShouldNotContain(f => f.Check == "lost-run");
    }

    [Fact]
    public async Task A_stopped_loop_is_reset_for_the_run_and_verified()
    {
        using var h = new HostHarness();
        h.AddAgent("cb-monitor");
        h.Host.IsOwnerAlive = (_, _) => true;
        var (_, _, runId) = await h.Host.AttachAsync("cb-monitor", 4243);
        using var args = JsonDocument.Parse("""{"key":"CB-1"}""");
        for (var i = 0; i < LoopDetector.Threshold; i++) h.Loops.Observe(runId, "task_update", args.RootElement);
        h.Loops.IsLooping(runId).ShouldBeTrue();
        var fixer = new DoctorFixer(RealDoctor(h, new ProcessInfo(1, 0, "System", null), new ProcessInfo(4243, 1, "kilo.exe", "kilo")),
            [new LostRunFix(h.Host), new LoopStoppedFix(h.Loops)], h.Clock) { VerifyDelay = TimeSpan.Zero };

        var report = await fixer.FixAsync();

        report.Results.ShouldContain(r => r.Id == $"loop-stopped:{runId}" && r.Outcome == FixOutcomes.Fixed);
        h.Loops.IsLooping(runId).ShouldBeFalse();
        h.Host.AttachedRuns().Count.ShouldBe(1); // the session itself is untouched
    }

    private sealed class CountingFix(string check, bool clears, List<string> open) : IDoctorFix
    {
        public int Calls { get; private set; }

        public string Check => check;

        public Task<bool> ApplyAsync(DoctorFinding finding, CancellationToken ct)
        {
            Calls++;
            if (clears) open.Remove(finding.Id);
            return Task.FromResult(true);
        }
    }

    private static DoctorFinding F(string id, string check, string? agent, string kind = FixKinds.Auto) =>
        new(id, check, agent, Severities.Medium, id, "evidence", "the fix", kind);

    private static Func<CancellationToken, Task<DoctorReport>> Fake(List<DoctorFinding> all, List<string> open) => _ =>
        Task.FromResult(new DoctorReport(Now, 1, [.. all.Where(f => open.Contains(f.Id))]));

    [Fact]
    public async Task A_fix_that_fails_twice_is_reported_and_never_retried_while_the_finding_lasts()
    {
        var clock = new FakeTimeProvider(Now);
        var all = new List<DoctorFinding> { F("lost-run:a", "lost-run", "kilo-dev") };
        var open = new List<string> { "lost-run:a" };
        var fix = new CountingFix("lost-run", clears: false, open);
        var fixer = new DoctorFixer(Fake(all, open), [fix], clock) { VerifyDelay = TimeSpan.Zero };

        (await fixer.FixAsync()).Results.Single().Outcome.ShouldBe(FixOutcomes.Failed);
        clock.Advance(TimeSpan.FromMinutes(2));
        (await fixer.FixAsync()).Results.Single().Outcome.ShouldBe(FixOutcomes.GivenUp);
        clock.Advance(TimeSpan.FromMinutes(2));
        var third = (await fixer.FixAsync()).Results.Single();
        third.Outcome.ShouldBe(FixOutcomes.GivenUp);
        third.Detail.ShouldContain("not retried");
        fix.Calls.ShouldBe(2);

        // Once the finding has gone, a later one with the same id may be fixed again.
        open.Clear();
        await fixer.FixAsync();
        open.Add("lost-run:a");
        clock.Advance(TimeSpan.FromMinutes(2));
        await fixer.FixAsync();
        fix.Calls.ShouldBe(3);
    }

    [Fact]
    public async Task At_most_one_fix_per_agent_per_minute()
    {
        var clock = new FakeTimeProvider(Now);
        var all = new List<DoctorFinding> { F("lost-run:a", "lost-run", "kilo-dev"), F("loop-stopped:b", "loop-stopped", "kilo-dev"), F("lost-run:c", "lost-run", "cb-monitor") };
        var open = all.Select(f => f.Id).ToList();
        var lost = new CountingFix("lost-run", clears: true, open);
        var loop = new CountingFix("loop-stopped", clears: true, open);
        var fixer = new DoctorFixer(Fake(all, open), [lost, loop], clock) { VerifyDelay = TimeSpan.Zero };

        var first = await fixer.FixAsync();

        first.Results.Single(r => r.Id == "lost-run:a").Outcome.ShouldBe(FixOutcomes.Fixed);
        first.Results.Single(r => r.Id == "loop-stopped:b").Outcome.ShouldBe(FixOutcomes.Waiting);
        first.Results.Single(r => r.Id == "lost-run:c").Outcome.ShouldBe(FixOutcomes.Fixed); // another agent
        clock.Advance(TimeSpan.FromSeconds(61));
        (await fixer.FixAsync()).Results.Single(r => r.Id == "loop-stopped:b").Outcome.ShouldBe(FixOutcomes.Fixed);
        loop.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Manual_and_confirm_findings_and_auto_ones_without_a_fix_are_left_alone()
    {
        var all = new List<DoctorFinding>
        {
            F("orphaned-bridge:9", "orphaned-bridge", null, FixKinds.Confirm),
            F("two-launchers:kilo-dev", "two-launchers", "kilo-dev", FixKinds.Manual),
            F("connection:push", "connection", null),
        };
        var open = all.Select(f => f.Id).ToList();
        var bridge = new CountingFix("orphaned-bridge", clears: true, open);
        var launchers = new CountingFix("two-launchers", clears: true, open);
        var fixer = new DoctorFixer(Fake(all, open), [bridge, launchers], new FakeTimeProvider(Now)) { VerifyDelay = TimeSpan.Zero };

        var report = await fixer.FixAsync();

        report.Results.Single(r => r.Id == "orphaned-bridge:9").Outcome.ShouldBe(FixOutcomes.NotAuto);
        report.Results.Single(r => r.Id == "two-launchers:kilo-dev").Outcome.ShouldBe(FixOutcomes.NotAuto);
        report.Results.Single(r => r.Id == "connection:push").Outcome.ShouldBe(FixOutcomes.NoFix);
        (bridge.Calls + launchers.Calls).ShouldBe(0);
        report.After.Findings.Count.ShouldBe(3);
    }

    [Fact]
    public void Findings_inferred_from_the_process_list_are_never_auto()
    {
        using var h = new HostHarness();
        var c = new DoctorContext(Now, h.Config.Current, null, [], [], [], DeviceStatuses.Approved, "live",
            new SystemSnapshot([new ProcessInfo(9, 777, "python.exe", "python -I bridge.py 7806"), new ProcessInfo(10, 778, "python.exe", "python -I bridge.py 7806")],
                new Dictionary<int, IReadOnlyList<int>>()), cmd => cmd, _ => null);

        var bridges = DoctorChecks.OrphanedBridge(c).ToList();

        bridges.Count.ShouldBe(3); // two orphans and the shared port
        bridges.ShouldAllBe(f => f.FixKind == FixKinds.Confirm);
    }

    private sealed class FixedProbe(params ProcessInfo[] processes) : ISystemProbe
    {
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemSnapshot(processes, new Dictionary<int, IReadOnlyList<int>>()));
    }

    [Fact]
    public async Task The_local_api_runs_the_fixes_and_answers_what_it_did()
    {
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = new InMemoryCredentialStore(),
            ServerApi = new FakeServerApi(),
            Clock = new FakeTimeProvider(Now),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
            SystemProbe = new FixedProbe(new ProcessInfo(1, 0, "System", null), new ProcessInfo(9, 777, "python.exe", "python -I bridge.py 7806")),
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/local/doctor/fix");
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");

        using var res = await client.SendAsync(req);

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        var results = body.GetProperty("results").EnumerateArray().ToList();
        results.ShouldContain(r => r.GetProperty("id").GetString() == "orphaned-bridge:9" && r.GetProperty("outcome").GetString() == FixOutcomes.NotAuto);
        body.GetProperty("after").GetProperty("findings").GetArrayLength().ShouldBeGreaterThan(0);
    }

    [Fact]
    public void The_cli_prints_what_fix_did()
    {
        var json = """{"at":"2026-12-01T18:00:00+00:00","results":[{"id":"lost-run:a","check":"lost-run","agent":"kilo-dev","outcome":"fixed","detail":"fixed and verified: the check no longer reports it"},{"id":"orphaned-bridge:9","check":"orphaned-bridge","agent":null,"outcome":"not-auto","detail":"confirm: End the orphaned bridge"}],"after":{"at":"2026-12-01T18:00:00+00:00","processes":3,"findings":[]}}""";

        var text = DoctorCommand.FormatFix(json);

        text.ShouldContain("doctor --fix: 2 finding(s) looked at");
        text.ShouldContain("fixed     lost-run:a: fixed and verified");
        text.ShouldContain("not-auto  orphaned-bridge:9: confirm: End the orphaned bridge");
    }
}
