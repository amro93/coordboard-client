using Coordboard.Client.Agents;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-85: a report that fails is retried in the background until the board accepts it.</summary>
public sealed class ReportRetryTests
{
    [Fact]
    public async Task A_run_report_fails_once_then_is_retried_without_a_restart()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.RunReportFailure = (_, n) => n == 1 ? new HttpRequestException("the API is restarting") : null;

        var run = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        await HostHarness.Eventually(() => h.Api.Runs.Count == 1);
        run.Reported.ShouldBeTrue();
        h.Api.Runs.Single().Handle.ShouldBe("claude-web-1");
    }

    [Fact]
    public async Task A_limit_report_fails_once_then_is_retried_without_a_restart()
    {
        using var h = new HostHarness(cfg => cfg.Adapters["fake"].Parser = "text");
        h.AddAgent("kilo-dev");
        h.Api.LimitReportFailure = (_, n) => n == 1 ? new HttpRequestException("the API is restarting") : null;

        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), "kilo-dev", "Error: usage limit reached, try again in 2 hours");

        await HostHarness.Eventually(() => h.Api.Limits.Count == 1);
        h.Api.Limits.Single().Handle.ShouldBe("kilo-dev");
    }

    // CB-3130: a board that does not answer in time ends the call with a TaskCanceledException, like a stop would.
    private static TaskCanceledException TimedOut() => new("The request was canceled due to the configured HttpClient.Timeout of 60 seconds elapsing.");

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a run started by hand
    public async Task CB3130_a_run_report_that_times_out_is_sent_again_once_and_the_waiting_wake_starts(bool attached)
    {
        const string agent = "claude-web-1";
        using var h = new HostHarness();
        h.AddAgent();
        var calls = 0;
        h.Api.RunReportFailure = (_, n) =>
        {
            Volatile.Write(ref calls, n);
            return n == 1 ? TimedOut() : null;
        };

        Func<Task> end;
        if (attached)
        {
            var (_, _, runId) = await h.Host.AttachAsync(agent);
            end = () => h.Host.DetachAsync(runId, 0);
        }
        else
        {
            var (wake, process) = await h.StartRunAsync();
            end = () =>
            {
                process.ExitWith(0);
                return wake.Run!;
            };
        }

        var before = h.Runner.Started.Count;
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-during", "BIM-1", 9);
        (await h.Host.WakeAsync(agent, "push")).Outcome.ShouldBe(WakeOutcome.Queued);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await end();

        await HostHarness.Eventually(() => h.Runner.Started.Count == before + 1);
        h.Runner.Last.Spec.StdIn!.ShouldContain("#9");
        await HostHarness.Eventually(() => h.Host.Find(agent)!.Runs[0].Reported);

        // Accepted once, and not sent again after that (the new run still goes on, so it has no report).
        await Task.Delay(1500);
        Volatile.Read(ref calls).ShouldBe(2);
        lock (h.Api.Runs) h.Api.Runs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CB3130_a_limit_report_that_times_out_in_the_retry_loop_is_sent_on_the_next_retry()
    {
        using var h = new HostHarness(cfg => cfg.Adapters["fake"].Parser = "text");
        h.AddAgent("kilo-dev");
        h.Api.LimitReportFailure = (_, n) => n switch
        {
            1 => new HttpRequestException("the API is restarting"),
            2 => TimedOut(),
            _ => null,
        };

        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), "kilo-dev", "Error: usage limit reached, try again in 2 hours");

        await HostHarness.Eventually(() => h.Api.Limits.Count == 1);
    }

    [Fact]
    public async Task CB3130_a_run_report_that_times_out_does_not_hold_back_the_limit_report()
    {
        using var h = new HostHarness(cfg => cfg.Adapters["fake"].Parser = "text");
        h.AddAgent("kilo-dev");
        h.Api.RunReportFailure = (_, n) => n == 1 ? TimedOut() : null;

        await h.RunOnceAsync(1, TimeSpan.FromSeconds(5), "kilo-dev", "Error: usage limit reached, try again in 2 hours");

        h.Api.Limits.Count.ShouldBe(1);
        await HostHarness.Eventually(() => h.Api.Runs.Count == 1);
    }
}