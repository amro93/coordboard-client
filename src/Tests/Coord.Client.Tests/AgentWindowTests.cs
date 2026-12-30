using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Claude;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1145: Open window for agents that are not Kilo. Claude Code opens <c>claude --resume &lt;id&gt;</c> in the folder its
/// conversation was made in, with the board server for the agent, after a running headless turn ends (taken over); the
/// command is done once the window attached. Antigravity opens on its folder; other apps are refused with the reason.
/// </summary>
public sealed class AgentWindowTests : IDisposable
{
    private const string Agent = "claude-dev";
    private const string Claude = @"C:\Tools\claude\claude.exe";
    private const string Client = @"C:\Tools\coordboard-client\coordboard-client.exe";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb1145-" + Guid.NewGuid().ToString("N"));
    private readonly string _workDir;
    private readonly string _cardDir;
    private readonly string _movedDir;
    private readonly AgentStateStore _store;

    public AgentWindowTests()
    {
        _workDir = Path.Combine(_root, "repo");
        _cardDir = Path.Combine(_root, "wt", "CB-7-f1");
        Directory.CreateDirectory(_workDir);
        Directory.CreateDirectory(_cardDir);
        Directory.CreateDirectory(_movedDir = Path.Combine(_root, "repo-moved"));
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

    private sealed class FakeWindows : IAppProcesses
    {
        public List<(string File, IReadOnlyList<string> Args, string WorkDir)> Started { get; } = [];

        public Func<int>? OnStart { get; set; }

        public bool Throw { get; set; }

        public List<ProcessInfo> Running { get; } = [];

        /// <summary>How often the process list was read since the last window started, and what happens at that read.</summary>
        public int Looks { get; private set; }

        public Action<int>? OnLook { get; set; }

        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default)
        {
            if (Started.Count > 0) OnLook?.Invoke(++Looks);
            return Task.FromResult(new SystemSnapshot([.. Running], new Dictionary<int, IReadOnlyList<int>>()));
        }

        public bool ProcessIsWindow { get; set; }

        public int Asked { get; private set; }

        public bool IsRunning(int pid)
        {
            Asked++;
            return Running.Any(p => p.Pid == pid);
        }

        public void KillTree(int pid) => throw new InvalidOperationException("Open window never stops an app");

        public int StartVisible(string fileName, IReadOnlyList<string> args, string workDir)
        {
            if (Throw) throw new InvalidOperationException("no desktop session");
            Started.Add((fileName, args, workDir));
            return OnStart?.Invoke() ?? 9100;
        }

        public List<(string File, IReadOnlyList<string> Args, string WorkDir)> Detached { get; } = [];

        public int StartDetached(string fileName, IReadOnlyList<string> args, string workDir)
        {
            if (Throw) throw new InvalidOperationException("no desktop session");
            Detached.Add((fileName, args, workDir));
            return 9200;
        }
    }

