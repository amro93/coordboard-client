using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-488 (sop-v2 U6): the rate-limit and usage-cap texts per CLI, as recorded in docs/reference/agent-cli-limits.md, are
/// classified RateLimited or UsageLimit, so the supervisor releases the card and pauses the provider instead of failing
/// it. A context limit is not a usage cap.
/// </summary>
public sealed class LimitFixtureTests
{
    private static string Fixture(string cli, string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            foreach (var candidate in new[] { Path.Combine(dir, "Fixtures", cli, file), Path.Combine(dir, "src", "Tests", "Coord.Client.Tests", "Fixtures", cli, file) })
            {
                if (File.Exists(candidate)) return candidate;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Fixture {cli}/{file} not found");
    }

    private static CliEvent Final(string file) =>
        File.ReadLines(Fixture("claude-code", file)).Select(line => new ClaudeCodeCli().Parse(line)).Last(e => e is { TurnCompleted: true })!;

    [Theory]
    [InlineData("usage-limit.ndjson")]          // 2.1.331: "You've hit your limit · resets 9pm (UTC)"
    [InlineData("usage-limit-legacy.ndjson")]   // older builds: "Claude AI usage limit reached|<epoch>"
    [InlineData("model-limit.ndjson")]          // a per-model weekly cap
    public void Claude_code_usage_caps_are_usage_limits(string file)
    {
        var e = Final(file);
        e.IsError.ShouldBeTrue();
        e.FailureKind.ShouldBe(CliFailureKind.UsageLimit);
    }

    [Fact]
    public void A_claude_code_429_is_rate_limited()
    {
        Final("rate-limit.ndjson").FailureKind.ShouldBe(CliFailureKind.RateLimited);
    }

    [Fact]
    public void A_context_limit_is_not_a_usage_cap()
    {
        Final("context-limit.ndjson").FailureKind.ShouldNotBe(CliFailureKind.UsageLimit);
    }

    [Theory]
    [InlineData("usage-limit.stderr", CliFailureKind.UsageLimit)]
    [InlineData("rate-limit.stderr", CliFailureKind.RateLimited)]
    public void Kilo_limit_lines_are_classified(string file, CliFailureKind kind)
    {
        var kilo = new KiloCli();
        File.ReadAllLines(Fixture("kilo", file)).ShouldAllBe(line => kilo.ClassifyStderr(line) == kind);
    }
}
