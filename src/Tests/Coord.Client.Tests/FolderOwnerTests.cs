using System.Text.Json.Nodes;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3461: an agent whose work folder was linked to the board for another agent. The link is made again for it when the other
/// one no longer works on this computer; while that one does, nothing is rewritten and nothing starts. An agent never joins the
/// board under another name, whether it is started in a window, again, or by the client itself.
/// </summary>
public sealed class FolderOwnerTests : IDisposable
{
    private const string Agent = "claude-new";
    private const string Old = "claude-old";
    private const string Client = "/opt/coordboard-client/coordboard-client";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb3461-" + Guid.NewGuid().ToString("N"));
    private readonly string _workDir;
    private readonly AgentStateStore _store;

    public FolderOwnerTests()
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

    private string Setting(string app) => Path.Combine(_workDir, app switch { "kilo-code" => "kilo.json", "opencode" => "opencode.json", _ => ".mcp.json" });

    /// <summary>The folder as the other agent left it, with a server and a setting of the person's own.</summary>
    private string LinkedForOld(string app = "claude-code")
    {
        File.WriteAllText(Setting(app), app switch
        {
            "kilo-code" => """{"theme":"mine","mcp":{"mine":{"type":"local","command":["mine"]}}}""",
            "opencode" => """{"theme":"mine","mcp":{"servers":{"mine":{"type":"local","command":["mine"]}}}}""",
            _ => """{"theme":"mine","mcpServers":{"mine":{"command":"mine"}}}""",
        });
        AgentLink.Link(app, Old, _workDir, Client, null, userProfile: _root);
        return File.ReadAllText(Setting(app));
    }

    private string? LinkedFor(string app = "claude-code") => WorkFolderCheck.BoardLink(app, _workDir, "BIM").Agent;