    private HostHarness Harness(string app = "claude-code", string? cliSession = null, string? cliDir = null)
    {
        if (cliSession is not null)
        {
            var saved = new SavedAgents();
            saved.Agents[Agent] = new SavedAgent { SessionId = Guid.NewGuid(), CliSessionId = cliSession, CliSessionDir = cliDir };
            _store.Save("BIM", saved);
        }

        var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = _workDir, App = app }, _store);
        h.AddAgent(Agent, app: app);
        h.Host.IsOwnerAlive = (_, _) => true;
        return h;
    }

    private AgentWindowOpener Opener(HostHarness h, FakeWindows windows, Func<string, string?>? find = null, int reads = 3, int noteAfter = 1) =>
        new(h.Config, h.Host, _store, new AppConversationLocator(_root, _ => null, (_, _, _, _) => Task.FromResult<string?>(null)), windows,
            h.Clock, h.Log, find ?? (cmd => cmd switch { "claude" => Claude, _ => null }), Client)
        {
            VerifyReads = reads,
            NoteAfter = noteAfter,
            VerifyDelay = TimeSpan.Zero,
            EndRunWait = TimeSpan.FromSeconds(10),
        };

    /// <summary>The fake window attaches to the board as the agent when it starts, as its <c>coordboard-client mcp</c> does.</summary>
    private static void Attaches(HostHarness h, FakeWindows windows, int pid = 9100) =>
        windows.OnStart = () =>
        {
            h.Host.AttachAsync(Agent, pid + 1, takeover: true).GetAwaiter().GetResult();
            return pid;
        };

    [Fact]
    public async Task A_claude_agent_opens_on_its_headless_conversation_in_the_card_folder_and_the_command_is_done()
    {
        using var h = Harness(cliSession: "sess-7", cliDir: _cardDir);
        var windows = new FakeWindows();
        Attaches(h, windows);

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("done", r.Detail);
        r.Conversation.ShouldBe("sess-7");
        r.Folder.ShouldBe(_cardDir);
        var (file, args, dir) = windows.Started.ShouldHaveSingleItem();
        file.ShouldBe(Claude);
        dir.ShouldBe(_cardDir);
        args.Take(3).ShouldBe(["--permission-mode=manual", "--resume", "sess-7"]);
        // The card worktree has no .mcp.json: the window gets the board server for the agent, from a file.
        var mcp = File.ReadAllText(args[args.ToList().IndexOf("--mcp-config") + 1]);
        mcp.ShouldContain(Client.Replace("\\", "\\\\", StringComparison.Ordinal));
        mcp.ShouldContain($"\"{Agent}\"");
        args.ShouldContain("mcp__coordboard");
        // Review round 1: a shell-executed claude.cmd ends the command line at a newline, so no argument may hold one,
        // and the line a person pastes reads back to the same arguments.
        args.ShouldAllBe(a => !a.Contains('\n') && !a.Contains('\r'));
        SplitArgs(AppProcesses.JoinArgs(args)).ShouldBe(args);
        h.Host.AttachedFor(Agent).ShouldNotBeNull();
        h.Host.IsLocallyPaused(Agent).ShouldBeFalse(); // the hold is lifted; the attached session holds the agent
        _store.LoadConversation("BIM", Agent).ShouldNotBeNull().Id.ShouldBe("sess-7");
    }

    [Theory]
    [InlineData("runs")] // the conversation of the client's own runs, in the card's folder
    [InlineData("window")] // only the one recorded at the last window
    [InlineData(null)] // none yet
    public async Task CB3881_the_preview_of_a_window_is_what_the_window_starts_with(string? conversation)
    {
        using var h = conversation == "runs" ? Harness(cliSession: "sess-7", cliDir: _cardDir) : Harness();
        if (conversation == "window") _store.SaveConversation("BIM", Agent, new AppConversation("claude-code", "sess-7", _workDir, h.Clock.GetUtcNow()));
        h.Host.ClaudeOptions = new ClaudeOptions(h.Config, new ClaudeHelp((_, _, _) => Task.FromResult<string?>(null)));
        var windows = new FakeWindows();
        Attaches(h, windows);
        var opener = Opener(h, windows);

        var preview = await h.Host.ClaudeOptions.PreviewAsync(h.Host, Agent, "window", null, null, Client, opener, TestContext.Current.CancellationToken);
        windows.Started.ShouldBeEmpty();
        (await opener.OpenAsync(Agent)).Status.ShouldBe("done");

        var args = windows.Started.ShouldHaveSingleItem().Args;
        preview.Problems.ShouldBeEmpty();
        preview.Args.Select(a => a.Text).ShouldBe(args);
        args.Contains("--resume").ShouldBe(conversation is not null);
        var guard = args.ToList().IndexOf("--settings");
        guard.ShouldBeGreaterThan(0, "the window refuses a push to main");
        preview.Args[guard].From.ShouldBe("client");
        preview.Args[guard + 1].From.ShouldBe("client");
    }

    [Theory]
    [InlineData("haiku", null, "--model haiku", "board")] // no start options at all
    [InlineData("haiku", "sonnet", "--model haiku", "board")]
    [InlineData(null, "sonnet", "--model=sonnet", "you")]
    [InlineData(" ", "sonnet", "--model=sonnet", "you")]
    [InlineData(null, null, null, null)]
    public async Task CB4311_a_window_and_its_preview_get_the_boards_model_else_the_one_chosen_here(string? board, string? own, string? expected, string? from)
    {
        using var h = Harness(cliSession: "sess-7", cliDir: _cardDir);
        SetBoardModel(h, board);
        if (own is not null) h.Config.Update(c => c.Agents[Agent].ClaudeOptions = new() { ["model"] = System.Text.Json.JsonSerializer.SerializeToElement(own) });
        h.Host.ClaudeOptions = new ClaudeOptions(h.Config, new ClaudeHelp((_, _, _) => Task.FromResult<string?>(null)));
        var windows = new FakeWindows();
        Attaches(h, windows);
        var opener = Opener(h, windows);

        var preview = await h.Host.ClaudeOptions.PreviewAsync(h.Host, Agent, "window", null, null, Client, opener, TestContext.Current.CancellationToken);
        (await opener.OpenAsync(Agent)).Status.ShouldBe("done");

        var args = windows.Started.ShouldHaveSingleItem().Args;
        ModelIn(args).ShouldBe(expected);
        preview.Args.Select(a => a.Text).ShouldBe(args);
        preview.Args.Where(a => a.Text.StartsWith("--model", StringComparison.Ordinal)).Select(a => a.From).ShouldBe(from is null ? [] : [from]);

        static string? ModelIn(IReadOnlyList<string> args)
        {
            var at = args.ToList().FindIndex(a => a.StartsWith("--model", StringComparison.Ordinal));
            args.Count(a => a.StartsWith("--model", StringComparison.Ordinal)).ShouldBe(at < 0 ? 0 : 1);
            return at < 0 ? null : args[at] == "--model" ? $"--model {args[at + 1]}" : args[at];
        }
    }

    [Theory]
    [InlineData("opus&calc")]
    [InlineData("--dangerously-skip-permissions")]
    public async Task CB4311_a_board_model_that_is_no_model_name_opens_no_window_and_says_why(string model)
    {
        using var h = Harness();
        SetBoardModel(h, model);
        var windows = new FakeWindows();

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("refused");
        r.Detail.ShouldContain("is not a model name");
        windows.Started.ShouldBeEmpty();
    }

    private static void SetBoardModel(HostHarness h, string? model) =>
        h.Host.SyncAgents([.. h.Host.Agents.Select(a => new AgentInfo(a.ParticipantId, a.Handle, a.Name, a.App, model, a.Roles, false, false, null))]);

    /// <summary>The window's files are kept by agent: an agent of its own, so that no other test writes them.</summary>
    private HostHarness HarnessOf(string agent)
    {
        var h = new HostHarness(cfg => cfg.Agents[agent] = new AgentLocalConfig { WorkDir = _workDir, App = "claude-code" }, _store);
        h.AddAgent(agent, app: "claude-code");
        h.Host.ClaudeOptions = new ClaudeOptions(h.Config, new ClaudeHelp((_, _, _) => Task.FromResult<string?>(null)));
        return h;
    }

    [Fact]
    public async Task CB4195_the_files_the_windows_line_names_are_there_before_a_window_was_opened()
    {
        var agent = "pasted-" + Guid.NewGuid().ToString("N")[..8];
        using var h = HarnessOf(agent);
        var windows = new FakeWindows();
        Task<ClaudePreview> Preview() =>
            h.Host.ClaudeOptions.PreviewAsync(h.Host, agent, "window", null, null, Client, Opener(h, windows), TestContext.Current.CancellationToken);

        var preview = await Preview();

        windows.Started.ShouldBeEmpty();
        preview.Notes.ShouldBeEmpty();
        var args = preview.Args.Select(a => a.Text).ToList();
        File.ReadAllText(args[args.IndexOf("--mcp-config") + 1]).ShouldContain(agent);
        var settings = args[args.IndexOf("--settings") + 1];
        var env = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(settings))!["env"]!.AsObject();
        var hooks = env.Single(e => e.Key.StartsWith("GIT_CONFIG_VALUE_", StringComparison.Ordinal)).Value!.GetValue<string>();
        File.Exists(Path.Combine(hooks, "pre-push")).ShouldBeTrue("the lock itself");

        // A file that can't be written: the line would not work, and the page says so.
        File.Delete(settings);
        Directory.CreateDirectory(settings);
        try
        {
            (await Preview()).Notes.ShouldHaveSingleItem().Message.ShouldStartWith("This line does not work yet: a file it names could not be written");
        }
        finally
        {
            Directory.Delete(settings);
        }
    }

    [Theory]
    [InlineData("run", true)]
    [InlineData("resume", true)]
    [InlineData("window", false)]
    public async Task CB4195_the_line_of_a_run_says_that_the_lock_is_not_in_it(string start, bool says)
    {
        var agent = "pasted-" + Guid.NewGuid().ToString("N")[..8];
        using var h = HarnessOf(agent);

        var preview = await h.Host.ClaudeOptions.PreviewAsync(h.Host, agent, start, null, null, Client, Opener(h, new FakeWindows()), TestContext.Current.CancellationToken);

        preview.Line.ShouldNotBeNull();
        preview.Notes.Any(n => n.Message.Contains("lock that refuses a push to main", StringComparison.Ordinal)).ShouldBe(says);
    }

    /// <summary>CommandLineToArgvW's reading of a command line (the Windows C runtime's rules).</summary>
    private static List<string> SplitArgs(string line)
    {
        List<string> args = [];
        var i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && line[i] == ' ') i++;
            if (i >= line.Length) break;
            var sb = new System.Text.StringBuilder();
            var quoted = false;
            while (i < line.Length && (quoted || line[i] != ' '))
            {
                var slashes = 0;
                while (i < line.Length && line[i] == '\\') { slashes++; i++; }
                if (i < line.Length && line[i] == '"')
                {
                    sb.Append('\\', slashes / 2);
                    if (slashes % 2 == 1) sb.Append('"'); else quoted = !quoted;
                    i++;
                }
                else
                {
                    sb.Append('\\', slashes);
                    if (i < line.Length && (quoted || line[i] != ' ')) { sb.Append(line[i]); i++; }
                }
            }

            args.Add(sb.ToString());
        }

        return args;
    }

    [Theory]
    [InlineData(true)] // the conversation of the client's own runs
    [InlineData(false)] // only the one recorded at the last window
    public async Task CB3635_after_a_move_the_window_opens_the_same_conversation_in_the_new_folder(bool ofRuns)
    {
        using var h = ofRuns ? Harness(cliSession: "sess-7", cliDir: _workDir) : Harness();
        if (!ofRuns) _store.SaveConversation("BIM", Agent, new AppConversation("claude-code", "sess-7", _workDir, h.Clock.GetUtcNow()));
        var windows = new FakeWindows();
        Attaches(h, windows);

        MoveTo(h, _movedDir);
        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("done", r.Detail);
        var (_, args, dir) = windows.Started.ShouldHaveSingleItem();
        dir.ShouldBe(_movedDir);
        args.Take(3).ShouldBe(["--permission-mode=manual", "--resume", "sess-7"]);
    }

    /// <summary>What Claude Code 2.1.358 writes first, with the fields the client reads.</summary>
    private static string StartLine(string conversation) =>
        $$"""{"type":"system","subtype":"init","session_id":"{{conversation}}","mcp_servers":[{"name":"coordboard","status":"connected"}],"tools":["mcp__coordboard__board_inbox"]}""";

    /// <summary>The agent never had a window: only its own run says which conversation it works in (test case CB-4055).</summary>
    [Theory]
    [InlineData("after the run")]
    [InlineData("during the run")]
    [InlineData("before its first line")]
    public async Task CB3635_after_a_move_the_window_opens_the_conversation_a_real_run_began(string moved)
    {
        using var h = Harness();
        var (wake, process) = await h.StartRunAsync(Agent);
        if (moved == "before its first line") MoveTo(h, _movedDir);
        process.Emit(StartLine("01a2c3ab-0000-7000-8000-00000000000a"));
        await HostHarness.Eventually(() => h.Host.HeadlessConversation(Agent) is not null);
        if (moved == "during the run") MoveTo(h, _movedDir);
        process.ExitWith(0);
        await wake.Run!;
        if (moved == "after the run") MoveTo(h, _movedDir);
        var windows = new FakeWindows();
        Attaches(h, windows);

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("done", r.Detail);
        var (_, args, dir) = windows.Started.ShouldHaveSingleItem();
        dir.ShouldBe(_movedDir);
        args.Take(3).ShouldBe(["--permission-mode=manual", "--resume", "01a2c3ab-0000-7000-8000-00000000000a"]);
    }

    [Fact]
    public void CB3635_only_the_start_line_names_the_conversation_not_the_result_of_a_failed_resume()
    {
        var usage = new RunUsage();
        OutputParsers.ParseClaudeStreamJson("""{"type":"result","subtype":"error_during_execution","is_error":true,"session_id":"01a2c3ab-0000-7000-8000-0000000000ff","errors":["No conversation found with session ID: 01a2c3ab-0000-7000-8000-0000000000ff"]}""", usage);
        usage.ClaudeConversation.ShouldBeNull();

        OutputParsers.ParseClaudeStreamJson(StartLine("sess-8"), usage);
        (usage.ClaudeConversation, usage.ExternalSessionId).ShouldBe(("sess-8", null));
    }

    [Fact]
    public async Task CB3635_a_conversation_of_a_cards_own_worktree_stays_there_after_a_move()
    {
        using var h = Harness(cliSession: "sess-7", cliDir: _cardDir);
        var windows = new FakeWindows();
        Attaches(h, windows);

        MoveTo(h, _movedDir);
        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("done", r.Detail);
        windows.Started.ShouldHaveSingleItem().WorkDir.ShouldBe(_cardDir);
    }

    [Fact]
    public async Task CB3635_a_window_opened_while_the_agent_is_being_woken_waits_for_the_wake_and_joins()
    {
        using var h = Harness();
        var windows = new FakeWindows();
        Attaches(h, windows);
        var claiming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = async _ =>
        {
            claiming.TrySetResult();
            await goOn.Task;
            return FakeServerApi.Batch("f1", "CB-1", 1);
        };
        var wake = h.Host.WakeAsync(Agent, "push");
        await claiming.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var opening = Opener(h, windows).OpenAsync(Agent);
        await Task.Delay(300);
        windows.Started.ShouldBeEmpty("no session can attach while the wake is starting");
        goOn.SetResult();

        var r = await opening;
        await wake;
        r.Status.ShouldBe("done", r.Detail);
        h.Runner.Started.ShouldBeEmpty();
    }

    private static void MoveTo(HostHarness h, string folder) =>
        h.Host.SyncAgents([new AgentInfo(h.Host.Find(Agent)!.ParticipantId, Agent, Agent, "claude-code", null, ["builder"], false, false, null) { WorkDir = folder, SettingsVersion = 1 }]);

    [Fact]
    public async Task A_running_headless_turn_ends_as_taken_over_before_the_window_opens()
    {
        using var h = Harness(cliSession: "sess-7", cliDir: _cardDir);
        var (wake, process) = await h.StartRunAsync(Agent);
        var windows = new FakeWindows();
        windows.OnStart = () =>
        {
            process.Killed.ShouldBeTrue(); // stopped before the window started
            h.Host.AttachAsync(Agent, 9101, takeover: true).GetAwaiter().GetResult();
            return 9100;
        };

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("done", r.Detail);
        var run = await wake.Run!;
        run.Result.ShouldBe(Coordboard.Client.Server.RunResults.TakenOver);
        run.Error.ShouldNotBeNull().ShouldStartWith("stopped by takeover");
    }

    [Fact]
    public async Task With_no_conversation_it_opens_a_new_one_in_the_work_folder()
    {
        using var h = Harness();
        var windows = new FakeWindows();
        Attaches(h, windows);

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("done", r.Detail);
        r.Detail.ShouldContain("new conversation");
        var (_, args, dir) = windows.Started.ShouldHaveSingleItem();
        dir.ShouldBe(_workDir);
        args.ShouldNotContain("--resume");
    }

    [Fact]
    public async Task A_window_in_a_linked_folder_gets_the_board_server_too_so_nobody_has_to_approve_it()
    {
        await File.WriteAllTextAsync(Path.Combine(_workDir, ".mcp.json"), """{"mcpServers":{"coordboard":{"type":"stdio","command":"x"}}}""");
        using var h = Harness();
        var windows = new FakeWindows();
        Attaches(h, windows);

        (await Opener(h, windows).OpenAsync(Agent)).Status.ShouldBe("done");

        // CB-3461: Claude Code asks about a folder's server, not about one from the command line; of the same name only that one starts.
        windows.Started.ShouldHaveSingleItem().Args.ShouldContain("--mcp-config");
    }

    [Fact]
    public async Task An_agent_already_open_in_a_session_is_refused_and_nothing_starts()
    {
        using var h = Harness(cliSession: "sess-7", cliDir: _cardDir);
        await h.Host.AttachAsync(Agent, 501);
        var windows = new FakeWindows();

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("refused");
        r.Detail.ShouldContain("already open in a session");
        windows.Started.ShouldBeEmpty();
        h.Host.IsLocallyPaused(Agent).ShouldBeFalse();
    }

    [Fact]
    public async Task A_window_that_never_attaches_fails_with_the_command_and_the_agent_goes_on_headless()
    {
        using var h = Harness(cliSession: "sess-7", cliDir: _cardDir);
        var windows = new FakeWindows();

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("failed");
        r.Detail.ShouldContain("did not attach");
        r.Detail.ShouldContain("--resume sess-7");
        h.Host.IsLocallyPaused(Agent).ShouldBeFalse();
    }

    [Fact]
    public async Task While_the_window_waits_the_page_says_that_a_person_has_to_answer_in_it()
    {
        // CB-3636: "Trust this repository?" is asked only in a window, after weeks of headless runs, and nobody knew.
        using var h = Harness(cliSession: "sess-7", cliDir: _cardDir);
        var told = new List<string>();
        var windows = new FakeWindows();
        windows.Running.Add(new(9100, 1, "claude.exe", "claude.exe")); // open, and nobody has answered in it
        var waits = await Opener(h, windows).OpenAsync(Agent, t => { told.Add(t); return Task.CompletedTask; });

        var note = told.ShouldHaveSingleItem();
        note.ShouldContain("trust the folder");
        note.ShouldContain("a person has to answer there: the client never answers for you");
        waits.Status.ShouldBe("failed");
        waits.Detail.ShouldContain("trust the folder"); // and the reason still names it at the end
    }

    [Fact]
    public async Task A_window_that_joins_at_once_has_nothing_to_say()
    {
        using var h = Harness();
        var windows = new FakeWindows();
        Attaches(h, windows);
        var told = new List<string>();

        var r = await Opener(h, windows).OpenAsync(Agent, t => { told.Add(t); return Task.CompletedTask; });

        r.Status.ShouldBe("done", r.Detail);
        told.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(3, 0)] // it joins within a few seconds: nothing to say
    [InlineData(0, 1)] // it waits: said once, after the fourth look (about 6 s)
    public async Task CB4196_only_a_window_that_still_waits_after_a_few_looks_shows_the_note(int joinsAtLook, int notes)
    {
        using var h = Harness();
        var windows = new FakeWindows();
        windows.OnLook = look =>
        {
            if (look == joinsAtLook) h.Host.AttachAsync(Agent, 9101, takeover: true).GetAwaiter().GetResult();
        };
        var told = new List<int>();

        var r = await Opener(h, windows, reads: 8, noteAfter: 3).OpenAsync(Agent, _ => { told.Add(windows.Looks); return Task.CompletedTask; });

        r.Status.ShouldBe(joinsAtLook > 0 ? "done" : "failed", r.Detail);
        told.ShouldBe(Enumerable.Repeat(4, notes));
    }

    /// <summary>A Linux window: the terminal (9100) and Claude Code in it (9105), both with the window's board setting on their command line.</summary>
    private static void OpensInATerminal(FakeWindows windows, bool claudeSeen = true) =>
        windows.OnStart = () =>
        {
            var line = "claude " + string.Join(' ', windows.Started[^1].Args);
            windows.Running.Add(new(9100, 1, "xterm", "xterm -e " + line));
            if (claudeSeen) windows.Running.Add(new(9105, 9100, "claude", line));
            return 9100;
        };

    [Fact]
    public async Task CB4196_a_closed_window_ends_the_command_two_looks_later_and_says_so()
    {
        using var h = Harness();
        var windows = new FakeWindows();
        OpensInATerminal(windows);
        windows.OnLook = look => { if (look == 3) windows.Running.Clear(); };

        var r = await Opener(h, windows, reads: 30).OpenAsync(Agent);

        r.Status.ShouldBe("failed");
        r.Detail.ShouldContain("the window was closed before Claude Code joined the board");
        windows.Looks.ShouldBe(4);
        h.Host.IsLocallyPaused(Agent).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)] // the terminal handed the window to another process: Claude Code still runs in it
    [InlineData(false)] // Claude Code was never seen, so its end can't be seen either
    public async Task CB4196_an_ended_terminal_alone_is_no_closed_window(bool claudeSeen)
    {
        using var h = Harness();
        var windows = new FakeWindows();
        OpensInATerminal(windows, claudeSeen);
        windows.OnLook = look => { if (look == 2) windows.Running.RemoveAll(p => p.Pid == 9100); };

        var r = await Opener(h, windows, reads: 8).OpenAsync(Agent);

        r.Status.ShouldBe("failed");
        r.Detail.ShouldContain("did not attach to the board in time");
        windows.Looks.ShouldBe(9); // every look, and the one for the reason
    }

    [Fact]
    public async Task CB4196_an_earlier_window_of_the_agent_that_closes_is_not_taken_for_the_new_one()
    {
        using var h = Harness();
        var windows = new FakeWindows();
        await Opener(h, windows).OpenAsync(Agent);
        windows.Running.Add(new(8000, 1, "claude", "claude " + string.Join(' ', windows.Started[^1].Args)));
        windows.OnStart = () =>
        {
            windows.OnLook = _ => windows.Running.Clear();
            return 9100;
        };

        var r = await Opener(h, windows, reads: 8).OpenAsync(Agent);

        r.Detail.ShouldContain("did not attach to the board in time");
    }

    [Fact]
    public async Task CB4196_on_Windows_the_started_process_is_the_window_and_the_process_list_is_not_read()
    {
        using var h = Harness();
        var windows = new FakeWindows { ProcessIsWindow = true, OnLook = _ => { } };

        var r = await Opener(h, windows, reads: 30).OpenAsync(Agent); // 9100 does not run: closed at once

        r.Status.ShouldBe("failed");
        r.Detail.ShouldContain("the window was closed before Claude Code joined the board");
        (windows.Asked, windows.Looks).ShouldBe((2, 0));
    }

    [Fact]
    public async Task A_note_the_board_does_not_take_does_not_end_the_window()
    {
        using var h = Harness();
        var windows = new FakeWindows();
        var opener = Opener(h, windows);

        var r = await opener.OpenAsync(Agent, _ =>
        {
            h.Host.AttachAsync(Agent, 9101, takeover: true).GetAwaiter().GetResult(); // the person answered meanwhile
            throw new HttpRequestException("the board is away");
        });

        r.Status.ShouldBe("done", r.Detail);
    }

    [Fact]
    public async Task A_window_that_waits_does_not_hold_up_another_agents()
    {
        const string Other = "claude-other";
        using var h = Harness();
        var folder = Path.Combine(_root, "other");
        Directory.CreateDirectory(folder);
        h.Config.Update(c => c.Agents[Other] = new AgentLocalConfig { WorkDir = folder, App = "claude-code" });
        h.AddAgent(Other, app: "claude-code");
        var windows = new FakeWindows();
        var opener = Opener(h, windows);
        var waiting = new TaskCompletionSource();
        var goOn = new TaskCompletionSource();
        var first = opener.OpenAsync(Agent, async _ => { waiting.SetResult(); await goOn.Task; });
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));

        windows.OnStart = () =>
        {
            h.Host.AttachAsync(Other, 9301, takeover: true).GetAwaiter().GetResult();
            return 9300;
        };
        var second = await opener.OpenAsync(Other).WaitAsync(TimeSpan.FromSeconds(30));

        second.Status.ShouldBe("done", second.Detail);
        first.IsCompleted.ShouldBeFalse();
        goOn.SetResult();
        (await first).Status.ShouldBe("failed"); // nobody answered in it
    }

    [Fact]
    public async Task A_window_that_cannot_start_fails_and_lifts_the_hold()
    {
        using var h = Harness();
        var windows = new FakeWindows { Throw = true };

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("failed", r.Detail);
        r.Detail.ShouldContain("no desktop session");
        h.Host.IsLocallyPaused(Agent).ShouldBeFalse();
    }

    [Fact]
    public async Task An_agent_paused_on_this_device_stays_paused_after_its_window()
    {
        using var h = Harness();
        h.Host.Pause(Agent);
        var windows = new FakeWindows();
        Attaches(h, windows);

        (await Opener(h, windows).OpenAsync(Agent)).Status.ShouldBe("done");

        h.Host.IsLocallyPaused(Agent).ShouldBeTrue();
    }

    [Fact]
    public async Task Claude_code_not_installed_is_refused()
    {
        using var h = Harness();
        var windows = new FakeWindows();

        var r = await Opener(h, windows, _ => null).OpenAsync(Agent);

        r.Status.ShouldBe("refused");
        r.Detail.ShouldContain("not installed");
        windows.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task Antigravity_opens_on_the_agent_folder_or_says_it_is_not_installed()
    {
        using var h = Harness(app: "antigravity");
        var windows = new FakeWindows();

        var opened = await Opener(h, windows, cmd => cmd == "antigravity" ? @"C:\Tools\Antigravity\antigravity.exe" : null).OpenAsync(Agent);
        var missing = await Opener(h, windows, _ => null).OpenAsync(Agent);

        opened.Status.ShouldBe("done", opened.Detail);
        windows.Started.ShouldBeEmpty("Antigravity is a GUI app: it never goes through the terminal (CB-1256)");
        var (file, args, dir) = windows.Detached.ShouldHaveSingleItem();
        file.ShouldEndWith("antigravity.exe");
        args.ShouldBe([_workDir]);
        dir.ShouldBe(_workDir);
        missing.Status.ShouldBe("refused");
        missing.Detail.ShouldContain("Antigravity is not installed");
    }

    [Fact]
    public async Task Antigravity_with_only_agy_on_path_opens_the_cli_in_a_terminal_on_the_agent_folder()
    {
        // CB-1577: a Linux install puts only the Antigravity CLI (agy) on PATH; the client used to refuse it as not installed.
        using var h = Harness(app: "antigravity");
        var windows = new FakeWindows();

        var opened = await Opener(h, windows, cmd => cmd == "agy" ? "/usr/local/bin/agy" : null).OpenAsync(Agent);

        opened.Status.ShouldBe("done", opened.Detail);
        opened.Detail.ShouldContain("agy");
        windows.Detached.ShouldBeEmpty("agy is a terminal app, not the GUI launcher");
        var (file, args, dir) = windows.Started.ShouldHaveSingleItem();
        file.ShouldBe("/usr/local/bin/agy");
        args.ShouldBeEmpty();
        dir.ShouldBe(_workDir);
    }

    [Fact]
    public async Task Antigravity_prefers_the_app_when_both_commands_are_on_path()
    {
        using var h = Harness(app: "antigravity");
        var windows = new FakeWindows();

        var opened = await Opener(h, windows, cmd => cmd switch
        {
            "antigravity" => @"C:\Tools\Antigravity\antigravity.exe",
            "agy" => @"C:\Tools\agy.exe",
            _ => null,
        }).OpenAsync(Agent);

        opened.Status.ShouldBe("done", opened.Detail);
        windows.Started.ShouldBeEmpty();
        windows.Detached.ShouldHaveSingleItem().File.ShouldEndWith("antigravity.exe");
    }

    [Fact]
    public async Task Antigravity_with_neither_command_is_refused_naming_both()
    {
        using var h = Harness(app: "antigravity");
        var windows = new FakeWindows();
        var asked = new List<string>();

        var missing = await Opener(h, windows, cmd => { asked.Add(cmd); return null; }).OpenAsync(Agent);

        missing.Status.ShouldBe("refused");
        missing.Detail.ShouldContain("neither antigravity nor agy was found on PATH");
        missing.Detail.ShouldContain("restart the client");
        asked.ShouldBe(["antigravity", "agy"]);
        windows.Started.ShouldBeEmpty();
        windows.Detached.ShouldBeEmpty();
    }

    [Fact]
    public async Task Antigravity_agy_start_failure_is_failed_with_the_reason()
    {
        using var h = Harness(app: "antigravity");
        var windows = new FakeWindows { Throw = true };

        var failed = await Opener(h, windows, cmd => cmd == "agy" ? "/usr/local/bin/agy" : null).OpenAsync(Agent);

        failed.Status.ShouldBe("failed");
        failed.Detail.ShouldContain("no desktop session");
    }

    [Fact]
    public async Task Another_app_is_refused_with_the_reason()
    {
        using var h = Harness(app: "codex");
        var windows = new FakeWindows();

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("refused");
        r.Detail.ShouldContain("has no window to open");
        windows.Started.ShouldBeEmpty();
    }

    [Fact]
    public void The_conversation_folder_is_read_back_from_the_saved_state()
    {
        using (var h = Harness(cliSession: "sess-9", cliDir: _cardDir))
        {
            h.Host.HeadlessConversation(Agent).ShouldBe(("sess-9", _cardDir));
        }
    }

    [Fact]
    public async Task A_claude_agent_with_no_work_folder_is_refused_with_how_to_set_one_up()
    {
        using var h = new HostHarness(null, _store);
        h.AddAgent(Agent, app: "claude-code");
        var windows = new FakeWindows();

        var r = await Opener(h, windows).OpenAsync(Agent);

        r.Status.ShouldBe("refused");
        r.Detail.ShouldBe($"@{Agent} has no work folder on this computer: set it up on this computer's local page, or run coordboard-client link {Agent} --app claude --folder DIR");
        r.Detail.ShouldNotContain("client.json");
        windows.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_claude_agent_with_no_work_folder_opens_in_the_folder_the_client_set_up()
    {
        using var h = new HostHarness(null, _store);
        h.AddAgent(Agent, app: "claude-code");
        h.Host.IsOwnerAlive = (_, _) => true;
        h.Host.Folders = new AgentFolders(h.Config, new FakeGit(), Client, null, h.Log, h.Clock, userHome: _root);
        var windows = new FakeWindows();
        Attaches(h, windows);

        var r = await Opener(h, windows).OpenAsync(Agent);

        var folder = Path.Combine(_root, "projects", "bim-" + Agent);
        r.Status.ShouldBe("done", r.Detail);
        windows.Started.ShouldHaveSingleItem().WorkDir.ShouldBe(folder);
        h.Config.Current.Agents[Agent].WorkDir.ShouldBe(folder);
    }
}
