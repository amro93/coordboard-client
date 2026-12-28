using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3760: a run says whether it is charged by use, from what the app itself says. What is not clear is "not known": the board's
/// spending limit would otherwise stop an agent that costs nothing extra.
/// </summary>
public sealed class RunPayerTests
{
    private const string Agent = "claude-web-1";

    private static string[] Recorded(string app, string file)
    {
        for (var dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            foreach (var root in new[] { dir, Path.Combine(dir, "src", "Tests", "Coord.Client.Tests") })
            {
                var path = Path.Combine(root, "Fixtures", app, file);
                if (File.Exists(path)) return File.ReadAllLines(path);
            }
        }

        throw new FileNotFoundException($"{app}/{file}");
    }

    /// <summary>The recorded start of a subscription, with what 2.1.358 said when it was started in another way.</summary>
    private static string Start(string source = "none", string served = "true") =>
        Recorded("claude-code", "success.ndjson")[0]
            .Replace("\"apiKeySource\": \"none\"", $"\"apiKeySource\": \"{source}\"", StringComparison.Ordinal)
            .Replace("\"served_by_anthropic\": true", $"\"served_by_anthropic\": {served}", StringComparison.Ordinal);

    private static bool? Claude(params string[] lines)
    {
        var usage = new RunUsage();
        foreach (var line in lines) OutputParsers.ParseClaudeStreamJson(line, usage);
        return usage.PaidByUse;
    }

    [Theory]
    [InlineData("claude-code", "success.ndjson")]
    [InlineData("claude-code", "resume.ndjson")]
    [InlineData("claude-code", "tool-use.ndjson")]
    [InlineData("claude-code", "permission-denied.ndjson")]
    public void A_recorded_run_on_a_subscription_is_not_paid_by_use_although_it_reports_a_cost(string app, string file)
    {
        var usage = new RunUsage();
        foreach (var line in Recorded(app, file)) OutputParsers.ParseClaudeStreamJson(line, usage);

        usage.PaidByUse.ShouldBe(false);
        usage.CostUsd.ShouldNotBeNull().ShouldBeGreaterThan(0m);
    }

    [Theory]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("apiKeyHelper")]
    [InlineData("/login managed key")]
    public void A_run_with_an_API_key_is_paid_by_use(string source) => Claude(Start(source)).ShouldBe(true);

    [Theory]
    [InlineData("none", "false")] // Bedrock, Vertex, a gateway's token: Claude Code says "none" there too
    [InlineData("ANTHROPIC_API_KEY", "false")] // a key of another server may belong to a plan with a fixed price
    [InlineData("none", "null")]
    [InlineData("oauth", "true")]
    [InlineData("something new", "true")]
    public void What_is_not_clear_is_not_known(string source, string served) => Claude(Start(source, served)).ShouldBeNull();

    [Fact]
    public void An_older_Claude_Code_without_the_fields_and_a_run_without_a_start_line_are_not_known()
    {
        Claude("""{"type":"system","subtype":"init","session_id":"s1","apiKeySource":"none"}""").ShouldBeNull();
        Claude("""{"type":"system","subtype":"init","session_id":"s1","served_by_anthropic":true}""").ShouldBeNull();
        Claude("""{"type":"result","subtype":"success","total_cost_usd":5.0}""").ShouldBeNull("never read from the amount");
        Claude("""{"type":"result","subtype":"success","total_cost_usd":0}""").ShouldBeNull();
    }

    [Theory]
    [InlineData("isUsingOverage")]
    [InlineData("overageInUse")]
    public void A_subscription_that_is_used_up_and_charges_extra_usage_is_not_known(string field)
    {
        var over = "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed\",\"" + field + "\":true}}";

        Claude(Start(), over).ShouldBeNull();
        Claude(over, Start()).ShouldBeNull("the event can come before the start line");
        Claude(Start("ANTHROPIC_API_KEY"), over).ShouldBe(true);
        Claude(Start(), over.Replace(":true", ":false", StringComparison.Ordinal)).ShouldBe(false);
    }

    [Theory]
    [InlineData("kilo", "success.ndjson")]
    [InlineData("opencode", "success.stream.jsonl")]
    [InlineData("goose", "success.stream.jsonl")]
    [InlineData("codex", "success.stream.jsonl")]
    [InlineData("antigravity", "success.stream.jsonl")]
    [InlineData("acp", "goose-turn-updates.jsonl")]
    public void An_app_that_does_not_say_it_is_not_known(string app, string file)
    {
        var usage = new RunUsage();
        foreach (var line in Recorded(app, file))
        {
            switch (app)
            {
                case "kilo": OutputParsers.ParseKiloJson(line, usage); break;
                case "opencode": OutputParsers.ParseOpenCodeJson(line, usage); break;
                case "goose": OutputParsers.ParseGooseStreamJson(line, usage); break;
                case "codex": OutputParsers.ParseCodexJson(line, usage); break;
                case "antigravity": OutputParsers.ParseAntigravityStreamJson(line, usage); break;
                default: OutputParsers.TryParseAcpLine(line, usage); break;
            }
        }

        usage.PaidByUse.ShouldBeNull();
    }

    [Theory]
    [InlineData("ANTHROPIC_API_KEY", true)]
    [InlineData("none", false)]
    [InlineData("something new", null)]
    public async Task The_board_gets_yes_no_or_nothing_and_neither_it_nor_the_log_how_the_app_is_signed_in(string source, bool? paid)
    {
        using var h = new HostHarness();
        h.AddAgent();

        // The recorded start line has no board tools, and the client stops such a run at once (CB-1261): the cost could be lost.
        var start = Start(source).Replace("\"mcp_servers\": []", "\"mcp_servers\": [{\"name\":\"coordboard\",\"status\":\"connected\"}]", StringComparison.Ordinal);
        var run = await h.RunOnceAsync(0, TimeSpan.FromMinutes(2), Agent, start,
            """{"type":"result","subtype":"success","session_id":"s1","total_cost_usd":0.5,"result":"Done"}""");
        run.Result.ShouldBe(RunResults.Ok);
        await HostHarness.Eventually(() => h.Api.Runs.Count == 1);

        run.PaidByUse.ShouldBe(paid);
        var report = h.Api.Runs[0].Report;
        report.PaidByUse.ShouldBe(paid);
        report.CostUsd.ShouldBe(0.5m);

        var sent = JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        sent.ShouldContain($"\"paidByUse\":{(paid is null ? "null" : paid.Value ? "true" : "false")}");
        foreach (var word in new[] { "apiKeySource", "ANTHROPIC_API_KEY", "something new", "served_by_anthropic" })
        {
            sent.ShouldNotContain(word);
            h.Log.Snapshot().ShouldNotContain(l => l.Message.Contains(word, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_run_kept_over_a_restart_still_says_it_and_one_of_an_older_client_does_not()
    {
        var run = new RunRecord { RunId = Guid.NewGuid(), Handle = Agent, SessionId = Guid.NewGuid(), StartedAt = HostHarness.Start, FreshSession = true, PaidByUse = true };
        var kept = JsonSerializer.Serialize(run);

        JsonSerializer.Deserialize<RunRecord>(kept)!.PaidByUse.ShouldBe(true);
        JsonSerializer.Deserialize<RunRecord>(kept.Replace("\"PaidByUse\":true", "\"Other\":true", StringComparison.Ordinal))!.PaidByUse.ShouldBeNull();
    }
}