    private HostHarness Harness(bool oldAtHome = false, string app = "claude-code")
    {
        var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = _workDir, App = app }, _store);
        if (oldAtHome) h.AddAgent(Old, app: app);
        h.AddAgent(Agent, app: app);
        h.Host.IsOwnerAlive = (_, _) => true;
        _store.SaveConversation("BIM", Agent, new AppConversation("claude-code", "sess-1", _workDir, HostHarness.Start));
        return h;
    }

    private AppConversationLocator Locator() => new(_root, _ => null, (_, _, _, _) => Task.FromResult<string?>(null));

    private AgentWindowOpener Opener(HostHarness h, FakeApps apps) =>
        new(h.Config, h.Host, _store, Locator(), apps, h.Clock, h.Log, cmd => cmd == "claude" ? "/usr/bin/claude" : null, Client) { VerifyReads = 1, VerifyDelay = TimeSpan.Zero };

    private AppRestarter Restarter(HostHarness h, FakeApps apps) =>
        new(h.Config, h.Host, _store, Locator(), apps, h.Clock, h.Log, cmd => cmd == "claude" ? "/usr/bin/claude" : null, Client) { VerifyReads = 1, VerifyDelay = TimeSpan.Zero };

    private AgentFolders Folders(HostHarness h)
    {
        var git = new FakeGit();
        git.Repos[_workDir] = (_workDir, Path.Combine(_root, "main", ".git"));
        return new AgentFolders(h.Config, git, Client, null, h.Api, h.DeviceTokens, h.Log, h.Clock);
    }

    /// <summary>Like the real Claude Code: the server of <c>--mcp-config</c> wins over the folder's of the same name. Joins as whom it names.</summary>
    private void Joins(HostHarness h, FakeApps apps, List<string> joined) => apps.OnStart = () =>
    {
        var args = apps.Started[^1].ToList();
        var option = args.IndexOf("--mcp-config");
        var file = option >= 0 ? args[option + 1] : Setting("claude-code");
        var name = JsonNode.Parse(File.ReadAllText(file))!["mcpServers"]!["coordboard"]!["args"]![1]!.GetValue<string>();
        joined.Add(name);
        if (h.Host.Find(name) is not null) h.Host.AttachAsync(name, 9001, takeover: true).GetAwaiter().GetResult();
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_window_in_a_folder_taken_over_joins_as_the_agent_and_the_folder_is_linked_for_it(bool restart)
    {
        LinkedForOld();
        using var h = Harness();
        var apps = new FakeApps();
        var joined = new List<string>();
        Joins(h, apps, joined);

        if (restart) (await Restarter(h, apps).RestartAsync(Agent, confirmed: true)).Outcome.ShouldBe(RestartOutcomes.Restarted);
        else (await Opener(h, apps).OpenAsync(Agent)).Status.ShouldBe(AgentWindowOpener.Done);

        joined.ShouldBe([Agent]);
        LinkedFor().ShouldBe(Agent);
        var file = File.ReadAllText(Setting("claude-code"));
        file.ShouldContain("\"theme\": \"mine\"");
        JsonNode.Parse(file)!["mcpServers"]!["mine"].ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task While_the_other_agent_works_here_nothing_is_rewritten_stopped_or_started(bool restart)
    {
        var before = LinkedForOld();
        using var h = Harness(oldAtHome: true);
        var apps = new FakeApps();
        apps.Running.AddRange([new(700, 1, "claude", "claude"), new(701, 700, "coordboard-client", $"coordboard-client mcp {Agent}")]);

        string detail;
        if (restart)
        {
            var r = await Restarter(h, apps).RestartAsync(Agent, confirmed: true);
            r.Outcome.ShouldBe(RestartOutcomes.Refused);
            detail = r.Detail;
        }
        else
        {
            var r = await Opener(h, apps).OpenAsync(Agent);
            r.Status.ShouldBe(AgentWindowOpener.Refused);
            detail = r.Detail;
        }

        foreach (var part in new[] { $"@{Agent}", $"@{Old}", _workDir, $"coordboard-client link {Agent} --app claude --folder" }) detail.ShouldContain(part);
        File.ReadAllText(Setting("claude-code")).ShouldBe(before);
        apps.Killed.ShouldBeEmpty();
        apps.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_restart_that_only_asks_does_not_link_the_folder()
    {
        var before = LinkedForOld();
        using var h = Harness();

        (await Restarter(h, new FakeApps()).RestartAsync(Agent, confirmed: false)).Outcome.ShouldBe(RestartOutcomes.NeedsConfirm);

        File.ReadAllText(Setting("claude-code")).ShouldBe(before);
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("kilo-code")]
    [InlineData("opencode")]
    public async Task Before_a_run_the_folder_of_an_agent_that_is_gone_is_linked_again_and_the_rest_of_the_file_stays(string app)
    {
        LinkedForOld(app);
        using var h = Harness(app: app);
        h.Host.Folders = Folders(h);

        (await h.Host.EnsureWorkFolderAsync(Agent)).Folder.ShouldBe(_workDir);

        LinkedFor(app).ShouldBe(Agent);
        var root = JsonNode.Parse(File.ReadAllText(Setting(app)))!;
        root["theme"]!.GetValue<string>().ShouldBe("mine");
        (app switch { "kilo-code" => root["mcp"]!["mine"], "opencode" => root["mcp"]!["servers"]!["mine"], _ => root["mcpServers"]!["mine"] }).ShouldNotBeNull();
        h.Log.Snapshot(e => e.Agent == Agent).ShouldContain(e => e.Message.Contains($"it was linked for @{Old}"));
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("kilo-code")]
    [InlineData("opencode")]
    public async Task No_run_starts_in_the_folder_of_an_agent_that_works_here_until_that_one_is_gone(string app)
    {
        var before = LinkedForOld(app);
        using var h = Harness(oldAtHome: true, app: app);
        var folders = Folders(h);
        h.Host.Folders = folders;

        var refused = await h.Host.EnsureWorkFolderAsync(Agent);

        refused.Folder.ShouldBeNull();
        refused.Problem!.ShouldContain($"linked to the board for @{Old}, who still works on this computer");
        File.ReadAllText(Setting(app)).ShouldBe(before);
        folders.HealthFindings().ShouldHaveSingleItem("the finding stays while the other agent is here").Agent.ShouldBe(Agent);

        h.Host.SyncAgents([.. h.Host.Agents.Where(a => a.Handle == Agent).Select(a => new Coordboard.Client.Server.AgentInfo(a.ParticipantId, a.Handle, a.Name, a.App, a.Model, a.Roles, false, false, null))]);
        folders.HealthFindings().ShouldBeEmpty();
        (await h.Host.EnsureWorkFolderAsync(Agent)).Folder.ShouldBe(_workDir);
        LinkedFor(app).ShouldBe(Agent);
    }

    [Fact]
    public async Task A_folder_linked_for_another_agent_after_a_good_check_is_seen_at_the_next_start()
    {
        AgentLink.Link("claude-code", Agent, _workDir, Client, null, userProfile: _root);
        using var h = Harness();
        h.Host.Folders = Folders(h);
        (await h.Host.EnsureWorkFolderAsync(Agent)).Folder.ShouldBe(_workDir);

        AgentLink.Link("claude-code", Old, _workDir, Client, null, userProfile: _root);
        await h.Host.EnsureWorkFolderAsync(Agent);

        LinkedFor().ShouldBe(Agent);
    }

    [Theory]
    [InlineData(Agent, false)]
    [InlineData(Old, true)]
    public void A_run_in_a_folder_linked_for_another_agent_is_given_its_own_board_server(string linkedFor, bool own)
    {
        AgentLink.Link("claude-code", linkedFor, _workDir, Client, null, userProfile: _root);

        var spec = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]).Build(new RunContext(Agent, "BIM", null, Guid.NewGuid(), true, "hi", _workDir,
            "local-token", "http://127.0.0.1:7788/api/local/mcp?project=BIM", IsSupervised: false));

        spec.Args.Contains("--mcp-config").ShouldBe(own);
    }

    [Theory]
    [InlineData("""{"mcpServers":{"coordboard":{"command":"x","args":["mcp","claude-old"]}}}""", Old)]
    [InlineData("""{"mcpServers":{"coordboard":{"command":"x","args":["mcp","BIM/claude-old","--config","c.json"]}}}""", Old)]
    [InlineData("""{"mcpServers":{"coordboard":{"type":"http","url":"http://127.0.0.1:7788/agents/claude-old/mcp"}}}""", Old)]
    [InlineData("""{"mcpServers":{"coordboard":{"command":"x","args":["mcp","Claude-New"]}}}""", null)]
    [InlineData("""{"mcpServers":{"coordboard":{"type":"http","url":"${COORDBOARD_MCP_URL}"}}}""", null)]
    [InlineData("""{"mcpServers":{"coordboard":{"command":"x","args":["mcp","OTHER/claude-old"]}}}""", null)] // another project: a check of its own
    [InlineData("""{"mcpServers":{"other":{"command":"x","args":["mcp","claude-old"]}}}""", null)]
    [InlineData("not json", null)]
    public void The_other_agent_is_read_from_every_kind_of_link(string mcpJson, string? other)
    {
        File.WriteAllText(Setting("claude-code"), mcpJson);

        FolderOwner.Other(Agent, "claude-code", _workDir, "BIM").ShouldBe(other);
    }

    [Fact]
    public void A_folder_that_cannot_be_linked_again_says_so_and_nothing_starts()
    {
        LinkedForOld();
        File.WriteAllText(Path.Combine(_workDir, ".claude", "settings.local.json"), "not json");
        using var h = Harness();

        FolderOwner.Settle(Agent, "claude-code", _workDir, h.Config, Client, null, _ => false, h.Log)!
            .ShouldContain($"to the board for @{Agent} failed (it is linked for @{Old})");
    }

    [Theory]
    [InlineData("claude-code", true)]
    [InlineData("claude-code", false)]
    [InlineData("kilo-code", false)]
    [InlineData("opencode", false)]
    public void The_doctor_names_a_folder_linked_for_another_agent(string app, bool oldAtHome)
    {
        LinkedForOld(app);
        using var h = Harness(oldAtHome, app);

        var finding = DoctorChecks.FolderLinks(Context(h)).ShouldHaveSingleItem();

        finding.Agent.ShouldBe(Agent);
        finding.Title.ShouldBe($"{Agent}'s work folder is linked to the board for {Old}");
        finding.Evidence.ShouldContain(_workDir);
        finding.Evidence.ShouldContain(oldAtHome ? "still works on this computer" : "no longer works on this computer");

        AgentLink.Link(app, Agent, _workDir, Client, null, userProfile: _root);
        DoctorChecks.FolderLinks(Context(h)).ShouldBeEmpty();
    }

    private static DoctorContext Context(HostHarness h) =>
        new(HostHarness.Start, h.Config.Current, null, [.. h.Host.Agents.Select(a => a.Handle)], [.. h.Host.Agents], [], "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null);
}
