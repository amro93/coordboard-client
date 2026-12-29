using System.Text.Json;
using Coordboard.Client.Proxy;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-365: a hand-attached session lives for hours. Checking the inbox every few minutes is the board loop working, not a
/// loop: 2026-11-28 antigravity-dev and cb-monitor were stopped for good after their fifth board_inbox of the session.
/// </summary>
public sealed class LoopWindowTests
{
    private static readonly JsonElement NoArgs = JsonDocument.Parse("{}").RootElement;
    private static readonly JsonElement Update = JsonDocument.Parse("""{"key":"CB-1","note":"x"}""").RootElement;

    [Fact]
    public void Inbox_checks_minutes_apart_over_hours_are_never_a_loop()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var loops = new LoopDetector(clock);
        var run = Guid.NewGuid();
        var fired = new List<string>();
        using var _ = loops.Register(run, fired.Add);

        for (var i = 0; i < 60; i++) // five hours, every five minutes
        {
            loops.Observe(run, "board_inbox", NoArgs).ShouldBeFalse();
            loops.Observe(run, "task_claim", NoArgs).ShouldBeFalse();
            clock.Advance(TimeSpan.FromMinutes(5));
        }

        fired.ShouldBeEmpty();
        loops.IsLooping(run).ShouldBeFalse();
    }

    [Fact]
    public void Polling_a_job_every_ten_seconds_is_not_a_loop()
    {
        // CB-406: a long call that went on as a job is polled with job_status (the same arguments each time).
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var loops = new LoopDetector(clock);
        var run = Guid.NewGuid();
        using var _ = loops.Register(run, _ => { });
        var job = JsonDocument.Parse("""{"job_id":"job_1"}""").RootElement;

        for (var i = 0; i < 30; i++) // five minutes
        {
            loops.Observe(run, "job_status", job).ShouldBeFalse();
            clock.Advance(TimeSpan.FromSeconds(10));
        }

        LoopDetector.NotCounted.ShouldContain("job_status");
    }

    [Fact]
    public void A_tight_loop_is_still_caught_with_the_threshold_of_its_kind()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var loops = new LoopDetector(clock);
        var run = Guid.NewGuid();

        for (var i = 1; i < LoopDetector.Threshold; i++)
        {
            loops.Observe(run, "task_update", Update).ShouldBeFalse();
        }

        loops.Observe(run, "task_update", Update).ShouldBeTrue(); // 5 identical writes within seconds

        for (var i = 1; i < LoopDetector.ReadThreshold; i++)
        {
            loops.Observe(run, "board_inbox", NoArgs);
        }

        loops.Observe(run, "board_inbox", NoArgs).ShouldBeTrue(); // 12 identical reads within seconds
    }

    [Fact]
    public void CB3995_a_call_without_an_answer_is_taken_back_by_its_own_time()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var loops = new LoopDetector(clock);
        var run = Guid.NewGuid();
        loops.Observe(run, "task_update", Update, out var lost).ShouldBeFalse();
        clock.Advance(LoopDetector.Window + TimeSpan.FromSeconds(1)); // it waited past the window before it was given up
        for (var i = 1; i < LoopDetector.Threshold; i++)
        {
            loops.Observe(run, "task_update", Update).ShouldBeFalse();
        }

        loops.TakeBack(run, lost.ShouldNotBeNull());

        loops.Observe(run, "task_update", Update).ShouldBeTrue(); // the four answered calls after it kept their count
        loops.Observe(run, "board_wait", NoArgs, out var none);
        none.ShouldBeNull();
        loops.TakeBack(Guid.NewGuid(), lost); // a run that ended meanwhile
        loops.RunsKept.ShouldBe(1);
    }

    [Fact]
    public void A_loop_clears_once_the_window_is_quiet_and_the_run_can_go_on()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var loops = new LoopDetector(clock);
        var run = Guid.NewGuid();
        var fired = new List<string>();
        using var _ = loops.Register(run, fired.Add);
        for (var i = 0; i < LoopDetector.Threshold; i++)
        {
            loops.Observe(run, "task_update", Update);
        }

        loops.IsLooping(run).ShouldBeTrue();
        fired.ShouldBe(["task_update"]);

        clock.Advance(LoopDetector.Window + TimeSpan.FromSeconds(1));

        loops.IsLooping(run).ShouldBeFalse();
        loops.Observe(run, "task_update", Update).ShouldBeFalse(); // the agent changed course and calls again later
    }

    [Fact]
    public void The_last_board_call_of_a_run_is_kept_for_the_doctor_and_forgotten_with_the_run()
    {
        // CB-397: the doctor says how long an attached session has been idle; board_wait counts as a call too.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var loops = new LoopDetector(clock);
        var run = Guid.NewGuid();
        var reg = loops.Register(run, _ => { });
        loops.LastCallAt(run).ShouldBeNull();

        loops.Observe(run, "board_inbox", null);
        var first = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromMinutes(3));
        loops.Observe(run, "board_wait", null);
        loops.LastCallAt(run).ShouldBe(first.AddMinutes(3));

        reg.Dispose();
        loops.LastCallAt(run).ShouldBeNull();
    }
}
