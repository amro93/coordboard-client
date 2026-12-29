using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-794: an attached Claude Code or Antigravity session that hits the provider's usage limit is limited by the client
/// within one pass, like a Kilo session (CB-767): limit until the reset, the card back with a WIP note, the breaker tripped.
/// </summary>
public sealed class AttachedLimitWatcherTests : IDisposable
{
    private static readonly DateTimeOffset Now = HostHarness.Start;

    // The shape Claude Code writes (2.x transcript): an assistant entry marked isApiErrorMessage, with the rejected quota.
    private const string ClaudeLimit =
        """{"parentUuid":"a","isSidechain":false,"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"You've hit your session limit · resets 4:20pm (Asia/Riyadh)"}]},"isApiErrorMessage":true,"error":"rate_limit","apiErrorStatus":429,"quotaLimits":{"status":"rejected","resetsAt":1795698000,"rateLimitType":"five_hour","overageStatus":"rejected"},"sessionId":"s","timestamp":"2026-11-26T08:00:00.000Z"}""";

    private const string ClaudeWeekly =
        """{"type":"assistant","message":{"content":[{"type":"text","text":"You've hit your limit"}]},"isApiErrorMessage":true,"quotaLimits":{"status":"rejected","resetsAt":1795698000,"rateLimitType":"seven_day"}}""";

    private const string ClaudeCredits =
        """{"type":"assistant","message":{"content":[{"type":"text","text":"Credit balance is too low"}]},"isApiErrorMessage":true,"error":"billing_error"}""";

    private const string ClaudeOtherError =
        """{"type":"assistant","message":{"content":[{"type":"text","text":"API Error: Connection lost mid-response."}]},"isApiErrorMessage":true,"error":"server_error"}""";

    // The conversation itself talks about limits (a card about limits): never a limit.
    private const string ClaudeProse =
        """{"type":"assistant","message":{"content":[{"type":"text","text":"The usage limit reached|1795698000 message is parsed by ProviderLimits"}]}}""";

    private const string AntigravityLimit =
        """E1126 08:00:01.000000   25 model_client.go:210] stream error: rpc error: code = ResourceExhausted desc = {"error":{"code":429,"message":"Quota exceeded for quota metric 'Generate Content API requests per minute'","status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"37s"}]}}""";

    private const string AntigravityDaily =
        """E1126 08:00:02.000000   25 model_client.go:210] stream error: rpc error: code = ResourceExhausted desc = {"error":{"code":429,"message":"Quota exceeded for quota metric 'Generate Content API requests per day'","status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"14400s"}]}}""";

    private const string AntigravityPlan = "E1126 08:00:03.000000   25 model_client.go:210] RESOURCE_EXHAUSTED: your plan's quota has been exhausted";

    private const string AntigravityInfo = "I1126 08:00:00.000000   25 server.go:1392] Language server listening on random port at 50214";

    private static readonly DateTimeOffset Reset = DateTimeOffset.FromUnixTimeSeconds(1795698000);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb794-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void A_claude_api_error_with_a_rejected_quota_resets_when_the_quota_says()
    {
        AttachedLimitWatcher.ClaudeEntry(ClaudeLimit, [], Now).ShouldBe(new AttachedLimitHit("You've hit your session limit · resets 4:20pm (Asia/Riyadh)", Reset));
        AttachedLimitWatcher.ClaudeEntry(ClaudeWeekly, [], Now)!.Error.ShouldContain("weekly");
        ProviderLimits.Window(AttachedLimitWatcher.ClaudeEntry(ClaudeWeekly, [], Now)!.Error).ShouldBe("weekly");
    }

    [Fact]
    public void Claude_words_without_a_quota_block_are_read_by_the_phrases_and_prose_never_counts()
    {
        AttachedLimitWatcher.ClaudeEntry(ClaudeCredits, [], Now).ShouldBe(new AttachedLimitHit("Credit balance is too low", Now.AddHours(1)));
        AttachedLimitWatcher.ClaudeEntry(ClaudeOtherError, [], Now).ShouldBeNull();
        AttachedLimitWatcher.ClaudeEntry(ClaudeProse, [], Now).ShouldBeNull();
        AttachedLimitWatcher.ClaudeEntry("not json \"isApiErrorMessage\":true", [], Now).ShouldBeNull();
        // A tool result that quotes a limit entry (grep over a transcript) is the conversation, not the session's error.
        AttachedLimitWatcher.ClaudeEntry(
            "{\"type\":\"user\",\"message\":{\"content\":\"x\"},\"toolUseResult\":{\"q\":{\"isApiErrorMessage\":true,\"quotaLimits\":{\"status\":\"rejected\",\"resetsAt\":1795698000}}}}",
            [], Now).ShouldBeNull();
    }

