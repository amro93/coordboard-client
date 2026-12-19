using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// Codex CLI 0.179 (<c>codex exec --json -</c>, resumed with <c>exec resume &lt;id&gt; --json -</c>). The fixtures are written
/// from the Codex CLI 0.179.0 event documentation and labelled in their header: codex is not signed in on this machine,
/// so no turn could be captured (a real run only prints "Error: Not logged in." to stderr).
/// </summary>
public sealed class CodexAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 0, 50, 0, TimeSpan.Zero);

    private static string FixturePath(string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "Fixtures", "codex", file);
            if (File.Exists(candidate)) return candidate;
            var repoCandidate = Path.Combine(dir, "src", "Tests", "Coord.Client.Tests", "Fixtures", "codex", file);
            if (File.Exists(repoCandidate)) return repoCandidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Fixture codex/{file} not found");
    }

    private static RunUsage Usage(string file)
    {
        var adapter = new TemplateAdapter("codex", DefaultAdapters.All["codex"]);
        var usage = new RunUsage();
        foreach (var line in File.ReadLines(FixturePath(file))) adapter.ParseLine(line, usage, Now);
        return usage;
    }

    [Fact]
    public void The_command_runs_codex_headless_and_resumes_with_exec_resume()
    {
        var defaults = DefaultAdapters.All["codex"];
        defaults.Command.ShouldBe("codex");
        defaults.FreshArgs.ShouldBe(["exec", "--json", "-"]);
        defaults.ResumeArgs.ShouldBe(["exec", "resume", "{cliSessionId}", "--json", "-"]);
        defaults.ModelArgs.ShouldBe(["--model", "{model}"]);
        defaults.PromptVia.ShouldBe("stdin");
        defaults.Parser.ShouldBe("codex-json");
        OutputParsers.CountsToolCalls("codex-json").ShouldBeTrue();

        var adapter = new TemplateAdapter("codex", defaults);
        adapter.CountsToolCalls.ShouldBeTrue();
        var fresh = adapter.Build(new RunContext("codex-dev", "CB", "gpt-5", Guid.NewGuid(), true, "do work", "/work", "tok", "http://127.0.0.1:7788/mcp"));
        fresh.FileName.ShouldBe("codex");
        fresh.StdIn.ShouldBe("do work");
        fresh.Args.ShouldBe(["exec", "--json", "-", "--model", "gpt-5"]);
        var resumed = adapter.Build(new RunContext("codex-dev", "CB", null, Guid.NewGuid(), false, "go on", "/work", "tok", "http://127.0.0.1:7788/mcp",
            CliSessionId: "019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b"));
        resumed.StdIn.ShouldBe("go on");
        resumed.Args.ShouldBe(["exec", "resume", "019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b", "--json", "-"]);
        // No recorded session: a fresh exec, never an empty resume id.
        adapter.Build(new RunContext("codex-dev", "CB", null, Guid.NewGuid(), false, "go on", "/work", "tok", "http://127.0.0.1:7788/mcp"))
            .Args.ShouldBe(["exec", "--json", "-"]);
        SessionContinuity.CannotResume(new ClientConfig(), "codex", null).ShouldBe("no resumable conversation was recorded");
        SessionContinuity.CannotResume(new ClientConfig(), "codex", "019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b").ShouldBeNull();
        DefaultAdapters.DefaultAcp("codex").ShouldBeNull();
    }

    [Fact]
    public void A_successful_turn_reports_the_thread_text_and_usage_without_double_counting_cached_tokens()
    {
        var success = Usage("success.stream.jsonl");

        success.ExternalSessionId.ShouldBe("019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b");
        success.LastText.ShouldBe("pong");
        success.TokensIn.ShouldBe(24763);
        success.TokensOut.ShouldBe(122);
        success.ContextTokens.ShouldBe(24763 + 122);
        success.ToolCalls.ShouldBe(0);
        success.LastErrorMessage.ShouldBeNull();

        var resumed = Usage("resume.stream.jsonl");
        resumed.ExternalSessionId.ShouldBe("019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b");
        resumed.LastText.ShouldBe("again");
        resumed.TokensIn.ShouldBe(24800);
        resumed.TokensOut.ShouldBe(12);
    }

    [Fact]
    public void Tool_events_count_commands_file_changes_and_mcp_calls()
    {
        var usage = Usage("tool-use.stream.jsonl");

        usage.ExternalSessionId.ShouldBe("019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5c");
        usage.ToolCalls.ShouldBe(3);
        usage.ToolsUsed.Order(StringComparer.Ordinal).ShouldBe(["command_execution", "file_change", "mcp_tool_call"]);
        usage.FilesWritten.ShouldBe(["hello.txt"]);
        usage.CommandsRun.ShouldContain(c => c.Contains("echo codex-tool-ok", StringComparison.Ordinal));
        usage.LastText.ShouldBe("done");
        usage.TokensIn.ShouldBe(15000);
        usage.TokensOut.ShouldBe(90);

        var signals = new RunUsage();
        var adapter = new TemplateAdapter("codex", DefaultAdapters.All["codex"]);
        adapter.ParseLine("""{"type":"item.completed","item":{"id":"i","type":"command_execution","command":"dotnet test","aggregated_output":"[main abc1234] fix\nPassed!  - Failed: 0, Passed: 12, Skipped: 0\n","exit_code":0,"status":"completed"}}""", signals, Now);
        signals.Commits.ShouldContain("abc1234");
        signals.Tests.ShouldNotBeEmpty();
    }

    [Fact]
    public void Failed_turns_and_error_events_are_reported_and_unknown_lines_are_ignored()
    {
        var failure = Usage("failure.stream.jsonl");
        failure.LastErrorMessage.ShouldBe("stream error: exceeded retry limit");
        failure.LastText.ShouldBe("stream error: exceeded retry limit");
        failure.ExternalSessionId.ShouldBe("019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5d");

        var adapter = new TemplateAdapter("codex", DefaultAdapters.All["codex"]);
        var failed = new RunUsage();
        adapter.ParseLine("""{"type":"turn.failed","error":{"message":"model not found: gpt-99"}}""", failed, Now);
        failed.LastErrorMessage.ShouldBe("model not found: gpt-99");

        var itemError = new RunUsage();
        adapter.ParseLine("""{"type":"item.completed","item":{"id":"e","type":"error","message":"sandbox denied the command"}}""", itemError, Now);
        itemError.LastErrorMessage.ShouldBe("sandbox denied the command");

        var failedTool = new RunUsage();
        adapter.ParseLine("""{"type":"item.completed","item":{"id":"c","type":"command_execution","command":"false","aggregated_output":"boom","exit_code":1,"status":"failed"}}""", failedTool, Now);
        failedTool.LastErrorMessage.ShouldBe("boom");

        var unknown = new RunUsage();
        adapter.ParseLine("""{"type":"future.event","x":1}""", unknown, Now);
        adapter.ParseLine("{not json", unknown, Now);
        adapter.ParseLine("", unknown, Now);
        unknown.LastText.ShouldBeNull();
        unknown.ExternalSessionId.ShouldBeNull();
        unknown.TokensIn.ShouldBeNull();
        unknown.ToolCalls.ShouldBeNull(); // an eventless/unknown line leaves the count unknown
    }
}
