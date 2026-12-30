using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Agents.Claude;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-4345: every agent learns at the start how to work with few approval questions — in one short text worded in its app's
/// tools for runs, consoles and windows, counted in the start budget, and offered as starter <c>AGENTS.md</c> in setup and
/// the readiness check without ever changing an existing file.
/// </summary>
public sealed class WorkGuidanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb4345-" + Guid.NewGuid().ToString("N"));

    public WorkGuidanceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // a locked temp file is left for the OS to clean
        }
    }

    [Theory]
    [InlineData("claude-code", "Write/Edit", "Read/Grep/Glob", "Bash")]
    [InlineData("kilo-code", "write/edit", "read/grep/glob", "bash")]
    [InlineData("opencode", "write/edit", "read/grep/glob", "bash")]
    [InlineData("codex", "apply_patch", "your reading tools", "shell")]
    [InlineData("gemini-cli", "write_file/replace", "read_file/grep/glob", "run_shell_command")]
    [InlineData("antigravity", "write_to_file/replace_file_content/multi_replace_file_content", "view_file/grep_search/find_by_name", "run_command")]
    [InlineData("goose", "text_editor", "text_editor", "shell")]
    [InlineData(null, "your file tools", "your reading tools", "the shell")]
    public void CB4345_start_text_covers_every_rule_in_each_apps_tool_words_and_fits_the_budget(string? app, string fileTools, string readTools, string shellTool)
    {
        var text = WorkGuidance.For(app);

        text.Length.ShouldBeLessThanOrEqualTo(WorkGuidance.Budget);
        text.ShouldContain(WorkGuidance.Heading);
        text.ShouldContain(fileTools);
        text.ShouldContain(readTools);
        text.ShouldContain(shellTool);
        text.ShouldContain("only inside your own work folder");
        text.ShouldContain(shellTool == "the shell" ? "one command per shell call" : $"one command per {shellTool} call");
        text.ShouldNotContain("per the shell call");
        text.ShouldContain("never /tmp");
        text.ShouldContain("Collect files before sending");
        text.ShouldContain("git push origin <branch name>");
        text.ShouldContain("one short command");

        var singleLine = WorkGuidance.ForSingleLine(app);
        singleLine.AsSpan().IndexOfAny("\r\n").ShouldBe(-1);
        singleLine.ShouldContain("git push origin <branch name>");

        var batch = WorkGuidance.ForBatch(app);
        batch.AsSpan().IndexOfAny("\r\n\"%&|<>^!").ShouldBe(-1);
        batch.ShouldContain("git push origin BRANCH");
    }

    [Fact]
    public async Task CB4345_claude_run_console_and_window_carry_the_same_guidance_and_count_in_start_budget()
    {
        var ct = TestContext.Current.CancellationToken;
        var work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        using var h = new HostHarness(cfg => cfg.Agents["claude-1"] = new AgentLocalConfig { WorkDir = work, App = "claude-code" });
        h.AddAgent("claude-1", app: "claude-code");
        var expected = WorkGuidance.For("claude-code");
        var expectedWindow = WorkGuidance.ForSingleLine("claude-code");

        var run = await h.Host.ClaudeStartArgsAsync("claude-1", ClaudeStartKind.Run, null, peek: true, ct: ct);
        var console = await h.Host.ClaudeStartArgsAsync("claude-1", ClaudeStartKind.Console, null, peek: true, ct: ct);
        var window = await h.Host.ClaudeStartArgsAsync("claude-1", ClaudeStartKind.Window, null, peek: true, ct: ct);

        var runArgs = run.Before(["-p"]);
        runArgs.ShouldContain("--append-system-prompt=" + expected);
        console.Meta!["systemPrompt"]!["append"]!.GetValue<string>().ShouldBe(expected);
        var plannedWindow = ClaudeWindow.Plan(h.Config, "claude-1", work, null, @"C:\bin\coordboard-client.exe", out _, window)!;
        plannedWindow.Args.ShouldContain("--append-system-prompt=" + expectedWindow);
        plannedWindow.Args.ShouldAllBe(a => !a.Contains('\n') && !a.Contains('\r'));

        // User's append-system-prompt + client's start guidance must stay within ClaudeStartArgs.MaxLength (8000).
        var maxUser = ClaudeStartArgs.MaxLength - expected.Length - 2;
        var ctx = new ClaudeStartContext(h.Config.Current, null, ClaudeStartKind.Run);
        ClaudeStartArgs.Build(new Dictionary<string, JsonElement> { ["append-system-prompt"] = JsonSerializer.SerializeToElement(new string('a', maxUser)) }, null, ctx)
            .Error.ShouldBeNull();
        ClaudeStartArgs.Build(new Dictionary<string, JsonElement> { ["append-system-prompt"] = JsonSerializer.SerializeToElement(new string('a', maxUser + 1)) }, null, ctx)
            .Error.ShouldNotBeNull().ShouldContain("8000");
    }

    [Fact]
    public void CB4345_windows_npm_claude_cmd_with_real_exe_sets_program_even_without_user_options()
    {
        var npm = Directory.CreateDirectory(Path.Combine(_root, "npm-with-exe")).FullName;
        var cmd = Path.Combine(npm, "claude.cmd");
        File.WriteAllText(cmd, "@echo off\r\n");
        var real = Path.Combine(npm, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(real)!);
        File.WriteAllText(real, "");

        var run = ClaudeStartArgs.None.WithMode(false, root: false).WithGuidance(ClaudeStartKind.Run, cmd, windows: true);
        run.Program.ShouldBe(real);
        var runArgs = run.Before(["-p"]);
        runArgs.ShouldContain("--append-system-prompt=" + WorkGuidance.For("claude-code"));
        Should.NotThrow(() => SafeStart.For(run.Program!, runArgs, windows: true));

        var cfg = new ConfigStore(Path.Combine(_root, "client-1.json"));
        var work = Directory.CreateDirectory(Path.Combine(_root, "win-work")).FullName;
        var window = ClaudeStartArgs.None.WithMode(false, root: false).WithGuidance(ClaudeStartKind.Window, cmd, windows: true);
        window.Program.ShouldBe(real);
        var planned = ClaudeWindow.Plan(cfg, "claude-1", work, null, @"C:\bin\coordboard-client.exe", out _, window)!;
        planned.Program.ShouldBe(real);
        planned.Args.ShouldContain("--append-system-prompt=" + WorkGuidance.ForSingleLine("claude-code"));
        Should.NotThrow(() => SafeStart.For(planned.Program!, planned.Args, windows: true));
    }

    [Fact]
    public void CB4345_windows_batch_only_claude_cmd_joins_user_append_prompt_with_space_and_passes_safe_start()
    {
        var npm = Directory.CreateDirectory(Path.Combine(_root, "npm-cmd-only")).FullName;
        var cmd = Path.Combine(npm, "claude.cmd");
        File.WriteAllText(cmd, "@echo off\r\n");
        var batch = WorkGuidance.ForBatch("claude-code");

        // No user options: stays on claude.cmd with single-line batch-safe guidance.
        var plainRun = ClaudeStartArgs.None.WithMode(false, root: false).WithGuidance(ClaudeStartKind.Run, cmd, windows: true);
        plainRun.Program.ShouldBeNull();
        var plainArgs = plainRun.Before(["-p"]);
        plainArgs.ShouldContain("--append-system-prompt=" + batch);
        Should.NotThrow(() => SafeStart.For(cmd, plainArgs, windows: true));

        // With user append-system-prompt: joined by a space (no line break), so SafeStart accepts claude.cmd.
        var cfg = new ClientConfig();
        foreach (var kind in new[] { ClaudeStartKind.Run, ClaudeStartKind.Window })
        {
            var built = ClaudeStartArgs.Build(
                    new Dictionary<string, JsonElement> { ["append-system-prompt"] = JsonSerializer.SerializeToElement("Always be brief.") },
                    null,
                    new ClaudeStartContext(cfg, null, kind, Program: cmd))
                .WithMode(false, root: false)
                .WithGuidance(kind, cmd, windows: true);
            built.Error.ShouldBeNull();
            built.Program.ShouldBeNull();
            var args = built.Before(["-p"]);
            var append = args.Single(a => a.StartsWith("--append-system-prompt=", StringComparison.Ordinal));
            append.ShouldBe("--append-system-prompt=Always be brief. " + batch);
            append.AsSpan().IndexOfAny("\r\n\"%&|<>^!").ShouldBe(-1);
            Should.NotThrow(() => SafeStart.For(cmd, args, windows: true));
        }
    }

    [Fact]
    public async Task CB4345_non_claude_console_decides_guidance_from_session_resumed_and_skips_slash_commands()
    {
        var work = Directory.CreateDirectory(Path.Combine(_root, "codex-work")).FullName;
        var acp = new ConsoleSessionTests.FakeAcp();
        var memory = new ConsoleSessionMemory(null);
        using var h = new HostHarness(cfg => cfg.Agents["codex-1"] = new AgentLocalConfig { WorkDir = work, App = "codex", Acp = "fake-acp" });
        h.AddAgent("codex-1", app: "codex");
        var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock, memory);
        h.Host.AttachConsole(manager);

        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync("codex-1", sessionId)).Status.ShouldBe("done");

        // A slash command must stay first in the text, without guidance prepended before it.
        (await manager.PromptAsync("codex-1", sessionId, "/help", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session is not null && acp.Session.Prompts.Count == 1);
        acp.Session!.Prompts[0].ShouldBe("/help");

        // The first normal prompt gets codex-worded work guidance; the next normal prompt does not repeat it.
        (await manager.PromptAsync("codex-1", sessionId, "fix the bug", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 2);
        acp.Session!.Prompts[1].ShouldBe(WorkGuidance.Prepend("codex", "fix the bug"));

        (await manager.PromptAsync("codex-1", sessionId, "follow up", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 3 && !manager.IsTurnRunning("codex-1"));
        acp.Session!.Prompts[2].ShouldBe("follow up");

        // When the session drops and reopen opens a NEW conversation (Resumed = false), guidance is sent again.
        acp.Forgets = true;
        var first = acp.Session!;
        first.Die("process exited");
        await HostHarness.Eventually(() => first.Disposed);

        (await manager.PromptAsync("codex-1", sessionId, "after crash", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => !ReferenceEquals(acp.Session, first) && acp.Session!.Prompts.Count == 1 && !manager.IsTurnRunning("codex-1"));
        acp.Session!.Resumed.ShouldBeFalse();
        acp.Session!.Prompts[0].ShouldBe(WorkGuidance.Prepend("codex", "after crash"));

        // When the session drops and reopen RESUMES the same conversation (Resumed = true), guidance is NOT repeated.
        acp.Forgets = false;
        var second = acp.Session!;
        second.Die("network blip");
        await HostHarness.Eventually(() => second.Disposed);

        (await manager.PromptAsync("codex-1", sessionId, "after resume", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => !ReferenceEquals(acp.Session, second) && acp.Session!.Prompts.Count == 1);
        acp.Session!.Resumed.ShouldBeTrue();
        acp.Session!.Prompts[0].ShouldBe("after resume");

        await manager.CloseAsync("codex-1", "test");

        // Adopted console (has a remembered AcpSessionId) where session/load fails (Forgets = true -> Resumed = false):
        // must still send guidance on its first prompt.
        var adoptedId = Guid.NewGuid();
        var mem2 = new ConsoleSessionMemory(null);
        mem2.TurnStarted("codex-1", new RememberedConsole(adoptedId, 5, "old-acp-id", h.Clock.GetUtcNow()));
        var acp2 = new ConsoleSessionTests.FakeAcp { Forgets = true };
        var manager2 = new ConsoleSessionManager(acp2, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock, mem2);
        h.Host.AttachConsole(manager2);

        (await manager2.PromptAsync("codex-1", adoptedId, "continue work", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp2.Session is not null && acp2.Session.Prompts.Count == 1);
        acp2.Resumes.ShouldContain("old-acp-id");
        acp2.Session!.Resumed.ShouldBeFalse();
        acp2.Session!.Prompts[0].ShouldBe(WorkGuidance.Prepend("codex", "continue work"));

        await manager2.CloseAsync("codex-1", "test");
    }

    [Fact]
    public void CB4345_prompt_builder_adds_app_worded_guidance_when_requested()
    {
        var claim = new ClaimResponse([], null, "", null, false);

        var codex = PromptBuilder.Build("codex-1", "CB", null, null, claim, app: "codex", includeGuidance: true);
        codex.ShouldContain("apply_patch");
        codex.ShouldContain("never /tmp");
        codex.ShouldContain("git push origin <branch name>");

        var plain = PromptBuilder.Build("claude-1", "CB", null, null, claim);
        plain.ShouldNotContain(WorkGuidance.Heading);
    }

    [Fact]
    public void CB4345_try_write_starter_creates_agents_md_when_missing_and_never_changes_existing_files()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        WorkGuidance.TryWriteStarter(empty, "claude-code", out var path, out var existing).ShouldBeTrue();
        existing.ShouldBeNull();
        path.ShouldBe(Path.Combine(empty, "AGENTS.md"));
        var content = File.ReadAllText(path);
        content.ShouldContain(WorkGuidance.For("claude-code"));

        // Running again leaves the existing AGENTS.md untouched.
        File.WriteAllText(path, "custom rules\n");
        WorkGuidance.TryWriteStarter(empty, "claude-code", out _, out var already).ShouldBeFalse();
        already.ShouldBe("AGENTS.md");
        File.ReadAllText(path).ShouldBe("custom rules\n");

        // A folder with CLAUDE.md is also left untouched.
        var hasClaude = Directory.CreateDirectory(Path.Combine(_root, "claude-only")).FullName;
        var claudeMd = Path.Combine(hasClaude, "CLAUDE.md");
        File.WriteAllText(claudeMd, "my claude rules\n");
        WorkGuidance.TryWriteStarter(hasClaude, "claude-code", out _, out var claudeExisting).ShouldBeFalse();
        claudeExisting.ShouldBe("CLAUDE.md");
        File.Exists(Path.Combine(hasClaude, "AGENTS.md")).ShouldBeFalse();
        File.ReadAllText(claudeMd).ShouldBe("my claude rules\n");
    }

    [Fact]
    public async Task CB4345_readiness_offers_write_instructions_when_missing_and_refuses_when_file_exists()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "agent-folder")).FullName;
        using var h = new HostHarness(cfg => cfg.Agents["claude-1"] = new AgentLocalConfig { WorkDir = folder, App = "claude-code" });
        h.AddAgent("claude-1", app: "claude-code");
        var git = new FakeGit();
        using var rules = new WorkRulesService(h.Host, h.Config, git, h.Runner, new AdapterFactory(h.Config), h.Log, h.Clock);

        var before = rules.Readiness("claude-1").Items.Single(i => i.Key == ReadinessKeys.Instructions);
        before.State.ShouldBe(ReadinessStates.Missing);
        before.Action.ShouldBe(ReadinessStates.WriteInstructions);

        var created = await rules.WriteInstructionsAsync("claude-1", CancellationToken.None);
        created.Status.ShouldBe("done");
        File.ReadAllText(Path.Combine(folder, "AGENTS.md")).ShouldContain(WorkGuidance.For("claude-code"));

        // Second call refuses and never modifies the file.
        File.WriteAllText(Path.Combine(folder, "AGENTS.md"), "owner text\n");
        var second = await rules.WriteInstructionsAsync("claude-1", CancellationToken.None);
        second.Status.ShouldBe("refused");
        File.ReadAllText(Path.Combine(folder, "AGENTS.md")).ShouldBe("owner text\n");
    }

    [Fact]
    public async Task CB4345_setup_wizard_offers_starter_agents_md_only_when_folder_has_none()
    {
        var missingBackend = new WizardFakeBackend { HasInstructionsValue = false };
        var acceptConsole = new WizardConsole(new StringReader(""));
        var exit = await new SetupWizard(acceptConsole, missingBackend).RunAsync(new SetupWizardOptions(Yes: true));
        exit.ShouldBe(0, acceptConsole.Output.ToString());
        missingBackend.WroteInstructions.ShouldBeTrue();
        acceptConsole.Output.ToString().ShouldContain("Create starter AGENTS.md");

        var existingBackend = new WizardFakeBackend { HasInstructionsValue = true };
        var skipConsole = new WizardConsole(new StringReader(""));
        (await new SetupWizard(skipConsole, existingBackend).RunAsync(new SetupWizardOptions(Yes: true))).ShouldBe(0);
        existingBackend.WroteInstructions.ShouldBeFalse();
        skipConsole.Output.ToString().ShouldNotContain("Create starter AGENTS.md");
    }

    private sealed class FakeGit : IGitCommands
    {
        public string? Run(string workingDirectory, params string[] args) => null;
    }

    private sealed class WizardConsole(TextReader reader) : ISetupConsole
    {
        public StringWriter Output { get; } = new();
        public TextReader Reader => reader;
        public TextWriter Writer => Output;
    }

    private sealed class WizardFakeBackend : ISetupBackend
    {
        public bool HasInstructionsValue { get; set; }
        public bool WroteInstructions { get; private set; }
        public string ConfigPath => "/cfg/client.json";
        public int Port => 7788;
        public string? Server => "https://board.test";
        public string? Project => "CB";
        public string DefaultFolder => "/work/cb";
        public string LocalPageUrl => "http://127.0.0.1:7788/?t=x";
        public Task<bool> IsSignedInAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<SetupCli>> DetectClisAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SetupCli>>([new("claude-code", "Claude Code", true, "2.1", "/bin/claude", null)]);
        public Task<IReadOnlyList<DetectedApp>> DetectAppsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DetectedApp>>([new("claude-code", "Claude Code", ".mcp.json", "claude", "/bin/claude")]);
        public string? AgentIn(string app, string folder) => null;
        public Task SavePortAsync(int port, CancellationToken ct = default) => Task.CompletedTask;
        public Task ConfigureAsync(string server, string project, CancellationToken ct = default) => Task.CompletedTask;
        public Task<SetupSignIn> SignInAsync(bool code, Action<string> say, CancellationToken ct = default) => Task.FromResult(new SetupSignIn(true));
        public Task<CliInstallResult> InstallCliAsync(string cli, CancellationToken ct = default) =>
            Task.FromResult(new CliInstallResult(cli, CliInstallService.Installed, "ok", "/bin/" + cli, "1.0.0", null));
        public Task<AgentSetupResult> SetupAgentAsync(AgentSetupRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AgentSetupResult("claude-1", request.App, request.Folder, true, true, ".mcp.json", new ConnectionTest(true, "ok"), false, null, HasInstructionsValue));
        public bool HasInstructions(string folder) => HasInstructionsValue;
        public Task<string?> WriteStarterInstructionsAsync(string folder, string app, CancellationToken ct = default)
        {
            WroteInstructions = true;
            return Task.FromResult<string?>(Path.Combine(folder, WorkGuidance.FileName));
        }
        public Task<IReadOnlyList<string>> WriteAliasesAsync(bool force, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<SetupDoctorResult> RunDoctorAsync(CancellationToken ct = default) => Task.FromResult(new SetupDoctorResult(true, []));
    }
}
