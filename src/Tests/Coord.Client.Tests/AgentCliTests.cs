using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-501: IAgentCli contract, Phase 0 fixture parsing, stderr classification, and startup self-check registry.</summary>
public sealed class AgentCliTests
{
    private static string FixturePath(string cli, string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "Fixtures", cli, file);
            if (File.Exists(candidate)) return candidate;
            var repoCandidate = Path.Combine(dir, "src", "Tests", "Coord.Client.Tests", "Fixtures", cli, file);
            if (File.Exists(repoCandidate)) return repoCandidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Fixture {cli}/{file} not found");
    }

    private static List<CliEvent> ParseAll(IAgentCli cli, string fixtureFolder, string file, CliRunContext? context = null)
    {
        var events = new List<CliEvent>();
        foreach (var line in File.ReadLines(FixturePath(fixtureFolder, file)))
        {
            var ev = cli.Parse(line, context);
            if (ev is not null) events.Add(ev);
        }

        return events;
    }

    [Fact]
    public void Build_produces_argument_list_without_shell_for_fresh_and_resumed_runs()
    {
        var claude = new ClaudeCodeCli();
        var fresh = claude.Build(@"D:\repo", "do work", model: "sonnet");
        fresh.FileName.ShouldBe("claude");
        fresh.ArgumentList.ShouldBe(["-p", "do work", "--output-format", "stream-json", "--verbose", "--model", "sonnet", "--allowedTools", "mcp__coordboard"]);

        var resumed = claude.Build(@"D:\repo", "next", sessionId: "s-123");
        resumed.ArgumentList.ShouldBe(["-p", "next", "--output-format", "stream-json", "--verbose", "--resume", "s-123", "--allowedTools", "mcp__coordboard"]);

        var kilo = new KiloCli();
        var kResumed = kilo.Build(@"D:\repo", "next", sessionId: "ses_1", model: "x/y");
        kResumed.FileName.ShouldBe("kilo");
        kResumed.ArgumentList.ShouldBe(["run", "--auto", "--format", "json", "next", "--session", "ses_1", "--model", "x/y"]);
    }

    [Theory]
    [InlineData("success.ndjson", false, false)]
    [InlineData("tool-use.ndjson", false, false)]
    [InlineData("resume.ndjson", false, false)]
    [InlineData("permission-denied.ndjson", false, true)]
    [InlineData("failure.ndjson", true, false)]
    public void Claude_parser_handles_all_phase0_fixtures(string file, bool expectError, bool expectDenied)
    {
        var cli = new ClaudeCodeCli();
        var events = ParseAll(cli, "claude-code", file);
        events.ShouldNotBeEmpty();
        events.ShouldContain(e => !string.IsNullOrEmpty(e.SessionId));
        var last = events.Last(e => e.TurnCompleted);
        last.IsError.ShouldBe(expectError);
        last.PermissionDenied.ShouldBe(expectDenied);
        if (file == "tool-use.ndjson")
        {
            events.ShouldContain(e => !string.IsNullOrEmpty(e.ToolName));
        }
    }

    [Fact]
    public void Claude_stderr_classifier_handles_phase0_failure_stderr()
    {
        var cli = new ClaudeCodeCli();
        var lines = File.ReadAllLines(FixturePath("claude-code", "failure.stderr"));
        lines.Select(cli.ClassifyStderr).ShouldContain(CliFailureKind.ModelNotFound);
    }

    [Theory]
    [InlineData("success.ndjson", false, false)]
    [InlineData("tool-use.ndjson", false, false)]
    [InlineData("resume.ndjson", false, false)]
    [InlineData("permission-denied.ndjson", false, true)]
    [InlineData("permission-denied-unavailable.ndjson", false, true)]
    [InlineData("failure.ndjson", true, false)]
    public void Kilo_parser_handles_all_phase0_fixtures(string file, bool expectError, bool expectDenied)
    {
        var cli = new KiloCli();
        // CB-670: 7.8.40 has no tool_use for a denied tool; the parser needs the run's denied tools to read the text.
        var context = file == "permission-denied-unavailable.ndjson"
            ? new CliRunContext(null, ["bash", "edit", "webfetch"])
            : null;
        var events = ParseAll(cli, "kilo", file, context);
        events.ShouldNotBeEmpty();
        events.ShouldContain(e => !string.IsNullOrEmpty(e.SessionId));
        events.Any(e => e.IsError).ShouldBe(expectError);
        if (expectDenied)
        {
            // 7.8.27 flags the denial on the tool_use; 7.8.40 removes the tool and says so (CB-670).
            events.Any(e => e.PermissionDenied).ShouldBeTrue();
            events.ShouldContain(e => e.PermissionDenied && e.FailureKind == CliFailureKind.PermissionDenied);
        }
        if (file == "tool-use.ndjson")
        {
            events.ShouldContain(e => !string.IsNullOrEmpty(e.ToolName));
        }
    }

    [Fact]
    public void Kilo_reads_the_project_permission_config_into_the_run_context()
    {
        // CB-670: a project that denies bash/edit/webfetch (7.8.40 removes them) is what makes a "no Bash tool"
        // answer a denial instead of a model talking about itself.
        var dir = Path.Combine(Path.GetTempPath(), "kilo-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".kilo"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "kilo.json"),
                """{"permission":{"bash":"deny","edit":"deny","webfetch":"deny","read":true}}""");
            File.WriteAllText(Path.Combine(dir, ".kilo", "kilo.json"), """{"permissions":{"task":{"*":"deny"}}}""");

            var context = KiloCli.ContextFromProject(dir);

            context.DeniedTools!.ShouldBe(["bash", "edit", "webfetch", "task"], ignoreOrder: true);
            var line = """{"type":"text","sessionID":"s","part":{"type":"text","text":"I do not have a Bash tool available."}}""";
            new KiloCli().Parse(line, context)!.PermissionDenied.ShouldBeTrue();
            // A missing-tool sentence about a tool that was not denied is not a permission denial.
            new KiloCli().Parse(line, new CliRunContext(dir, ["webfetch"]))!.PermissionDenied.ShouldBeFalse();
            new KiloCli().Parse(line)!.PermissionDenied.ShouldBeFalse();

            // CB-670 review: a granular config denies a tool only through its catch-all.
            File.WriteAllText(Path.Combine(dir, "kilo.json"),
                """{"permission":{"bash":{"git push *":"deny","*":"allow"},"edit":{"*":"deny"}}}""");
            var granular = KiloCli.ContextFromProject(dir);
            granular.DeniedTools!.ShouldNotContain("bash");
            granular.DeniedTools!.ShouldContain("edit");

            // Talk about a denied rule is not the run saying it has no such tool.
            var talk = """{"type":"text","part":{"type":"text","text":"git push is denied here, so I stopped at the commit."}}""";
            var talk2 = """{"type":"text","part":{"type":"text","text":"The write tool is not available for docs, I edited the file instead."}}""";
            var all = new CliRunContext(dir, ["bash", "write"]);
            new KiloCli().Parse(talk, all)!.PermissionDenied.ShouldBeFalse();
            new KiloCli().Parse(talk2, all)!.PermissionDenied.ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>CB-670:</summary>
    [Fact]
    public void Kilo_marks_a_denied_tool_as_unavailable_when_the_config_denied_it()
    {
        var cli = new KiloCli();
        var lines = File.ReadAllLines(FixturePath("kilo", "permission-denied-unavailable.ndjson"));
        var denied = lines.Select(l => cli.Parse(l, new CliRunContext(null, ["bash"]))).Where(e => e is not null).ToList();
        denied.ShouldContain(e => e!.PermissionDenied && e.FailureKind == CliFailureKind.PermissionDenied);

        // The 7.8.27 tool_use shape is still accepted without any context.
        var old = ParseAll(cli, "kilo", "permission-denied.ndjson");
        old.Any(e => e.PermissionDenied).ShouldBeTrue();
    }

    [Fact]
    public async Task Registry_checks_clis_at_start_and_disables_missing_or_signed_out_ones()
    {
        var runner = new StubProcessRunner(spec =>
        {
            var p = new FakeProcess(spec);
            if (spec.FileName.Contains("claude"))
            {
                p.Emit("2.1.331 (Claude Code)");
                p.ExitWith(0);
            }
            return p;
        });

        var registry = new AgentCliRegistry(
            [new ClaudeCodeCli(), new KiloCli()],
            runner,
            cmd => cmd == "claude" ? @"C:\tools\claude.exe" : null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));

        var statuses = await registry.CheckAllAsync();
        statuses.Count.ShouldBe(2);
        registry.IsAvailable("claude-code").ShouldBeTrue();
        registry.IsAvailable("kilo-code").ShouldBeFalse();
        var kilo = statuses.Single(s => s.Name == "kilo-code");
        kilo.Available.ShouldBeFalse();
        kilo.Reason.ShouldNotBeNull().ShouldContain("kilo not found");
    }


    [Fact]
    public async Task Every_install_is_kept_and_the_newest_detected_one_is_used_by_default()
    {
        var runner = new StubProcessRunner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit(spec.FileName.Contains("KiloDesktop", StringComparison.OrdinalIgnoreCase) ? "2.0.0" : "1.0.0");
            p.ExitWith(0);
            return p;
        });
        IReadOnlyList<CliInstall> installs =
        [
            new(@"C:\Program Files\nodejs\kilo.cmd", "npm global"),
            new(@"C:\Users\me\AppData\Local\KiloDesktop\app-1.2\resources\kilo\windows-x64-baseline\bin\kilo.exe", "Kilo Desktop"),
        ];
        var registry = new AgentCliRegistry([new KiloCli()], runner, _ => null, configuredPath: _ => null,
            installs: (_, _) => Task.FromResult(installs));

        var status = (await registry.CheckAllAsync()).Single(s => s.Name == "kilo-code");

        status.Available.ShouldBeTrue();
        status.Source.ShouldBe("detected at Kilo Desktop");
        status.Version.ShouldBe("2.0.0");
        status.Candidates.ShouldNotBeNull();
        status.Candidates!.Count.ShouldBe(2);
        status.Candidates.ShouldContain(c => c.Source == "npm global" && !c.InUse && c.Runs);
        status.Candidates.ShouldContain(c => c.Source == "Kilo Desktop" && c.InUse && c.Version == "2.0.0");
    }

    [Fact]
    public async Task PATH_wins_over_a_newer_detected_install()
    {
        var runner = new StubProcessRunner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit(spec.FileName.Contains("KiloDesktop", StringComparison.OrdinalIgnoreCase) ? "9.0.0" : "1.0.0");
            p.ExitWith(0);
            return p;
        });
        var registry = new AgentCliRegistry([new KiloCli()], runner, _ => @"C:\path\kilo.exe", configuredPath: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([new(@"C:\KiloDesktop\kilo.exe", "Kilo Desktop")]));

        var status = (await registry.CheckAllAsync()).Single(s => s.Name == "kilo-code");

        status.Source.ShouldBe("PATH");
        status.Path.ShouldBe(@"C:\path\kilo.exe");
    }

    [Fact]
    public async Task A_detected_path_is_handed_to_the_resolver_for_runs()
    {
        using var scope = CommandResolver.Isolate(); // CB-1318: other classes' registries can't clear "claude" mid-test
        var path = Path.Combine(Path.GetTempPath(), "claude-cb654-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllText(path, "");
        var runner = new StubProcessRunner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit("2.1.331 (Claude Code)");
            p.ExitWith(0);
            return p;
        });
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, _ => null, configuredPath: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([new(path, "~/.local/bin")]));

        var status = (await registry.CheckAllAsync()).Single(s => s.Name == "claude-code");

        status.Source.ShouldBe("detected at ~/.local/bin");
        status.Path.ShouldBe(path);
        CommandResolver.TryFind("claude").ShouldBe(path);
    }
    [Fact]
    public async Task The_machine_self_check_runs_once_for_every_caller_and_never_blocks_them()
    {
        // CB-557: every project's worker asks; one --version check per CLI runs, in the background.
        var started = 0;
        var gate = new TaskCompletionSource();
        var runner = new StubProcessRunner(spec =>
        {
            Interlocked.Increment(ref started);
            var p = new FakeProcess(spec);
            _ = gate.Task.ContinueWith(_ =>
            {
                p.Emit("2.1.331 (Claude Code)");
                p.ExitWith(0);
            }, TaskScheduler.Default);
            return p;
        });
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, _ => @"C:\tools\claude.exe", checkTimeout: TimeSpan.FromSeconds(30), installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));

        var first = registry.EnsureCheckedAsync();
        var second = registry.EnsureCheckedAsync();

        second.ShouldBeSameAs(first);
        first.IsCompleted.ShouldBeFalse("the callers go on while --version is still running");
        gate.SetResult();
        (await first).Single().Available.ShouldBeTrue();
        (await registry.EnsureCheckedAsync()).Count.ShouldBe(1);
        started.ShouldBe(1);
    }

    [Fact]
    public async Task Registry_times_out_hanging_version_check_kills_process_and_marks_disabled()
    {
        FakeProcess? hanging = null;
        var runner = new StubProcessRunner(spec =>
        {
            hanging = new FakeProcess(spec);
            return hanging;
        });

        var registry = new AgentCliRegistry(
            [new ClaudeCodeCli()],
            runner,
            _ => @"C:\tools\claude.exe",
            checkTimeout: TimeSpan.FromMilliseconds(50),
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));

        var statuses = await registry.CheckAllAsync();
        statuses.Count.ShouldBe(1);
        registry.IsAvailable("claude-code").ShouldBeFalse();
        statuses[0].Reason.ShouldBe("--version timed out");
        hanging.ShouldNotBeNull();
        hanging.Killed.ShouldBeTrue();
    }

    [Fact]
    public void Kilo_template_adapter_uses_auto_json_and_parses_phase0_fixtures()
    {
        var adapter = new TemplateAdapter("kilo-code", DefaultAdapters.All["kilo-code"]);
        var spec = adapter.Build(new RunContext("kilo-dev", "CB", "x/y", Guid.NewGuid(), true, "do work", @"D:\repo", "tok", "http://127.0.0.1:7788/mcp"));
        spec.FileName.ShouldBe("kilo");
        spec.Args.ShouldBe(["run", "--auto", "--format", "json", "do work", "-m", "x/y"]);

        var usage = new RunUsage();
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        foreach (var line in File.ReadLines(FixturePath("kilo", "tool-use.ndjson")))
        {
            adapter.ParseLine(line, usage, now);
        }

        usage.ToolCalls.ShouldBe(1);
        usage.ToolsUsed.ShouldContain("write");
        usage.FilesWritten.ShouldContain("kilo.txt");
        usage.TokensIn.ShouldNotBeNull().ShouldBeGreaterThan(0);
        usage.TokensOut.ShouldNotBeNull().ShouldBeGreaterThan(0);
        usage.LastText.ShouldBe("Created kilo.txt with \"hi\".");
        usage.ExternalSessionId.ShouldBe("ses_dd5a85623ffeKk2Mss32bIwBI4");
        usage.LimitHit.ShouldBeFalse();

        var resumed = adapter.Build(new RunContext("kilo-dev", "CB", "x/y", Guid.NewGuid(), false, "continue", @"D:\repo", "tok", "http://127.0.0.1:7788/mcp", CliSessionId: usage.ExternalSessionId));
        resumed.Args.ShouldBe(["run", "--auto", "--format", "json", "--session", "ses_dd5a85623ffeKk2Mss32bIwBI4", "continue", "-m", "x/y"]);

        // Without an external session ID yet, resume falls back to FreshArgs instead of passing an empty --session.
        var fallback = adapter.Build(new RunContext("kilo-dev", "CB", "x/y", Guid.NewGuid(), false, "continue", @"D:\repo", "tok", "http://127.0.0.1:7788/mcp"));
        fallback.Args.ShouldBe(["run", "--auto", "--format", "json", "continue", "-m", "x/y"]);
    }

    [Fact]
    public async Task AgentHost_captures_kilo_session_id_and_passes_it_on_resume()
    {
        using var h = new HostHarness(c => c.Agents["kilo-dev"] = new AgentLocalConfig { App = "kilo-code" });
        h.AddAgent("kilo-dev");
        var sesLine = """{"type":"step_finish","sessionID":"ses_kilo_abc123","part":{"reason":"stop","cost":0,"tokens":{"input":10,"output":2,"cache":{"read":0,"write":0}}}}""";

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), "kilo-dev", sesLine);
        await h.RunOnceAsync(1, TimeSpan.FromMinutes(1), "kilo-dev", sesLine);

        h.Runner.Started.Count.ShouldBe(2);
        h.Runner.Started[0].Spec.Args.ShouldNotContain("--session");
        h.Runner.Started[1].Spec.Args.ShouldContain("--session");
        h.Runner.Started[1].Spec.Args.ShouldContain("ses_kilo_abc123");
    }

    [Fact]
    public void Goose_build_produces_fresh_and_resumed_arguments_and_parses_its_fixtures()
    {
        var goose = new GooseCli();
        (goose.Name, goose.Provider, goose.Command).ShouldBe(("goose", "goose", "goose"));
        goose.Build("/work", "do work").ArgumentList.ShouldBe(["run", "--output-format", "stream-json", "--text", "do work"]);
        goose.Build("/work", "next", sessionId: "20261219_2", model: "m1").ArgumentList
            .ShouldBe(["run", "--output-format", "stream-json", "--resume", "--session-id", "20261219_2", "--text", "next", "--model", "m1"]);

        var success = ParseAll(goose, "goose", "success.stream.jsonl");
        success.ShouldContain(e => e.SessionId == "20261219_2");
        success.ShouldContain(e => e.Text == "pong");
        var done = success.Single(e => e.TurnCompleted);
        (done.IsError, done.TokensIn, done.TokensOut).ShouldBe((false, 8603L, 4L));

        var tools = ParseAll(goose, "goose", "tool-use.stream.jsonl");
        // One line of this fixture carries two toolRequest blocks (write, shell); a CLI event carries the first, while
        // GooseAdapterTests reads every block through the adapter parser.
        tools.Where(e => e.ToolName is not null).Select(e => e.ToolName).ShouldBe(["write"]);
        tools.ShouldContain(e => e.ToolName == "write" && e.ToolTarget == "<workspace>/combined.txt");
        tools.ShouldContain(e => e.Text == "done");

        var failure = ParseAll(goose, "goose", "failure.stream.jsonl");
        failure.ShouldContain(e => e.IsError && e.FailureKind != CliFailureKind.None);
        failure.Where(e => e.IsError).ShouldAllBe(e => e.ErrorMessage!.Contains("Model not exist"));
        new GooseCli().ClassifyStderr(File.ReadLines(FixturePath("goose", "failure.stream.jsonl")).Last())
            .ShouldBe(CliFailureKind.None); // the stderr text is a provider error, not a known limit
        new AgentCliRegistry([new GooseCli()]).Get("Goose").ShouldBeOfType<GooseCli>();
    }

    [Fact]
    public void OpenCode_build_produces_fresh_and_resumed_arguments_and_parses_its_fixtures()
    {
        var opencode = new OpenCodeCli();
        (opencode.Name, opencode.Provider, opencode.Command).ShouldBe(("opencode", "opencode", "opencode"));
        opencode.Build("/work", "do work").ArgumentList.ShouldBe(["run", "--format", "json", "--auto", "do work"]);
        opencode.Build("/work", "next", sessionId: "ses_1", model: "p/m").ArgumentList
            .ShouldBe(["run", "--format", "json", "--auto", "--session", "ses_1", "--model", "p/m", "next"]);

        var success = ParseAll(opencode, "opencode", "success.stream.jsonl");
        success.ShouldContain(e => e.SessionId == "ses_d743fc874ffeY8cYqpPcp0TB4q");
        success.ShouldContain(e => e.Text == "pong");
        var done = success.Single(e => e.TurnCompleted);
        (done.IsError, done.TokensIn, done.TokensOut).ShouldBe((false, 9904L, 27L));

        var tools = ParseAll(opencode, "opencode", "tool-use.stream.jsonl");
        tools.Where(e => e.ToolName is not null).Select(e => e.ToolName).ShouldBe(["write", "shell"]);

        var failure = ParseAll(opencode, "opencode", "failure.stream.jsonl");
        failure.ShouldContain(e => e.IsError && e.ErrorMessage!.Contains("Model unavailable: no-such/model-x"));

        var denied = ParseAll(opencode, "opencode", "permission-denied.stream.jsonl", new CliRunContext(null, ["shell"]));
        denied.ShouldContain(e => e.PermissionDenied && e.FailureKind == CliFailureKind.PermissionDenied);
        new AgentCliRegistry([new OpenCodeCli()]).Get("OpenCode").ShouldBeOfType<OpenCodeCli>();
    }

    [Fact]
    public void Codex_build_produces_fresh_and_resumed_arguments_and_parses_its_fixtures()
    {
        var codex = new CodexCli();
        (codex.Name, codex.Provider, codex.Command).ShouldBe(("codex", "openai", "codex"));
        var fresh = codex.Build("/work", "do work");
        fresh.ArgumentList.ShouldBe(["exec", "--json", "-"]);
        fresh.StdIn.ShouldBe("do work");
        codex.Build("/work", "next", sessionId: "019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b", model: "m").ArgumentList
            .ShouldBe(["exec", "resume", "019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b", "--json", "--model", "m", "-"]);

        var success = ParseAll(codex, "codex", "success.stream.jsonl");
        success.ShouldContain(e => e.SessionId == "019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b");
        success.ShouldContain(e => e.Text == "pong");
        var done = success.Single(e => e.TurnCompleted);
        (done.IsError, done.TokensIn, done.TokensOut).ShouldBe((false, 24763L, 122L));

        var tools = ParseAll(codex, "codex", "tool-use.stream.jsonl");
        tools.Where(e => e.ToolName is not null).Select(e => e.ToolName)
            .ShouldBe(["command_execution", "file_change", "mcp_tool_call"]);
        tools.ShouldContain(e => e.ToolName == "command_execution" && e.ToolTarget == "/bin/bash -lc 'echo codex-tool-ok'");
        tools.ShouldContain(e => e.ToolName == "file_change" && e.ToolTarget == "/work/hello.txt");
        tools.ShouldContain(e => e.ToolName == "mcp_tool_call" && e.ToolTarget == "coordboard.board_status");

        var failure = ParseAll(codex, "codex", "failure.stream.jsonl");
        failure.ShouldContain(e => e.IsError && e.ErrorMessage == "stream error: exceeded retry limit");
        codex.ClassifyStderr("Error: Not logged in. Run `codex login` or set CODEX_API_KEY.").ShouldBe(CliFailureKind.Auth);
        new AgentCliRegistry([new CodexCli()]).Get("Codex").ShouldBeOfType<CodexCli>();
    }

    private sealed class StubProcessRunner(Func<ProcessSpec, FakeProcess> onStart) : IProcessRunner
    {
        public IAgentProcess Start(ProcessSpec spec) => onStart(spec);
    }
}