    [Fact]
    public void A_per_day_or_plan_quota_is_a_limit_and_a_per_minute_429_the_app_retries_is_not()
    {
        // claude-bell round 1: Google logs every 429 as RESOURCE_EXHAUSTED; a per-minute one (37 s) is transient.
        AttachedLimitWatcher.TextLine(AntigravityLimit, [], Now).ShouldBeNull();
        AttachedLimitWatcher.IsTransient(AntigravityLimit).ShouldBeTrue();
        AttachedLimitWatcher.TextLine("RESOURCE_EXHAUSTED quota exceeded, retryDelay: 120s", [], Now).ShouldBeNull();

        var daily = AttachedLimitWatcher.TextLine(AntigravityDaily, [], Now).ShouldNotBeNull();
        daily.Until.ShouldBe(Now.AddHours(4));
        daily.Error.ShouldContain("per day");
        AttachedLimitWatcher.TextLine(AntigravityPlan, [], Now).ShouldBe(new AttachedLimitHit(AntigravityPlan, Now.AddHours(1)));
        AttachedLimitWatcher.TextLine(AntigravityInfo, [], Now).ShouldBeNull();
    }

    [Fact]
    public void The_apps_limit_patterns_replace_the_built_in_phrases()
    {
        var only = OutputParsers.CompileLimitPatterns([@"^E\d+ .*ResourceExhausted"], out _);
        AttachedLimitWatcher.TextLine(AntigravityDaily, only, Now).ShouldNotBeNull();
        AttachedLimitWatcher.TextLine(AntigravityLimit, only, Now).ShouldBeNull(); // still transient
        AttachedLimitWatcher.TextLine("I1126 Quota exceeded is only a word here", only, Now).ShouldBeNull();
        AttachedLimitWatcher.TextLine("my provider says: tokens gone", OutputParsers.CompileLimitPatterns(["tokens gone"], out _), Now).ShouldNotBeNull();
    }

