using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-364: run summary built from recorded claude stream-json events without file contents or secrets.</summary>
public sealed class RunSummaryTests
{
    [Fact]
    public void Builds_compact_summary_from_recorded_stream_json_and_redacts_secrets()
    {
        var usage = new RunUsage();
        var lines = new[]
        {
            """{"type":"assistant","message":{"usage":{"input_tokens":100,"cache_read_input_tokens":50,"cache_creation_input_tokens":10,"output_tokens":20},"content":[{"type":"tool_use","id":"t1","name":"Edit","input":{"file_path":"src/Modules/Coord/Entities.cs","old_string":"SECRET_FILE_CONTENT_DO_NOT_LEAK","new_string":"updated"}},{"type":"tool_use","id":"t2","name":"Bash","input":{"command":"git commit -m 'CB-364: work' && dotnet test --token=mysecret123"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t2","content":"[agent/antigravity-dev abc1234] CB-364: work\nPassed!  - Failed:     0, Passed:    12, Skipped:     0, Total:    12"}]}}""",
            """{"type":"result","total_cost_usd":0.0425,"transcript_path":"/tmp/claude/session-1.jsonl","usage":{"input_tokens":1200,"cache_read_input_tokens":300,"cache_creation_input_tokens":100,"output_tokens":450},"result":"Done"}""",
        };

        foreach (var line in lines)
        {
            OutputParsers.ParseClaudeStreamJson(line, usage);
        }

        var summary = RunSummaryBuilder.Build("ok", usage);

        summary.ShouldContain("run: ok");
        summary.ShouldContain("tools: Bash, Edit");
        summary.ShouldContain("files: Entities.cs");
        summary.ShouldContain("commits made: 1");
        summary.ShouldContain("tests: Passed: 12 passed, 0 failed");
        summary.ShouldContain("tokens: 1600 in / 450 out");
        summary.ShouldContain("reported cost (API price): $0.0425");
        usage.TranscriptPath.ShouldBe("/tmp/claude/session-1.jsonl");
        // no hex run of 7+ chars may appear: the merge preflight would read it as a commit
        System.Text.RegularExpressions.Regex.IsMatch(summary, @"\b[0-9a-f]{7,40}\b").ShouldBeFalse();
        summary.ShouldNotContain("SECRET_FILE_CONTENT_DO_NOT_LEAK");
        summary.ShouldNotContain("mysecret123");

        var sanitized = RunSummaryBuilder.SanitizeCommand("curl -H 'Authorization: Bearer topsecret999' https://example.com");
        sanitized.ShouldNotContain("topsecret999");
        sanitized.ShouldContain("[REDACTED]");
    }
}
