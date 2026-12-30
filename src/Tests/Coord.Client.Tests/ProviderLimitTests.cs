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

    // CB-3822: what Claude Code answered on 28 Dec 2026 at 20:41 UTC, when the weekly limit was reached.
    private const string ClaudeRefused =
        """{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1798524000,"rateLimitType":"seven_day","overageStatus":"rejected","overageDisabledReason":"out_of_credits","isUsingOverage":false}}""";

    private const string ClaudeWords = "You've hit your weekly limit · resets 9am (Asia/Riyadh) · out of usage credits";

    private static readonly DateTimeOffset Evening = new(2026, 12, 28, 20, 41, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset Morning = new(2026, 12, 29, 6, 0, 0, TimeSpan.Zero);

    private static RunUsage ClaudeRun(params string[] lines)
    {
        var usage = new RunUsage();
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);
        foreach (var line in lines) adapter.ParseLine(line, usage, Evening);
        return usage;
    }

    private static string ClaudeResult(string words, string more = "") =>
        "{\"type\":\"result\",\"is_error\":true,\"result\":\"" + words + "\"" + more + "}";

    [Fact]
    public void A_claude_run_is_limited_until_the_reset_of_the_window_that_refused()
    {
        var usage = ClaudeRun(ClaudeRefused, ClaudeResult(ClaudeWords));
        (usage.LimitHit, usage.LimitUntil, usage.LimitWindow).ShouldBe((true, Morning, "weekly"));

        // The window's own reset, not that of another one, and not a date that stands elsewhere in the answer.
        var both = ClaudeRefused.Replace("\"isUsingOverage\":false", "\"unifiedWindows\":{\"five_hour\":{\"resetsAt\":1798500000},\"seven_day\":{\"resetsAt\":1798524000}}", StringComparison.Ordinal);
        ClaudeRun(both, ClaudeResult("You've hit your weekly limit", ",\"other\":\"2027-01-19T01:32:01Z\"")).LimitUntil.ShouldBe(Morning);
    }

    [Fact]
    public void Without_that_answer_the_words_are_read_and_a_date_beside_them_is_not()
    {
        ProviderLimits.ResetAt(ClaudeWords, Evening).ShouldBe(Morning);
        ProviderLimits.ResetAt("You've hit your weekly limit · resets Dec 29, 9:30am (Asia/Riyadh)", Evening).ShouldBe(Morning.AddMinutes(30));
        ProviderLimits.ResetAt("You've hit your limit · resets 9pm (UTC)", Evening).ShouldBe(new DateTimeOffset(2026, 12, 28, 21, 0, 0, TimeSpan.Zero));
        ProviderLimits.ResetAt("You've hit your limit · resets 12am (UTC)", Evening).ShouldBe(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        ClaudeRun(ClaudeResult("You've hit your weekly limit", ",\"other\":\"2026-12-30T01:32:01Z\"")).LimitUntil.ShouldBe(Evening.AddHours(1));
    }

    [Fact]
    public void A_reset_further_away_than_the_window_is_not_believed()
    {
        ClaudeRun(ClaudeRefused.Replace("1798524000", "1800322321", StringComparison.Ordinal), ClaudeResult(ClaudeWords)).LimitUntil.ShouldBe(Evening.AddHours(1));
        ProviderLimits.ResetAt("weekly limit reached, resets 2027-01-19T01:32:01Z", Evening).ShouldBeNull();
        ProviderLimits.ResetAt("session limit reached, resets 2026-12-29T06:00:00Z", Evening).ShouldBeNull();
        ProviderLimits.ResetAt("monthly quota exhausted, resets 2027-01-19T01:32:01Z", Evening).ShouldNotBeNull();
        // A limit that names no window and lasts longer than 5 hours is reported as a weekly one.
        ProviderLimits.Window("usage limit reached", Morning, Evening).ShouldBe("weekly");
        ProviderLimits.Window("You've hit your session limit · out of usage credits").ShouldBe("5h");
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

    /// <summary>CB-2893: a refusal that names no time rests as long wherever it is read.</summary>
    [Fact]
    public void Without_a_time_in_the_message_every_reader_takes_the_same_rest()
    {
        const string limit = "You've hit your limit";
        ClassifiedError Ended(string error) => ErrorClassifier.Classify(
            new TurnFacts(Looped: false, ToolCalls: 0, HeadBefore: null, HeadAfter: null, ExitCode: 1, TimedOut: false, ErrorTail: error), new RunUsage(), Now);
        var usage = new RunUsage();
        OutputParsers.DetectLimit(limit, usage, Now);

        usage.LimitUntil.ShouldBe(Now.AddHours(1));
        AttachedLimitWatcher.TextLine(limit, [], Now)!.Until.ShouldBe(Now.AddHours(1));
        Ended(limit).ShouldBe(new ClassifiedError(RunErrorKind.UsageLimit, Now.AddHours(1), "usage_limit"));
        Ended("429 Too Many Requests").ShouldBe(new ClassifiedError(RunErrorKind.RateLimited, Now.AddMinutes(2), "rate_limited"));
        Ended("401 Unauthorized").ShouldBe(new ClassifiedError(RunErrorKind.Auth, Now.AddHours(24), "auth"));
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
