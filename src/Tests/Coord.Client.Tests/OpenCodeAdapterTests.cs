using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// OpenCode 2.6 (<c>opencode run --format json --auto</c>, the headless fallback; <c>opencode acp</c> is the default path).
/// Fixtures were captured from real runs on 2026-12-19 with npm <c>@opencode/cli</c> 2.6.4.
/// </summary>
public sealed class OpenCodeAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 0, 45, 0, TimeSpan.Zero);

    private static string FixturePath(string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "Fixtures", "opencode", file);
            if (File.Exists(candidate)) return candidate;
            var repoCandidate = Path.Combine(dir, "src", "Tests", "Coord.Client.Tests", "Fixtures", "opencode", file);
            if (File.Exists(repoCandidate)) return repoCandidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Fixture opencode/{file} not found");
    }

    private static RunUsage Usage(string file, IReadOnlyCollection<string>? deniedTools = null)
    {
        var adapter = new TemplateAdapter("opencode", DefaultAdapters.All["opencode"]);
        var usage = new RunUsage { DeniedTools = deniedTools };
        foreach (var line in File.ReadLines(FixturePath(file))) adapter.ParseLine(line, usage, Now);
        return usage;
    }

    [Fact]
    public void The_command_runs_opencode_headless_and_resumes_by_session_with_ACP_opt_in()
    {
        var defaults = DefaultAdapters.All["opencode"];
        defaults.Command.ShouldBe("opencode");
        defaults.FreshArgs.ShouldBe(["run", "--format", "json", "--auto", "{prompt}"]);
        defaults.ResumeArgs.ShouldBe(["run", "--format", "json", "--auto", "--session", "{cliSessionId}", "{prompt}"]);
        defaults.ModelArgs.ShouldBe(["--model", "{model}"]);
        defaults.PromptVia.ShouldBe("arg");
        defaults.Parser.ShouldBe("opencode-json");
        OutputParsers.CountsToolCalls("opencode-json").ShouldBeTrue();

        var adapter = new TemplateAdapter("opencode", defaults);
        adapter.CountsToolCalls.ShouldBeTrue();
        var fresh = adapter.Build(new RunContext("opencode-dev", "CB", "provider/model", Guid.NewGuid(), true, "do work", "/work", "tok", "http://127.0.0.1:7788/mcp"));
        fresh.FileName.ShouldBe("opencode");
        fresh.StdIn.ShouldBeNull();
        fresh.Args.ShouldBe(["run", "--format", "json", "--auto", "do work", "--model", "provider/model"]);
        var resumed = adapter.Build(new RunContext("opencode-dev", "CB", null, Guid.NewGuid(), false, "go on", "/work", "tok", "http://127.0.0.1:7788/mcp", CliSessionId: "ses_d743fc874ffeY8cYqpPcp0TB4q"));
        resumed.Args.ShouldBe(["run", "--format", "json", "--auto", "--session", "ses_d743fc874ffeY8cYqpPcp0TB4q", "go on"]);
        // No session id yet: a fresh turn, never an empty --session.
        adapter.Build(new RunContext("opencode-dev", "CB", null, Guid.NewGuid(), false, "go on", "/work", "tok", "http://127.0.0.1:7788/mcp"))
            .Args.ShouldBe(["run", "--format", "json", "--auto", "go on"]);

        DefaultAdapters.NormalizeApp("OpenCode").ShouldBe("opencode");
        DefaultAdapters.NormalizeApp("open-code").ShouldBe("opencode");
        DefaultAdapters.NormalizeApp("opencode-cli").ShouldBe("opencode");
        DefaultAdapters.DefaultAcp("opencode").ShouldBeNull("ACP is opt-in for OpenCode: set \"acp\": \"opencode acp\" in client.json");
        DefaultAdapters.DefaultAcpMode("opencode").ShouldBeNull();
    }

    [Fact]
    public void A_successful_turn_reports_the_session_text_and_usage_with_reasoning()
    {
        var success = Usage("success.stream.jsonl");

        success.ExternalSessionId.ShouldBe("ses_d743fc874ffeY8cYqpPcp0TB4q");
        success.LastText.ShouldBe("pong");
        success.TokensIn.ShouldBe(5808 + 4096);
        success.TokensOut.ShouldBe(12 + 15);
        success.ContextTokens.ShouldBe(5808 + 4096 + 12 + 15);
        success.ToolCalls.ShouldBe(0);
        success.LastErrorMessage.ShouldBeNull();
        success.LimitHit.ShouldBeFalse();

        var resumed = Usage("resume.stream.jsonl");
        resumed.ExternalSessionId.ShouldBe("ses_d743fc874ffeY8cYqpPcp0TB4q");
        resumed.LastText.ShouldBe("again");
        resumed.TokensIn.ShouldBe(199 + 9728);
        resumed.TokensOut.ShouldBe(12 + 34);
        resumed.ContextTokens.ShouldBe(199 + 9728 + 12 + 34);
    }

    [Fact]
    public void A_tool_turn_counts_tools_files_commands_and_bash_signals()
    {
        var usage = Usage("tool-use.stream.jsonl");

        usage.ExternalSessionId.ShouldBe("ses_d743fc665ffeJcauAUQZm2DEPM");
        usage.ToolCalls.ShouldBe(2);
        usage.ToolsUsed.Order(StringComparer.Ordinal).ShouldBe(["shell", "write"]);
        usage.FilesWritten.ShouldBe(["hello.txt"]);
        usage.CommandsRun.ShouldContain(c => c.Contains("echo opencode-tool-ok", StringComparison.Ordinal));
        usage.LastText.ShouldBe("done");
        usage.TokensIn.ShouldBe(209 + 9728 + 278 + 9728);
        usage.TokensOut.ShouldBe(41 + 198 + 12 + 20);
        usage.ContextTokens.ShouldBe(278 + 9728 + 12 + 20);

        var signals = new RunUsage();
        var adapter = new TemplateAdapter("opencode", DefaultAdapters.All["opencode"]);
        adapter.ParseLine("""{"type":"tool_use","sessionID":"s","part":{"type":"tool","tool":"shell","state":{"status":"completed","input":{"command":"dotnet test"},"output":"[main abc1234] fix\nPassed!  - Failed: 0, Passed: 12, Skipped: 0\n"}}}""", signals, Now);
        signals.Commits.ShouldContain("abc1234");
        signals.Tests.ShouldNotBeEmpty();
    }

    [Fact]
    public void A_failed_model_is_reported_from_the_error_event_and_unknown_lines_are_ignored()
    {
        var failure = Usage("failure.stream.jsonl");
        failure.LastErrorMessage.ShouldBe("Model unavailable: no-such/model-x");
        failure.LastText.ShouldBe("Model unavailable: no-such/model-x");

        var adapter = new TemplateAdapter("opencode", DefaultAdapters.All["opencode"]);
        var v1 = new RunUsage();
        adapter.ParseLine("""{"type":"error","error":{"data":{"message":"boom"}}}""", v1, Now);
        v1.LastErrorMessage.ShouldBe("boom");

        var unknown = new RunUsage();
        adapter.ParseLine("""{"type":"new-event","payload":[1,2]}""", unknown, Now);
        adapter.ParseLine("{not json", unknown, Now);
        adapter.ParseLine("", unknown, Now);
        unknown.LastText.ShouldBeNull();
        unknown.ExternalSessionId.ShouldBeNull();
        unknown.TokensIn.ShouldBeNull();
        unknown.ToolCalls.ShouldBe(0);
    }

    [Fact]
    public void A_denied_shell_tool_answer_is_a_permission_denial_when_the_config_denied_it()
    {
        var denied = Usage("permission-denied.stream.jsonl", deniedTools: ["shell"]);
        var adapter = new TemplateAdapter("opencode", DefaultAdapters.All["opencode"]);
        // RunUsage's DeniedTools is set per run; re-read the fixture with the adapter so the text event sees it.
        var usage = new RunUsage { DeniedTools = ["shell"] };
        foreach (var line in File.ReadLines(FixturePath("permission-denied.stream.jsonl"))) adapter.ParseLine(line, usage, Now);

        usage.PermissionDenied.ShouldBeTrue();
        usage.DeniedTool.ShouldBe("shell");
        usage.LastText.ShouldNotBeNull().ShouldContain("don’t have");
        denied.LastText.ShouldNotBeNull().ShouldContain("don’t have");

        // Without the config denying it, the same words are just the model's text.
        var noConfig = Usage("permission-denied.stream.jsonl");
        noConfig.PermissionDenied.ShouldBeFalse();

        var dir = Directory.CreateTempSubdirectory("cb-oc-deny-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "opencode.json"),
                """{"$schema":"https://opencode.ai/config.json","permissions":[{"action":"shell","resource":"*","effect":"deny"},{"action":"read","resource":"*.env","effect":"deny"}]}""");
            var ctx = OpenCodeCli.ContextFromProject(dir);
            ctx.DeniedTools.ShouldNotBeNull().ShouldBe(["shell"], ignoreOrder: true);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
