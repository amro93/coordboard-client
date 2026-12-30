using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-370: doctor restart stops an agent's app and starts it again on the same conversation (Kilo <c>--session ses_…</c>,
/// Claude Code <c>--resume &lt;session id&gt;</c>), then verifies the new app attached. Every check runs before the stop, so a
/// refused restart leaves the old app untouched.
/// </summary>
public sealed class AppRestartTests : IDisposable
{
    private const string Kilo = @"C:\Tools\kilo\kilo.exe";
    private const string Claude = @"C:\Tools\claude\claude.exe";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb370-" + Guid.NewGuid().ToString("N"));
    private readonly string _workDir;
    private readonly AgentStateStore _store;

    public AppRestartTests()
    {
        _workDir = Path.Combine(_root, "worktrees", "kilo-dev");
        Directory.CreateDirectory(_workDir);
        _store = new AgentStateStore(Path.Combine(_root, "coordboard.db"));
    }

    public void Dispose()
    {
        _store.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // a locked temp file is left for the OS to clean
        }
    }

    private sealed class FakeProcesses(params ProcessInfo[] processes) : IAppProcesses
    {
        public List<int> Killed { get; } = [];

        public List<(string File, IReadOnlyList<string> Args, string WorkDir)> Started { get; } = [];

        public Action<int>? OnKill { get; set; }

        public Func<int>? OnStart { get; set; }

        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemSnapshot(processes, new Dictionary<int, IReadOnlyList<int>>()));

        public void KillTree(int pid)
        {
            Killed.Add(pid);
            OnKill?.Invoke(pid);
        }

        public int StartVisible(string fileName, IReadOnlyList<string> args, string workDir)
        {
            Started.Add((fileName, args, workDir));
            return OnStart?.Invoke() ?? 9000;
        }

        public List<(string File, IReadOnlyList<string> Args, string WorkDir)> Detached { get; } = [];

        public int StartDetached(string fileName, IReadOnlyList<string> args, string workDir)
        {
            Detached.Add((fileName, args, workDir));
            return 9001;
        }
    }

    private HostHarness Harness(string handle, string app, bool allowRestart = false)
    {
        var h = new HostHarness(cfg => cfg.Agents[handle] = new AgentLocalConfig { WorkDir = _workDir, App = app, AllowRestart = allowRestart }, _store);
        h.AddAgent(handle);
        h.Host.IsOwnerAlive = (_, _) => true;
        return h;
    }

    private AppRestarter Restarter(HostHarness h, IAppProcesses processes, AppConversationLocator locator) =>
        new(h.Config, h.Host, _store, locator, processes, h.Clock, h.Log, cmd => cmd switch { "kilo" => Kilo, "claude" => Claude, _ => null },
            @"C:\Tools\coordboard-client\coordboard-client.exe")
        {
            VerifyReads = 3,
            VerifyDelay = TimeSpan.Zero,
        };

    private AppConversationLocator KiloLocator(Func<string?> sessionList) =>
        new(_root, cmd => cmd == "kilo" ? Kilo : null, (_, _, _, _) => Task.FromResult(sessionList()));

    /// <summary>A shell, the app under it and the app's <c>coordboard-client mcp</c> board connection.</summary>
    private static ProcessInfo[] AppWithMcp(string handle, string appExe, int appPid) =>
    [
        new(100, 1, "cmd.exe", "cmd.exe"),
        new(appPid, 100, appExe, appExe),
        new(appPid + 1, appPid, "coordboard-client.exe", $"coordboard-client.exe mcp {handle}"),
    ];

    /// <summary>The fake app: killing it detaches its board connection; starting the new one attaches a new one.</summary>
    private static void Wire(HostHarness h, FakeProcesses processes, string handle, Guid oldRun, int newPid = 9000)
    {
        processes.OnKill = _ => h.Host.DetachAsync(oldRun, 0).GetAwaiter().GetResult();
        processes.OnStart = () =>
        {
            h.Host.AttachAsync(handle, newPid + 1).GetAwaiter().GetResult();
            return newPid;
        };
    }

    [Fact]
    public async Task A_kilo_restart_keeps_its_ses_conversation()
    {
        using var h = Harness("kilo-dev", "kilo-code");
        var (_, _, oldRun) = await h.Host.AttachAsync("kilo-dev", 501);
        var other = Path.Combine(_root, "worktrees", "kilo-dev-2");
        var list = System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            new { id = "ses_other", directory = other, time = new { updated = 3000 } }, // another worktree of the repository
            new { id = "ses_child", directory = _workDir, parentID = "ses_kept", time = new { updated = 2500 } }, // a subagent's
            new { id = "ses_kept", directory = _workDir.Replace('\\', '/') + "/", time = new { updated = 2000 } },
            new { id = "ses_old", directory = _workDir, time = new { updated = 1000 } },
        });
        var processes = new FakeProcesses(AppWithMcp("kilo-dev", "kilo.exe", 500));
        Wire(h, processes, "kilo-dev", oldRun);

        var result = await Restarter(h, processes, KiloLocator(() => list)).RestartAsync("kilo-dev", confirmed: true);

        result.Outcome.ShouldBe(RestartOutcomes.Restarted, result.Detail);
        result.Conversation.ShouldBe("ses_kept"); // its own folder's newest top-level session, not kilo-dev-2's or a child's
        processes.Killed.ShouldBe([500]);
        var started = processes.Started.Single();
        started.File.ShouldBe(Kilo);
        started.Args.ShouldBe(["--session", "ses_kept"]);
        started.WorkDir.ShouldBe(_workDir);
        result.OldPid.ShouldBe(500);
        result.NewPid.ShouldBe(9000);
        _store.LoadConversation("BIM", "kilo-dev")!.Id.ShouldBe("ses_kept");
    }

    [Fact]
    public async Task A_claude_code_restart_resumes_the_same_session_id()
    {
        using var h = Harness("claude-web-1", "claude-code");
        var (_, _, oldRun) = await h.Host.AttachAsync("claude-web-1", 701);
        var transcripts = Path.Combine(_root, ".claude", "projects", AgentReportBuilder.ProjectSlug(_workDir));
        Directory.CreateDirectory(transcripts);
        var older = Guid.NewGuid();
        var current = Guid.NewGuid();
        File.WriteAllText(Path.Combine(transcripts, older + ".jsonl"), "{}");
        File.SetLastWriteTimeUtc(Path.Combine(transcripts, older + ".jsonl"), DateTime.UtcNow.AddHours(-2));
        File.WriteAllText(Path.Combine(transcripts, current + ".jsonl"), "{}");
        File.WriteAllText(Path.Combine(transcripts, "notes.jsonl"), "{}"); // not a session
        File.SetLastWriteTimeUtc(Path.Combine(transcripts, "notes.jsonl"), DateTime.UtcNow.AddHours(1));
        var processes = new FakeProcesses(AppWithMcp("claude-web-1", "claude.exe", 700));
        Wire(h, processes, "claude-web-1", oldRun);
        var locator = new AppConversationLocator(_root, _ => null, (_, _, _, _) => Task.FromResult<string?>(null));

        // What it asks about has every part it then starts with, the guard's settings too (CB-3881).
        var ask = await Restarter(h, processes, locator).RestartAsync("claude-web-1", confirmed: false);
        var result = await Restarter(h, processes, locator).RestartAsync("claude-web-1", confirmed: true);

        result.Outcome.ShouldBe(RestartOutcomes.Restarted, result.Detail);
        processes.Started.Single().Args.ShouldContain("--settings");
        ask.Detail.ShouldContain(" --settings ");
        result.Conversation.ShouldBe(current.ToString());
        processes.Killed.ShouldBe([700]);
        processes.Started.Single().Args.Take(3).ShouldBe(["--permission-mode=manual", "--resume", current.ToString()]);
        processes.Started.Single().File.ShouldBe(Claude);
    }

    [Fact]
    public async Task A_refused_restart_leaves_the_old_process_untouched()
    {
        using var h = Harness("kilo-dev", "kilo-code");
        await h.Host.AttachAsync("kilo-dev", 501);
        const string list = """[{"id":"ses_kept","time":{"updated":1}}]""";

        // No yes and no policy: it only says what it would do.
        var processes = new FakeProcesses(AppWithMcp("kilo-dev", "kilo.exe", 500));
        var ask = await Restarter(h, processes, KiloLocator(() => list)).RestartAsync("kilo-dev", confirmed: false);
        ask.Outcome.ShouldBe(RestartOutcomes.NeedsConfirm);
        ask.Detail.ShouldContain("pid 500");
        ask.Detail.ShouldContain("--session ses_kept");

        // No conversation found or recorded: a restart would lose it.
        var none = await Restarter(h, processes, KiloLocator(() => "[]")).RestartAsync("kilo-dev", confirmed: true);
        none.Outcome.ShouldBe(RestartOutcomes.Refused);
        none.Detail.ShouldContain("nothing was stopped");

        // The app is not installed.
        var missing = await new AppRestarter(h.Config, h.Host, _store, KiloLocator(() => list), processes, h.Clock, h.Log, _ => null)
            .RestartAsync("kilo-dev", confirmed: true);
        missing.Outcome.ShouldBe(RestartOutcomes.Refused);

        // Two app processes and no --pid; and a --pid that is not the agent's app.
        var two = new FakeProcesses([.. AppWithMcp("kilo-dev", "kilo.exe", 500), .. AppWithMcp("kilo-dev", "kilo.exe", 600)]);
        (await Restarter(h, two, KiloLocator(() => list)).RestartAsync("kilo-dev", confirmed: true)).Outcome.ShouldBe(RestartOutcomes.Refused);
        (await Restarter(h, two, KiloLocator(() => list)).RestartAsync("kilo-dev", confirmed: true, pid: 100)).Outcome.ShouldBe(RestartOutcomes.Refused);

        processes.Killed.ShouldBeEmpty();
        processes.Started.ShouldBeEmpty();
        two.Killed.ShouldBeEmpty();
        two.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_agents_policy_allows_a_restart_without_a_yes_and_pid_picks_one_of_two_apps()
    {
        using var h = Harness("kilo-dev", "kilo-code", allowRestart: true);
        var (_, _, oldRun) = await h.Host.AttachAsync("kilo-dev", 601);
        var processes = new FakeProcesses([.. AppWithMcp("kilo-dev", "kilo.exe", 500), .. AppWithMcp("kilo-dev", "kilo.exe", 600)]);
        Wire(h, processes, "kilo-dev", oldRun);

        var result = await Restarter(h, processes, KiloLocator(() => """[{"id":"ses_kept"}]""")).RestartAsync("kilo-dev", confirmed: false, pid: 600);

        result.Outcome.ShouldBe(RestartOutcomes.Restarted, result.Detail);
        processes.Killed.ShouldBe([600]);
    }

    [Fact]
    public async Task The_conversation_recorded_at_attach_is_resumed_when_the_app_no_longer_lists_it()
    {
        using var h = Harness("kilo-dev", "kilo-code");
        var (_, _, oldRun) = await h.Host.AttachAsync("kilo-dev", 501);
        var answer = """[{"id":"ses_recorded"}]""";
        var locator = KiloLocator(() => answer);
        var processes = new FakeProcesses(AppWithMcp("kilo-dev", "kilo.exe", 500));
        Wire(h, processes, "kilo-dev", oldRun);
        var restarter = Restarter(h, processes, locator);
        await restarter.RememberAsync("kilo-dev");
        answer = null!; // kilo session list fails now

        var result = await restarter.RestartAsync("kilo-dev", confirmed: true);

        result.Outcome.ShouldBe(RestartOutcomes.Restarted, result.Detail);
        processes.Started.Single().Args.ShouldBe(["--session", "ses_recorded"]);
    }

    [Fact]
    public async Task A_restart_whose_app_does_not_attach_is_reported_not_verified_and_a_failed_start_says_how_to_start_it()
    {
        using var h = Harness("kilo-dev", "kilo-code");
        await h.Host.AttachAsync("kilo-dev", 501);
        var locator = KiloLocator(() => """[{"id":"ses_kept"}]""");

        var silent = new FakeProcesses(AppWithMcp("kilo-dev", "kilo.exe", 500)) { OnStart = () => 9100 };
        var notVerified = await Restarter(h, silent, locator).RestartAsync("kilo-dev", confirmed: true);
        notVerified.Outcome.ShouldBe(RestartOutcomes.NotVerified);
        notVerified.NewPid.ShouldBe(9100);

        var broken = new FakeProcesses(AppWithMcp("kilo-dev", "kilo.exe", 500)) { OnStart = () => throw new InvalidOperationException("no console") };
        var failed = await Restarter(h, broken, locator).RestartAsync("kilo-dev", confirmed: true);
        failed.Outcome.ShouldBe(RestartOutcomes.StartFailed);
        failed.Detail.ShouldContain($"{Kilo} --session ses_kept");
    }

    [Fact]
    public void The_app_is_found_above_its_board_connection_or_under_a_run_wrapper_never_the_shell()
    {
        var snapshot = new SystemSnapshot(
        [
            new(100, 1, "cmd.exe", "cmd.exe"),
            // npm's claude.cmd: the app process is node, with the mcp server under a cmd /c.
            new(200, 100, "node.exe", "node claude.js"),
            new(201, 200, "cmd.exe", "cmd /c coordboard-client mcp claude-web-1"),
            new(202, 201, "coordboard-client.exe", "coordboard-client.exe mcp claude-web-1"),
            // a run wrapper with the app and its bridge
            new(300, 100, "coordboard-client.exe", "coordboard-client.exe run kilo-dev -- kilo"),
            new(301, 300, "kilo.exe", "kilo"),
            new(302, 300, "python.exe", "python -I bridge.py 7806"),
        ], new Dictionary<int, IReadOnlyList<int>>());

        AppRestarter.AppProcessesOf(snapshot, "claude-web-1", "claude.cmd", new ClientConfig()).Select(p => p.Pid).ShouldBe([200]);
        AppRestarter.AppProcessesOf(snapshot, "kilo-dev", Kilo, new ClientConfig()).Select(p => p.Pid).ShouldBe([301]);
        AppRestarter.AppProcessesOf(snapshot, "nobody", Kilo, new ClientConfig()).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_app_hosted_by_an_ide_is_not_identified_and_its_restart_is_refused_without_stopping_the_host()
    {
        // The mcp's nearest non-shell ancestor is VS Code's host, not the app: stopping its tree would close the IDE.
        ProcessInfo[] hosted =
        [
            new(100, 1, "explorer.exe", "explorer.exe"),
            new(400, 100, "Code.exe", "Code.exe --type=extensionHost"),
            new(401, 400, "coordboard-client.exe", "coordboard-client.exe mcp claude-web-1"),
        ];
        var snapshot = new SystemSnapshot(hosted, new Dictionary<int, IReadOnlyList<int>>());
        AppRestarter.AppProcessesOf(snapshot, "claude-web-1", Claude, new ClientConfig(), out var unidentified).ShouldBeEmpty();
        unidentified.Select(p => p.Pid).ShouldBe([400]);

        using var h = Harness("claude-web-1", "claude-code", allowRestart: true);
        await h.Host.AttachAsync("claude-web-1", 401);
        var processes = new FakeProcesses(hosted);
        var locator = new AppConversationLocator(_root, _ => null, (_, _, _, _) => Task.FromResult<string?>(null));
        var restarter = Restarter(h, processes, locator);
        _store.SaveConversation("BIM", "claude-web-1", new AppConversation("claude-code", Guid.NewGuid().ToString(), _workDir, DateTimeOffset.UtcNow));

        var result = await restarter.RestartAsync("claude-web-1", confirmed: true);

        result.Outcome.ShouldBe(RestartOutcomes.Refused, result.Detail);
        result.Detail.ShouldContain("could not be identified (nearest: Code.exe 400): name it with --pid");
        processes.Killed.ShouldBeEmpty();
        processes.Started.ShouldBeEmpty();
    }

    [Fact]
    public void Arguments_are_quoted_for_the_console()
    {
        AppProcesses.JoinArgs(["--session", "ses_1"]).ShouldBe("--session ses_1");
        AppProcesses.JoinArgs(["a b", "say \"hi\"", @"C:\x y\"]).ShouldBe("\"a b\" \"say \\\"hi\\\"\" \"C:\\x y\\\\\"");
    }
    [Fact]
    public async Task Restart_never_starts_a_gui_app_like_antigravity_in_a_terminal()
    {
        // CB-1256: only the terminal apps (Claude Code, Kilo) are restarted through StartVisible; Antigravity is refused
        // before anything is stopped or started.
        using var h = Harness("ag-dev", "antigravity");
        var processes = new FakeProcesses(AppWithMcp("ag-dev", "antigravity.exe", 700));

        var result = await Restarter(h, processes, KiloLocator(() => "[]")).RestartAsync("ag-dev", confirmed: true);

        result.Outcome.ShouldBe(RestartOutcomes.Refused, result.Detail);
        processes.Killed.ShouldBeEmpty();
        processes.Started.ShouldBeEmpty();
        processes.Detached.ShouldBeEmpty();
    }

    /// <summary>A client with a second project, CB2, that has an agent <c>kilo-dev</c> too; answers the harness and CB2's view of the config.</summary>
    private (HostHarness Harness, ConfigStore Further) TwoProjects()
    {
        var h = new HostHarness(cfg =>
        {
            cfg.Agents["kilo-dev"] = new AgentLocalConfig { WorkDir = _workDir, App = "kilo-code" };
            cfg.Projects = [new EnrolmentConfig { Server = "https://board2.test", Project = "CB2", Agents = { ["kilo-dev"] = new AgentLocalConfig { WorkDir = _workDir, App = "kilo-code" } } }];
        }, _store);
        h.AddAgent("kilo-dev");
        h.Host.IsOwnerAlive = (_, _) => true;
        return (h, h.Config.ForEnrolment(h.Config.Current.Projects[0].Key));
    }

    private AppRestarter Restarter(HostHarness h, ConfigStore config, IAppProcesses processes) =>
        new(config, h.Host, _store, KiloLocator(() => """[{"id":"ses_kept"}]"""), processes, h.Clock, h.Log, cmd => cmd == "kilo" ? Kilo : null,
            @"C:\Tools\coordboard-client\coordboard-client.exe") { VerifyReads = 1, VerifyDelay = TimeSpan.Zero };

    [Fact]
    public async Task CB3503_the_open_window_of_a_further_projects_agent_is_stopped()
    {
        var (h, further) = TwoProjects();
        using var _ = h;
        var processes = new FakeProcesses(AppWithMcp("CB2/kilo-dev", "kilo.exe", 500));

        var result = await Restarter(h, further, processes).RestartAsync("kilo-dev", confirmed: true);

        result.OldPid.ShouldBe(500, result.Detail);
        processes.Killed.ShouldBe([500]);
        processes.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CB3503_the_agent_with_the_same_name_in_another_project_is_never_stopped()
    {
        var (h, further) = TwoProjects();
        using var _ = h;
        ProcessInfo[] both = [.. AppWithMcp("kilo-dev", "kilo.exe", 500), .. AppWithMcp("CB2/kilo-dev", "kilo.exe", 600)];

        var second = new FakeProcesses(both);
        await Restarter(h, further, second).RestartAsync("kilo-dev", confirmed: true);
        second.Killed.ShouldBe([600]);

        var first = new FakeProcesses(both);
        await Restarter(h, h.Config, first).RestartAsync("kilo-dev", confirmed: true);
        first.Killed.ShouldBe([500]);

        // Only the other project's window is open: there is nothing to stop, and naming its process does not help.
        var other = new FakeProcesses(AppWithMcp("kilo-dev", "kilo.exe", 500));
        (await Restarter(h, further, other).RestartAsync("kilo-dev", confirmed: true, pid: 500)).Outcome.ShouldBe(RestartOutcomes.Refused);
        await Restarter(h, further, other).RestartAsync("kilo-dev", confirmed: true);
        other.Killed.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("kilo-dev", true, false)]
    [InlineData("BIM/kilo-dev", true, false)]
    [InlineData("bim/KILO-DEV", true, false)]
    [InlineData("CB2/kilo-dev", false, true)]
    [InlineData("OTHER/kilo-dev", false, false)]
    [InlineData("CB2/kilo-dev-2", false, false)]
    public void CB3503_an_address_without_a_project_means_the_first_one(string address, bool first, bool second)
    {
        var (h, further) = TwoProjects();
        using var _ = h;

        AgentAddress.Parse(address).Means("kilo-dev", h.Config.Current).ShouldBe(first);
        AgentAddress.Parse(address).Means("kilo-dev", further.Current).ShouldBe(second);
    }
}
