using System.Diagnostics;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Agents.Claude;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Server;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3615: how a Claude Code agent starts, with permission checks or in bypass mode, is what a person chose on the board. The
/// client asks before every start and says the answer on the command line; anything but a clear yes is "with checks".
/// </summary>
public sealed class ClaudeStartModeTests : IDisposable
{
    private const string Handle = "claude-dev";
    private static readonly StartModeAnswer Bypass = new(StartModeAnswer.Bypass, "chosen", "Amr", new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero));
    private static readonly StartModeAnswer Checks = new(StartModeAnswer.Checks, "chosen");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb3615-" + Guid.NewGuid().ToString("N"));
    private readonly string _work;
    private readonly string _home;

    public ClaudeStartModeTests()
    {
        _work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        _home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a locked temp file is left for the OS to clean
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string? ModeOf(IEnumerable<string> args) => args.Single(a => a.StartsWith("--permission-mode"))["--permission-mode=".Length..];

    private static Dictionary<string, JsonElement> Option(string name, object value) => new() { [name] = JsonSerializer.SerializeToElement(value) };

    private HostHarness Harness(StartModeAnswer? answer, string app = "claude-code", string? acp = "none", Action<AgentLocalConfig>? agent = null, Action<AdapterConfig>? adapter = null)
    {
        var program = Path.Combine(_root, "claude-here.exe");
        File.WriteAllText(program, "");
        var h = new HostHarness(cfg =>
        {
            var claude = DefaultAdapters.Resolve(new ClientConfig(), "claude-code");
            var own = new AdapterConfig
            {
                Command = program, FreshArgs = [.. claude.FreshArgs], ResumeArgs = [.. claude.ResumeArgs], ModelArgs = claude.ModelArgs,
                ReadOnlyArgs = claude.ReadOnlyArgs, PromptVia = claude.PromptVia, Parser = claude.Parser,
            };
            adapter?.Invoke(own);
            cfg.Adapters["claude-code"] = own;
            var local = new AgentLocalConfig { WorkDir = _work, Acp = acp };
            agent?.Invoke(local);
            cfg.Agents[Handle] = local;
        }, claudeHome: _home);
        h.AddAgent(Handle, app: app);
        h.Api.StartMode = _ => answer;
        return h;
    }

    private static async Task<IReadOnlyList<string>> RunAsync(HostHarness h)
    {
        var (_, process) = await h.StartRunAsync(Handle);
        var args = process.Spec.Args;
        process.ExitWith(0);
        return args;
    }

    private void UserSettings(string mode) =>
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_home, ".claude")).FullName, "settings.json"), JsonSerializer.Serialize(new { permissions = new { defaultMode = mode } }));

    [Theory]
    [InlineData("checks", "manual")]
    [InlineData("bypass", "bypassPermissions")]
    public async Task A_run_starts_as_the_board_says_and_is_asked_about_once(string answer, string mode)
    {
        using var h = Harness(answer == "bypass" ? Bypass : Checks);

        ModeOf(await RunAsync(h)).ShouldBe(mode);

        h.Api.StartAsks.ShouldHaveSingleItem().ShouldBe((Handle, "run", false, false));
        h.Host.Find(Handle)!.StartMode.ShouldBe(answer);
    }

    [Fact]
    public async Task Every_start_asks_again_so_going_back_counts_from_the_next_one()
    {
        using var h = Harness(Bypass);
        ModeOf(await RunAsync(h)).ShouldBe("bypassPermissions");
        await h.EndedAsync(Handle);

        // Back to checks, bypass switched off for the project, a person who no longer answers for the computer: the board says "checks".
        h.Api.StartMode = _ => new StartModeAnswer(StartModeAnswer.Checks, "setting_off");
        ModeOf((await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, null, ct: Ct)).Before(["-p"])).ShouldBe("manual");
    }

    [Theory]
    [InlineData("no answer")]
    [InlineData("not reachable")]
    [InlineData("refused")]
    [InlineData("too slow")]
    [InlineData("a word this client does not know")]
    public async Task Without_a_clear_yes_a_run_is_with_checks_whatever_was_said_before(string board)
    {
        using var h = Harness(null);
        h.Host.Find(Handle)!.StartMode = StartModeAnswer.Bypass; // the last word before the client was started again
        h.Api.StartMode = _ => board switch
        {
            "no answer" => null,
            "not reachable" => throw new HttpRequestException("no route"),
            "refused" => throw new InvalidOperationException("the device is not approved"),
            "too slow" => throw new OperationCanceledException(),
            _ => new StartModeAnswer("free", "?"),
        };

        ModeOf(await RunAsync(h)).ShouldBe("manual");
    }

    [Theory]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("--allow-dangerously-skip-permissions")]
    [InlineData("--permission-mode bypassPermissions")]
    [InlineData("--permission-mode=acceptEdits")]
    public async Task A_mode_set_by_hand_never_wins_over_the_answer(string own)
    {
        UserSettings("bypassPermissions");
        using var h = Harness(Checks, agent: a => a.AcpMode = "bypassPermissions", adapter: a => a.FreshArgs = [.. a.FreshArgs, .. own.Split(' ')]);

        var args = await RunAsync(h);

        ModeOf(args).ShouldBe("manual");
        args.ShouldNotContain(a => a.Contains("skip-permissions") || a.Contains("bypass") || a == "acceptEdits");
        h.Api.StartAsks.Single().ByHand.ShouldBeTrue("the board hears it, to show it and to keep the agent going where the project allows it");
    }

    [Fact]
    public void Bypass_set_by_hand_is_found_in_each_place_and_only_for_claude_code()
    {
        using (var none = Harness(null)) none.Host.BypassSetByHand(Handle).ShouldBeFalse();
        using (var local = Harness(null, agent: a => a.AcpMode = "bypassPermissions")) local.Host.BypassSetByHand(Handle).ShouldBeTrue();
        using (var args = Harness(null, adapter: a => a.ResumeArgs = [.. a.ResumeArgs, "--dangerously-skip-permissions"])) args.Host.BypassSetByHand(Handle).ShouldBeTrue();
        UserSettings("bypassPermissions");
        using (var user = Harness(null)) user.Host.BypassSetByHand(Handle).ShouldBeTrue();
        using (var other = Harness(null, app: "fake")) other.Host.BypassSetByHand(Handle).ShouldBeFalse();
    }

    [Fact]
    public async Task Another_app_is_not_asked_about_and_starts_as_before()
    {
        using var h = Harness(Bypass, app: "fake");
        (await RunAsync(h)).ShouldNotContain(a => a.StartsWith("--permission-mode"));
        h.Api.StartAsks.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("dontAsk")]
    public void A_stricter_mode_of_this_computer_stays_with_checks(string mode)
    {
        var start = ClaudeStartArgs.None.WithMode(bypass: false, root: false);
        start.Before(["-p", "--permission-mode", mode]).ShouldBe(["-p", $"--permission-mode={mode}"]);
        start.Before(["-p", $"--permission-mode={mode}"]).ShouldBe(["-p", $"--permission-mode={mode}"]);
    }

    /// <summary>One computer where the agent can't use bypass mode, for each reason (CB-3898).</summary>
    private HostHarness CannotBypass(string reason, StartModeAnswer? answer)
    {
        var h = Harness(answer, agent: a => a.ClaudeOptions = reason == BypassUse.OwnOption ? Option("permission-mode", "plan") : null);
        h.Host.RunsAsRoot = reason == BypassUse.Root;
        if (reason == BypassUse.GitHooks)
        {
            h.Host.HooksFolder = Path.Combine(_root, "in-the-way");
            File.WriteAllText(h.Host.HooksFolder, "a file where the folder should be");
        }

        return h;
    }

    [Theory]
    [InlineData(BypassUse.Root, "manual", true)]
    [InlineData(BypassUse.Root, "manual", false)]
    [InlineData(BypassUse.OwnOption, "plan", true)]
    [InlineData(BypassUse.OwnOption, "plan", false)]
    [InlineData(BypassUse.GitHooks, "manual", true)]
    [InlineData(BypassUse.GitHooks, "manual", false)]
    public async Task CB3898_an_agent_that_cannot_use_bypass_goes_on_with_checks(string reason, string mode, bool newBoard)
    {
        using var h = CannotBypass(reason, Bypass);
        h.Api.ReadsNoBypass = newBoard;

        ModeOf(await RunAsync(h)).ShouldBe(mode, "its own chosen mode counts, as at every start with checks");

        h.Api.NoBypass.ShouldAllBe(r => r == reason);
        // The board records the start with checks; an older one, which would record one in bypass mode, hears only the question.
        h.Api.StartAsks.Select(a => a.Peek).ShouldBe(newBoard ? [true, false] : [true]);
        h.Host.StartsInBypass(Handle).ShouldBeFalse();
        h.Host.View(h.Host.Find(Handle)!).StartMode.ShouldBe("checks");
        h.Log.Snapshot().ShouldContain(e => e.Message.Contains("starts with permission checks") && e.Message.Contains(BypassUse.Say(reason)));
        var report = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, x => x, _home).Build(h.Host.Find(Handle)!);
        report.Bypass.ShouldBe(reason);
        report.Command.ShouldNotBeNull().ShouldNotContain("bypass");
        (report.CannotWorkReason ?? "").ShouldNotContain("start option");
    }

    private static readonly StartModeAnswer Auto = new(StartModeAnswer.Auto, "chosen", "Amr", new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));

    /// <summary>A Claude cloud session: the client runs as root, with this Claude Code.</summary>
    private static HostHarness InCloud(HostHarness h, string version = "2.1.358")
    {
        h.Host.RunsAsRoot = true;
        h.Host.InCloud = true;
        h.Host.ClaudeOptions = new ClaudeOptions(h.Config, new ClaudeHelp((_, argument, _) =>
            Task.FromResult<string?>(argument == "--version" ? $"{version} (Claude Code)" : "  --permission-mode <mode>  Mode")));
        return h;
    }

    private static JsonElement Permissions(string settings) => JsonDocument.Parse(settings).RootElement.GetProperty("permissions");

    private static void ShouldStayInsideAndAskNobody(JsonElement permissions)
    {
        foreach (var name in new[] { "blockWritesOutsideWorkingDirectories", "blockReadsOutsideWorkingDirectories", "denyInsteadOfPrompting" })
            permissions.GetProperty(name).GetBoolean().ShouldBeTrue(name);
    }

    [Fact]
    public async Task CB4402_in_a_cloud_session_a_run_starts_in_auto_with_its_settings_and_the_git_lock()
    {
        using var h = InCloud(Harness(Auto));

        var (_, process) = await h.StartRunAsync(Handle);
        var spec = process.Spec;
        process.ExitWith(0);

        ModeOf(spec.Args).ShouldBe("auto");
        ShouldStayInsideAndAskNobody(Permissions(spec.Args.Single(a => a.StartsWith("--settings="))["--settings=".Length..]));
        spec.Env.Values.ShouldContain("core.hooksPath");
        h.Api.Auto.ShouldAllBe(a => a == AutoUse.Open);
        h.Api.StartAsks.Select(a => a.Peek).ShouldBe([true, false], "the board records one start");
        h.Host.View(h.Host.Find(Handle)!).StartMode.ShouldBe("auto");
        var report = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, x => x, _home).Build(h.Host.Find(Handle)!);
        (report.Auto, report.Bypass).ShouldBe((AutoUse.Open, BypassUse.Root));
        report.Command.ShouldNotBeNull().ShouldContain("--permission-mode=auto");
    }

    private static void SayYes(HostHarness h) => h.Config.Update(c => c.WorkRulesFingerprint = Coordboard.Client.Setup.WorkRules.Fingerprint([]));

    private static List<string> Rules(JsonElement permissions, string name) => [.. permissions.GetProperty(name).EnumerateArray().Select(r => r.GetString()!)];

    /// <summary>The owner's list and the refusals, with the agent's folder written out (CB-4490).</summary>
    private void ShouldHoldTheOwnersRules(JsonElement permissions)
    {
        var allow = Rules(permissions, "allow");
        allow.ShouldContain("Bash(git add*)");
        allow.ShouldContain($"Bash(git push origin agent/{Handle}-*)");
        allow.ShouldContain(GivenRules.InFolder("Edit(/**)", _work));
        allow.ShouldNotContain("Edit(/**)", "in a settings file elsewhere it would name that file's own place");
        var deny = Rules(permissions, "deny");
        deny.ShouldContain(GivenRules.InFolder("Edit(/.claude/settings.local.json*)", _work));
        deny.ShouldContain("Bash(git push origin * *)");
    }

    [Fact]
    public async Task CB4490_a_run_gets_the_owners_allowed_commands_with_its_start_until_the_yes_is_taken_back()
    {
        using var h = Harness(Checks);
        SayYes(h);
        var (_, process) = await h.StartRunAsync(Handle);
        var file = process.Spec.Args.Single(a => a.StartsWith("--settings="))["--settings=".Length..];
        process.ExitWith(0);
        file.ShouldNotStartWith(_work, Case.Insensitive, "never a file of the repository");
        ShouldHoldTheOwnersRules(Permissions(await File.ReadAllTextAsync(file, Ct)));

        h.Config.Update(c => c.WorkRulesFingerprint = null);
        (await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, null, ct: Ct)).StartSettings().ShouldBeNull();
    }

    [Fact]
    public async Task CB4490_a_window_and_a_console_get_them_too_but_not_a_start_in_bypass_mode()
    {
        using var h = Harness(Checks);
        SayYes(h);
        var window = await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Window, null, ct: Ct);
        var plan = ClaudeWindow.Plan(h.Config, Handle, _work, null, "coordboard-client", out _, window).ShouldNotBeNull();
        plan.Args.Count(a => a.StartsWith("--settings")).ShouldBe(1, "Claude Code takes only one");
        var settings = plan.Settings.ShouldNotBeNull().Content;
        ShouldHoldTheOwnersRules(Permissions(settings));
        JsonDocument.Parse(settings).RootElement.GetProperty("env").EnumerateObject().ShouldNotBeEmpty("the git lock stays");

        var console = await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Console, null, ct: Ct);
        ShouldHoldTheOwnersRules(Permissions(console.Meta!["claudeCode"]!["options"]!["settings"]!.ToJsonString()));

        using var free = Harness(Bypass);
        SayYes(free);
        (await free.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, null, ct: Ct)).StartSettings().ShouldBeNull();
    }

    [Fact]
    public async Task CB4490_auto_mode_keeps_its_own_settings_beside_the_owners_rules()
    {
        using var h = InCloud(Harness(Auto));
        SayYes(h);
        var start = await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, null, ct: Ct);
        var permissions = Permissions(start.StartSettings()!.ToJsonString());
        ShouldStayInsideAndAskNobody(permissions);
        ShouldHoldTheOwnersRules(permissions);
    }

    [Fact]
    public async Task CB4490_a_settings_argument_given_by_hand_stays_the_only_one()
    {
        using var h = Harness(Checks, adapter: a => a.FreshArgs = [.. a.FreshArgs, "--settings", "mine.json"]);
        SayYes(h);
        var (_, process) = await h.StartRunAsync(Handle);
        process.ExitWith(0);
        process.Spec.Args.Count(a => a.StartsWith("--settings")).ShouldBe(1);
        process.Spec.Args.ShouldContain("mine.json");
    }

    [Fact]
    public async Task CB4490_a_start_keeps_the_rules_file_of_an_older_client_out_of_git()
    {
        Directory.CreateDirectory(Path.Combine(_work, ".git"));
        using var h = Harness(Checks);
        await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, null, peek: true, ct: Ct);
        File.Exists(Path.Combine(_work, ".git", "info", "exclude")).ShouldBeFalse("only looked at");
        await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, null, ct: Ct);
        await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, null, ct: Ct);
        File.ReadAllLines(Path.Combine(_work, ".git", "info", "exclude")).ShouldBe(["/.claude/settings.local.json*"]);
    }

    [Fact]
    public void CB4490_writing_the_rules_keeps_them_and_their_copies_out_of_git()
    {
        Directory.CreateDirectory(Path.Combine(_work, ".git"));
        Coordboard.Client.Setup.HeadlessPermissions.Apply(_work, ["Bash(git add*)"], sponsorApproved: true, Handle);
        File.ReadAllLines(Path.Combine(_work, ".git", "info", "exclude")).ShouldContain("/.claude/settings.local.json*");
    }

    [Theory]
    [InlineData("Bash(git add*)", false)]
    [InlineData("Edit(//somewhere/else/**)", false)]
    [InlineData("Edit(/**)", true)]
    public void CB4490_only_a_rule_for_the_agents_folder_is_written_out(string rule, bool changes)
    {
        var made = GivenRules.InFolder(rule, _work);
        if (!changes) made.ShouldBe(rule);
        else made.ShouldBe($"Edit(/{(OperatingSystem.IsWindows() ? "/" + char.ToLowerInvariant(_work[0]) + _work[2..].Replace('\\', '/') : _work)}/**)");
    }

    [Theory]
    [InlineData(AutoUse.NotCloud, "manual")]
    [InlineData(AutoUse.OwnOption, "plan")]
    [InlineData(AutoUse.GitHooks, "manual")]
    [InlineData(AutoUse.OldClaude, "manual")]
    public async Task CB4402_where_auto_cannot_be_used_the_agent_starts_with_checks_and_the_board_hears_why(string reason, string mode)
    {
        using var h = InCloud(CannotBypass(reason, Auto), reason == AutoUse.OldClaude ? "2.1.318" : "2.1.358");
        h.Host.InCloud = reason != AutoUse.NotCloud;

        var args = await RunAsync(h);

        ModeOf(args).ShouldBe(mode);
        args.ShouldNotContain(a => a.StartsWith("--settings"));
        h.Api.Auto.ShouldAllBe(a => a == reason);
        h.Host.AutoReport(Handle).ShouldBe(reason);
        h.Host.StartsInAuto(Handle).ShouldBeFalse();
        h.Host.View(h.Host.Find(Handle)!).StartMode.ShouldBe("checks");
        h.Log.Snapshot().ShouldContain(e => e.Message.Contains("Auto mode can't be used") && e.Message.Contains(AutoUse.Say(reason)));
    }

    [Fact]
    public async Task CB4402_settings_given_by_hand_would_take_the_place_of_the_modes_own_so_there_is_no_auto()
    {
        using var h = InCloud(Harness(Auto, adapter: a => a.FreshArgs = [.. a.FreshArgs, "--settings", "mine.json"]));
        ModeOf(await RunAsync(h)).ShouldBe("manual");
        h.Host.AutoReport(Handle).ShouldBe(AutoUse.OwnOption);
    }

    [Fact]
    public async Task CB4402_a_yes_to_bypass_never_becomes_auto()
    {
        using var h = InCloud(Harness(Bypass, agent: a => a.AcpMode = "bypassPermissions"));
        ModeOf(await RunAsync(h)).ShouldBe("manual");
        h.Host.StartsInAuto(Handle).ShouldBeFalse();
    }

    [Fact]
    public async Task CB4402_a_window_in_auto_has_one_settings_file_with_the_mode_and_the_git_lock()
    {
        using var h = InCloud(Harness(Auto));
        var chosen = await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Window, null, ct: Ct);

        var window = ClaudeWindow.Plan(new ConfigStore(Path.Combine(_root, "client.json"), h.Config.Current), Handle, _work, "c1", "/opt/coordboard-client", out _, chosen).ShouldNotBeNull();
        window.Write();

        ModeOf(window.Args).ShouldBe("auto");
        window.Args.Count(a => a.StartsWith("--settings")).ShouldBe(1);
        var text = File.ReadAllText(window.Args[window.Args.ToList().IndexOf("--settings") + 1]);
        ShouldStayInsideAndAskNobody(Permissions(text));
        text.ShouldContain("core.hooksPath");
    }

    [Fact]
    public async Task CB4402_a_console_in_auto_refuses_a_question_without_the_board_and_goes_back_to_checks()
    {
        var (h, manager, acp) = Console(Auto, "auto");
        using var host = InCloud(h);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");

        acp.AskedModes.ShouldBe(["auto"]);
        ShouldStayInsideAndAskNobody(Permissions(acp.Opens[0].Command.SessionMeta!["claudeCode"]!["options"]!["settings"]!.ToJsonString()));

        (await acp.Permissions!(EditQuestion, Ct)).ShouldBeFalse("refused at once");

        h.Api.StartMode = _ => Checks;
        (await manager.PromptAsync(Handle, null, "go on", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 1);
        acp.Session!.ModeAsks.ShouldBe(["default"]);

        // The uploads keep their order: one question at the board means that the one in Auto mode never went there.
        var asked = acp.Permissions!(EditQuestion, Ct);
        await HostHarness.Eventually(() => Uploaded(h, "permission.requested").Count > 0);
        asked.IsCompleted.ShouldBeFalse("with checks a person answers");
        Uploaded(h, "permission.requested").Count.ShouldBe(1);
        await manager.CloseAsync(Handle, "test");
        (await asked).ShouldBeFalse();
    }

    private static readonly AcpPermissionRequest EditQuestion = new("Edit", "Edit README.md", """{"toolCallId":"t1","kind":"edit"}""");

    private static List<ConsoleEventUpload> Uploaded(HostHarness h, string kind) =>
        h.Api.ConsoleUploads.SelectMany(u => u.Request.Events).Where(e => e.Kind == kind).ToList();

    [Theory]
    [InlineData("acceptEdits")] // the adapter fell back to a mode that asks less
    [InlineData("default")]
    public async Task CB4402_a_session_that_refuses_auto_goes_on_with_checks_and_asks_the_board(string current)
    {
        var (h, manager, acp) = Console(Auto, current, refuse: "this model has no Auto mode", refusedMode: "auto");
        using var host = InCloud(h);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");

        foreach (var turn in new[] { 1, 2 })
        {
            await HostHarness.Eventually(() => !manager.IsTurnRunning(Handle));
            (await manager.PromptAsync(Handle, null, "go on", "alice")).Status.ShouldBe("done");
            await HostHarness.Eventually(() => acp.Session!.Prompts.Count == turn);
        }

        acp.Session!.ModeAsks.ShouldBe(current == "default" ? ["auto"] : ["auto", "default"], "it is not tried again with every turn");
        h.Api.StartAsks.Count(a => !a.Peek).ShouldBe(1, "only the opening: the board does not hear of a turn in Auto mode that never was");
        h.Log.Snapshot().ShouldContain(e => e.Message.Contains("the session refused Auto mode"));
        await HostHarness.Eventually(() => Uploaded(h, "modes").LastOrDefault()?.Data.GetProperty("current").GetString() == "default");
        var asked = acp.Permissions!(EditQuestion, Ct);
        await HostHarness.Eventually(() => Uploaded(h, "permission.requested").Count == 1);
        await manager.CloseAsync(Handle, "test");
        (await asked).ShouldBeFalse();
    }

    [Fact]
    public async Task CB4402_a_wake_over_acp_in_auto_refuses_a_question_without_the_board()
    {
        using var h = InCloud(Harness(Auto, acp: "claude-agent-acp"));
        var acp = new ConsoleSessionTests.FakeAcp();
        h.Host.AcpClient = acp;
        h.Api.ToolAnswer = (tool, _) => tool == "acp_permission_request" ? """{"behavior":"allow","updatedInput":{}}""" : $"{tool}: ok";
        var wake = await h.Host.WakeAsync(Handle, "test");
        await wake.Run!;
        acp.AskedModes.ShouldBe(["auto"]);

        (await acp.Permissions!(EditQuestion, Ct)).ShouldBeFalse();

        lock (h.Api.ToolCalls) h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "acp_permission_request");
    }

    [Fact]
    public async Task CB4403_an_open_session_that_cannot_keep_its_conversation_stays_with_checks()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = InCloud(h);
        await TalkAsync(manager, acp);

        h.Api.StartMode = _ => Auto;
        await SayAsync(manager, "go on");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 2);

        acp.Opens.Count.ShouldBe(1);
        acp.Session!.ModeAsks.ShouldBeEmpty("never in Auto mode without the settings that go with it");
        await manager.CloseAsync(Handle, "test");
    }

    /// <summary>An open console, with checks, whose agent was asked something already.</summary>
    private static async Task TalkAsync(ConsoleSessionManager manager, ConsoleSessionTests.FakeAcp acp)
    {
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await SayAsync(manager, "hello");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 1);
    }

    private static async Task SayAsync(ConsoleSessionManager manager, string text)
    {
        await HostHarness.Eventually(() => !manager.IsTurnRunning(Handle));
        (await manager.PromptAsync(Handle, null, text, "alice")).Status.ShouldBe("done");
    }

    [Fact]
    public async Task CB4403_a_yes_reaches_an_open_session_with_its_conversation_at_the_next_prompt()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = InCloud(h);
        acp.CanReopen = true;
        await TalkAsync(manager, acp);
        var before = acp.Session!;

        h.Api.StartMode = _ => Auto;
        acp.Modes = acp.Modes! with { Current = "auto" };
        await SayAsync(manager, "go on");
        await HostHarness.Eventually(() => acp.Session != before && acp.Session!.Prompts.Count == 1);

        before.Disposed.ShouldBeTrue("never two processes in one conversation");
        acp.Resumes.ShouldBe([null, before.SessionId]);
        acp.AskedModes.ShouldBe(["default", "auto"]);
        ShouldStayInsideAndAskNobody(Permissions(acp.Opens[1].Command.SessionMeta!["claudeCode"]!["options"]!["settings"]!.ToJsonString()));
        acp.Session!.Prompts[0].ShouldBe($"{ConsoleSessionManager.ReopenedNote}\n\ngo on");
        (await acp.Permissions!(EditQuestion, Ct)).ShouldBeFalse("refused at once, nobody is asked");

        await SayAsync(manager, "and on");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 2);
        acp.Session!.Prompts[1].ShouldBe("and on");
        acp.Opens.Count.ShouldBe(2, "once is enough");
        await HostHarness.Eventually(() => Uploaded(h, "session.reconnected").Count == 1);
        Uploaded(h, "session.reconnected")[0].Data.GetProperty("resumed").GetBoolean().ShouldBeTrue();
        Uploaded(h, "session.lost").ShouldBeEmpty("it was no accident");
        Uploaded(h, "permission.requested").ShouldBeEmpty();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB4403_a_yes_reaches_an_open_session_also_with_a_wake()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = InCloud(h);
        acp.CanReopen = true;
        await TalkAsync(manager, acp);
        await HostHarness.Eventually(() => !manager.IsTurnRunning(Handle));

        h.Api.StartMode = _ => Auto;
        using var wake = manager.TryCreateWakeProcess(Handle, "new work", TimeSpan.FromMinutes(1)).ShouldNotBeNull();

        (await wake.Exit).ShouldBe(0);
        acp.Resumes.ShouldBe([null, "s1"]);
        acp.AskedModes.ShouldBe(["default", "auto"]);
        acp.Session!.Prompts.ShouldHaveSingleItem().ShouldContain("new work");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB4403_a_session_nobody_has_spoken_to_is_replaced_by_a_new_one()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = InCloud(h);
        acp.CanReopen = true;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        var before = acp.Session!;

        h.Api.StartMode = _ => Auto;
        await SayAsync(manager, "go on");
        await HostHarness.Eventually(() => acp.Session != before && acp.Session!.Prompts.Count == 1);

        acp.Resumes.ShouldBe([null, null], "the app may not have kept an empty conversation");
        acp.AskedModes.ShouldBe(["default", "auto"]);
        acp.Session!.Prompts.ShouldBe(["go on"]);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB4403_when_the_conversation_is_gone_the_prompt_runs_in_a_new_one()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = InCloud(h);
        acp.CanReopen = true;
        await TalkAsync(manager, acp);
        var before = acp.Session!;

        h.Api.StartMode = _ => Auto;
        acp.Forgets = true;
        await SayAsync(manager, "go on");
        await HostHarness.Eventually(() => acp.Session != before && acp.Session!.Prompts.Count == 1);

        acp.AskedModes[^1].ShouldBe("auto");
        await HostHarness.Eventually(() => Uploaded(h, "session.reconnected").Count == 1);
        Uploaded(h, "session.reconnected")[0].Data.GetProperty("resumed").GetBoolean().ShouldBeFalse("the page says that it is a new conversation");
        await manager.CloseAsync(Handle, "test");
    }

    /// <summary>CB-4520: the page got the text back, once, and nothing else of that turn.</summary>
    private static async Task ShouldBeLostAsync(HostHarness h, ConsoleSessionManager manager, string text)
    {
        await HostHarness.Eventually(() => Uploaded(h, "prompt.lost").Count > 0 && !manager.IsTurnRunning(Handle));
        var lost = Uploaded(h, "prompt.lost").ShouldHaveSingleItem().Data;
        lost.GetProperty("text").GetString().ShouldBe(text);
        lost.GetProperty("by").GetString().ShouldBe("alice");
        lost.GetProperty("reason").GetString().ShouldBe("Stop was pressed before it ran");
        Uploaded(h, "error").ShouldBeEmpty();
        Uploaded(h, "user_prompt").ShouldNotContain(e => e.Data.GetProperty("text").GetString() == text);
    }

    [Fact]
    public async Task CB4520_stop_while_the_session_is_opened_again_gives_the_text_back_and_keeps_the_new_session()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = InCloud(h);
        acp.CanReopen = true;
        await TalkAsync(manager, acp);
        var before = acp.Session!;

        h.Api.StartMode = _ => Auto;
        acp.Modes = acp.Modes! with { Current = "auto" };
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        acp.SlowOpen = slow.Task;
        await SayAsync(manager, "go on");
        await HostHarness.Eventually(() => acp.Opens.Count == 2);
        (await manager.CancelAsync(Handle)).Status.ShouldBe("done");
        slow.SetResult();

        await ShouldBeLostAsync(h, manager, "go on");
        acp.Session.ShouldNotBe(before);
        acp.Session!.Disposed.ShouldBeFalse();
        acp.Session.Prompts.ShouldBeEmpty();

        await SayAsync(manager, "and on");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 1);
        acp.Session!.Prompts[0].ShouldBe($"{ConsoleSessionManager.ReopenedNote}\n\nand on", "the stopped prompt did not bring it");
        acp.Session.Modes!.Current.ShouldBe("auto");
        acp.Opens.Count.ShouldBe(2);
        acp.AskedModes.ShouldBe(["default", "auto"]);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB4520_stop_while_the_board_is_asked_gives_the_text_back()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = InCloud(h);
        await TalkAsync(manager, acp);
        await HostHarness.Eventually(() => !manager.IsTurnRunning(Handle));

        var asked = h.Api.StartAsks.Count;
        h.Api.StartModeHangs = true;
        await SayAsync(manager, "go on");
        await HostHarness.Eventually(() => h.Api.StartAsks.Count > asked);
        (await manager.CancelAsync(Handle)).Status.ShouldBe("done");
        await ShouldBeLostAsync(h, manager, "go on");

        h.Api.StartModeHangs = false;
        await SayAsync(manager, "and on");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 2);
        acp.Session!.Prompts[1].ShouldBe("and on");
        acp.Opens.Count.ShouldBe(1);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB4520_a_wake_stopped_before_it_ran_is_cancelled_and_loses_no_prompt()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = InCloud(h);
        await TalkAsync(manager, acp);
        await HostHarness.Eventually(() => !manager.IsTurnRunning(Handle));

        var asked = h.Api.StartAsks.Count;
        h.Api.StartModeHangs = true;
        using var wake = manager.TryCreateWakeProcess(Handle, "new work", TimeSpan.FromMinutes(1)).ShouldNotBeNull();
        await HostHarness.Eventually(() => h.Api.StartAsks.Count > asked);
        (await manager.CancelAsync(Handle)).Status.ShouldBe("done");

        (await wake.Exit).ShouldBe(0);
        wake.ResultOverride.ShouldBe(RunResults.Cancelled);
        acp.Session!.Prompts.Count.ShouldBe(1);
        await manager.CloseAsync(Handle, "test"); // sends what is left
        Uploaded(h, "prompt.lost").ShouldBeEmpty();
        Uploaded(h, "error").ShouldBeEmpty();
    }

    [Fact]
    public async Task CB4520_stop_during_the_switch_to_auto_is_no_refusal_of_it()
    {
        var (h, manager, acp) = Console(Auto, "auto");
        using var host = InCloud(h);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        h.Api.StartMode = _ => Checks;
        await SayAsync(manager, "hello");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 1);

        h.Api.StartMode = _ => Auto;
        acp.Session!.ModeHangs = true;
        await SayAsync(manager, "go on");
        await HostHarness.Eventually(() => acp.Session!.ModeAsks.Count == 2);
        (await manager.CancelAsync(Handle)).Status.ShouldBe("done");
        await ShouldBeLostAsync(h, manager, "go on");

        acp.Session!.ModeHangs = false;
        await SayAsync(manager, "and on");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 2);
        acp.Session!.ModeAsks.ShouldBe(["default", "auto", "auto"], "tried again, not given up");
        acp.Session.Modes!.Current.ShouldBe("auto");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB4403_a_model_without_auto_is_not_opened_again_with_every_prompt()
    {
        var (h, manager, acp) = Console(Checks, "default", refuse: "this model has no Auto mode", refusedMode: "auto");
        using var host = InCloud(h);
        acp.CanReopen = true;
        await TalkAsync(manager, acp);
        var before = acp.Session!;

        h.Api.StartMode = _ => Auto;
        await SayAsync(manager, "go on");
        await HostHarness.Eventually(() => acp.Session != before && acp.Session!.Prompts.Count == 1);
        await SayAsync(manager, "and on");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 2);

        acp.Opens.Count.ShouldBe(2);
        acp.Session!.ModeAsks.ShouldBe(["auto"]);
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData("true", null, true)]
    [InlineData(null, "1", true)]
    [InlineData("false", "0", false)]
    [InlineData(null, null, false)]
    public void CB4402_a_cloud_session_is_known_by_claudes_variable_or_the_scripts(string? claude, string? script, bool cloud) =>
        AutoMode.InCloud(name => name == "CLAUDE_CODE_REMOTE" ? claude : name == AutoMode.CloudVariable ? script : null).ShouldBe(cloud);

    [Fact]
    public async Task CB3898_once_the_cause_is_gone_the_choice_counts_again()
    {
        using var h = CannotBypass(BypassUse.GitHooks, Bypass);
        ModeOf(await RunAsync(h)).ShouldBe("manual");
        await h.EndedAsync(Handle);

        h.Host.HooksFolder = Path.Combine(_root, "hooks");

        ModeOf((await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Run, null, ct: Ct)).Before(["-p"])).ShouldBe("bypassPermissions");
        h.Host.BypassReport(Handle).ShouldBe(BypassUse.Usable);
    }

    [Fact]
    public async Task CB3898_the_hooks_are_tried_again_without_a_start_for_an_agent_that_is_held()
    {
        using var h = CannotBypass(BypassUse.GitHooks, Bypass);
        ModeOf(await RunAsync(h)).ShouldBe("manual");
        await h.EndedAsync(Handle);
        h.Clock.Advance(AgentHost.HooksRetryAfter);
        h.Host.BypassReport(Handle).ShouldBe(BypassUse.GitHooks, "the obstacle is still there");

        File.Delete(h.Host.HooksFolder!);
        h.Host.BypassReport(Handle).ShouldBe(BypassUse.GitHooks, "looked at a moment ago");
        h.Clock.Advance(AgentHost.HooksRetryAfter);

        h.Host.BypassReport(Handle).ShouldBe(BypassUse.Usable);
        h.Host.StartsInBypass(Handle).ShouldBeFalse("the board has not answered to that report yet");
        h.Host.Find(Handle)!.StartMode = StartModeAnswer.Bypass; // as the next list of agents says it
        h.Host.StartsInBypass(Handle).ShouldBeTrue();
        h.Runner.Started.Count.ShouldBe(1);
    }

    [Fact]
    public void CB3898_the_report_says_whether_bypass_can_be_used_and_only_for_claude_code()
    {
        using (var h = Harness(Checks))
        {
            h.Host.RunsAsRoot = false;
            h.Host.BypassReport(Handle).ShouldBe(BypassUse.Usable);
        }

        using var other = Harness(Checks, app: "fake");
        other.Host.BypassReport(Handle).ShouldBeNull();
    }

    [Theory]
    [InlineData("run")]
    [InlineData("window")]
    public async Task CB3898_the_preview_shows_the_start_with_checks_and_why(string start)
    {
        using var h = CannotBypass(BypassUse.Root, Bypass);
        h.Host.Find(Handle)!.StartMode = StartModeAnswer.Bypass;

        using var store = new AgentStateStore(Path.Combine(_root, "windows.db"));
        var opener = new AgentWindowOpener(h.Config, h.Host, store, new AppConversationLocator(_root, _ => null, (_, _, _, _) => Task.FromResult<string?>(null)),
            Substitute.For<IAppProcesses>(), h.Clock, h.Log);
        var preview = await h.Host.ClaudeOptions.PreviewAsync(h.Host, Handle, start, null, null, "/opt/coordboard-client", opener, Ct);

        preview.Problems.ShouldBeEmpty();
        ModeOf(preview.Args.Select(a => a.Text)).ShouldBe("manual");
        preview.Notes.ShouldContain(n => n.Message.Contains("bypass mode can't be used") && n.Message.Contains("root"));
    }

    [Fact]
    public void As_root_bypass_is_refused_with_the_reason_and_checks_start()
    {
        ClaudeStartArgs.None.WithMode(bypass: true, root: true).Error.ShouldNotBeNull().ShouldContain("root");
        ClaudeStartArgs.None.WithMode(bypass: false, root: true).Before([]).ShouldBe(["--permission-mode=manual"]);
        ClaudeStartArgs.None.WithMode(bypass: true, root: false).Before([]).ShouldBe(["--permission-mode=bypassPermissions"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_plan_first_run_loses_every_editing_tool_in_both_modes_also_with_an_older_settings_file(bool bypass)
    {
        var claude = DefaultAdapters.Resolve(new ClientConfig(), "claude-code");
        foreach (var refused in new[] { claude.ReadOnlyArgs, ["--allowedTools", "mcp__coordboard", "--disallowedTools", "Edit Write MultiEdit NotebookEdit Bash"] })
        {
            var template = new AdapterConfig { Command = "claude", FreshArgs = claude.FreshArgs, ReadOnlyArgs = refused, PromptVia = "stdin", Parser = claude.Parser };
            var args = new TemplateAdapter("claude-code", template).Build(new RunContext(Handle, "CB", null, Guid.NewGuid(), true, "p", _work, "t", "http://127.0.0.1:1/mcp",
                ReadOnly: true, Claude: ClaudeStartArgs.None.WithMode(bypass, root: false))).Args.ToList();
            args[args.IndexOf("--disallowedTools") + 1].Split(' ').ShouldBe(["Edit", "Write", "MultiEdit", "NotebookEdit", "Bash", "PowerShell"]);
        }
    }

    [Theory]
    [InlineData(true, "bypassPermissions")]
    [InlineData(false, "manual")]
    public async Task A_window_gets_the_mode_and_the_git_lock_from_a_file(bool bypass, string mode)
    {
        using var h = Harness(bypass ? Bypass : Checks);
        var chosen = await h.Host.ClaudeStartArgsAsync(Handle, ClaudeStartKind.Window, null, ct: Ct);

        var window = ClaudeWindow.Plan(new ConfigStore(Path.Combine(_root, "client.json"), h.Config.Current), Handle, _work, "c1", "/opt/coordboard-client", out _, chosen).ShouldNotBeNull();
        window.Write();

        ModeOf(window.Args).ShouldBe(mode);
        var file = window.Args[window.Args.ToList().IndexOf("--settings") + 1];
        JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("env").EnumerateObject().Select(p => p.Value.GetString()).ShouldContain("core.hooksPath");
        h.Api.StartAsks.ShouldHaveSingleItem().Start.ShouldBe("window");
    }

    [Fact]
    public async Task The_console_opens_in_the_mode_and_goes_back_to_checks_with_the_next_turn()
    {
        var (h, manager, acp) = Console(Bypass, "bypassPermissions");
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        acp.AskedModes.ShouldBe(["bypassPermissions"]);
        acp.Opens[0].Command.Environment!.Values.ShouldContain("core.hooksPath");

        (await manager.PromptAsync(Handle, null, "go on", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 1);
        acp.Session!.ModeAsks.ShouldBeEmpty("the answer is the same");

        h.Api.StartMode = _ => Checks;
        await HostHarness.Eventually(() => !manager.IsTurnRunning(Handle));
        (await manager.PromptAsync(Handle, null, "and on", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 2);
        acp.Session.ModeAsks.ShouldBe(["default"]);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_console_a_person_switched_to_checks_stays_there_and_the_board_decides_not_the_file()
    {
        var (h, manager, acp) = Console(Bypass, "bypassPermissions");
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");

        h.Api.StartMode = _ => Checks; // the board kept the person's switch as the answer
        (await manager.SetModeAsync(Handle, null, "default", "alice")).Status.ShouldBe("done");
        (await manager.PromptAsync(Handle, null, "go on", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session!.Prompts.Count == 1);

        acp.Session!.ModeAsks.ShouldBe(["default"], "only the person's own switch");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_console_that_cannot_go_back_to_checks_runs_no_turn()
    {
        var (h, manager, acp) = Console(Bypass, "bypassPermissions", refuse: "no");
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        h.Api.StartMode = _ => Checks;

        await manager.PromptAsync(Handle, null, "go on", "alice");

        await HostHarness.Eventually(() =>
            h.Api.ConsoleUploads.SelectMany(u => u.Request.Events).Any(e => e.Kind == "error" && e.Data.GetRawText().Contains("permission checks")));
        acp.Session!.Prompts.ShouldBeEmpty();
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData("acceptEdits")]
    [InlineData("auto")]
    public async Task The_console_offers_nothing_between_checks_and_bypass(string mode)
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = h;
        var session = Guid.NewGuid();
        (await manager.OpenAsync(Handle, session)).Status.ShouldBe("done");

        (await manager.SetModeAsync(Handle, session, mode, "alice")).Status.ShouldBe("refused");

        acp.Session!.ModeAsks.ShouldBeEmpty();
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData(true, "refused")]
    [InlineData(false, "done")]
    public async Task CB3910_bypass_in_an_open_console_is_refused_for_root_and_the_session_goes_on(bool root, string status)
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = h;
        manager.RunsAsRoot = root;
        var session = Guid.NewGuid();
        (await manager.OpenAsync(Handle, session)).Status.ShouldBe("done");

        var answer = await manager.SetModeAsync(Handle, session, "bypassPermissions", "alice");

        answer.Status.ShouldBe(status, answer.Detail);
        if (root)
        {
            answer.Detail.ShouldContain("runs as root");
            acp.Session!.ModeAsks.ShouldBeEmpty();
            (await manager.SetModeAsync(Handle, session, "plan", "alice")).Status.ShouldBe("done", "a stricter mode still works");
        }

        (await manager.OpenAsync(Handle, session)).Detail.ShouldContain("already open");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB3910_an_open_that_fails_says_why_and_the_next_one_works()
    {
        var (h, manager, acp) = Console(Checks, "default");
        using var host = h;
        acp.FailOpens.Enqueue(AcpFailure.NotInstalled);

        var failed = await manager.OpenAsync(Handle, Guid.NewGuid());

        failed.Status.ShouldBe("failed");
        failed.Detail.ShouldContain("open failed: NotInstalled");
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await manager.CloseAsync(Handle, "test");
    }

    private (HostHarness H, ConsoleSessionManager Manager, ConsoleSessionTests.FakeAcp Acp) Console(StartModeAnswer answer, string current, string? refuse = null, string? refusedMode = null)
    {
        var h = Harness(answer, acp: "claude-agent-acp");
        var acp = new ConsoleSessionTests.FakeAcp
        {
            RefuseMode = refuse,
            RefusedMode = refusedMode,
            Modes = new AcpModes(current, [new("default", "Default", null), new("plan", "Plan", null), new("bypassPermissions", "Bypass", null)]),
        };
        var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock);
        h.Host.AttachConsole(manager);
        return (h, manager, acp);
    }

    [Theory]
    [InlineData(true, "bypassPermissions")]
    [InlineData(false, "default")]
    public async Task A_wake_over_acp_gets_the_mode_and_a_run_in_its_place_the_same_one(bool bypass, string mode)
    {
        using var h = Harness(bypass ? Bypass : Checks, acp: "claude-agent-acp");
        var acp = new ConsoleSessionTests.FakeAcp();
        acp.FailOpens.Enqueue(AcpFailure.Handshake);
        h.Host.AcpClient = acp;

        ModeOf(await RunAsync(h)).ShouldBe(bypass ? "bypassPermissions" : "manual");

        acp.AskedModes.ShouldBe([mode]);
        h.Api.StartAsks.ShouldHaveSingleItem("one start, one line in the audit log");
    }

    [Fact]
    public async Task The_clients_own_page_takes_with_checks_and_nothing_more()
    {
        using var h = Harness(Bypass);
        h.Host.Find(Handle)!.StartMode = StartModeAnswer.Bypass;
        h.Host.View(h.Host.Find(Handle)!).StartMode.ShouldBe("bypass");

        (await h.Host.ChooseChecksAsync(Handle, Ct)).ShouldBeTrue();

        h.Api.ChecksChosen.ShouldBe([Handle]);
        h.Host.StartsInBypass(Handle).ShouldBeFalse();
        using var other = Harness(Bypass, app: "fake");
        (await other.Host.ChooseChecksAsync(Handle, Ct)).ShouldBeFalse();
        other.Host.View(other.Host.Find(Handle)!).StartMode.ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_report_says_whether_the_client_runs_as_root(bool root)
    {
        using var h = Harness(Checks);
        var builder = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, x => x, _home);
        builder.RunsAsRoot.ShouldBe(ClaudeStartArgs.RunsAsRoot, "the same rule as the refusal before a start");
        builder.RunsAsRoot = root;
        builder.BuildClient().RunsAsRoot.ShouldBe(root);
    }

    [Fact]
    public void The_report_says_who_can_ask_and_what_was_set_by_hand()
    {
        new ClientReport("1", 0, null, []).StartModes.ShouldBeTrue();
        UserSettings("bypassPermissions");
        using var h = Harness(Checks);
        var report = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, x => x, _home).Build(h.Host.Find(Handle)!);
        report.StartModeByHand.ShouldBeTrue();
        report.Command.ShouldNotBeNull().ShouldContain("--permission-mode=manual");
        report.CanWork.ShouldBe(false, "the file's bypass mode does not count, and there are no command rules");
        h.Host.Find(Handle)!.StartMode = StartModeAnswer.Bypass;
        new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, x => x, _home).Build(h.Host.Find(Handle)!).CanWork.ShouldNotBe(false);
    }

    // The second lock, with the real git: what a run gets in its environment, in a repository of its own.
    [Theory]
    [InlineData("push origin agent/x", true)]
    [InlineData("push origin agent/x:refs/heads/agent/y", true)]
    [InlineData("push origin HEAD:main", false)]
    [InlineData("-C . push origin agent/x:refs/heads/main", false)]
    [InlineData("push origin HEAD^{/two}:refs/heads/main", false)]
    [InlineData("p", false)] // an alias
    [InlineData("push origin HEAD:master", false)]
    [InlineData("push origin --delete agent/old", false)]
    [InlineData("push origin :agent/old", false)]
    [InlineData("push --force origin HEAD~1:refs/heads/agent/old", false)]
    [InlineData("push origin +HEAD~1:refs/heads/agent/old", false)]
    public void Git_itself_refuses_a_push_to_main_a_deletion_and_a_forced_push(string command, bool goes)
    {
        var env = GitLock.Install(Path.Combine(_root, "hooks"), _ => null);
        Repository();

        var (code, text) = Git(env, command.Split(' '));

        code.ShouldBe(goes ? 0 : 1, text);
        text.Contains("coordboard: this push is refused").ShouldBe(!goes, text);
        if (goes) text.ShouldContain("own hook ran", customMessage: "the project's own hook still runs");
    }

    [Fact]
    public void The_projects_own_hook_can_still_stop_a_commit_and_a_push()
    {
        var env = GitLock.Install(Path.Combine(_root, "hooks"), _ => null);
        Repository();
        Git(null, "config", "core.hooksPath", "tools");
        Hook(Path.Combine(_work, "tools", "pre-commit"), "echo stopped; exit 1");
        Hook(Path.Combine(_work, "tools", "pre-push"), "echo stopped; exit 1");

        Git(env, "commit", "-q", "--allow-empty", "-m", "four").Text.ShouldContain("stopped");
        Git(env, "push", "origin", "agent/x").Text.ShouldContain("stopped");
    }

    [Fact]
    public void Git_settings_the_environment_already_holds_stay_and_a_second_client_adds_nothing_twice()
    {
        var folder = Path.Combine(_root, "hooks");
        var had = new Dictionary<string, string> { ["GIT_CONFIG_COUNT"] = "2" };
        var shown = GitLock.Env(folder, had.GetValueOrDefault);
        Directory.Exists(folder).ShouldBeFalse("a preview writes no hooks (CB-3881)");
        var first = GitLock.Install(folder, had.GetValueOrDefault);
        first.ShouldBe(shown);
        first["GIT_CONFIG_COUNT"].ShouldBe("3");
        first["GIT_CONFIG_KEY_2"].ShouldBe("core.hooksPath");
        GitLock.Install(folder, first.GetValueOrDefault).ShouldBe(first);
    }

    private void Repository()
    {
        var server = Path.Combine(_root, "server.git");
        Git(null, "init", "-q", "--bare", server);
        Git(null, "init", "-q", "-b", "main");
        Git(null, "config", "user.name", "t");
        Git(null, "config", "user.email", "t@example.test");
        Git(null, "remote", "add", "origin", server);
        Git(null, "config", "alias.p", "!git push origin HEAD:main");
        foreach (var name in new[] { "one", "two", "three" }) Git(null, "commit", "-q", "--allow-empty", "-m", name);
        Git(null, "push", "-q", "origin", "main~2:refs/heads/main", "main:refs/heads/agent/old").Code.ShouldBe(0);
        Git(null, "checkout", "-q", "-b", "agent/x");
        Hook(Path.Combine(_work, ".git", "hooks", "pre-push"), "echo own hook ran");
    }

    private static void Hook(string path, string script)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"#!/bin/sh\n{script}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private (int Code, string Text) Git(IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _work, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Not what this test run itself was started with.
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal) || k == GitLock.Before).ToList()) psi.Environment.Remove(key);
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var error = p.StandardError.ReadToEndAsync(Ct);
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output + error.GetAwaiter().GetResult());
    }
}
