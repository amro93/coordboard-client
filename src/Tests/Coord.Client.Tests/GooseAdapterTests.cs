using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// Goose 1.64 (<c>goose run --output-format stream-json</c>, the headless fallback when <c>goose acp</c> cannot open).
/// ACP is the primary path: its session mode defaults to <c>approve</c> so board tools come through the board's
/// approval_request; the fixtures were captured from real runs on 2026-12-19.
/// </summary>
public sealed class GooseAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 0, 30, 0, TimeSpan.Zero);

    private static string FixturePath(string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "Fixtures", "goose", file);
            if (File.Exists(candidate)) return candidate;
            var repoCandidate = Path.Combine(dir, "src", "Tests", "Coord.Client.Tests", "Fixtures", "goose", file);
            if (File.Exists(repoCandidate)) return repoCandidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Fixture goose/{file} not found");
    }

    private static RunUsage Usage(params string[] files)
    {
        var adapter = new TemplateAdapter("goose", DefaultAdapters.All["goose"]);
        var usage = new RunUsage();
        foreach (var file in files)
        {
            foreach (var line in File.ReadLines(FixturePath(file))) adapter.ParseLine(line, usage, Now);
        }

        return usage;
    }

    [Fact]
    public void The_command_runs_goose_headless_and_resumes_by_session_id_with_ACP_defaults()
    {
        var defaults = DefaultAdapters.All["goose"];
        defaults.Command.ShouldBe("goose");
        defaults.FreshArgs.ShouldBe(["run", "--output-format", "stream-json", "--text", "{prompt}"]);
        defaults.ResumeArgs.ShouldBe(["run", "--output-format", "stream-json", "--resume", "--session-id", "{cliSessionId}", "--text", "{prompt}"]);
        defaults.ModelArgs.ShouldBe(["--model", "{model}"]);
        defaults.PromptVia.ShouldBe("arg");
        defaults.Parser.ShouldBe("goose-stream-json");
        defaults.CanCompact.ShouldBe(true);
        defaults.ResumeAfterStop.ShouldBe(true);
        OutputParsers.CountsToolCalls("goose-stream-json").ShouldBeTrue();

        var adapter = new TemplateAdapter("goose", defaults);
        adapter.CountsToolCalls.ShouldBeTrue();
        var fresh = adapter.Build(new RunContext("goose-dev", "CB", "gpt-5", Guid.NewGuid(), true, "do work", "/work", "tok", "http://127.0.0.1:7788/mcp"));
        fresh.FileName.ShouldBe("goose");
        fresh.StdIn.ShouldBeNull();
        fresh.Args.ShouldBe(["run", "--output-format", "stream-json", "--text", "do work", "--model", "gpt-5"]);
        var resumed = adapter.Build(new RunContext("goose-dev", "CB", null, Guid.NewGuid(), false, "go on", "/work", "tok", "http://127.0.0.1:7788/mcp", CliSessionId: "20261219_2"));
        resumed.Args.ShouldBe(["run", "--output-format", "stream-json", "--resume", "--session-id", "20261219_2", "--text", "go on"]);
        // No session id yet: a fresh turn, never an empty --session-id.
        adapter.Build(new RunContext("goose-dev", "CB", null, Guid.NewGuid(), false, "go on", "/work", "tok", "http://127.0.0.1:7788/mcp"))
            .Args.ShouldBe(["run", "--output-format", "stream-json", "--text", "go on"]);

        DefaultAdapters.NormalizeApp("Goose").ShouldBe("goose");
        DefaultAdapters.NormalizeApp("block-goose").ShouldBe("goose");
        DefaultAdapters.NormalizeApp("goose-ai").ShouldBe("goose");
        DefaultAdapters.DefaultAcp("goose").ShouldBe("goose acp");
        DefaultAdapters.DefaultAcpMode("goose").ShouldBe("approve");
        DefaultAdapters.DefaultAcp("claude-code").ShouldBeNull();
        DefaultAdapters.DefaultAcpMode("claude-code").ShouldBeNull();
    }

    [Fact]
    public void A_successful_turn_reports_the_session_text_and_usage()
    {
        var success = Usage("success.stream.jsonl");

        success.ExternalSessionId.ShouldBe("20261219_2");
        success.LastText.ShouldBe("pong");
        success.TokensIn.ShouldBe(8603);
        success.TokensOut.ShouldBe(4);
        success.ContextTokens.ShouldBe(8607);
        success.ToolCalls.ShouldBe(0);
        success.LastErrorMessage.ShouldBeNull();
        success.LimitHit.ShouldBeFalse();

        var resumed = Usage("resume.stream.jsonl");
        resumed.ExternalSessionId.ShouldBe("20261219_2");
        resumed.LastText.ShouldBe("pong");
        resumed.TokensIn.ShouldBe(17270);
        resumed.TokensOut.ShouldBe(229);
        resumed.ContextTokens.ShouldBe(17499);
    }

    [Fact]
    public void A_tool_turn_counts_tools_files_commands_and_bash_signals()
    {
        var usage = Usage("tool-use.stream.jsonl");

        usage.ExternalSessionId.ShouldBe("20261219_11");
        usage.ToolCalls.ShouldBe(2);
        usage.ToolsUsed.Order(StringComparer.Ordinal).ShouldBe(["shell", "write"]);
        usage.FilesWritten.ShouldBe(["combined.txt"]);
        usage.CommandsRun.ShouldContain(c => c.Contains("echo goose-tool-ok", StringComparison.Ordinal));
        usage.LastText.ShouldBe("done");
        usage.TokensIn.ShouldBe(17434);
        usage.TokensOut.ShouldBe(132);
        usage.ContextTokens.ShouldBe(17566);

        var toolResponse = """
            {"type":"message","message":{"id":"m2","role":"user","content":[{"type":"toolResponse","id":"c1","toolResult":{"status":"success","value":{"resultType":"complete","content":[{"type":"text","text":"[main abc1234] fix\nPassed!  - Failed: 0, Passed: 12, Skipped: 0"}],"structuredContent":{"stdout":"Passed! - Failed: 0, Passed: 12"},"isError":false}}}]}}
            """;
        var signals = new RunUsage();
        var adapter = new TemplateAdapter("goose", DefaultAdapters.All["goose"]);
        adapter.ParseLine(toolResponse, signals, Now);
        signals.Commits.ShouldContain("abc1234");
        signals.Tests.ShouldNotBeEmpty();
    }

    [Fact]
    public void Usage_is_read_in_camelCase_and_snake_case_and_unknown_lines_are_ignored()
    {
        var adapter = new TemplateAdapter("goose", DefaultAdapters.All["goose"]);
        var usage = new RunUsage();

        adapter.ParseLine("""{"type":"complete","inputTokens":10,"outputTokens":3,"totalTokens":13,"cacheReadTokens":7,"cost":0.25}""", usage, Now);
        usage.TokensIn.ShouldBe(10);
        usage.TokensOut.ShouldBe(3);
        usage.ContextTokens.ShouldBe(13);
        usage.CostUsd.ShouldBe(0.25m);

        var snake = new RunUsage();
        adapter.ParseLine("""{"type":"complete","input_tokens":20,"output_tokens":5,"total_tokens":25,"cache_read_input_tokens":17,"cost":0.5}""", snake, Now);
        snake.TokensIn.ShouldBe(20);
        snake.TokensOut.ShouldBe(5);
        snake.ContextTokens.ShouldBe(25);
        snake.CostUsd.ShouldBe(0.5m);

        var unknown = new RunUsage();
        adapter.ParseLine("""{"type":"a-new-event","payload":{"x":1}}""", unknown, Now);
        adapter.ParseLine("{not json", unknown, Now);
        adapter.ParseLine("", unknown, Now);
        unknown.TokensIn.ShouldBeNull();
        unknown.LastText.ShouldBeNull();
        unknown.ExternalSessionId.ShouldBeNull();
        unknown.ToolCalls.ShouldBe(0);
    }

    [Fact]
    public void Streamed_text_fragments_of_one_message_are_joined_and_a_new_message_replaces_them()
    {
        var adapter = new TemplateAdapter("goose", DefaultAdapters.All["goose"]);
        var usage = new RunUsage();

        adapter.ParseLine("""{"type":"message","message":{"id":"m1","role":"assistant","content":[{"type":"text","text":"p"}]}}""", usage, Now);
        adapter.ParseLine("""{"type":"message","message":{"id":"m1","role":"assistant","content":[{"type":"text","text":"ong"}]}}""", usage, Now);
        usage.LastText.ShouldBe("pong");
        adapter.ParseLine("""{"type":"message","message":{"id":"m2","role":"assistant","content":[{"type":"text","text":"done"}]}}""", usage, Now);
        usage.LastText.ShouldBe("done");
    }

    [Fact]
    public void Error_lines_are_reported_from_the_message_block_and_the_top_level_error_event()
    {
        var failure = Usage("failure.stream.jsonl");
        failure.LastErrorMessage.ShouldNotBeNull().ShouldContain("Model not exist");
        failure.LastText.ShouldNotBeNull().ShouldContain("Model not exist");
        failure.TokensIn.ShouldBeNull();

        var adapter = new TemplateAdapter("goose", DefaultAdapters.All["goose"]);
        var nested = new RunUsage();
        adapter.ParseLine("""{"type":"error","error":{"message":"provider refused"}}""", nested, Now);
        nested.LastErrorMessage.ShouldBe("provider refused");

        var inner = new RunUsage();
        adapter.ParseLine("""{"type":"message","message":{"id":"e1","role":"assistant","content":[{"type":"error","kind":"other","message":"quota reached"}]}}""", inner, Now);
        inner.LastErrorMessage.ShouldBe("quota reached");
    }
}
