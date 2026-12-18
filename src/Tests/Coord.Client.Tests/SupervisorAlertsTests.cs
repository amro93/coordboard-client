using Coordboard.Client.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>CB-681 (sop-v2/09 §4, 12 §4): every R1-R10 rule fires on its deliberately staged condition, and is clear
/// without it. The event log's windows and the runbook URL are covered too. CB-710: each test owns its event log with a
/// fake clock, so nothing is shared or reset.</summary>
public sealed class SupervisorAlertsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly FakeTimeProvider Clock = new(Now);
    private static readonly TimeSpan MaxRun = TimeSpan.FromMinutes(60);

    private static SupervisorAlerts.Signals Quiet() => new(
        [], 0, 0, ClaimsLast15Min: 1, [], 0, null, DiskUsedPercent: 10, null, 0, 0, MaxRun);

    private static SupervisorAlerts.Status Of(string id) =>
        SupervisorAlerts.Evaluate(Quiet(), Clock).Single(a => a.Id == id);

    private static SupervisorAlerts.Status Evaluate(SupervisorAlerts.Signals signals, string id) =>
        SupervisorAlerts.Evaluate(signals, Clock).Single(a => a.Id == id);

    private static SupervisorAlerts.Signals With(SupervisorAlerts.Signals s,
        IReadOnlyList<SupervisorAlerts.RunSignal>? runs = null, int? blocked = null, int? queued = null,
        int? claims = null, IReadOnlyList<SupervisorAlerts.PausedProvider>? paused = null, int? auth = null,
        DateTimeOffset? down = null, double? disk = null, DateTimeOffset? secret = null, int? fences = null,
        int? leases = null) =>
        s with
        {
            Runs = runs ?? s.Runs,
            BlockedCards = blocked ?? s.BlockedCards,
            QueuedCards = queued ?? s.QueuedCards,
            ClaimsLast15Min = claims ?? s.ClaimsLast15Min,
            PausedProviders = paused ?? s.PausedProviders,
            AuthFailuresLastDay = auth ?? s.AuthFailuresLastDay,
            BoardUnreachableSince = down ?? s.BoardUnreachableSince,
            DiskUsedPercent = disk ?? s.DiskUsedPercent,
            SecretFoundAt = secret ?? s.SecretFoundAt,
            FenceRejectionsLast15Min = fences ?? s.FenceRejectionsLast15Min,
            LeaseExpirationsLastHour = leases ?? s.LeaseExpirationsLastHour,
        };

    [Fact]
    public void A_quiet_client_has_all_ten_rules_clear()
    {
        var alerts = SupervisorAlerts.Evaluate(Quiet(), Clock);
        alerts.Count.ShouldBe(10);
        alerts.ShouldAllBe(a => !a.Firing);
        alerts.Select(a => a.Rule).ShouldBe(["R1", "R2", "R3", "R4", "R5", "R6", "R7", "R8", "R9", "R10"]);
    }

    [Fact]
    public void R1_zombie_activity_fires_on_a_fence_rejection_and_points_at_runbook_R6()
    {
        var firing = Evaluate(With(Quiet(), fences: 1), "zombie");
        firing.Firing.ShouldBeTrue();
        firing.Severity.ShouldBe(SupervisorAlerts.Warning);
        firing.Runbook.ShouldBe("R6");
        firing.Evidence.ShouldContain("1 fence rejection");

        Evaluate(With(Quiet(), fences: 0), "zombie").Firing.ShouldBeFalse();
    }

    [Fact]
    public void R2_lease_churn_fires_above_three_expirations_an_hour()
    {
        Evaluate(With(Quiet(), leases: 3), "lease-churn").Firing.ShouldBeFalse();
        var firing = Evaluate(With(Quiet(), leases: 4), "lease-churn");
        firing.Firing.ShouldBeTrue();
        firing.Runbook.ShouldBe("R5");
    }

    [Fact]
    public void R3_stuck_task_fires_when_a_run_is_older_than_two_max_run_times()
    {
        var stuck = new SupervisorAlerts.RunSignal("CB-681", "kilo", "client-run", Now.AddHours(-3), Now.AddMinutes(-121));
        var firing = Evaluate(With(Quiet(), runs: [stuck]), "stuck-task");
        firing.Firing.ShouldBeTrue();
        firing.Severity.ShouldBe(SupervisorAlerts.Critical);
        firing.Runbook.ShouldBe("R1");
        firing.Evidence.ShouldContain("CB-681");
        firing.Since.ShouldBe(Now.AddMinutes(-1));

        var alive = stuck with { LastSeenAt = Now.AddMinutes(-119) };
        Evaluate(With(Quiet(), runs: [alive]), "stuck-task").Firing.ShouldBeFalse();
    }

    [Fact]
    public void R4_blocked_pile_up_fires_above_ten()
    {
        Evaluate(With(Quiet(), blocked: 10), "blocked-pile-up").Firing.ShouldBeFalse();
        Evaluate(With(Quiet(), blocked: 11), "blocked-pile-up").Firing.ShouldBeTrue();
    }

    [Fact]
    public void R5_provider_paused_is_information_at_first_and_a_warning_after_thirty_minutes()
    {
        var fresh = new SupervisorAlerts.PausedProvider("kilo", Now.AddMinutes(-5), Now.AddHours(1));
        var freshAlert = Evaluate(With(Quiet(), paused: [fresh]), "provider-paused");
        freshAlert.Firing.ShouldBeTrue();
        freshAlert.Severity.ShouldBe(SupervisorAlerts.Info);
        freshAlert.Since.ShouldBe(fresh.Since);

        var old = fresh with { Since = Now.AddMinutes(-31) };
        Evaluate(With(Quiet(), paused: [old]), "provider-paused").Severity.ShouldBe(SupervisorAlerts.Warning);
        Of("provider-paused").Firing.ShouldBeFalse();
    }

    [Fact]
    public void R6_auth_failure_is_critical()
    {
        var firing = Evaluate(With(Quiet(), auth: 1), "auth-failure");
        firing.Firing.ShouldBeTrue();
        firing.Severity.ShouldBe(SupervisorAlerts.Critical);
        firing.Runbook.ShouldBe("R4");
    }

    [Fact]
    public void R7_board_unreachable_fires_only_after_five_minutes()
    {
        Evaluate(With(Quiet(), down: Now.AddMinutes(-4)), "board-unreachable").Firing.ShouldBeFalse();
        var firing = Evaluate(With(Quiet(), down: Now.AddMinutes(-6)), "board-unreachable");
        firing.Firing.ShouldBeTrue();
        firing.Severity.ShouldBe(SupervisorAlerts.Critical);
        firing.Since.ShouldBe(Now.AddMinutes(-6));
    }

    [Fact]
    public void R8_disk_pressure_fires_above_eighty_percent()
    {
        Evaluate(With(Quiet(), disk: 80), "disk").Firing.ShouldBeFalse();
        Evaluate(With(Quiet(), disk: 80.5), "disk").Firing.ShouldBeTrue();
    }

    [Fact]
    public void R9_a_secret_found_is_critical_for_a_day()
    {
        var firing = Evaluate(With(Quiet(), secret: Now.AddHours(-2)), "secret-found");
        firing.Firing.ShouldBeTrue();
        firing.Severity.ShouldBe(SupervisorAlerts.Critical);
        firing.Runbook.ShouldBe("R9");

        Evaluate(With(Quiet(), secret: Now.AddDays(-2)), "secret-found").Firing.ShouldBeFalse();
    }

    [Fact]
    public void R10_queue_starvation_needs_queued_work_and_no_recent_claim()
    {
        Evaluate(With(Quiet(), queued: 0, claims: 0), "queue-starvation").Firing.ShouldBeFalse();
        Evaluate(With(Quiet(), queued: 2, claims: 1), "queue-starvation").Firing.ShouldBeFalse();
        var firing = Evaluate(With(Quiet(), queued: 2, claims: 0), "queue-starvation");
        firing.Firing.ShouldBeTrue();
        firing.Severity.ShouldBe(SupervisorAlerts.Critical);
        firing.Runbook.ShouldBe("R10");
    }

    [Fact]
    public void The_event_windows_count_only_events_inside_them()
    {
        var clock = new FakeTimeProvider(Now.AddDays(-2));
        var events = new SupervisorAlertEvents(clock);

        void At(DateTimeOffset when) => clock.SetUtcNow(when);

        At(Now.AddHours(-3));
        events.CardBlocked("CB-2");
        At(Now.AddHours(-2));
        events.AuthFailed();
        events.CardBlocked("CB-1");
        At(Now.AddMinutes(-40));
        events.FenceRejected();
        At(Now.AddMinutes(-30));
        events.LeaseExpired();
        At(Now.AddMinutes(-6));
        events.BoardLost();
        At(Now.AddMinutes(-5));
        events.FenceRejected();
        At(Now.AddMinutes(-1));
        events.Claimed();
        events.SecretFound();
        At(Now);

        events.FencesSince(Now.AddMinutes(-15)).ShouldBe(1);
        events.LeasesSince(Now.AddHours(-1)).ShouldBe(1);
        events.ClaimsSince(Now.AddMinutes(-15)).ShouldBe(1);
        events.AuthSince(Now.AddDays(-1)).ShouldBe(1);
        events.BlockedCardsSince(Now.AddDays(-1)).ShouldBe(2);
        events.SecretFoundAt.ShouldBe(Now.AddMinutes(-1));
        events.BoardUnreachableSince.ShouldBe(Now.AddMinutes(-6));

        events.BoardUp();
        events.BoardUnreachableSince.ShouldBeNull();
    }

    [Fact]
    public void The_runbook_link_opens_the_sop_doc_on_the_board_web_app_and_is_null_without_one()
    {
        // CB-681 review: the board's web app, not its API server, and no #fragment (the Markdown renderer makes no heading ids).
        SupervisorAlerts.RunbookUrl(new Uri("https://board.test/")).ShouldBe("https://board.test/knowledge/docs/sop-v2%2F12-sop-operations");
        SupervisorAlerts.RunbookUrl(new Uri("https://board.test/app/")).ShouldBe("https://board.test/app/knowledge/docs/sop-v2%2F12-sop-operations");
        SupervisorAlerts.RunbookUrl(null).ShouldBeNull();
        SupervisorAlerts.RunbookLabel("R7").ShouldBe("sop-v2/12-sop-operations §4 · R7");
    }

    [Fact]
    public void Two_event_logs_do_not_share_their_windows()
    {
        var clock = new FakeTimeProvider(Now);
        var one = new SupervisorAlertEvents(clock);
        var two = new SupervisorAlertEvents(clock);

        one.CardBlocked("CB-1");

        one.BlockedCardsSince(Now.AddDays(-1)).ShouldBe(1);
        two.BlockedCardsSince(Now.AddDays(-1)).ShouldBe(0);
    }
}