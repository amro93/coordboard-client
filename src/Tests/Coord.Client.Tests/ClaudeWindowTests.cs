using System.Text.Json.Nodes;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3389: Open window and Restart join the board for the three kinds of folder: connected on the setup page (a setting that
/// reads variables a window hasn't got), linked by command, and without a <c>.mcp.json</c>. A window that can't join names why.
/// </summary>
public sealed class ClaudeWindowTests : IDisposable
{
    private const string Agent = "claude-dev";
    private const string Claude = @"C:\Tools\claude\claude.exe";
    private const string Client = @"C:\Tools\coordboard-client\coordboard-client.exe";
    private const string SetupPage = "setup page";
    private const string Linked = "linked by command";
    private const string NoFile = "no .mcp.json";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb3389-" + Guid.NewGuid().ToString("N"));
    private readonly string _workDir;
    private readonly AgentStateStore _store;

    public ClaudeWindowTests()
    {
        _workDir = Path.Combine(_root, "repo");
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

    private sealed class FakeApps : IAppProcesses
    {
        public List<ProcessInfo> Running { get; } = [];

        public List<int> Killed { get; } = [];

        public List<IReadOnlyList<string>> Started { get; } = [];

        public Action? OnStart { get; set; }

        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemSnapshot([.. Running], new Dictionary<int, IReadOnlyList<int>>()));

        public void KillTree(int pid) => Killed.Add(pid);

        public int StartVisible(string fileName, IReadOnlyList<string> args, string workDir)
        {
            Started.Add(args);
            OnStart?.Invoke();
            return 9000;
        }

        public int StartDetached(string fileName, IReadOnlyList<string> args, string workDir) => throw new InvalidOperationException("not a window");
    }

    private void Folder(string kind)
    {
        if (kind == SetupPage)
        {
            McpConfigWriter.Write(AgentApps.Find("claude-code")!, _workDir, "http://127.0.0.1:7788/mcp");
        }
        else if (kind == Linked)
        {
            AgentLink.Link("claude-code", Agent, _workDir, Client, null, userProfile: _root);
        }
    }

    private HostHarness Harness()
    {
        var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = _workDir, App = "claude-code" }, _store);
        h.AddAgent(Agent, app: "claude-code");
        h.Host.IsOwnerAlive = (_, _) => true;
        _store.SaveConversation("BIM", Agent, new AppConversation("claude-code", "sess-1", _workDir, HostHarness.Start));
        return h;
    }

    private AppConversationLocator Locator() => new(_root, _ => null, (_, _, _, _) => Task.FromResult<string?>(null));

    private AgentWindowOpener Opener(HostHarness h, FakeApps apps, string? client = Client) =>
        new(h.Config, h.Host, _store, Locator(), apps, h.Clock, h.Log, cmd => cmd == "claude" ? Claude : null, client)
        {
            VerifyReads = 2,
            VerifyDelay = TimeSpan.Zero,
        };

    private AppRestarter Restarter(HostHarness h, FakeApps apps, string? client = Client) =>
        new(h.Config, h.Host, _store, Locator(), apps, h.Clock, h.Log, cmd => cmd == "claude" ? Claude : null, client)
        {
            VerifyReads = 2,
            VerifyDelay = TimeSpan.Zero,
        };

    /// <summary>
    /// The fake Claude Code: like the real one it takes the server of <c>--mcp-config</c> over the folder's of the same name,
    /// and joins only when that is a program it can start (the window has no COORDBOARD_ variables).
    /// </summary>
    private void JoinsLikeClaudeCode(HostHarness h, FakeApps apps) => apps.OnStart = () =>
    {
        var args = apps.Started[^1].ToList();
        var option = args.IndexOf("--mcp-config");
        var file = option >= 0 ? args[option + 1] : Path.Combine(_workDir, ".mcp.json");
        if (!File.Exists(file)) return;
        var server = JsonNode.Parse(File.ReadAllText(file))!["mcpServers"]!["coordboard"]!;
        if (server["command"]?.GetValue<string>() != Client) return;
        server["args"]!.AsArray().Select(a => a!.GetValue<string>()).Take(2).ShouldBe(["mcp", Agent]);
        h.Host.AttachAsync(Agent, 9001, takeover: true).GetAwaiter().GetResult();
    };

    [Theory]
    [InlineData(SetupPage)]
    [InlineData(Linked)]
    [InlineData(NoFile)]
    public async Task Open_window_joins_the_board_from_every_kind_of_folder(string kind)
    {
        Folder(kind);
        using var h = Harness();
        var apps = new FakeApps();
        JoinsLikeClaudeCode(h, apps);

        var r = await Opener(h, apps).OpenAsync(Agent);

        r.Status.ShouldBe(AgentWindowOpener.Done, r.Detail);
        apps.Started.ShouldHaveSingleItem().Take(3).ShouldBe(["--permission-mode=manual", "--resume", "sess-1"]);
    }

    [Theory]
    [InlineData(SetupPage)]
    [InlineData(Linked)]
    [InlineData(NoFile)]
    public async Task Restart_joins_the_board_from_every_kind_of_folder(string kind)
    {
        Folder(kind);
        using var h = Harness();
        var apps = new FakeApps();
        JoinsLikeClaudeCode(h, apps);

        var r = await Restarter(h, apps).RestartAsync(Agent, confirmed: true);

        r.Outcome.ShouldBe(RestartOutcomes.Restarted, r.Detail);
        apps.Started.ShouldHaveSingleItem().Take(3).ShouldBe(["--permission-mode=manual", "--resume", "sess-1"]);
    }

    [Fact]
    public async Task The_windows_setting_and_command_line_hold_no_key_and_the_folders_setting_stays()
    {
        Folder(SetupPage);
        var before = await File.ReadAllTextAsync(Path.Combine(_workDir, ".mcp.json"));
        using var h = Harness();
        var apps = new FakeApps();
        JoinsLikeClaudeCode(h, apps);

        await Restarter(h, apps).RestartAsync(Agent, confirmed: true);

        var args = apps.Started.ShouldHaveSingleItem().ToList();
        var setting = await File.ReadAllTextAsync(args[args.IndexOf("--mcp-config") + 1]);
        foreach (var text in new[] { setting, string.Join(' ', args) })
        {
            text.ShouldNotContain("Bearer", Case.Insensitive);
            text.ShouldNotContain("Authorization", Case.Insensitive);
            text.ShouldNotContain("TOKEN", Case.Insensitive);
        }

        (await File.ReadAllTextAsync(Path.Combine(_workDir, ".mcp.json"))).ShouldBe(before);
    }

    [Fact]
    public async Task A_restart_that_only_asks_writes_nothing()
    {
        using var h = Harness();
        var path = Path.Combine(_root, "client", "client.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var config = new ConfigStore(path, h.Config.Current);
        var restarter = new AppRestarter(config, h.Host, _store, Locator(), new FakeApps(), h.Clock, h.Log, _ => Claude, Client);

        (await restarter.RestartAsync(Agent, confirmed: false)).Outcome.ShouldBe(RestartOutcomes.NeedsConfirm);

        Directory.Exists(Path.Combine(_root, "client", "windows")).ShouldBeFalse();
    }

    [Fact]
    public void An_agent_of_a_further_project_is_named_with_its_project()
    {
        var first = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            Projects = [new EnrolmentConfig { Server = "https://board2.test", Project = "CB2" }],
        });
        var further = first.ForEnrolment(first.Current.Projects[0].Key);

        var one = ClaudeWindow.Plan(first, Agent, _workDir, null, Client, out _)!;
        var two = ClaudeWindow.Plan(further, Agent, _workDir, null, Client, out _)!;

        Address(one).ShouldBe(Agent);
        Address(two).ShouldBe($"CB2/{Agent}");
        two.File.ShouldNotBe(one.File);

        static string Address(ClaudeWindow w) => JsonNode.Parse(w.Content!)!["mcpServers"]!["coordboard"]!["args"]![1]!.GetValue<string>();
    }

    [Fact]
    public async Task A_window_whose_connection_the_client_refused_says_the_refusal()
    {
        Folder(SetupPage);
        using var h = Harness();
        h.Host.NoteAttachRefused(Agent, "an older refusal");
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var apps = new FakeApps { OnStart = () => h.Host.NoteAttachRefused(Agent, "this session runs in the main checkout") };

        var opened = await Opener(h, apps).OpenAsync(Agent);
        var restarted = await Restarter(h, apps).RestartAsync(Agent, confirmed: true);

        opened.Status.ShouldBe(AgentWindowOpener.Failed);
        opened.Detail.ShouldContain("the client refused its board connection: this session runs in the main checkout");
        restarted.Outcome.ShouldBe(RestartOutcomes.NotVerified);
        restarted.Detail.ShouldContain("the client refused its board connection: this session runs in the main checkout");
    }

    [Fact]
    public async Task A_window_without_a_board_connection_says_it_closed_or_waits_or_that_the_connection_runs()
    {
        Folder(SetupPage);
        using var h = Harness();
        h.Host.NoteAttachRefused(Agent, "an older refusal");
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var apps = new FakeApps();

        var closed = await Opener(h, apps).OpenAsync(Agent);
        apps.Running.Add(new(9000, 1, "claude.exe", "claude.exe"));
        var waits = await Opener(h, apps).OpenAsync(Agent);
        apps.OnStart = () => apps.Running.Add(new(9002, 9000, "coordboard-client.exe", $"coordboard-client.exe mcp {Agent}", h.Clock.GetUtcNow()));
        var runs = await Opener(h, apps).OpenAsync(Agent);

        closed.Detail.ShouldContain("the window closed");
        closed.Detail.ShouldNotContain("older refusal");
        closed.Detail.ShouldNotContain("MCP approval");
        waits.Detail.ShouldContain("Claude Code has not started its board connection: it waits for an answer in that window (sign in, or trust the folder)");
        waits.Detail.ShouldNotContain("closed");
        runs.Detail.ShouldContain("its board connection runs (coordboard-client mcp, pid 9002)");
    }

    [Fact]
    public async Task A_window_that_could_never_join_is_refused_before_anything_stops()
    {
        Folder(SetupPage);
        using var h = Harness();
        var apps = new FakeApps();
        apps.Running.AddRange(
        [
            new(700, 1, "claude.exe", "claude.exe"),
            new(701, 700, "coordboard-client.exe", $"coordboard-client.exe mcp {Agent}"),
        ]);

        // No client program given: the test host is not coordboard-client either.
        var opened = await Opener(h, apps, client: null).OpenAsync(Agent);
        var restarted = await Restarter(h, apps, client: null).RestartAsync(Agent, confirmed: true);

        opened.Status.ShouldBe(AgentWindowOpener.Refused);
        opened.Detail.ShouldContain($"coordboard-client link {Agent} --app claude");
        restarted.Outcome.ShouldBe(RestartOutcomes.Refused);
        restarted.Detail.ShouldContain("nothing was stopped");
        apps.Killed.ShouldBeEmpty();
        apps.Started.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"mcpServers":{"coordboard":{"type":"stdio","command":"x"}}}""", true)]
    [InlineData("""{"mcpServers":{"coordboard":{"type":"http","url":"${COORDBOARD_MCP_URL}"}}}""", false)]
    [InlineData("""{"mcpServers":{"other":{"command":"coordboard"}}}""", false)]
    [InlineData("""{"mcpServers":[]}""", false)]
    [InlineData("not json", false)]
    public void Only_a_server_claude_code_starts_itself_works_in_a_window(string mcpJson, bool works)
    {
        File.WriteAllText(Path.Combine(_workDir, ".mcp.json"), mcpJson);

        AgentLink.FolderLinksWindow(_workDir).ShouldBe(works);
    }
}
