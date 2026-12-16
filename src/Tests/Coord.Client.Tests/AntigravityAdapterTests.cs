using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-504 (sop-v2/05 §3.4): the Antigravity adapter on the agy 1.5.22 fixtures (CB-639). Headless with stream-json, resumed
/// by conversation id, permissions from the CLI's own settings (never --dangerously-skip-permissions), and a soft deny
/// (status SUCCESS, exit 0, denied_actions) is a failure.
/// </summary>
public sealed class AntigravityAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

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

    private static List<CliEvent> Events(string file) =>
        [.. File.ReadLines(FixturePath(file)).Select(l => new AntigravityCli().Parse(l)).OfType<CliEvent>()];

    private static RunUsage Usage(params string[] files)
    {
        var adapter = new TemplateAdapter("antigravity", DefaultAdapters.All["antigravity"]);
        var usage = new RunUsage();
        foreach (var file in files)
        {
            foreach (var line in File.ReadLines(FixturePath(file))) adapter.ParseLine(line, usage, Now);
        }

        return usage;
    }

    [Fact]
    public void The_command_runs_agy_headless_with_stream_json_and_resumes_by_conversation_id_without_skipping_permissions()
    {
        var cli = new AntigravityCli();
        (cli.Name, cli.Provider, cli.Command).ShouldBe(("antigravity", "google", "agy"));
        var fresh = cli.Build(@"D:\repo", "do work", model: "gemini-4-neon-low");
        fresh.FileName.ShouldBe("agy");
        fresh.WorkDir.ShouldBe(@"D:\repo");
        fresh.ArgumentList.ShouldBe(["-p", "do work", "--output-format", "stream-json", "--model", "gemini-4-neon-low"]);
        cli.Build(@"D:\repo", "go on", sessionId: "conv-1").ArgumentList
            .ShouldBe(["-p", "go on", "--output-format", "stream-json", "--conversation", "conv-1"]);

        var adapter = new TemplateAdapter("antigravity", DefaultAdapters.All["antigravity"]);
        var spec = adapter.Build(new RunContext("antigravity-dev", "CB", "gemini-4-neon-low", Guid.NewGuid(), true, "do work", @"D:\repo", "tok", "http://127.0.0.1:7788/mcp"));
        spec.FileName.ShouldBe("agy");
        spec.StdIn.ShouldBeNull();
        spec.Args.ShouldBe(["-p", "do work", "--output-format", "stream-json", "--model", "gemini-4-neon-low"]);
        var resumed = adapter.Build(new RunContext("antigravity-dev", "CB", null, Guid.NewGuid(), false, "go on", @"D:\repo", "tok", "http://127.0.0.1:7788/mcp", CliSessionId: "conv-1"));
        resumed.Args.ShouldBe(["-p", "go on", "--output-format", "stream-json", "--conversation", "conv-1"]);
        // No conversation id yet: a fresh turn, never an empty --conversation.
        adapter.Build(new RunContext("antigravity-dev", "CB", null, Guid.NewGuid(), false, "go on", @"D:\repo", "tok", "http://127.0.0.1:7788/mcp"))
            .Args.ShouldBe(["-p", "go on", "--output-format", "stream-json"]);

        foreach (var args in new[] { fresh.ArgumentList, spec.Args, resumed.Args })
        {
            args.ShouldNotContain("--dangerously-skip-permissions");
        }

        DefaultAdapters.NormalizeApp("agy").ShouldBe("antigravity");
        new AgentCliRegistry([new ClaudeCodeCli(), new KiloCli(), new AntigravityCli()]).Get("agy").ShouldBeOfType<AntigravityCli>();
    }

    [Fact]
    public void A_successful_turn_with_a_tool_call_and_its_resume_read_as_one_conversation()
    {
        var success = Events("success.stream.jsonl");
        success[0].SessionId.ShouldBe("00000000-0000-7000-8000-000000000001");
        var end = success.Single(e => e.TurnCompleted);
        (end.IsError, end.PermissionDenied, end.FailureKind).ShouldBe((false, false, CliFailureKind.None));
        end.Text.ShouldBe("FIXTURE_OK\n");
        end.TokensIn.ShouldBe(12015);
        end.TokensOut.ShouldBe(33 + 28);

        var tool = Events("tool-use.stream.jsonl");
        tool.Count(e => e.ToolName is not null).ShouldBe(1); // ACTIVE is the call; DONE is its result
        tool.Single(e => e.ToolName is not null).ShouldSatisfyAllConditions(
            e => e.ToolName.ShouldBe("read_file"),
            e => e.ToolTarget.ShouldBe(@"<workspace>\hello.txt"));

        Events("resume.stream.jsonl").ShouldAllBe(e => e.SessionId == null || e.SessionId == "00000000-0000-7000-8000-000000000001");

        var usage = Usage("tool-use.stream.jsonl");
        usage.ToolCalls.ShouldBe(1);
        usage.ToolsUsed.ShouldBe(["read_file"]);
        usage.ExternalSessionId.ShouldBe("00000000-0000-7000-8000-000000000002");
        usage.LastText.ShouldBe("second line\n");
        usage.TokensIn.ShouldBe(14288 + 9964);
        usage.TokensOut.ShouldBe(142 + 97);
        usage.ContextTokens.ShouldBe(2275 + 9964 + 19);
        usage.PermissionDenied.ShouldBeFalse();
        usage.LimitHit.ShouldBeFalse();
    }

    [Fact]
    public void A_soft_deny_that_exits_0_with_status_SUCCESS_is_a_permission_failure()
    {
        var events = Events("permission-denied.stream.jsonl");
        events.ShouldContain(e => e.ToolError && e.PermissionDenied && e.ToolName == "write_file");
        var end = events.Single(e => e.TurnCompleted);
        end.IsError.ShouldBeTrue();
        end.PermissionDenied.ShouldBeTrue();
        end.FailureKind.ShouldBe(CliFailureKind.PermissionDenied);
        end.ErrorMessage.ShouldBe("permission denied: write_file");

        // The same deny as agy prints it on stderr (stdout and stderr reach the parser together).
        var stderr = File.ReadAllLines(FixturePath("permission-denied.stderr")).First(l => l.Length > 0);
        new AntigravityCli().ClassifyStderr(stderr).ShouldBe(CliFailureKind.PermissionDenied);
        new AntigravityCli().Parse(stderr).ShouldNotBeNull().ToolName.ShouldBe("write_file");

        var usage = Usage("permission-denied.stream.jsonl");
        usage.PermissionDenied.ShouldBeTrue();
        usage.DenialReported.ShouldBeTrue();
        usage.DeniedTool.ShouldBe("write_file");
        var fromStderr = Usage("permission-denied.stderr");
        (fromStderr.DenialReported, fromStderr.DeniedTool).ShouldBe((true, "write_file"));
    }

    [Fact]
    public void A_failed_turn_and_a_quota_end_are_classified()
    {
        var failure = Events("failure.stream.jsonl").Single();
        (failure.TurnCompleted, failure.IsError).ShouldBe((true, true));
        failure.SessionId.ShouldBeNull(); // an empty conversation_id is no conversation
        failure.FailureKind.ShouldBe(CliFailureKind.ModelNotFound);
        failure.ErrorMessage.ShouldNotBeNull().ShouldContain("definitely-not-a-model");
        new AntigravityCli().ClassifyStderr(File.ReadLines(FixturePath("failure.stderr")).First()).ShouldBe(CliFailureKind.ModelNotFound);

        var limited = Events("rate-limit.stream.jsonl").Single();
        limited.IsError.ShouldBeTrue();
        limited.FailureKind.ShouldBe(CliFailureKind.UsageLimit);
        var usage = Usage("rate-limit.stream.jsonl");
        usage.LimitHit.ShouldBeTrue();
        usage.LimitWindow.ShouldBe("quota");
        usage.LastErrorMessage.ShouldNotBeNull().ShouldContain("individual quota reached");
        usage.PermissionDenied.ShouldBeFalse();

        var failed = Usage("failure.stream.jsonl");
        failed.LimitHit.ShouldBeFalse();
        failed.LastText.ShouldNotBeNull().ShouldStartWith("invalid model selection");
    }

    [Fact]
    public async Task A_run_that_did_work_but_was_soft_denied_ends_as_an_error_and_the_next_turn_resumes_its_conversation()
    {
        using var h = new HostHarness(c => c.Agents["antigravity-dev"] = new AgentLocalConfig { App = "antigravity" });
        h.AddAgent("antigravity-dev", app: "antigravity");

        var denied = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), "antigravity-dev",
            [.. File.ReadLines(FixturePath("tool-use.stream.jsonl")).Take(5), .. File.ReadLines(FixturePath("permission-denied.stream.jsonl")).Skip(3)]);
        h.Runner.Started[0].Spec.FileName.ShouldBe("agy");
        denied.Result.ShouldBe(RunResults.Error);
        denied.Error.ShouldNotBeNull().ShouldContain("permission denied");
        denied.Error.ShouldContain("write_file");

        var ok = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), "antigravity-dev", [.. File.ReadLines(FixturePath("success.stream.jsonl"))]);
        ok.Result.ShouldBe(RunResults.Ok);
        h.Runner.Started[1].Spec.Args.ShouldContain("--conversation");
        h.Runner.Started[1].Spec.Args.ShouldContain("00000000-0000-7000-8000-000000000003");
    }
}
