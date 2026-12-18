using Coordboard.Client.Agents;
using Coordboard.Client.Config;

namespace Coord.Client.Tests;

/// <summary>
/// CB-435: each agent app's config says how a usage limit is read from its output: <c>limitDetection: off</c>, or
/// <c>limitPatterns</c> that replace the built-in phrases (Kilo: only its own error lines).
/// </summary>
public sealed class LimitDetectionConfigTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 7, 0, 0, TimeSpan.Zero);

    private static RunUsage Parse(AdapterConfig cfg, params string[] lines)
    {
        var adapter = new TemplateAdapter("kilo-code", cfg);
        var usage = new RunUsage();
        foreach (var line in lines)
        {
            adapter.ParseLine(line, usage, Now);
        }

        return usage;
    }

    private static AdapterConfig Kilo() => DefaultAdapters.All["kilo-code"];

    [Fact]
    public void Kilo_prose_about_a_usage_limit_is_not_a_limit()
    {
        var usage = Parse(Kilo(), "CB-434: the client reported a usage limit from text; quota exceeded is now ignored in prose.");

        usage.LimitHit.ShouldBeFalse();
    }

    [Theory]
    [InlineData("Error: quota exceeded for this model")]
    [InlineData("error: Usage limit reached. Try again in 2 hours")]
    [InlineData("[ERROR] insufficient credits")]
    public void A_Kilo_error_line_about_a_limit_is_a_limit(string line)
    {
        var usage = Parse(Kilo(), line);

        usage.LimitHit.ShouldBeTrue();
        usage.LimitUntil.ShouldNotBeNull();
    }

    [Fact]
    public void A_relative_reset_in_a_Kilo_error_line_is_kept()
    {
        var usage = Parse(Kilo(), "Error: usage limit reached, try again in 2 hours");

        usage.LimitUntil.ShouldBe(Now.AddHours(2));
    }

    [Fact]
    public void Limit_detection_off_never_reads_a_limit_from_output()
    {
        var cfg = new AdapterConfig { Parser = "text", LimitDetection = "off" };

        Parse(cfg, "Error: usage limit reached").LimitHit.ShouldBeFalse();
    }

    [Fact]
    public void Without_patterns_a_text_app_keeps_the_built_in_phrases()
    {
        var cfg = new AdapterConfig { Parser = "text" };

        Parse(cfg, "You have reached your usage limit").LimitHit.ShouldBeTrue();
    }

    [Fact]
    public void Custom_patterns_replace_the_built_in_phrases()
    {
        var cfg = new AdapterConfig { Parser = "text", LimitPatterns = ["^FATAL: credits"] };

        Parse(cfg, "You have reached your usage limit").LimitHit.ShouldBeFalse();
        Parse(cfg, "FATAL: credits exhausted").LimitHit.ShouldBeTrue();
    }

    // Review CB-435 r1 (1): a pattern that does not compile is skipped and named, the adapter still works.
    [Fact]
    public void An_invalid_pattern_is_skipped_and_named_and_the_others_still_work()
    {
        var cfg = new AdapterConfig { Parser = "text", LimitPatterns = ["(unbalanced", "^FATAL: credits"] };

        var adapter = new TemplateAdapter("kilo-code", cfg);

        adapter.InvalidLimitPatterns.ShouldBe(["(unbalanced"]);
        Parse(cfg, "FATAL: credits exhausted").LimitHit.ShouldBeTrue();
    }

    // Review CB-435 r1 (2): a pattern that times out on a line is no match, reading output never throws.
    [Fact]
    public void A_pattern_that_times_out_is_no_match()
    {
        var cfg = new AdapterConfig { Parser = "text", LimitPatterns = [@"^(a+)+$"] };

        var usage = Should.NotThrow(() => Parse(cfg, new string('a', 40) + "!"));

        usage.LimitHit.ShouldBeFalse();
    }

    [Fact]
    public void Kilo_json_error_event_detects_usage_limit_while_text_event_ignores_prose()
    {
        var prose = Parse(Kilo(), """{"type":"text","sessionID":"ses_1","part":{"text":"Error: quota exceeded in prose"}}""");
        prose.LimitHit.ShouldBeFalse();

        var err = Parse(Kilo(), """{"type":"error","sessionID":"ses_1","error":{"name":"UnknownError","data":{"message":"Usage limit reached, try again in 2 hours"}}}""");
        err.LimitHit.ShouldBeTrue();
        err.LimitUntil.ShouldBe(Now.AddHours(2));
    }
}