    [Fact]
    public async Task An_attached_claude_code_session_that_hits_its_limit_is_limited_within_one_pass()
    {
        const string handle = "claude-web-1";
        var work = Path.Combine(_root, "wt", handle);
        Directory.CreateDirectory(work);
        using var h = new HostHarness(c => c.Agents[handle] = new AgentLocalConfig { App = "claude-code", WorkDir = work });
        h.AddAgent(handle, app: "claude-code");
        var home = Path.Combine(_root, "home");
        var folder = Path.Combine(home, ".claude", "projects", AgentReportBuilder.ProjectSlug(work));
        Directory.CreateDirectory(folder);
        var transcript = Path.Combine(folder, "old-session.jsonl");
        File.WriteAllText(transcript, ClaudeLimit + "\n"); // history: an earlier limit, long handled
        var old = DateTime.UtcNow.AddMinutes(-10); // CB-1624: given to the watcher; File.SetCreationTimeUtc does nothing on Linux
        var watcher = new AttachedLimitWatcher(h.Host, h.Config, h.Clock, h.Log, home: home, appData: Path.Combine(_root, "appdata"),
            createdUtc: f => f == transcript ? old : File.GetCreationTimeUtc(f));

        // Not attached: never read (the existing transcript is skipped once the agent attaches).
        (await watcher.TickAsync(default)).ShouldBeEmpty();

        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(handle, 4242, via: AttachVia.Run, command: "claude");
        (await watcher.TickAsync(default)).ShouldBeEmpty(); // the old lines are history; the offset records the end of them
        File.AppendAllText(transcript, ClaudeProse + "\n" + ClaudeOtherError + "\n");
        (await watcher.TickAsync(default)).ShouldBeEmpty();

        File.AppendAllText(transcript, ClaudeLimit + "\n");
        (await watcher.TickAsync(default)).ShouldBe([handle]);

        h.Host.Find(handle)!.LimitUntil.ShouldBe(Reset);
        var (who, report) = h.Api.Limits.ShouldHaveSingleItem();
        who.ShouldBe(handle);
        (report.Until, report.Window).ShouldBe((Reset, "5h"));
        report.Note!.ShouldContain("You've hit your session limit");
        var trip = h.Api.BreakerTrips.ShouldHaveSingleItem();
        (trip.Kind, trip.PausedUntil).ShouldBe(("usage_limit", Reset));

        // Already limited: a second limit line is not a second report.
        File.AppendAllText(transcript, ClaudeLimit + "\n");
        (await watcher.TickAsync(default)).ShouldBeEmpty();
        h.Api.Limits.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_new_conversation_file_is_read_from_its_start_and_a_half_written_line_waits()
    {
        const string handle = "claude-web-1";
        var work = Path.Combine(_root, "wt2");
        Directory.CreateDirectory(work);
        using var h = new HostHarness(c => c.Agents[handle] = new AgentLocalConfig { App = "claude-code", WorkDir = work });
        h.AddAgent(handle, app: "claude-code");
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(handle, 4242, via: AttachVia.Mcp);
        var home = Path.Combine(_root, "home2");
        var folder = Path.Combine(home, ".claude", "projects", AgentReportBuilder.ProjectSlug(work));
        Directory.CreateDirectory(folder);
        var watcher = new AttachedLimitWatcher(h.Host, h.Config, h.Clock, h.Log, home: home, appData: Path.Combine(_root, "appdata"));

        var fresh = Path.Combine(folder, "new-session.jsonl");
        File.WriteAllText(fresh, ClaudeLimit[..40]); // the app is still writing the line
        (await watcher.TickAsync(default)).ShouldBeEmpty();
        File.AppendAllText(fresh, ClaudeLimit[40..] + "\n");
        (await watcher.TickAsync(default)).ShouldBe([handle]);
    }

    [Fact]
    public async Task CB3069_a_pass_that_got_no_answer_leaves_the_watch_running()
    {
        const string handle = "claude-web-1";
        var work = Path.Combine(_root, "wt4");
        Directory.CreateDirectory(work);
        using var h = new HostHarness(c => c.Agents[handle] = new AgentLocalConfig { App = "claude-code", WorkDir = work });
        h.AddAgent(handle, app: "claude-code");
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(handle, 4242, via: AttachVia.Mcp);
        var home = Path.Combine(_root, "home4");
        var folder = Path.Combine(home, ".claude", "projects", AgentReportBuilder.ProjectSlug(work));
        Directory.CreateDirectory(folder);
        var looks = 0;
        var watcher = new AttachedLimitWatcher(h.Host, h.Config, h.Clock, h.Log, home: home, appData: Path.Combine(_root, "appdata4"),
            createdUtc: _ => Interlocked.Increment(ref looks) == 1 ? throw new TaskCanceledException("no answer") : DateTime.UtcNow);
        File.WriteAllText(Path.Combine(folder, "new-session.jsonl"), ClaudeLimit + "\n");
        using var watch = new AttachedLimitWatch(h.Host, h.Config, h.Clock, h.Log, own: watcher);

        await watch.StartAsync(CancellationToken.None);
        for (var i = 0; i < 200 && h.Api.Limits.Count == 0; i++)
        {
            h.Clock.Advance(AttachedLimitWatch.Interval);
            await Task.Delay(20);
        }

        h.Api.Limits.ShouldHaveSingleItem().Handle.ShouldBe(handle);
        looks.ShouldBeGreaterThan(1);
        watch.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await watch.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task An_attached_antigravity_session_is_limited_from_its_log()
    {
        const string handle = "antigravity-dev";
        using var h = new HostHarness(c => c.Agents[handle] = new AgentLocalConfig { App = "antigravity" });
        h.AddAgent(handle, app: "antigravity");
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(handle, 4242, via: AttachVia.Mcp);
        var appData = Path.Combine(_root, "appdata3");
        var logs = Path.Combine(appData, "Antigravity", "logs");
        Directory.CreateDirectory(logs);
        var log = Path.Combine(logs, "language_server.log");
        File.WriteAllText(log, AntigravityInfo + "\n");
        var old = DateTime.UtcNow.AddMinutes(-10); // CB-1624: given to the watcher; File.SetCreationTimeUtc does nothing on Linux
        var watcher = new AttachedLimitWatcher(h.Host, h.Config, h.Clock, h.Log, home: Path.Combine(_root, "home3"), appData: appData,
            createdUtc: f => f == log ? old : File.GetCreationTimeUtc(f));
        (await watcher.TickAsync(default)).ShouldBeEmpty();

        File.AppendAllText(log, AntigravityLimit + "\n"); // per minute: the app retries it, the agent keeps its card
        (await watcher.TickAsync(default)).ShouldBeEmpty();
        h.Api.Limits.ShouldBeEmpty();

        File.AppendAllText(log, AntigravityDaily + "\n");
        (await watcher.TickAsync(default)).ShouldBe([handle]);
        h.Host.Find(handle)!.LimitUntil.ShouldBe(h.Clock.GetUtcNow().AddHours(4));
        h.Api.Limits.ShouldHaveSingleItem().Limit.Window.ShouldBe("quota");
        h.Api.BreakerTrips.ShouldHaveSingleItem().Kind.ShouldBe("usage_limit");
    }

    [Fact]
    public async Task Limit_detection_off_and_custom_session_logs_come_from_the_adapter()
    {
        const string handle = "antigravity-dev";
        var custom = Path.Combine(_root, "custom");
        Directory.CreateDirectory(custom);
        using var h = new HostHarness(c =>
        {
            c.Agents[handle] = new AgentLocalConfig { App = "antigravity" };
            c.Adapters["antigravity"] = new AdapterConfig { Command = "agy", SessionLogs = [Path.Combine(custom, "*.txt")] };
        });
        h.AddAgent(handle, app: "antigravity");
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(handle, 4242, via: AttachVia.Mcp);
        var watcher = new AttachedLimitWatcher(h.Host, h.Config, h.Clock, h.Log, home: Path.Combine(_root, "home4"), appData: Path.Combine(_root, "appdata4"));

        File.WriteAllText(Path.Combine(custom, "agent.txt"), AntigravityDaily + "\n");
        (await watcher.TickAsync(default)).ShouldBe([handle]);

        h.Config.Current.Adapters["antigravity"].LimitDetection = "off";
        h.Host.Find(handle)!.LimitUntil = null;
        File.AppendAllText(Path.Combine(custom, "agent.txt"), AntigravityDaily + "\n");
        (await watcher.TickAsync(default)).ShouldBeEmpty();
    }
}
