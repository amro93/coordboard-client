using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-767: a provider's used-up quota (the Alibaba token plan that stopped four Kilo agents on 2026-12-04) is a usage
/// limit with its reset, in a headless run and in a Kilo session, and the agent stops until the reset.
/// </summary>
public sealed class ProviderLimitTests
{
    // The message kilo logged on 2026-12-04 07:38:51 UTC, verbatim.
    private const string Alibaba =
        "AI_APICallError: Your token-plan 1-month quota has been exhausted. The quota will reset at 12-24 16:00:00 UTC.";

    private static readonly DateTimeOffset Now = new(2026, 12, 4, 7, 38, 51, TimeSpan.Zero);

    [Theory]
    [InlineData(Alibaba)]
    [InlineData("Claude AI usage limit reached|1796385600")]
    [InlineData("You've hit your limit · resets 3pm (Europe/Berlin)")]
    [InlineData("Your credit balance is too low to access the Anthropic API")]
    [InlineData("429 RESOURCE_EXHAUSTED: Quota exceeded for quota metric 'Generate Content API requests per day'")]
    [InlineData("insufficient balance: top up your account")]
    public void Provider_quota_and_credit_messages_are_usage_limits(string text) =>
        ProviderLimits.IsUsageLimit(text).ShouldBeTrue();

    [Theory]
    [InlineData("rate limit reached, retry in 20s")]
    [InlineData("Connection reset by server")]
    [InlineData("Range of input length should be [1, 1048576]")]
    [InlineData("")]
    public void Transient_and_other_errors_are_not(string text) =>
        ProviderLimits.IsUsageLimit(text).ShouldBeFalse();

    [Fact]
    public void The_reset_and_window_come_from_the_message()
    {
        ProviderLimits.ResetAt(Alibaba, Now).ShouldBe(new DateTimeOffset(2026, 12, 24, 16, 0, 0, TimeSpan.Zero));
        ProviderLimits.Window(Alibaba).ShouldBe("quota");
        // A month-day already past this year is next year's.
        ProviderLimits.ResetAt("quota will reset at 01-02 00:00 UTC", Now).ShouldBe(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));
        ProviderLimits.ResetAt("Claude AI usage limit reached|1796385600", Now).ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1796385600));
        ProviderLimits.ResetAt("Quota exceeded, try again in 3 days", Now).ShouldBe(Now.AddDays(3));
        ProviderLimits.ResetAt("usage limit, resets 2026-12-04T12:00:00Z", Now).ShouldBe(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        ProviderLimits.ResetAt("You've hit your limit", Now).ShouldBeNull();
        ProviderLimits.Window("weekly limit reached").ShouldBe("weekly");
        ProviderLimits.Window("You've hit your limit · resets 3pm").ShouldBe("5h");
    }

    [Fact]
    public void A_429_that_says_the_quota_is_used_up_is_a_usage_limit_not_a_two_minute_rate_limit()
    {
        var facts = new TurnFacts(Looped: false, ToolCalls: 0, HeadBefore: null, HeadAfter: null, ExitCode: 1, TimedOut: false,
            ErrorTail: "429 Too Many Requests: " + Alibaba);
        var classified = ErrorClassifier.Classify(facts, new RunUsage(), Now);
        classified.Kind.ShouldBe(RunErrorKind.UsageLimit);
        classified.RetryAt.ShouldBe(new DateTimeOffset(2026, 12, 24, 16, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_headless_runs_output_line_records_the_quota_reset()
    {
        var usage = new RunUsage();
        OutputParsers.DetectLimit(Alibaba, usage, Now);
        usage.LimitHit.ShouldBeTrue();
        usage.LimitWindow.ShouldBe("quota");
        usage.LimitUntil.ShouldBe(new DateTimeOffset(2026, 12, 24, 16, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task A_kilo_session_limit_limits_the_agent_hands_the_card_back_with_a_wip_note_and_trips_the_breaker()
    {
        const string handle = "kilo-dev";
        using var h = new HostHarness(c => c.Agents[handle] = new AgentLocalConfig { App = "kilo" });
        h.AddAgent(handle, app: "kilo");
        var until = new DateTimeOffset(2026, 12, 24, 16, 0, 0, TimeSpan.Zero);
        var repo = NewRepo();
        try
        {
            await h.Host.ReportSessionLimitAsync(handle, repo, "CB-759", Alibaba, until, CancellationToken.None);

            h.Host.Find(handle)!.LimitUntil.ShouldBe(until);
            var (who, report) = h.Api.Limits.ShouldHaveSingleItem();
            who.ShouldBe(handle);
            report.Until.ShouldBe(until);
            report.Window.ShouldBe("quota");
            report.Note.ShouldNotBeNull();
            report.Note.ShouldContain("CB-759");
            report.Note.ShouldContain("quota has been exhausted");
            report.Note.ShouldContain("WIP: branch ");
            report.Note.ShouldContain("1 uncommitted file(s): wip.txt");
            var trip = h.Api.BreakerTrips.ShouldHaveSingleItem();
            (trip.Provider, trip.Kind, trip.PausedUntil).ShouldBe(("kilo-code", "usage_limit", until));

            // No pushes until the reset: a wake is refused at the limit.
            (await h.Host.WakeAsync(handle, "push")).Outcome.ShouldBe(WakeOutcome.AtLimit);
        }
        finally
        {
            DeleteRepo(repo);
        }
    }

    private static string NewRepo()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb767-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-q");
        Git(dir, "-c", "user.email=t@t", "-c", "user.name=t", "commit", "-q", "--allow-empty", "-m", "CB-759: start");
        File.WriteAllText(Path.Combine(dir, "wip.txt"), "half done");
        return dir;
    }

    private static void Git(string dir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(dir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit();
    }

    private static void DeleteRepo(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
