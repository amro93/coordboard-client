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
}