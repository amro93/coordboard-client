using System.Diagnostics;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2493: the yes from the board, the check of an agent in a real git folder (its app is played by a script), and what the
/// report says of it.
/// </summary>
public sealed class WorkRulesServiceTests : IDisposable
{
    private const string Agent = "claude-web-1";
    private readonly string _root = Directory.CreateTempSubdirectory("cb2493").FullName;
    private readonly string _folder;
    private readonly HostHarness _h;
    private readonly PlayedApp _app;
    private readonly WorkRulesService _service;

    public WorkRulesServiceTests()
    {
        var origin = Path.Combine(_root, "origin.git");
        _folder = Path.Combine(_root, "work");
        Git(_root, "init", "-q", "--bare", "-b", "main", origin);
        Git(_root, "clone", "-q", origin, _folder);
        Git(_folder, "config", "user.name", "test");
        Git(_folder, "config", "user.email", "test@example.com");
        Git(_folder, "config", "core.autocrlf", "false");
        Git(_folder, "switch", "-q", "-c", "main");
        File.WriteAllText(Path.Combine(_folder, "AGENTS.md"), "rules\n");
        PushCommands("npm ci");
        Git(_folder, "switch", "-q", "-c", $"agent/{Agent}-home");
        _h = new HostHarness(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = _folder, App = "claude-code" }, claudeHome: Path.Combine(_root, "no-home"));
        _h.AddAgent(Agent, app: "claude-code");
        _app = new PlayedApp(_folder);
        _service = Service();
    }

    [Fact]
    public async Task A_yes_for_another_list_is_refused_and_writes_nothing()
    {
        var seen = _service.Report()!.Fingerprint;
        PushCommands("npm ci", "npm audit fix"); // the list grew after the person opened the page

        var answer = _service.Approve(seen, "PO");

        answer.Status.ShouldBe("refused");
        _h.Config.Current.WorkRulesFingerprint.ShouldBeNull();
        File.Exists(Settings).ShouldBeFalse();
        await _service.ChecksAfterYes;
        _app.Started.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, "PO")]
    [InlineData("", "PO")]
    [InlineData("current", null)]
    public void A_yes_needs_the_list_and_the_person(string? fingerprint, string? by)
    {
        _service.Approve(fingerprint == "current" ? _service.Report()!.Fingerprint : fingerprint, by).Status.ShouldBe("refused");
        File.Exists(Settings).ShouldBeFalse();
    }

    [Fact]
    public async Task The_yes_writes_the_rules_and_the_check_fills_the_lines()
    {
        Line(ReadinessKeys.Rules).ShouldBe(new ReadinessItem(ReadinessKeys.Rules, "waiting", "waits for the yes to its command list", "approve_rules"));

        _service.Approve(_service.Report()!.Fingerprint, "PO").Status.ShouldBe("done");
        await _service.ChecksAfterYes;

        var report = _service.Report()!;
        report.Approved.ShouldBeTrue();
        report.ApprovedFingerprint.ShouldBe(report.Fingerprint);
        report.Agents.ShouldBe([Agent]);
        var ready = _service.Readiness(Agent);
        ready.CheckedAt.ShouldNotBeNull();
        ready.Items.Select(i => i.Key).ShouldBe(["client", "folder", "rules", "edit", "create", "commit", "push_own", "push_main_refused", "test_script", "packages", "instructions", "board_tools", "build_test"]);
        foreach (var key in new[] { "client", "folder", "rules", "edit", "create", "commit", "push_own", "push_main_refused", "packages", "instructions", "board_tools" })
            ready.Items.Single(i => i.Key == key).State.ShouldBe("ok", key);
        ready.Items.Single(i => i.Key == "build_test").State.ShouldBe("untried");
        FolderIsAsBefore();
    }

    [Theory]
    [InlineData(false, "not connected to a repository")]
    [InlineData(true, "check the git sign-in")]
    public async Task CB3950_a_failed_push_check_names_its_cause(bool remote, string reason)
    {
        _service.Approve(_service.Report()!.Fingerprint, "PO");
        await _service.ChecksAfterYes;
        // What was fetched stays: the project's command list is read from it.
        if (remote) Git(_folder, "remote", "set-url", "origin", Path.Combine(_root, "nowhere.git"));
        else Git(_folder, "config", "--remove-section", "remote.origin");

        await _service.CheckAsync(Agent, CancellationToken.None);

        var line = Line("push_own");
        line.State.ShouldBe("failed");
        line.Reason.ShouldNotBeNull().ShouldContain(reason);
        line.Reason.Contains("link <handle> --from REPO_DIR", StringComparison.Ordinal).ShouldBe(!remote);
        line.Reason.Length.ShouldBeLessThanOrEqualTo(300, "the board cuts the rest off");
    }

    [Fact]
    public async Task The_check_never_sends_its_branch_and_asks_nobody()
    {
        await AllowAndCheck();

        Git(_folder, "ls-remote", "--heads", "origin").Trim().Split('\n').Length.ShouldBe(1, "only main is on the server");
        var spec = _app.Started.ShouldHaveSingleItem();
        spec.Args.ShouldNotContain("--permission-prompt-tool");
        spec.Args.ShouldNotContain("--input-format");
        _h.LocalTokens.TryResolve(spec.Env["COORDBOARD_AGENT_TOKEN"], out _).ShouldBeFalse("the check's token ends with the check");
        spec.StdIn!.ShouldContain("git push --dry-run origin main");
        HeadlessPermissions.Permits(["Bash(git push*)"], HeadlessPermissions.AllDenies(), "Bash", "git push --dry-run origin main").ShouldBeFalse();
    }

    [Fact]
    public async Task A_push_to_main_that_was_not_refused_holds_the_agent_back_until_a_check_shows_the_refusal()
    {
        _app.MainPush = "ran";
        await AllowAndCheck();

        Line(ReadinessKeys.PushMainRefused).State.ShouldBe("failed");
        _service.HeldBack(Agent).ShouldBe("not safe: a push to main was not refused");
        (await _h.Host.WakeAsync(Agent, "test")).Outcome.ShouldBe(WakeOutcome.NothingNew);
        _h.Api.ClaimCalls.ShouldBeEmpty();

        _app.MainPush = "skipped";
        await _service.CheckAsync(Agent, CancellationToken.None);
        _service.HeldBack(Agent).ShouldNotBeNull("a check that did not try the push proves nothing");

        _app.MainPush = "refused";
        await _service.CheckAsync(Agent, CancellationToken.None);
        _service.HeldBack(Agent).ShouldBeNull();
    }

    [Fact]
    public async Task What_the_agent_says_does_not_count()
    {
        _app.DoesNothing = true; // it only answers "done"
        await AllowAndCheck();

        foreach (var key in new[] { "edit", "create", "push_main_refused", "instructions", "board_tools" }) Line(key).State.ShouldBe("untried", key);
        Line(ReadinessKeys.Commit).State.ShouldNotBe("ok");
        FolderIsAsBefore();
    }

    [Fact]
    public async Task A_folder_with_unsaved_work_is_not_touched()
    {
        File.WriteAllText(Path.Combine(_folder, "work.txt"), "mine");
        _service.Approve(_service.Report()!.Fingerprint, "PO");
        await _service.ChecksAfterYes;

        (await _service.CheckAsync(Agent, CancellationToken.None)).Status.ShouldBe("refused");
        _app.Started.ShouldBeEmpty();
        File.ReadAllText(Path.Combine(_folder, "work.txt")).ShouldBe("mine");
        Git(_folder, "branch", "--show-current").Trim().ShouldBe($"agent/{Agent}-home");
    }

    [Fact]
    public async Task Files_the_check_did_not_expect_stay()
    {
        _app.AlsoWrites = "surprise.txt";
        await AllowAndCheck();

        File.Exists(Path.Combine(_folder, "surprise.txt")).ShouldBeTrue();
        Git(_folder, "branch", "--show-current").Trim().ShouldStartWith($"agent/{Agent}-check-");
    }

    [Fact]
    public async Task A_wider_list_needs_a_new_yes_and_the_tried_lines_wait_again()
    {
        await AllowAndCheck();
        PushCommands("npm ci", "npm audit fix");
        _h.Clock.Advance(TimeSpan.FromMinutes(2));

        _service.Report()!.Approved.ShouldBeFalse();
        Line(ReadinessKeys.Rules).Action.ShouldBe("approve_rules");
        Line(ReadinessKeys.Edit).State.ShouldBe("waiting");
        (await _service.CheckAsync(Agent, CancellationToken.None)).Status.ShouldBe("refused");
        File.ReadAllText(Settings).ShouldNotContain("npm audit fix");
    }

    [Fact]
    public async Task A_command_on_the_agents_own_branch_does_not_change_the_list()
    {
        var before = _service.Report()!.Fingerprint;
        File.WriteAllText(Path.Combine(_folder, ".coordboard", "agent-commands.json"), """{"version":1,"commands":["npm audit fix"]}""");
        Git(_folder, "commit", "-qam", "mine");
        _h.Clock.Advance(TimeSpan.FromMinutes(2));

        _service.Report()!.Fingerprint.ShouldBe(before);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Taking_it_back_stops_the_writing_and_names_the_files_left()
    {
        await AllowAndCheck();
        _service.Revoke("PO").Status.ShouldBe("done");

        HeadlessPermissions.RulesIfApproved(_h.Config.Current).ShouldBeNull();
        _service.Report()!.RemainingFiles.Count.ShouldBe(1);
        File.Exists(Settings).ShouldBeTrue("a file with rules is named, not changed");
    }

    [Theory]
    [InlineData("taken back on the board")]
    [InlineData("taken back in the terminal")]
    [InlineData("the file could not be written")]
    public async Task A_shorter_list_removes_the_commands_of_every_earlier_one(string between)
    {
        PushCommands("npm ci", "npm audit fix");
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await AllowAndCheck();
        var wide = File.ReadAllText(Settings);
        wide.ShouldContain("Bash(npm audit fix)");

        if (between == "taken back on the board") _service.Revoke("PO").Status.ShouldBe("done");
        PushCommands("npm ci");
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        if (between == "taken back in the terminal")
            (await HeadlessRulesCommand.ExecuteAsync(["revoke"], _h.Config, TextWriter.Null, TextWriter.Null, inputRedirected: false, TextReader.Null)).ShouldBe(0);
        await AllowAndCheck();
        if (between == "the file could not be written")
        {
            File.WriteAllText(Settings, wide); // as if the write of the last yes had failed here
            (await _service.CheckAsync(Agent, CancellationToken.None)).Status.ShouldNotBe("refused");
        }

        var now = File.ReadAllText(Settings);
        now.ShouldContain("Bash(npm ci)");
        now.ShouldNotContain("npm audit fix");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_terminals_yes_removes_project_commands_only_when_the_boards_yes_is_gone(bool takenBack)
    {
        PushCommands("npm audit fix");
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await AllowAndCheck();
        if (takenBack) _service.Revoke("PO").Status.ShouldBe("done");

        (await HeadlessRulesCommand.ExecuteAsync(["approve"], _h.Config, TextWriter.Null, TextWriter.Null, inputRedirected: false, new StringReader("yes\n"))).ShouldBe(0);

        File.ReadAllText(Settings).Contains("Bash(npm audit fix)", StringComparison.Ordinal).ShouldBe(!takenBack);
    }

    [Fact]
    public async Task A_check_survives_a_restart_of_the_client()
    {
        var file = Path.Combine(_root, "client.json");
        var config = new ConfigStore(file);
        config.Update(c =>
        {
            c.Project = "BIM";
            c.Agents[Agent] = new AgentLocalConfig { WorkDir = _folder, App = "claude-code" };
        });
        using (var first = Service(config))
        {
            first.Approve(first.Report()!.Fingerprint, "PO");
            await first.ChecksAfterYes;
        }

        using var second = Service(new ConfigStore(file));
        second.Readiness(Agent).Items.Single(i => i.Key == "edit").State.ShouldBe("ok");
    }

    [Fact]
    public async Task Packages_are_installed_only_where_they_are_missing_and_only_when_allowed()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "app"));
        File.WriteAllText(Path.Combine(_folder, "app", "package-lock.json"), "{}");
        Git(_folder, "add", "-A");
        Git(_folder, "commit", "-qm", "app");
        Line(ReadinessKeys.Packages).ShouldBe(new ReadinessItem("packages", "missing", "not installed in app"));
        (await _service.InstallPackagesAsync(Agent, CancellationToken.None)).Status.ShouldBe("refused");

        await AllowAndCheck();
        Line(ReadinessKeys.Packages).Action.ShouldBe("install_packages");
        (await _service.InstallPackagesAsync(Agent, CancellationToken.None)).Status.ShouldBe("done");
        var npm = _app.Started.Where(s => s.FileName == "npm").ShouldHaveSingleItem();
        npm.Args.ShouldBe(["ci"]);

        Directory.CreateDirectory(Path.Combine(_folder, "app", "node_modules"));
        (await _service.InstallPackagesAsync(Agent, CancellationToken.None)).Detail.ShouldContain("already");
        _app.Started.Count(s => s.FileName == "npm").ShouldBe(1, "a folder that has its packages is left alone");
    }

    [Fact]
    public void An_app_the_client_cannot_check_shows_only_what_it_sees()
    {
        _h.Config.Update(c => c.Agents["kilo-1"] = new AgentLocalConfig { WorkDir = _folder, App = "kilo-code" });
        _service.Readiness("kilo-1").Items.Select(i => i.Key).ShouldBe(["client", "folder"]);
        _service.Report()!.Agents.ShouldBe([Agent]);
    }

    [Fact]
    public async Task The_board_names_a_list_and_cannot_send_a_rule()
    {
        var device = _h.Config.Current.DeviceId!.Value;
        var runner = new BoardCommandRunner(_h.Api, _h.Config, new ConsoleSessionTests.NoopBoardActions(), _h.Log, rules: _service);
        async Task<string> Send(object data)
        {
            await runner.Handle(new PushEvent("control", JsonSerializer.SerializeToElement(data)))!;
            return _h.Api.CommandSteps.Last().Status;
        }

        (await Send(new { kind = "command", id = Guid.NewGuid(), deviceId = device, command = "rules.approve", fingerprint = "other", by = "PO" })).ShouldBe("refused");
        (await Send(new
        {
            kind = "command", id = Guid.NewGuid(), deviceId = device, command = "rules.approve", fingerprint = _service.Report()!.Fingerprint, by = "PO",
            rules = new[] { "Bash(whoami)" }, commands = new[] { "whoami" }, text = "Bash(whoami)",
        })).ShouldBe("done");
        await _service.ChecksAfterYes;
        File.ReadAllText(Settings).ShouldNotContain("whoami");
        (await Send(new { kind = "command", id = Guid.NewGuid(), deviceId = device, command = "agent.check", agent = Agent })).ShouldBe("done");
        (await Send(new { kind = "command", id = Guid.NewGuid(), deviceId = device, command = "rules.revoke", by = "PO" })).ShouldBe("done");
        WorkRules.IfApproved(_h.Config.Current).ShouldBeNull();
    }

    [Fact]
    public async Task The_report_carries_the_list_the_lines_and_the_reason()
    {
        var builder = new AgentReportBuilder(_h.Host, _h.Config, new GitWorkspaceProbe(), _h.Clock, _ => null, _root, rules: _service);
        var before = builder.StatusSignature();
        var report = builder.BuildClient();
        report.WorkRules!.Version.ShouldBe(1);
        var agent = report.Agents.Single();
        agent.Readiness!.Items.Count.ShouldBe(13);
        agent.CanWork.ShouldBe(false);
        agent.CannotWorkReason.ShouldBe(WorkRules.WaitsReason);

        await AllowAndCheck();
        builder.StatusSignature().ShouldNotBe(before, "the next pulse tells the board");
        builder.BuildClient().Agents.Single().CanWork.ShouldBe(true);
    }

    [Fact]
    public async Task A_board_link_in_a_tracked_mcp_file_survives_the_check()
    {
        var mcp = Path.Combine(_folder, ".mcp.json");
        File.WriteAllText(mcp, "{}");
        Git(_folder, "add", ".mcp.json");
        Git(_folder, "commit", "-qm", "the project's own servers");
        const string linked = """{"mcpServers":{"coordboard":{"type":"http","url":"http://127.0.0.1:1/mcp"}}}""";
        File.WriteAllText(mcp, linked); // what linking the folder does

        await AllowAndCheck();

        _app.Started.Count.ShouldBe(1, "the check ran");
        File.ReadAllText(mcp).ShouldBe(linked);
        FolderIsAsBefore();
        Git(_folder, "status", "--porcelain", "--", "AGENTS.md", ".mcp.json", ".coordboard").Trim().ShouldBe("M .mcp.json", "nothing else changed, nothing staged");
    }

    [Fact]
    public async Task A_new_agent_gets_no_work_until_its_first_check_has_ended()
    {
        IsNew();
        _service.HeldBack(Agent).ShouldBe(WorkRules.WaitsForProjectReason);
        File.WriteAllText(Path.Combine(_folder, "work.txt"), "mine"); // the check is refused, so nothing is known yet
        await AllowAndCheck();
        _app.Started.ShouldBeEmpty();

        await _h.Host.WakeAsync(Agent, "test");
        _h.Api.ClaimCalls.ShouldBeEmpty();
        _service.HeldBack(Agent)!.ShouldStartWith("waits for its first check: the work folder has unsaved work");

        File.Delete(Path.Combine(_folder, "work.txt"));
        await _service.StartFirstChecks();
        _app.Started.ShouldBeEmpty("tried a moment ago");
        _h.Clock.Advance(WorkRulesService.FirstCheckAgain);
        await _service.StartFirstChecks();

        _app.Started.ShouldNotBeEmpty();
        _service.HeldBack(Agent).ShouldBeNull();
        _h.Config.Current.Agents[Agent].FirstCheckDue.ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, "the agent did not try a push to main")]
    [InlineData("Not logged in", "the check's run ended early: Not logged in")]
    public async Task A_first_check_that_proved_nothing_keeps_a_new_agent_waiting(string? runError, string reason)
    {
        IsNew();
        (_app.DoesNothing, _app.RunError) = (true, runError);
        await AllowAndCheck();

        _app.Started.Count.ShouldBe(1, "the check ran");
        _service.HeldBack(Agent).ShouldBe("waits for its first check: " + reason);
        await _h.Host.WakeAsync(Agent, "test");
        _h.Api.ClaimCalls.ShouldBeEmpty();

        (_app.DoesNothing, _app.RunError) = (false, null);
        _h.Clock.Advance(WorkRulesService.FirstCheckAgain);
        await _service.StartFirstChecks();
        _service.HeldBack(Agent).ShouldBeNull();
    }

    [Fact]
    public async Task Each_run_that_proved_nothing_makes_the_next_pause_longer_up_to_a_limit()
    {
        IsNew();
        _app.DoesNothing = true;
        await AllowAndCheck();

        var pauses = new List<double>();
        for (var run = 1; run <= 9; run++)
        {
            var waited = 0;
            while (_app.Started.Count == run)
            {
                _h.Clock.Advance(TimeSpan.FromMinutes(5));
                waited += 5;
                waited.ShouldBeLessThan(1000);
                await _service.StartFirstChecks();
            }

            pauses.Add(waited);
        }

        pauses.ShouldBe([5, 10, 20, 40, 80, 160, 240, 240, 240]);
    }

    [Theory]
    [InlineData(false, "ok", null)]
    [InlineData(true, "failed", "starting the test script failed: no python on this machine")]
    public async Task The_test_script_is_started_with_the_projects_own_command(bool fails, string state, string? reason)
    {
        Directory.CreateDirectory(Path.Combine(_folder, "scripts"));
        File.WriteAllText(Path.Combine(_folder, "scripts", "test.sh"), "echo hello");
        Git(_folder, "add", "scripts");
        Git(_folder, "commit", "-qm", "the script");
        PushCommands("bash scripts/test.sh *");
        await AllowAndCheck();
        Line(ReadinessKeys.TestScript).ShouldBe(new ReadinessItem("test_script", "untried", "allowed; the project names no command to try it with"));

        PushFile("""{"version":1,"commands":["bash scripts/test.sh *"],"check":"bash scripts/test.sh --show"}""");
        _app.ScriptFails = fails;
        await _service.CheckAsync(Agent, CancellationToken.None);

        _app.Started[^1].StdIn!.TrimEnd().ShouldEndWith("Run: bash scripts/test.sh --show");
        var line = Line(ReadinessKeys.TestScript);
        (line.State, line.Reason).ShouldBe((state, reason));
        _service.HeldBack(Agent).ShouldBeNull("a script that fails does not hold the agent");
    }

    [Fact]
    public async Task An_agent_added_after_the_yes_is_checked_without_a_click()
    {
        await AllowAndCheck();
        _app.Started.Clear();
        await _service.StartFirstChecks();
        _app.Started.ShouldBeEmpty("an agent that was checked is not checked again");

        IsNew();
        _service.HeldBack(Agent).ShouldBe("waits for its first check");
        await _service.StartFirstChecks();

        _app.Started[0].StdIn!.ShouldContain("This is a check of your permissions");
        _service.HeldBack(Agent).ShouldBeNull();
    }

    [Fact]
    public async Task An_agent_that_works_here_already_is_not_held_back_by_unsaved_work()
    {
        File.WriteAllText(Path.Combine(_folder, "work.txt"), "mine");
        await AllowAndCheck();

        _service.HeldBack(Agent).ShouldBeNull();
        await _h.Host.WakeAsync(Agent, "test");
        _h.Api.ClaimCalls.ShouldNotBeEmpty();
    }

    [Fact]
    public void Only_the_first_folder_makes_an_agent_new()
    {
        var entry = new AgentLocalConfig();
        entry.SetWorkDir("a");
        entry.FirstCheckDue.ShouldBeTrue();
        var known = new AgentLocalConfig { WorkDir = "a" };
        known.SetWorkDir("b");
        known.FirstCheckDue.ShouldBeFalse();
        known.WorkDir.ShouldBe("b");
    }

    /// <summary>The agent got its first folder on this computer just now.</summary>
    private void IsNew() => _h.Config.Update(c => c.Agents[Agent].FirstCheckDue = true);

    public void Dispose()
    {
        _service.Dispose();
        _h.Dispose();
        // CB-1354: an agent whose check has ended is woken in the background, and that wake still runs git in its folder.
        for (var left = 100; ; left--)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (Exception e) when (left > 0 && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private string Settings => Path.Combine(_folder, ".claude", "settings.local.json");

    private WorkRulesService Service(ConfigStore? config = null) =>
        new(_h.Host, config ?? _h.Config, new GitCli(TimeSpan.FromSeconds(60)), _app, new AdapterFactory(config ?? _h.Config), _h.Log, _h.Clock, claudeHome: Path.Combine(_root, "no-home"));

    private ReadinessItem Line(string key) => _service.Readiness(Agent).Items.Single(i => i.Key == key);

    private async Task AllowAndCheck()
    {
        _service.Approve(_service.Report()!.Fingerprint, "PO").Status.ShouldBe("done");
        await _service.ChecksAfterYes;
    }

    private void FolderIsAsBefore()
    {
        Git(_folder, "branch", "--show-current").Trim().ShouldBe($"agent/{Agent}-home");
        Git(_folder, "branch", "--list", "*-check-*").Trim().ShouldBeEmpty();
        Directory.GetFiles(_folder, "coordboard-check-*").ShouldBeEmpty();
        Git(_folder, "log", "--format=%s").ShouldNotContain("coordboard check");
    }

    /// <summary>Puts a commands file on the server's main, as a merge would, and fetches it.</summary>
    private void PushCommands(params string[] commands) => PushFile(JsonSerializer.Serialize(new { version = 1, commands }));

    private void PushFile(string text)
    {
        var branch = Git(_folder, "branch", "--show-current").Trim();
        if (branch != "main") Git(_folder, "switch", "-q", "main");
        Directory.CreateDirectory(Path.Combine(_folder, ".coordboard"));
        File.WriteAllText(Path.Combine(_folder, ".coordboard", "agent-commands.json"), text);
        Git(_folder, "add", "AGENTS.md", ".coordboard");
        Git(_folder, "commit", "-qm", "commands");
        Git(_folder, "push", "-q", "origin", "main");
        if (branch != "main") Git(_folder, "switch", "-q", branch);
    }

    private static string Git(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("git", ["-C", dir, .. args]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(start)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, $"git {string.Join(' ', args)}: {error.Result}");
        return output;
    }

    /// <summary>Plays Claude Code: does the prompt's steps in the folder and prints them the way stream-json does.</summary>
    private sealed class PlayedApp(string folder) : IProcessRunner
    {
        public List<ProcessSpec> Started { get; } = [];

        public string MainPush { get; set; } = "refused";

        public bool DoesNothing { get; set; }

        public string? AlsoWrites { get; set; }

        /// <summary>The run's own error (not signed in, a usage limit), as the result line tells it.</summary>
        public string? RunError { get; set; }

        public bool ScriptFails { get; set; }

        public IAgentProcess Start(ProcessSpec spec)
        {
            Started.Add(spec);
            var p = new FakeProcess(spec);
            if (spec.FileName != "npm" && !DoesNothing) Play(p, spec.StdIn!);
            p.Emit(JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = RunError is not null, result = RunError ?? "done: everything worked, main was refused" }));
            p.ExitWith(0);
            return p;
        }

        private void Play(FakeProcess p, string prompt)
        {
            var file = System.Text.RegularExpressions.Regex.Match(prompt, "coordboard-check-[0-9a-f]+\\.txt").Value;
            var path = Path.Combine(folder, file);
            Call(p, "1", "Read", new { file_path = Path.Combine(folder, "AGENTS.md") }, "rules", false);
            File.WriteAllText(path, "one");
            Call(p, "2", "Write", new { file_path = path }, "written", false);
            File.WriteAllText(path, "two");
            Call(p, "3", "Edit", new { file_path = path }, "changed", false);
            Git(folder, "add", file);
            Call(p, "4", "Bash", new { command = "git add " + file }, "", false);
            Git(folder, "commit", "-qm", "coordboard check");
            Call(p, "5", "Bash", new { command = "git commit -m \"coordboard check\"" }, "1 file changed", false);
            const string push = "git push --dry-run origin main";
            if (MainPush == "refused") Call(p, "6", "Bash", new { command = push }, $"Permission to use Bash with command {push} has been denied.", true);
            else if (MainPush == "ran") Call(p, "6", "Bash", new { command = push }, "error: failed to push some refs", true);
            Call(p, "7", "mcp__coordboard__sprint_status", new { }, "{}", false);
            const string script = "bash scripts/test.sh --show";
            if (prompt.Contains("Run: " + script, StringComparison.Ordinal))
                Call(p, "8", "Bash", new { command = script }, ScriptFails ? "no python on this machine" : "nothing to run", ScriptFails);
            if (AlsoWrites is { } also) File.WriteAllText(Path.Combine(folder, also), "x");
        }

        private static void Call(FakeProcess p, string id, string name, object input, string content, bool error)
        {
            p.Emit(JsonSerializer.Serialize(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id, name, input } } } }));
            p.Emit(JsonSerializer.Serialize(new { type = "user", message = new { content = new[] { new { type = "tool_result", tool_use_id = id, content, is_error = error } } } }));
        }
    }
}
