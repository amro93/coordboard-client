using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-639: the Antigravity 1.5.22 fixtures exist, parse as JSONL and pin what the client will read when its run adapter
/// (CB-504) lands. Captured on Windows with a real signed-in CLI; see docs/dev/cli-versions.md.
/// </summary>
public sealed class AntigravityFixtureTests
{
    private static string FixturePath(string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "Fixtures", "antigravity", file);
            if (File.Exists(candidate)) return candidate;
            var repoCandidate = Path.Combine(dir, "src", "Tests", "Coord.Client.Tests", "Fixtures", "antigravity", file);
            if (File.Exists(repoCandidate)) return repoCandidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Fixture antigravity/{file} not found");
    }

    private static List<JsonNode> Read(string file) =>
        [.. File.ReadLines(FixturePath(file)).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => JsonNode.Parse(l)!)];

    [Fact]
    public void Every_fixture_parses_as_JSONL_and_carries_no_account_data()
    {
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(FixturePath("success.stream.jsonl"))!, "*.jsonl"))
        {
            foreach (var line in File.ReadLines(file).Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                JsonNode.Parse(line).ShouldNotBeNull();
            }

            var text = File.ReadAllText(file);
            text.ShouldNotContain("amro_");
            text.ShouldNotContain(@"AppData\Local\Temp");
        }
    }

    [Fact]
    public void Success_tool_use_and_resume_pin_the_fields_the_client_reads()
    {
        var success = Read("success.stream.jsonl");
        success[0]["event"]!.GetValue<string>().ShouldBe("init");
        var id = success[0]["conversation_id"]!.GetValue<string>();
        success[0]["init"]!["model"]!.GetValue<string>().ShouldBe("gemini-4-neon-low");
        // 1.5.22 advertises view_file in init.tools[] but reports the step as read_file (both appear below).
        success[0]["init"]!["tools"]!.AsArray().Select(t => t!.GetValue<string>()).ShouldContain("view_file");
        var result = success.Last()["result"]!;
        result["status"]!.GetValue<string>().ShouldBe("SUCCESS");
        result["response"]!.GetValue<string>().ShouldBe("FIXTURE_OK\n");

        var toolUse = Read("tool-use.stream.jsonl");
        toolUse.Any(n => n["step_update"]?["step_type"]?.GetValue<string>() == "tool"
            && n["step_update"]!["tool_name"]!.GetValue<string>() == "read_file").ShouldBeTrue();
        toolUse.Any(n => n["step_update"]?["tool_info"]?["output"] is not null).ShouldBeTrue();

        var resume = Read("resume.stream.jsonl");
        resume[0]["conversation_id"]!.GetValue<string>().ShouldBe(id);
        resume.Last()["result"]!["num_turns"]!.GetValue<int>().ShouldBe(2);
    }

    [Fact]
    public void Failure_permission_denial_and_rate_limit_pin_their_diagnostics()
    {
        var failure = Read("failure.stream.jsonl").Single();
        failure["result"]!["status"]!.GetValue<string>().ShouldBe("ERROR");
        failure["result"]!["finished_reason"]!.GetValue<string>().ShouldBe("error");

        var denied = Read("permission-denied.stream.jsonl");
        denied.Any(n => n["step_update"]?["state"]?.GetValue<string>() == "ERROR"
            && n["step_update"]!["tool_info"]!["error"]!["type"]!.GetValue<string>() == "TOOL_ERROR").ShouldBeTrue();
        denied.Last()["result"]!["denied_actions"]!.AsArray()
            .Any(a => a!["action"]!.GetValue<string>() == "write_file").ShouldBeTrue();

        var limited = Read("rate-limit.stream.jsonl").Single();
        limited["result"]!["synthetic"]!.GetValue<bool>().ShouldBeTrue();
    }
}