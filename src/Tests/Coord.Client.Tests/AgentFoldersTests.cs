using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1254: an agent homed on this device works without hand edits to client.json. With no work folder here, the client
/// sets one up (a worktree of the project repository next to the other agents' folders, or an empty folder), links it to
/// the board, records it, and posts one notice. When that fails, nothing is left behind, no headless run starts, and one
/// finding says how to fix it. <c>link --folder</c> records the folder too. Git, processes and the board are fakes.
/// </summary>
public sealed class AgentFoldersTests : IDisposable
{
    private const string Agent = "claude-xu-2";
    private const string Exe = "/opt/coordboard-client";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb1254-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects;
    private readonly string _repo;
    private readonly string _builder;
    private readonly FakeGit _git = new();
    private readonly FakeTimeProvider _clock = new(HostHarness.Start);

    public AgentFoldersTests()
    {
        _projects = Path.Combine(_root, "projects");
        _repo = Path.Combine(_projects, "coordboard");
        _builder = Path.Combine(_projects, "coordboard-builder");
        Directory.CreateDirectory(_repo);
        Directory.CreateDirectory(_builder);
    }

    public void Dispose()
    {
        try
        {
            // The tests with the real git leave read-only object files, which Windows refuses to delete.
            foreach (var file in Directory.EnumerateFiles(_root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // a locked temp file is left for the OS to clean
        }
    }

    /// <summary>Another agent works in a worktree of ~/projects/coordboard (its repository).</summary>
    private void BuilderInRepo() => _git.Repos[_builder] = (_builder, Path.Combine(_repo, ".git"));

    private ConfigStore Config(bool withBuilder = true) =>
        new(null, new ClientConfig
        {
            Project = "CB",
            DeviceName = "amro-G3-3590",
            DeviceId = Guid.NewGuid(),
            Agents = withBuilder
                ? new(StringComparer.OrdinalIgnoreCase) { ["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" } }
                : new(StringComparer.OrdinalIgnoreCase),
        });

    private AgentFolders Folders(ConfigStore config, ActivityLog? log = null) =>
        new(config, _git, Exe, null, log, _clock, userHome: Path.Combine(_root, "home"));

    [Fact]
    public async Task An_agent_with_no_folder_gets_a_worktree_next_to_the_other_agents_folders_linked_and_recorded()
    {
        BuilderInRepo();
        var config = Config();

        var made = await Folders(config).EnsureAsync(Agent, "claude-code");

        var expected = Path.Combine(_projects, "coordboard-" + Agent);
        made.Problem.ShouldBeNull();
        made.Folder.ShouldBe(expected);
        made.Created.ShouldBeTrue();
        var add = _git.CallsOf("worktree", "add").ShouldHaveSingleItem();
        add.ShouldBe(["worktree", "add", "-b", $"agent/{Agent}-home", expected, "origin/main"]);
        var mcp = File.ReadAllText(Path.Combine(expected, ".mcp.json"));
        mcp.ShouldContain("\"coordboard\"");
        mcp.ShouldContain(Agent);
        File.Exists(Path.Combine(expected, ".claude", "settings.local.json")).ShouldBeTrue();
        AgentLink.FolderLinksBoard(expected).ShouldBeTrue();
        config.Current.Agents[Agent].WorkDir.ShouldBe(expected);
        config.Current.Agents[Agent].App.ShouldBe("claude-code");
        config.Current.Agents["claude-builder"].WorkDir.ShouldBe(_builder, "the other agent keeps its folder");
    }

    [Fact]
    public async Task The_set_up_is_logged_once()
    {
        BuilderInRepo();
        var config = Config();
        var log = new ActivityLog(_clock);
        var folders = Folders(config, log);

        await folders.EnsureAsync(Agent, "claude-code");
        var again = await folders.EnsureAsync(Agent, "claude-code");

        again.Created.ShouldBeFalse("the second call finds the recorded folder");
        var expected = $"set up a work folder for @{Agent} on amro-G3-3590: {Path.Combine(_projects, "coordboard-" + Agent)}";
        log.Snapshot(e => e.Agent == Agent).ShouldHaveSingleItem().Message.ShouldBe(expected);
    }

    [Fact]
    public async Task With_no_other_agents_a_repository_is_started_under_the_home_projects_folder_and_the_agent_gets_a_worktree_of_it()
    {
        _git.RemoteHead = null;
        var config = Config(withBuilder: false);

        var made = await Folders(config).EnsureAsync(Agent, null);

        var repository = Path.Combine(_root, "home", "projects", "cb");
        var expected = Path.Combine(_root, "home", "projects", "cb-" + Agent);
        made.Folder.ShouldBe(expected);
        _git.Calls.ShouldContain(c => c.Dir == repository && c.Args[0] == "init");
        _git.Calls.ShouldContain(c => c.Dir == repository && c.Args.Contains("commit") && c.Args.Contains("--allow-empty"));
        _git.CallsOf("worktree", "add").ShouldHaveSingleItem().ShouldBe(["worktree", "add", "-b", $"agent/{Agent}-home", expected, "HEAD"]);
        File.Exists(Path.Combine(expected, ".mcp.json")).ShouldBeTrue("linked to the board");
        config.Current.Agents[Agent].WorkDir.ShouldBe(expected);
        config.Current.Agents[Agent].App.ShouldBe("claude-code", "the default app");
    }

    [Fact]
    public async Task The_boards_app_is_recorded_when_client_json_has_none()
    {
        var config = Config(withBuilder: false);

        await Folders(config).EnsureAsync(Agent, "Kilo Code");

        config.Current.Agents[Agent].App.ShouldBe("kilo-code");
        File.Exists(Path.Combine(config.Current.Agents[Agent].WorkDir!, "kilo.json")).ShouldBeTrue();
    }

    [Fact]
    public async Task An_existing_folder_is_reused_as_it_is()
    {
        var folder = Path.Combine(_projects, "coordboard-" + Agent);
        _git.AddRepo(_repo, _builder, folder); // CB-3608: a worktree from before; without git it is refused (the test below)
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
        var config = Config();

        var made = await Folders(config).EnsureAsync(Agent, "claude-code");

        made.Folder.ShouldBe(folder);
        _git.CallsOf("worktree", "add").ShouldBeEmpty("a folder already there is never replaced");
        File.ReadAllText(Path.Combine(folder, "notes.txt")).ShouldBe("mine");
        File.Exists(Path.Combine(folder, ".mcp.json")).ShouldBeTrue();
        config.Current.Agents[Agent].WorkDir.ShouldBe(folder);
    }

    [Fact]
    public async Task A_recorded_folder_is_kept_nothing_is_set_up_and_only_its_missing_board_link_is_written()
    {
        // CB-1576 acceptance 3 changes CB-1254's "a chosen folder is not touched": a folder that only lacks the board link is
        // linked, as the client links a folder it sets up. Nothing else in it changes, and no worktree is made. (CB-3608: only
        // on a computer without git; with git an empty folder is made a worktree.)
        _git.Missing = true;
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        var config = Config();
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });

        var made = await Folders(config).EnsureAsync(Agent, "claude-code");

        made.Folder.ShouldBe(own);
        made.Created.ShouldBeFalse();
        _git.CallsOf("worktree").ShouldBeEmpty();
        AgentLink.FolderLinksBoard(own).ShouldBeTrue("the missing board link is written");
        Directory.EnumerateFileSystemEntries(own).Select(Path.GetFileName).Order().ShouldBe([".claude", ".mcp.json"]);
    }

    // ---- CB-3633: a recorded folder that was deleted comes back without a wake ----

    [Fact]
    public async Task CB3633_a_deleted_worktree_is_made_again_on_its_branch_with_real_git_and_the_agent_is_idle_again()
    {
        using var h = new HostHarness(cfg => cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" });
        var (git, own) = RealRepositoryAndAFolderWithoutGit(h);
        (await h.Host.EnsureWorkFolderAsync(Agent)).Folder.ShouldBe(own);
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-empty", null); // nothing waits: the wake after the folder is back starts no run
        git.Run(own, "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "the agent's commit").ShouldNotBeNull();
        var commit = git.Run(own, "rev-parse", "HEAD");
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);
        Directory.Delete(own, recursive: true);
        reports.Build(h.Host.Find(Agent)!).Status.ShouldBe("no work folder");

        await h.Host.RestoreFoldersAsync();

        Directory.Exists(own).ShouldBeTrue();
        git.Run(own, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe($"agent/{Agent}-home");
        git.Run(own, "rev-parse", "HEAD").ShouldBe(commit, "the commits on its branch are still there");
        AgentLink.FolderLinksBoard(own).ShouldBeTrue();
        await HostHarness.Eventually(() => reports.Build(h.Host.Find(Agent)!).Status == "idle");
    }

    [Fact]
    public async Task CB3633_a_folder_that_cannot_be_made_is_tried_every_ten_minutes_and_the_report_says_why()
    {
        BuilderInRepo();
        _git.FailWorktreeAdd = true;
        var own = Path.Combine(_projects, "coordboard-" + Agent);
        using var h = new HostHarness(cfg =>
        {
            cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" };
            cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" };
        });
        h.AddAgent(Agent, app: "claude-code");
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock, userHome: Path.Combine(_root, "home"));
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);

        for (var minute = 0; minute < 10; minute++)
        {
            await h.Host.RestoreFoldersAsync();
            _git.CallsOf("worktree", "add").Count().ShouldBe(1, $"minute {minute}");
            h.Host.Folders.HealthFindings().ShouldHaveSingleItem().Evidence.ShouldStartWith($"setting up {own} failed: ");
            var report = reports.Build(h.Host.Find(Agent)!);
            report.Status.ShouldBe("no work folder");
            report.StatusReason.ShouldNotBeNull().ShouldStartWith($"its work folder {own} does not exist: setting up {own} failed: ");
            h.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        _git.FailWorktreeAdd = false;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "CB-1", 1)); // came while the folder was missing
        await h.Host.RestoreFoldersAsync();

        Directory.Exists(own).ShouldBeTrue();
        h.Host.Folders.HealthFindings().ShouldBeEmpty();
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Started.ShouldHaveSingleItem().Spec.WorkDir.ShouldBe(own);
    }

    [Fact]
    public async Task CB3633_a_folder_that_exists_and_is_refused_is_not_touched_and_neither_is_that_of_a_paused_agent()
    {
        using var h = new HostHarness();
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, "notes.txt"), "mine");
        var gone = Path.Combine(_root, "gone");
        h.AddAgent(Agent, app: "claude-code");
        h.AddAgent("claude-paused", app: "claude-code");
        h.Host.Find("claude-paused")!.LocalPaused = true;
        h.Config.Update(c =>
        {
            c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" };
            c.Agents["claude-paused"] = new AgentLocalConfig { WorkDir = gone, App = "claude-code" };
        });
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock, userHome: Path.Combine(_root, "home"));
        (await h.Host.WakeAsync(Agent, "test")).Outcome.ShouldBe(WakeOutcome.NeedsFolder);
        var calls = _git.Calls.Count;

        await h.Host.RestoreFoldersAsync();

        _git.Calls.Count.ShouldBe(calls);
        Directory.EnumerateFileSystemEntries(own).Select(Path.GetFileName).ShouldBe(["notes.txt"]);
        Directory.Exists(gone).ShouldBeFalse("it is made once the agent may work again");
    }

    // ---- CB-3608: a recorded folder without git is judged the same before and after the agent's first file ----

    /// <summary>The project's repository with real git, the builder's worktree of it, and the agent's recorded folder without git.</summary>
    private (GitCli Git, string Own) RealRepositoryAndAFolderWithoutGit(HostHarness h)
    {
        var git = new GitCli();
        git.Run(_repo, "init").ShouldNotBeNull();
        git.Run(_repo, "config", "user.name", "test").ShouldNotBeNull();
        git.Run(_repo, "config", "user.email", "test@localhost").ShouldNotBeNull();
        git.Run(_repo, "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "first").ShouldNotBeNull();
        git.Run(_repo, "worktree", "add", "-b", "agent/claude-builder-home", _builder, "HEAD").ShouldNotBeNull();
        var own = Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(own);
        AgentLink.Link("claude", Agent, own, Exe, null);
        h.AddAgent(Agent, app: "claude-code");
        h.Config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        h.Host.Folders = new AgentFolders(h.Config, git, Exe, null, h.Log, h.Clock, userHome: Path.Combine(_root, "home"));
        return (git, own);
    }

    [Fact]
    public async Task CB3608_a_run_that_writes_its_first_file_into_a_folder_without_git_does_not_stop_the_next_wake()
    {
        using var h = new HostHarness(cfg => cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" });
        var (git, own) = RealRepositoryAndAFolderWithoutGit(h);

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(3), Agent);
        File.WriteAllText(Path.Combine(own, "CB-3521.md"), "the agent's first file");
        var changes = git.Run(own, "status", "--porcelain"); // before the next run, which may commit what the last one left
        h.Clock.Advance(AgentFolders.RetryAfter);
        var (_, process) = await h.StartRunAsync(Agent);

        process.Spec.WorkDir.ShouldBe(own);
        h.Host.Folders!.HealthFindings().ShouldBeEmpty();
        git.Run(own, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe($"agent/{Agent}-home", "it was made a worktree before the first run");
        AgentLink.FolderLinksBoard(own).ShouldBeTrue("the link files are still there");
        changes.ShouldBe("?? CB-3521.md", "only the agent's own file is new, not the client's link files");
        Directory.EnumerateDirectories(_projects).Select(Path.GetFileName).Order().ShouldBe(["coordboard", "coordboard-builder", "coordboard-" + Agent]);
    }

    [Fact]
    public async Task CB3608_a_folder_with_files_and_no_git_under_the_agents_own_name_is_refused_at_once_not_after_one_run()
    {
        BuilderInRepo();
        var folder = Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
        var config = Config();

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Problem.ShouldNotBeNull().ShouldContain("is not a git repository or worktree");

        Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).ShouldBe(["notes.txt"]);
        config.Current.Agents.ContainsKey(Agent).ShouldBeFalse();
    }

    [Fact]
    public async Task CB3608_a_persons_own_rules_in_the_link_files_survive_the_change_to_a_worktree()
    {
        var (config, own) = Recorded();
        var settings = Path.Combine(own, ".claude", "settings.local.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, """{"permissions":{"allow":["Bash(make all)"]}}""");

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);

        _git.CallsOf("worktree", "add").ShouldHaveSingleItem().ShouldBe(["worktree", "add", "-b", $"agent/{Agent}-home", own, "origin/main"]);
        File.ReadAllText(settings).ShouldContain("Bash(make all)");
    }

    [Fact]
    public async Task CB3608_a_link_file_the_checkout_has_too_is_not_overwritten_and_the_old_one_is_kept_next_to_the_folder()
    {
        var (config, own) = Recorded();
        File.WriteAllText(Path.Combine(own, ".mcp.json"), """{"mcpServers":{"mine":{"command":"x"}}}""");
        _git.AfterWorktreeAdd = folder => File.WriteAllText(Path.Combine(folder, ".mcp.json"), """{"mcpServers":{"theirs":{"command":"y"}}}""");
        var log = new ActivityLog(_clock);

        (await Folders(config, log).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);

        File.ReadAllText(Path.Combine(own, ".mcp.json")).ShouldContain("theirs");
        var aside = Directory.EnumerateDirectories(_projects, "coordboard-" + Agent + ".coordboard-*").ShouldHaveSingleItem();
        File.ReadAllText(Path.Combine(aside, ".mcp.json")).ShouldContain("mine");
        log.Snapshot(e => e.Agent == Agent).ShouldContain(e => e.Message.Contains(aside, StringComparison.Ordinal), "the log says where it is");
    }

    [Fact]
    public async Task CB3608_a_folder_that_cannot_become_a_worktree_is_refused_before_the_first_run_and_gets_its_files_back()
    {
        var (config, own) = Recorded();
        AgentLink.Link("claude", Agent, own, Exe, null);
        var before = File.ReadAllText(Path.Combine(own, ".mcp.json"));
        _git.FailWorktreeAdd = true;
        var folders = Folders(config);
        var woken = new List<string>();
        folders.Repaired = woken.Add;

        var refused = await folders.EnsureAsync(Agent, "claude-code");
        await folders.EnsureAsync(Agent, "claude-code");

        refused.Folder.ShouldBeNull();
        refused.Problem.ShouldNotBeNull().ShouldStartWith($"setting up {own} failed: git worktree add");
        File.ReadAllText(Path.Combine(own, ".mcp.json")).ShouldBe(before);
        Directory.EnumerateDirectories(_projects, "*.coordboard-*").ShouldBeEmpty();
        _git.CallsOf("worktree", "add").Count().ShouldBe(1, "not tried again on every wake");
        folders.HealthFindings().ShouldHaveSingleItem("the finding stays while it is refused").Evidence.ShouldBe(refused.Problem);
        woken.ShouldBeEmpty();

        // After the wait it is tried again, and works.
        _git.FailWorktreeAdd = false;
        _clock.Advance(AgentFolders.RetryAfter);
        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3608_a_folder_linked_for_another_project_is_refused_and_not_made_a_worktree()
    {
        var (config, own) = Recorded();
        AgentLink.Link("claude", "BIM/" + Agent, own, Exe, null);

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Problem.ShouldNotBeNull().ShouldContain("linked to the board for project BIM, not CB");

        _git.CallsOf("worktree", "add").ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3608_without_git_on_the_computer_the_folder_stays_accepted_after_the_first_file()
    {
        _git.Missing = true;
        var config = Config(withBuilder: false);
        var folders = Folders(config);
        var own = (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldNotBeNull();

        File.WriteAllText(Path.Combine(own, "first.md"), "the agent's first file");
        _clock.Advance(AgentFolders.RetryAfter);

        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3608_a_checkout_is_refused_while_git_is_missing_as_nothing_about_it_can_be_checked()
    {
        var (config, own) = Recorded();
        File.WriteAllText(Path.Combine(own, ".git"), "gitdir: elsewhere");
        _git.Repos.Clear();
        _git.Missing = true;

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Problem.ShouldNotBeNull().ShouldContain("git can't be run");
    }

    [Fact]
    public async Task CB3608_asked_for_a_worktree_the_agent_gets_a_new_one_and_the_refused_folder_stays_as_it_is()
    {
        var (config, own) = Recorded(); // the refused folder has the name the client would give
        File.WriteAllText(Path.Combine(own, "notes.txt"), "mine");
        var folders = Folders(config);
        var woken = new List<string>();
        folders.Repaired = woken.Add;
        (await folders.EnsureAsync(Agent, "claude-code")).Problem.ShouldNotBeNull();

        var made = await folders.RetryAsync(Agent, "claude-code");

        made.Folder.ShouldBe(own + "-2");
        config.Current.Agents[Agent].WorkDir.ShouldBe(own + "-2");
        AgentLink.FolderLinksBoard(own + "-2").ShouldBeTrue();
        Directory.EnumerateFileSystemEntries(own).Select(Path.GetFileName).ShouldBe(["notes.txt"]);
        folders.HealthFindings().ShouldBeEmpty();
        woken.ShouldBe([Agent]);
    }

    [Fact]
    public async Task CB3608_a_folder_the_board_sends_is_checked_at_once_and_not_at_the_next_wake()
    {
        using var h = new HostHarness(cfg => cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" });
        _git.AddRepo(_repo, _builder);
        h.AddAgent(Agent, app: "claude-code");
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock, userHome: Path.Combine(_root, "home"));
        var given = Path.Combine(_projects, "typed-by-hand");
        Directory.CreateDirectory(given);
        File.WriteAllText(Path.Combine(given, "notes.txt"), "mine");
        var id = h.Host.Find(Agent)!.ParticipantId;

        h.Host.SyncAgents([new AgentInfo(id, Agent, Agent, "claude-code", null, ["builder"], false, false, null) { WorkDir = given, SettingsVersion = 1 }]);

        // The first report that says the settings are applied carries the refusal too: the board's edit window waits for it.
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);
        AgentReport? applied = null;
        await HostHarness.Eventually(() => (applied = reports.Build(h.Host.Find(Agent)!)).SettingsVersion == 1);
        applied!.Status.ShouldBe("no work folder");
        applied.StatusReason!.ShouldContain($"{given} is not a git repository or worktree");
        h.Host.Folders.HealthFindings()[0].Evidence.ShouldContain($"{given} is not a git repository or worktree");
        h.Runner.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3608_a_refused_folder_is_reported_as_no_work_folder_with_the_reason_until_it_is_repaired()
    {
        using var h = new HostHarness();
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, "notes.txt"), "mine");
        h.AddAgent(Agent, app: "claude-code");
        h.Config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock, userHome: Path.Combine(_root, "home"));
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);
        var before = reports.StatusSignature();

        (await h.Host.WakeAsync(Agent, "test")).Outcome.ShouldBe(WakeOutcome.NeedsFolder);

        var report = reports.Build(h.Host.Find(Agent)!);
        report.Status.ShouldBe("no work folder", "the board knows this status by these words");
        report.StatusReason.ShouldBe($"{own} is not a git repository or worktree, so the agent's commits have nowhere to go. Give it a worktree of the project's repository.");
        reports.StatusSignature().ShouldNotBe(before, "the board hears of it at the next pulse");

        _git.AddRepo(own);
        h.Host.Folders.HealthFindings().ShouldBeEmpty();
        reports.Build(h.Host.Find(Agent)!).Status.ShouldNotBe("no work folder");
    }

    // ---- CB-3762: no report calls the settings applied while the refusal of their folder is not told ----

    /// <summary>An agent in the good folder <c>own</c>, and a folder the client refuses that the board can give it.</summary>
    private (HostHarness H, string Own, string Refused) TwoFolders()
    {
        var own = Path.Combine(_projects, "own");
        var refused = Path.Combine(_projects, "typed-by-hand");
        Directory.CreateDirectory(own);
        Directory.CreateDirectory(refused);
        File.WriteAllText(Path.Combine(refused, "notes.txt"), "mine");
        _git.AddRepo(_repo, _builder, own);
        var h = new HostHarness(cfg =>
        {
            cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" };
            cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" };
        });
        h.AddAgent(Agent, app: "claude-code");
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock, userHome: Path.Combine(_root, "home"));
        return (h, own, refused);
    }

    private static void GiveFolder(HostHarness h, string folder, int version) =>
        h.Host.SyncAgents([new AgentInfo(h.Host.Find(Agent)!.ParticipantId, Agent, Agent, "claude-code", null, ["builder"], false, false, null) { WorkDir = folder, SettingsVersion = version }]);

    [Fact]
    public async Task CB3762_an_agent_that_waits_after_failed_runs_reports_its_refused_folder_too()
    {
        var (h, _, refused) = TwoFolders();
        using var harness = h;
        var a = h.Host.Find(Agent)!;
        a.BackoffUntil = h.Clock.GetUtcNow().AddMinutes(5);
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);

        GiveFolder(h, refused, 1);

        AgentReport? applied = null;
        await HostHarness.Eventually(() => (applied = reports.Build(a)).SettingsVersion == 1);
        applied!.Status.ShouldBe("no work folder");
        applied.StatusReason!.ShouldContain($"{refused} is not a git repository or worktree");
    }

    [Fact]
    public async Task CB3762_while_the_refusal_cannot_be_told_the_settings_are_not_applied_and_with_it_they_are()
    {
        var (h, own, refused) = TwoFolders();
        using var harness = h;
        var a = h.Host.Find(Agent)!;
        a.LimitUntil = h.Clock.GetUtcNow().AddMinutes(5);
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);

        h.Host.SyncAgents([Info(refused, 1, a.LimitUntil)]);
        await HostHarness.Eventually(() => h.Host.Folders!.Refusal(Agent) is not null && !h.Host.CheckingFolder(Agent));

        var hidden = reports.Build(a);
        hidden.Status.ShouldBe("at limit");
        hidden.SettingsVersion.ShouldBe(0, "the board's edit window goes on waiting");

        h.Host.SyncAgents([Info(refused, 1, null)]); // the limit is over
        var told = reports.Build(a);
        told.Status.ShouldBe("no work folder");
        told.SettingsVersion.ShouldBe(1);

        h.Host.SyncAgents([Info(own, 2, h.Clock.GetUtcNow().AddMinutes(5))]); // a good folder is applied at once, whatever the agent does
        await HostHarness.Eventually(() => reports.Build(a).SettingsVersion == 2);

        AgentInfo Info(string folder, int version, DateTimeOffset? limit) =>
            new(a.ParticipantId, Agent, Agent, "claude-code", null, ["builder"], false, false, limit) { WorkDir = folder, SettingsVersion = version };
    }

    [Fact]
    public async Task CB3762_settings_that_arrive_while_a_report_is_built_do_not_count_in_it()
    {
        var (h, own, refused) = TwoFolders();
        using var harness = h;
        var a = h.Host.Find(Agent)!;
        var arrive = true;
        var reports = new AgentReportBuilder(h.Host, h.Config, new HookedProbe(() =>
        {
            if (!arrive) return;
            arrive = false;
            GiveFolder(h, refused, 1);
            SpinWait.SpinUntil(() => !h.Host.CheckingFolder(Agent), TimeSpan.FromSeconds(10)).ShouldBeTrue();
        }), h.Clock, _ => null, _root);

        var during = reports.Build(a);
        during.WorkDir.ShouldBe(own);
        during.SettingsVersion.ShouldBe(0, "this report still names the folder from before");

        var after = reports.Build(a);
        after.WorkDir.ShouldBe(refused);
        after.SettingsVersion.ShouldBe(1);
        after.Status.ShouldBe("no work folder");
    }

    [Fact]
    public async Task CB3762_two_reports_at_the_same_time_arrive_in_the_order_they_were_built()
    {
        var (h, _, refused) = TwoFolders();
        using var harness = h;
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);
        var reporter = new ClientReporter(h.Api, h.Config, reports, h.Clock, h.Log);
        var line = new TaskCompletionSource();
        var first = true;
        h.Api.OnClientReport = _ =>
        {
            if (!first) return Task.CompletedTask;
            first = false;
            return line.Task; // the older report hangs on a slow line
        };

        var older = reporter.ReportAsync(default);
        GiveFolder(h, refused, 1);
        await HostHarness.Eventually(() => reports.Build(h.Host.Find(Agent)!).SettingsVersion == 1);
        var newer = reporter.ReportAsync(default);
        line.SetResult();
        await Task.WhenAll(older, newer);

        h.Api.ClientReports.Select(r => r.Report.Agents.Single(x => x.Handle == Agent).SettingsVersion).ShouldBe([0, 1]);
        h.Api.ClientReports[^1].Report.Agents.Single(x => x.Handle == Agent).Status.ShouldBe("no work folder", "the last word on the board");
    }

    /// <summary>A worktree of the project's repository the board can give the agent.</summary>
    private string GoodFolder(string own, string name = "good")
    {
        var good = Path.Combine(_projects, name);
        Directory.CreateDirectory(good);
        _git.AddRepo(_repo, _builder, own, good);
        return good;
    }

    private static void SayYes(ConfigStore config) => config.Update(c => c.WorkRulesFingerprint = WorkRules.Fingerprint([]));

    [Fact]
    public async Task CB3635_in_a_new_folder_the_agent_works_on_what_waited_without_a_start()
    {
        var (h, own, _) = TwoFolders();
        using var harness = h;
        SayYes(h.Config);
        var good = GoodFolder(own);
        h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "CB-1", 1));

        GiveFolder(h, good, 1);

        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Started.ShouldHaveSingleItem().Spec.WorkDir.ShouldBe(good);
        AgentLink.FolderLinksBoard(good).ShouldBeTrue();
        HeadlessPermissions.HasNoneOf(good, HeadlessPermissions.RulesIfApproved(h.Config.Current)!, Path.Combine(_root, "home", ".claude")).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CB3635_a_folder_linked_before_without_rules_gets_them_only_when_the_list_has_its_yes(bool yes)
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        AgentLink.Link("claude-code", Agent, own, Exe, null);
        if (yes) SayYes(config);

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);

        File.ReadAllText(Path.Combine(own, ".claude", "settings.local.json")).Contains("Bash(git commit", StringComparison.Ordinal).ShouldBe(yes);
    }

    [Fact]
    public async Task CB3635_the_rules_come_into_a_linked_folder_of_a_further_project_and_its_link_stays()
    {
        _git.AddRepo(_repo, _builder);
        var own = Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(own);
        _git.AddRepo(_repo, _builder, own);
        var first = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test", Project = "ONE",
            Projects = [new EnrolmentConfig { Server = "https://board.test", Project = "TWO" }],
        });
        var further = first.ForEnrolment(first.Current.Projects[0].Key);
        further.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        SayYes(further);
        AgentLink.Link("claude-code", $"TWO/{Agent}", own, Exe, null);
        var link = File.ReadAllText(Path.Combine(own, ".mcp.json"));
        link.ShouldContain($"TWO/{Agent}");

        (await Folders(further).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);

        File.ReadAllText(Path.Combine(own, ".claude", "settings.local.json")).ShouldContain("Bash(git commit");
        File.ReadAllText(Path.Combine(own, ".mcp.json")).ShouldBe(link, "a link without the project would join the first project");
    }

    /// <summary>A client of project ONE that serves project TWO as well.</summary>
    private static (ConfigStore First, ConfigStore Further) TwoProjects(string? path = null)
    {
        var config = new ClientConfig
        {
            Server = "https://board.test", Project = "ONE",
            Projects = [new EnrolmentConfig { Server = "https://board.test", Project = "TWO" }],
        };
        var first = path is null ? new ConfigStore(null, config) : new ConfigStore(path);
        if (path is not null)
        {
            first.Update(c => (c.Server, c.Project, c.Projects) = (config.Server, config.Project, config.Projects));
        }

        return (first, first.ForEnrolment(first.Current.Projects[0].Key));
    }

    /// <summary>The agent the folder's link starts the board server for.</summary>
    private static string LinkedAs(string folder) =>
        System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(folder, ".mcp.json")))!["mcpServers"]!["coordboard"]!["args"]![1]!.GetValue<string>();

    [Theory] // without the project a session there would join project ONE
    [InlineData(false, Agent)]
    [InlineData(true, "TWO/" + Agent)]
    public async Task CB4040_a_made_folder_and_one_without_a_link_name_the_project_of_an_agent_of_a_further_one(bool further, string expected)
    {
        _git.AddRepo(_repo, _builder);
        var (one, two) = TwoProjects();
        var config = further ? two : one;
        config.Update(c => c.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" });
        SayYes(config);

        var made = (await Folders(config).EnsureAsync(Agent, "claude-code")).Folder.ShouldNotBeNull();
        LinkedAs(made).ShouldBe(expected);
        File.ReadAllText(Path.Combine(made, ".claude", "settings.local.json"))
            .ShouldContain($"git push origin agent/{Agent}-", customMessage: "its branches carry no project");

        _git.AddRepo(_repo, _builder, made);
        File.Delete(Path.Combine(made, ".mcp.json"));
        (await Folders(config).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(made);
        LinkedAs(made).ShouldBe(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the link names this client's own client.json, whose first project is ONE
    public async Task CB4040_a_folder_linked_without_the_project_before_is_linked_again(bool ownFile)
    {
        var path = ownFile ? Path.Combine(_root, "client", "client.json") : null;
        var (_, two) = TwoProjects(path);
        var own = Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(own);
        _git.AddRepo(_repo, _builder, own);
        two.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        AgentLink.Link("claude-code", Agent, own, Exe, path);

        var folders = new AgentFolders(two, _git, Exe, path, null, _clock, userHome: Path.Combine(_root, "home"));
        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);

        LinkedAs(own).ShouldBe($"TWO/{Agent}");
        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public void CB4040_the_hint_to_link_a_folder_by_hand_names_the_project_too()
    {
        var (one, two) = TwoProjects();
        AgentFolders.NoFolderRefusal(Agent, "claude-code", two.Current).ShouldContain($"coordboard-client link TWO/{Agent} --app claude");
        AgentFolders.NoFolderRefusal(Agent, "claude-code", one.Current).ShouldContain($"coordboard-client link {Agent} --app claude");
    }

    [Fact]
    public async Task CB4040_a_link_without_the_project_stays_when_it_is_the_first_projects_agent_or_another_clients()
    {
        var (one, two) = TwoProjects();
        var own = Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(own);
        _git.AddRepo(_repo, _builder, own);
        two.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        AgentLink.Link("claude-code", Agent, own, Exe, Path.Combine(_root, "other-client.json"));
        await Folders(two).EnsureAsync(Agent, "claude-code");
        LinkedAs(own).ShouldBe(Agent, "another client's");

        AgentLink.Link("claude-code", Agent, own, Exe, null);
        one.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        await Folders(two).EnsureAsync(Agent, "claude-code");
        LinkedAs(own).ShouldBe(Agent, "the agent of the same name in project ONE works in this folder");
    }

    [Fact]
    public async Task CB3635_a_folder_with_a_broken_settings_file_is_refused_with_the_reason_and_names_start()
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        SayYes(config);
        var settings = Path.Combine(own, ".claude", "settings.local.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, "{ not json");
        var folders = Folders(config);

        var problem = (await folders.EnsureAsync(Agent, "claude-code")).Problem.ShouldNotBeNull();
        problem.ShouldContain("settings.local.json is not valid JSON");
        problem.ShouldContain($"Repair that, then press Start on @{Agent}'s page");
        File.ReadAllText(settings).ShouldBe("{ not json");
        folders.HealthFindings().ShouldHaveSingleItem().Evidence.ShouldBe(problem);
        folders.HealthFindings().ShouldHaveSingleItem("the doctor looks every minute: the notice stays").Evidence.ShouldBe(problem);
        folders.Refusal(Agent).ShouldBe(problem);

        File.Delete(settings);
        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3635_a_folder_linked_by_hand_after_a_failed_link_needs_no_start()
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        SayYes(config);
        var settings = Path.Combine(own, ".claude", "settings.local.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, "{ not json");
        var folders = Folders(config);
        var woken = new List<string>();
        folders.Repaired = woken.Add;
        (await folders.EnsureAsync(Agent, "claude-code")).Problem.ShouldNotBeNull();
        folders.HealthFindings();
        woken.ShouldBeEmpty();

        File.Delete(settings);
        AgentLink.Link("claude-code", Agent, own, Exe, null, headlessRules: HeadlessPermissions.RulesIfApproved(config.Current));

        folders.HealthFindings().ShouldBeEmpty();
        folders.HealthFindings().ShouldBeEmpty();
        woken.ShouldBe([Agent], "once, not every minute");
    }

    [Fact]
    public async Task CB3762_a_second_folder_is_not_applied_when_the_check_of_the_first_one_ends()
    {
        var (h, _, refused) = TwoFolders();
        using var harness = h;
        var good = Path.Combine(_projects, "good");
        Directory.CreateDirectory(good);
        _git.AddRepo(_repo, _builder, good);
        var a = h.Host.Find(Agent)!;
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);
        using var otherStarted = new ManualResetEventSlim();
        using var otherMayGo = new ManualResetEventSlim();
        using var firstStarted = new ManualResetEventSlim();
        using var firstMayGo = new ManualResetEventSlim();
        using var secondStarted = new ManualResetEventSlim();
        using var secondMayGo = new ManualResetEventSlim();
        _git.OnRun = dir =>
        {
            if (dir == _builder) Hold(otherStarted, otherMayGo);
            else if (dir == good) Hold(firstStarted, firstMayGo);
            else if (dir == refused) Hold(secondStarted, secondMayGo);
        };

        // Folders are checked one at a time. Another agent's check runs, so the first save's check waits and the sync goes on.
        var other = Task.Run(() => h.Host.EnsureWorkFolderAsync("claude-builder"));
        Reached(otherStarted);
        GiveFolder(h, good, 1);
        otherMayGo.Set();
        await other;
        Reached(firstStarted);
        GiveFolder(h, refused, 2);
        firstMayGo.Set();
        Reached(secondStarted);

        h.Host.CheckingFolder(Agent).ShouldBeTrue("the first check is over, the second is not");
        reports.Build(a).SettingsVersion.ShouldBe(0);

        secondMayGo.Set();
        await HostHarness.Eventually(() => reports.Build(a).SettingsVersion == 2);
        reports.Build(a).Status.ShouldBe("no work folder");

        static void Reached(ManualResetEventSlim step) => step.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();

        static void Hold(ManualResetEventSlim started, ManualResetEventSlim mayGo)
        {
            started.Set();
            mayGo.Wait(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>A probe that lets something happen in the middle of a report.</summary>
    private sealed class HookedProbe(Action onBranch) : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(true, null, "abc1234");

        public bool HasCommit(string dir, string hash) => false;

        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;

        public string? Branch(string dir)
        {
            onBranch();
            return "main";
        }
    }

    // ---- CB-1576: a recorded folder is validated on every device (first sight and before every headless run) ----

    private const string Upstream = "https://github.com/amro93/coordboard.git";

    /// <summary>The builder's worktree of the project repository (origin <see cref="Upstream"/>) and the agent's recorded folder.</summary>
    private (ConfigStore Config, string Own) Recorded(string? own = null)
    {
        _git.AddRepo(_repo, _builder);
        _git.Heads[_builder] = "agent/claude-builder";
        _git.Remotes[Path.Combine(_repo, ".git")] = Upstream;
        own ??= Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(own);
        var config = Config();
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        return (config, own);
    }

    [Fact]
    public async Task A_recorded_folder_that_is_no_git_repository_is_refused_with_the_reason_and_a_worktree_is_accepted()
    {
        var (config, own) = Recorded();
        File.WriteAllText(Path.Combine(own, "notes.txt"), "a folder someone typed by hand");
        var folders = Folders(config);

        var refused = await folders.EnsureAsync(Agent, "claude-code");

        refused.Folder.ShouldBeNull();
        refused.Problem.ShouldBe($"{own} is not a git repository or worktree, so the agent's commits have nowhere to go. Give it a worktree of the project's repository.");
        File.Exists(Path.Combine(own, ".mcp.json")).ShouldBeFalse("a refused folder is never written to");
        var finding = folders.HealthFindings().ShouldHaveSingleItem();
        finding.Check.ShouldBe(AgentFolders.FindingCheck);
        finding.Title.ShouldBe($"@{Agent} needs a work folder on amro-G3-3590");
        finding.Evidence.ShouldBe(refused.Problem);
        finding.Fix.ShouldBe(AgentFolders.FixHint(Agent, "claude-code"));

        // Made a worktree of the project's repository: accepted at the next wake (CB-3386: a refusal is not kept).
        _git.AddRepo(_repo, _builder, own);
        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task An_empty_folder_with_no_repository_yet_stays_accepted_as_CB_1254_makes_it()
    {
        var (config, own) = Recorded();

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);
    }

    [Fact]
    public async Task A_checkout_of_another_repository_is_refused_naming_the_expected_and_the_found_remote()
    {
        var (config, own) = Recorded();
        _git.Repos[own] = (own, Path.Combine(own, ".git"));
        _git.Remotes[Path.Combine(own, ".git")] = "git@github.com:someone/other-app.git";
        var folders = Folders(config);

        var refused = await folders.EnsureAsync(Agent, "claude-code");

        refused.Folder.ShouldBeNull();
        refused.Problem.ShouldBe($"{own} is a checkout of git@github.com:someone/other-app.git, not of the project's repository ({Upstream}, " +
                                 "the repository the other agents on this device work in). Give the agent a worktree of the project's repository.");
        File.Exists(Path.Combine(own, ".mcp.json")).ShouldBeFalse();
    }

    [Fact]
    public async Task The_merge_worker_is_a_reference_only_for_the_project_it_serves()
    {
        // Review of CB-1576 (claude-bell): a device serving two projects (CB-342) has one merge worker, for the first
        // project. A second project's first agent in a right worktree of its own repository is not refused for it.
        var a = Path.Combine(_projects, "a-merge");
        var b = Path.Combine(_projects, "b-" + Agent);
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        _git.Repos[a] = (a, Path.Combine(_projects, "a.git"));
        _git.Remotes[Path.Combine(_projects, "a.git")] = "https://github.com/acme/project-a.git";
        _git.Repos[b] = (b, Path.Combine(_projects, "b.git"));
        _git.Remotes[Path.Combine(_projects, "b.git")] = "https://github.com/acme/project-b.git";
        ClientConfig View(string? enrolment) => new()
        {
            Project = enrolment is null ? "A" : "B",
            DeviceName = "amro-G3-3590",
            DeviceId = Guid.NewGuid(),
            EnrolmentKey = enrolment,
            MergeWorker = new MergeWorkerConfig { WorkDir = a },
            Agents = new(StringComparer.OrdinalIgnoreCase) { [Agent] = new AgentLocalConfig { WorkDir = b, App = "claude-code" } },
        };

        var second = new ConfigStore(null, View("https://board/t1/B"));
        (await Folders(second).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(b, "project B's agent in B's worktree");

        var first = new ConfigStore(null, View(null));
        (await Folders(first).EnsureAsync(Agent, "claude-code")).Problem.ShouldNotBeNull()
            .ShouldContain("not of the project's repository (https://github.com/acme/project-a.git");
        WorkFolderCheck.References(Agent, View("https://board/t1/B")).ShouldBeEmpty();
        WorkFolderCheck.References(Agent, View(null)).ShouldBe([a]);
    }

    [Fact]
    public void A_folder_inside_the_merge_worker_is_wrong_for_every_project()
    {
        var a = Path.Combine(_projects, "a-merge");
        var inside = Path.Combine(a, "sub");
        Directory.CreateDirectory(inside);
        var cfg = new ClientConfig { Project = "B", EnrolmentKey = "https://board/t1/B", MergeWorker = new MergeWorkerConfig { WorkDir = a } };

        WorkFolderCheck.Nested(Agent, inside, cfg).ShouldNotBeNull().ShouldContain("the work folder of the merge worker");
    }

    [Theory]
    [InlineData("ssh://git@github.com:22/amro93/coordboard.git")]
    [InlineData("git@github.com:amro93/coordboard.git")]
    [InlineData("https://github.com/amro93/coordboard")]
    [InlineData("https://amro@GitHub.com/amro93/coordboard/")]
    [InlineData("ssh://git@github.com/amro93/coordboard.git")]
    public async Task One_repository_spelled_another_way_is_the_same_repository(string spelling)
    {
        var (config, own) = Recorded();
        _git.Repos[own] = (own, Path.Combine(own, ".git"));
        _git.Remotes[Path.Combine(own, ".git")] = spelling;

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);
    }

    [Fact]
    public async Task With_no_other_folder_on_the_device_the_remote_is_not_judged()
    {
        var own = Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(own);
        _git.Repos[own] = (own, Path.Combine(own, ".git"));
        _git.Remotes[Path.Combine(own, ".git")] = "https://github.com/someone/anything.git";
        var config = Config(withBuilder: false);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own, "nothing to compare with: never guessed");
    }

    [Fact]
    public async Task A_folder_linked_for_another_project_is_refused_and_left_as_it_is()
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        var otherConfig = Path.Combine(_root, "bim-client.json");
        File.WriteAllText(otherConfig, """{ "project": "BIM" }""");
        AgentLink.Link("claude", Agent, own, Exe, otherConfig);
        var before = File.ReadAllText(Path.Combine(own, ".mcp.json"));
        var folders = Folders(config);

        var refused = await folders.EnsureAsync(Agent, "claude-code");

        refused.Folder.ShouldBeNull();
        refused.Problem.ShouldBe($"{own} is linked to the board for project BIM, not CB: an agent started there works on the other project. " +
                                 "Link it again for this project, or give the agent a folder of its own.");
        File.ReadAllText(Path.Combine(own, ".mcp.json")).ShouldBe(before, "the client never rewrites it");
    }

    [Fact]
    public async Task A_folder_linked_as_an_agent_of_another_project_is_refused()
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        AgentLink.Link("claude", "BIM/" + Agent, own, Exe, null);

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Problem.ShouldNotBeNull().ShouldContain("linked to the board for project BIM, not CB");
    }

    [Fact]
    public async Task A_kilo_folder_with_no_board_link_is_linked_then_accepted()
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        config.Update(c => c.Agents[Agent].App = "kilo-code");
        var log = new ActivityLog(_clock);

        (await Folders(config, log).EnsureAsync(Agent, "kilo-code")).Folder.ShouldBe(own);

        File.ReadAllText(Path.Combine(own, "kilo.json")).ShouldContain("\"coordboard\"");
        WorkFolderCheck.BoardLink("kilo-code", own, "CB").ShouldBe(new FolderLink(true, null, Agent));
        log.Snapshot(e => e.Agent == Agent).ShouldContain(e => e.Message.Contains("it had no board link"));
    }

    [Fact]
    public async Task A_claude_folder_the_client_links_again_loses_the_project_commands_the_list_no_longer_has()
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        var settings = Path.Combine(own, ".claude", "settings.local.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, """{"permissions":{"allow":["Bash(npm audit fix)","Bash(make all)"]}}""");
        config.Update(c =>
        {
            c.WorkRulesWritten = ["npm audit fix"];
            c.WorkRulesFingerprint = WorkRules.Fingerprint([]);
        });

        (await Folders(config).EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);

        var now = File.ReadAllText(settings);
        now.ShouldNotContain("npm audit fix", Case.Sensitive, "CB-2919: no yes stands for it any more");
        now.ShouldContain("Bash(make all)", Case.Sensitive, "a person's own rule stays");
    }

    [Fact]
    public async Task A_folder_the_client_cannot_write_to_is_refused_with_the_permission_reason()
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        var folders = new AgentFolders(config, _git, Exe, null, null, _clock, Path.Combine(_root, "home"), canWrite: _ => false);

        var refused = await folders.EnsureAsync(Agent, "claude-code");

        refused.Folder.ShouldBeNull();
        refused.Problem.ShouldBe($"the client cannot write to {own} (permission denied), so linking it or committing there fails. " +
                                 "Give the client's user write access, or choose a folder it owns.");
    }

    [Fact]
    public void The_write_check_passes_a_folder_the_client_can_write_to_and_leaves_nothing_behind()
    {
        var dir = Path.Combine(_root, "writable");
        Directory.CreateDirectory(dir);

        WorkFolderCheck.NotWritable(dir).ShouldBeNull();
        Directory.EnumerateFileSystemEntries(dir).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_folder_inside_another_agents_folder_is_refused()
    {
        var (config, _) = Recorded();
        var inside = Path.Combine(_builder, "sub", Agent);
        Directory.CreateDirectory(inside);
        config.Update(c => c.Agents[Agent].WorkDir = inside);
        var folders = Folders(config);

        var refused = await folders.EnsureAsync(Agent, "claude-code");

        refused.Folder.ShouldBeNull();
        refused.Problem.ShouldBe($"{inside} is inside {_builder}, the work folder of @claude-builder on this device: the two agents' runs and git state get in each other's way. " +
                                 "Give the agent a folder of its own, next to the others.");
    }

    [Fact]
    public async Task A_refused_folder_is_one_finding_and_one_log_line_and_a_changed_folder_is_checked_at_once()
    {
        var (config, own) = Recorded();
        File.WriteAllText(Path.Combine(own, "notes.txt"), "not a repository");
        var log = new ActivityLog(_clock);
        var folders = Folders(config, log);

        await folders.EnsureAsync(Agent, "claude-code");
        await folders.EnsureAsync(Agent, "claude-code");
        _clock.Advance(AgentFolders.RetryAfter);
        await folders.EnsureAsync(Agent, "claude-code");

        // CB-3386: the board tells the agent's sponsor from the finding. A message of the client's own needed a permission
        // its device does not have, and an agent that can't run would not have read it.
        folders.HealthFindings().ShouldHaveSingleItem().Evidence.ShouldContain("is not a git repository or worktree");
        log.Snapshot(e => e.Agent == Agent && e.Kind == LogKinds.Error).ShouldHaveSingleItem("logged once per reason, not per wake");

        // Another folder recorded: checked at once, not after the kept verdict.
        var fresh = Path.Combine(_projects, "coordboard-" + Agent + "-2");
        Directory.CreateDirectory(fresh);
        _git.AddRepo(_repo, _builder, fresh);
        config.Update(c => c.Agents[Agent].WorkDir = fresh);
        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(fresh);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_recorded_trunk_with_worktrees_is_not_linked_and_raises_the_finding()
    {
        // CB-1304: client.json names the main checkout (the repository has the builder's worktree): a link there would make
        // every session opened in the trunk attach as the agent and take it over.
        _git.AddRepo(_repo, _builder);
        var config = Config();
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = _repo, App = "claude-code" });
        var log = new ActivityLog(_clock);
        var folders = Folders(config, log);

        var made = await folders.EnsureAsync(Agent, "claude-code");
        await folders.EnsureAsync(Agent, "claude-code");

        made.Folder.ShouldBeNull();
        made.Problem.ShouldNotBeNull().ShouldStartWith($"{_repo} is the main checkout of coordboard, not a worktree of its own");
        File.Exists(Path.Combine(_repo, ".mcp.json")).ShouldBeFalse("the trunk is never linked");
        _git.CallsOf("worktree", "add").ShouldBeEmpty();
        config.Current.Agents[Agent].WorkDir.ShouldBe(_repo, "client.json is not rewritten");
        var finding = folders.HealthFindings().ShouldHaveSingleItem();
        finding.Title.ShouldBe($"@{Agent} needs a work folder on amro-G3-3590");
        finding.Fix.ShouldBe(AgentFolders.FixHint(Agent, "claude-code"));
        log.Snapshot(e => e.Agent == Agent && e.Kind == LogKinds.Error).ShouldHaveSingleItem("reported once");

        // Given its own worktree, the finding goes (a worktree is on a branch of its own, so CB-1327's shared-folder
        // check lets it be even though the builder's entry names it too).
        _git.Heads[_builder] = "agent/claude-builder";
        config.Update(c => c.Agents[Agent].WorkDir = _builder);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_recorded_trunk_of_a_repository_without_worktrees_is_kept()
    {
        _git.AddRepo(_repo);
        var config = Config(withBuilder: false);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = _repo, App = "claude-code" });
        var folders = Folders(config);

        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(_repo);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_worktree_leaves_nothing_behind_and_raises_the_finding()
    {
        BuilderInRepo();
        _git.FailWorktreeAdd = true;
        var config = Config();
        var folders = Folders(config);

        var made = await folders.EnsureAsync(Agent, "claude-code");

        made.Folder.ShouldBeNull();
        made.Problem.ShouldNotBeNull();
        Directory.Exists(Path.Combine(_projects, "coordboard-" + Agent)).ShouldBeFalse();
        config.Current.Agents.ContainsKey(Agent).ShouldBeFalse("client.json is not written");
        var finding = folders.HealthFindings().ShouldHaveSingleItem();
        finding.Agent.ShouldBe(Agent);
        finding.Title.ShouldBe($"@{Agent} needs a work folder on amro-G3-3590");
        finding.Fix.ShouldBe($"run coordboard-client link {Agent} --app claude --folder DIR, or set it up on this computer's local page");
        finding.FixKind.ShouldBe("manual");
    }

    [Fact]
    public async Task A_failure_after_the_worktree_was_made_removes_the_worktree_and_its_branch()
    {
        BuilderInRepo();
        // .claude is a file in the checkout: linking (.claude/settings.local.json) fails after the worktree was made.
        _git.AfterWorktreeAdd = folder => File.WriteAllText(Path.Combine(folder, ".claude"), "not a folder");
        var config = Config();
        var folders = Folders(config);

        var made = await folders.EnsureAsync(Agent, "claude-code");

        var folder = Path.Combine(_projects, "coordboard-" + Agent);
        made.Folder.ShouldBeNull();
        _git.CallsOf("worktree", "remove").ShouldHaveSingleItem().ShouldContain(folder);
        _git.Branches.ShouldNotContain($"agent/{Agent}-home");
        Directory.Exists(folder).ShouldBeFalse();
        config.Current.Agents.ContainsKey(Agent).ShouldBeFalse();
        folders.HealthFindings().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_failed_set_up_is_not_tried_again_on_every_wake_and_its_finding_goes_once_the_agent_has_a_folder()
    {
        BuilderInRepo();
        _git.FailWorktreeAdd = true;
        var config = Config();
        var folders = Folders(config);
        await folders.EnsureAsync(Agent, "claude-code");

        await folders.EnsureAsync(Agent, "claude-code");
        _git.CallsOf("worktree", "add").Count().ShouldBe(1);
        _clock.Advance(AgentFolders.RetryAfter);
        await folders.EnsureAsync(Agent, "claude-code");
        _git.CallsOf("worktree", "add").Count().ShouldBe(2);

        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_headless_wake_with_no_folder_starts_no_run_counts_no_back_off_and_raises_one_finding()
    {
        using var h = new HostHarness(cfg => cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" });
        BuilderInRepo();
        _git.FailWorktreeAdd = true;
        h.AddAgent(Agent, app: "claude-code");
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock);

        var first = await h.Host.WakeAsync(Agent, "test");
        var second = await h.Host.WakeAsync(Agent, "test");

        first.Outcome.ShouldBe(WakeOutcome.NeedsFolder);
        second.Outcome.ShouldBe(WakeOutcome.NeedsFolder);
        h.Runner.Started.ShouldBeEmpty();
        h.Api.ClaimCalls.ShouldBeEmpty("nothing is claimed for an agent that cannot run");
        h.Host.Agents.Single(a => a.Handle == Agent).BackoffUntil.ShouldBeNull();
        h.Host.Folders.HealthFindings().ShouldHaveSingleItem().Agent.ShouldBe(Agent);
        h.Log.Snapshot(e => e.Agent == Agent && e.Kind == LogKinds.Error).ShouldHaveSingleItem("reported once, not on every wake");
    }

    [Fact]
    public async Task A_headless_wake_whose_recorded_folder_is_the_trunk_starts_no_run_claims_nothing_and_raises_one_finding()
    {
        // CB-1327: on 2026-12-11 the client started claude-builder 11 times in D:\Repos\coordboard, the trunk checkout: a
        // run that is not card-driven starts in the recorded folder as it is. The wake now refuses it before the claim.
        using var h = new HostHarness(cfg => cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" });
        _git.AddRepo(_repo, _builder);
        h.AddAgent(Agent, app: "claude-code");
        h.Config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = _repo, App = "claude-code" });
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock);

        var first = await h.Host.WakeAsync(Agent, "test");
        var checks = _git.CallsOf("worktree", "list").Count();
        var second = await h.Host.WakeAsync(Agent, "test");

        first.Outcome.ShouldBe(WakeOutcome.NeedsFolder);
        second.Outcome.ShouldBe(WakeOutcome.NeedsFolder);
        h.Runner.Started.ShouldBeEmpty("no run starts in the trunk");
        h.Api.ClaimCalls.ShouldBeEmpty("nothing is claimed for an agent that cannot run");
        _git.CallsOf("worktree", "list").Count().ShouldBe(2 * checks, "CB-3386: a refused folder is looked at again on every wake, so a repair counts at once");
        var finding = h.Host.Folders.HealthFindings().ShouldHaveSingleItem();
        finding.Agent.ShouldBe(Agent);
        finding.Evidence.ShouldStartWith($"{_repo} is the main checkout of coordboard, not a worktree of its own");
        h.Log.Snapshot(e => e.Agent == Agent && e.Kind == LogKinds.Error).ShouldHaveSingleItem("reported once, not on every wake");

        // Given its own worktree, the next wake runs there at once (a new folder is checked, not the kept verdict).
        var own = Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(own);
        _git.AddRepo(_repo, _builder, own);
        h.Config.Update(c => c.Agents[Agent].WorkDir = own);
        var (_, process) = await h.StartRunAsync(Agent);
        process.Spec.WorkDir.ShouldBe(own);
        h.Host.Folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_headless_wake_in_the_agents_own_worktree_runs_there()
    {
        var own = Path.Combine(_projects, "coordboard-" + Agent);
        Directory.CreateDirectory(own);
        using var h = new HostHarness(cfg => cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" });
        _git.AddRepo(_repo, _builder, own);
        h.AddAgent(Agent, app: "claude-code");
        h.Config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "claude-code" });
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock);

        var (_, process) = await h.StartRunAsync(Agent);

        process.Spec.WorkDir.ShouldBe(own);
        h.Host.Folders.HealthFindings().ShouldBeEmpty();

        // A good verdict is kept: no git calls on every wake.
        var calls = _git.Calls.Count;
        (await h.Host.Folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(own);
        _git.Calls.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task A_folder_another_agent_shares_on_the_default_branch_is_refused_and_kept_on_a_branch_of_its_own()
    {
        // CB-1327: no worktrees listed (so no trunk refusal), but the builder records the same folder, checked out on main.
        _git.AddRepo(_repo);
        var config = Config(withBuilder: false);
        config.Update(c =>
        {
            c.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _repo, App = "claude-code" };
            c.Agents[Agent] = new AgentLocalConfig { WorkDir = _repo, App = "claude-code" };
        });
        var folders = Folders(config);

        var refused = await folders.EnsureAsync(Agent, "claude-code");

        refused.Folder.ShouldBeNull();
        refused.Problem.ShouldBe($"{_repo} is on the default branch main and is also the work folder of @claude-builder on this device: " +
                                 $"runs there overwrite each other's work on the shared branch (CB-1327). Give @{Agent} its own worktree.");
        folders.HealthFindings().ShouldHaveSingleItem().Agent.ShouldBe(Agent);

        // Checked out on a branch of its own: accepted at the next wake.
        _git.Heads[_repo] = "agent/claude-xu-2";
        (await folders.EnsureAsync(Agent, "claude-code")).Folder.ShouldBe(_repo);
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_headless_wake_with_no_folder_runs_in_the_folder_the_client_set_up()
    {
        using var h = new HostHarness(cfg => cfg.Agents["claude-builder"] = new AgentLocalConfig { WorkDir = _builder, App = "claude-code" });
        BuilderInRepo();
        h.AddAgent(Agent, app: "claude-code");
        h.Host.Folders = new AgentFolders(h.Config, _git, Exe, null, h.Log, h.Clock);

        var (_, process) = await h.StartRunAsync(Agent);

        var folder = Path.Combine(_projects, "coordboard-" + Agent);
        process.Spec.WorkDir.ShouldBe(folder);
        h.Config.Current.Agents[Agent].WorkDir.ShouldBe(folder);
        process.Spec.Args.ShouldNotContain("--mcp-config", "the folder is linked to the board");
    }

    [Fact]
    public void An_unsupervised_claude_run_in_a_folder_not_linked_to_the_board_gets_the_board_server_inline()
    {
        var bare = Path.Combine(_root, "bare");
        Directory.CreateDirectory(bare);
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);

        var spec = adapter.Build(new RunContext(Agent, "CB", null, Guid.NewGuid(), true, "hi", bare, "local-token",
            "http://127.0.0.1:7788/api/local/mcp?project=CB", IsSupervised: false));

        var i = spec.Args.ToList().IndexOf("--mcp-config");
        i.ShouldBeGreaterThanOrEqualTo(0, "without it the run has no approval_request and no board tools");
        spec.Args[i + 1].ShouldContain("http://127.0.0.1:7788/api/local/mcp?project=CB");
        spec.Args[i + 1].ShouldContain("${COORDBOARD_AGENT_TOKEN}");
    }

    [Fact]
    public void An_unsupervised_claude_run_in_a_linked_folder_uses_the_folder_server()
    {
        var linked = Path.Combine(_root, "linked");
        Directory.CreateDirectory(linked);
        AgentLink.Link("claude", Agent, linked, Exe, null);
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);

        var spec = adapter.Build(new RunContext(Agent, "CB", null, Guid.NewGuid(), true, "hi", linked, "local-token",
            "http://127.0.0.1:7788/api/local/mcp?project=CB", IsSupervised: false));

        spec.Args.ShouldNotContain("--mcp-config");
    }

    [Fact]
    public async Task Link_records_the_folder_and_app_when_the_agent_has_none()
    {
        var folder = Path.Combine(_root, "linked");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(_root, "client.json");
        var config = new ConfigStore(path);

        var code = await LinkCommand.ExecuteAsync([Agent, "--app", "claude", "--folder", folder], config, path, configGiven: true);

        code.ShouldBe(0);
        var saved = new ConfigStore(path).Current.Agents[Agent];
        saved.WorkDir.ShouldBe(folder);
        saved.App.ShouldBe("claude-code");
    }

    [Fact]
    public async Task Link_keeps_a_different_recorded_folder_unless_forced()
    {
        var mine = Path.Combine(_root, "mine");
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(mine);
        Directory.CreateDirectory(other);
        var path = Path.Combine(_root, "client.json");
        var config = new ConfigStore(path);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = mine, App = "claude-code" });

        (await LinkCommand.ExecuteAsync([Agent, "--app", "claude", "--folder", other], config, path, configGiven: true)).ShouldBe(0);
        new ConfigStore(path).Current.Agents[Agent].WorkDir.ShouldBe(mine);

        (await LinkCommand.ExecuteAsync([Agent, "--app", "claude", "--folder", other, "--force"], config, path, configGiven: true)).ShouldBe(0);
        new ConfigStore(path).Current.Agents[Agent].WorkDir.ShouldBe(other);
    }

    [Fact]
    public async Task Link_refuses_a_folder_that_is_no_repository_before_writing_anything()
    {
        // CB-1576: link --folder runs the work-folder checks first; --force does not skip them.
        var folder = Path.Combine(_root, "typed-by-hand");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "not a repository");
        var path = Path.Combine(_root, "client.json");
        var config = new ConfigStore(path);

        var code = await LinkCommand.ExecuteAsync([Agent, "--app", "claude", "--folder", folder, "--force"], config, path, configGiven: true, git: _git);

        code.ShouldBe(2);
        File.Exists(Path.Combine(folder, ".mcp.json")).ShouldBeFalse("nothing is written");
        new ConfigStore(path).Current.Agents.ContainsKey(Agent).ShouldBeFalse("nothing is recorded");
    }

    [Fact]
    public void The_link_check_names_another_repository_and_a_nested_folder()
    {
        var (config, own) = Recorded();
        _git.Repos[own] = (own, Path.Combine(own, ".git"));
        _git.Remotes[Path.Combine(own, ".git")] = "https://github.com/someone/other-app.git";

        LinkCommand.FolderCheck(_git, own, Agent, config.Current).ShouldNotBeNull().ShouldContain("not of the project's repository");
        var inside = Path.Combine(_builder, "nested");
        Directory.CreateDirectory(inside);
        LinkCommand.FolderCheck(_git, inside, Agent, config.Current).ShouldNotBeNull().ShouldContain("the work folder of @claude-builder");
        LinkCommand.FolderCheck(_git, Path.Combine(_root, "not-made-yet"), Agent, config.Current).ShouldBeNull("link makes a missing folder");
    }

    [Fact]
    public void The_local_page_refuses_a_nested_or_unwritable_folder_and_leaves_a_new_repository_to_its_git_init()
    {
        var (config, own) = Recorded();
        var inside = Path.Combine(_builder, "nested");
        Directory.CreateDirectory(inside);

        AgentSetupService.FolderRefusal(_git, inside, Agent, config.Current).ShouldNotBeNull().ShouldContain("the work folder of @claude-builder");
        AgentSetupService.FolderRefusal(_git, own, Agent, config.Current, canWrite: _ => false).ShouldNotBeNull().ShouldStartWith("the client cannot write to");
        File.WriteAllText(Path.Combine(own, "app.txt"), "a project with no git yet");
        AgentSetupService.FolderRefusal(_git, own, Agent, config.Current).ShouldBeNull("the page runs git init in it");
    }

    [Fact]
    public void Recording_a_folder_says_which_folder_it_kept()
    {
        var config = new ConfigStore(null, new ClientConfig());
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = "/work/mine" });

        var (recorded, kept) = LinkCommand.RecordFolder(config, Agent, "/work/other", "claude-code", force: false);

        recorded.ShouldBeFalse();
        kept.ShouldBe("/work/mine");
        config.Current.Agents[Agent].App.ShouldBe("claude-code", "the app is recorded when missing");
    }

    // ---- CB-3386: the folder the client makes itself, on a computer with no repository of the project yet ----

    [Fact]
    public async Task A_second_agent_gets_a_worktree_of_the_repository_the_client_started_and_the_first_one_stays_accepted()
    {
        var config = Config(withBuilder: false);
        var folders = Folders(config);
        var first = (await folders.EnsureAsync("coord-client-1", "opencode")).Folder.ShouldNotBeNull();

        var second = (await folders.EnsureAsync("coord-client-2", "opencode")).Folder.ShouldNotBeNull();

        second.ShouldBe(Path.Combine(_root, "home", "projects", "cb-coord-client-2"));
        _git.CallsOf("init").Count().ShouldBe(1, "one repository for the project");
        _clock.Advance(AgentFolders.RetryAfter);
        (await folders.EnsureAsync("coord-client-1", "opencode")).Folder.ShouldBe(first, "it is a worktree, not the trunk (CB-1304)");
        folders.HealthFindings().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("claude-code", ".mcp.json")]
    [InlineData("kilo-code", "kilo.json")]
    [InlineData("opencode", "opencode.json")]
    public async Task A_folder_that_holds_only_the_clients_own_link_file_is_no_foreign_folder(string app, string file)
    {
        // An earlier client made it without git, and refused it for OpenCode because of the file it had written itself.
        var (config, own) = Recorded();
        config.Update(c => c.Agents[Agent].App = app);
        AgentLink.Link(app, Agent, own, Exe, null);
        File.Exists(Path.Combine(own, file)).ShouldBeTrue();

        (await Folders(config).EnsureAsync(Agent, app)).Folder.ShouldBe(own);
    }

    [Fact]
    public async Task Without_git_on_the_computer_the_agent_gets_an_empty_folder_as_before_and_the_log_says_so()
    {
        _git.Missing = true;
        var config = Config(withBuilder: false);
        var log = new ActivityLog(_clock);

        var made = await Folders(config, log).EnsureAsync(Agent, "opencode");

        made.Folder.ShouldBe(Path.Combine(_root, "home", "projects", "cb-" + Agent));
        Directory.Exists(Path.Combine(_root, "home", "projects", "cb")).ShouldBeFalse("nothing half-made is left");
        log.Snapshot(e => e.Agent == Agent).ShouldContain(e => e.Message.Contains("without git", StringComparison.Ordinal));
        (await Folders(config).EnsureAsync(Agent, "opencode")).Folder.ShouldBe(made.Folder, "and it is accepted at the next wake");
    }

    [Fact]
    public async Task A_set_up_that_fails_after_the_repository_was_started_takes_the_repository_away_again()
    {
        _git.FailWorktreeAdd = true;
        var config = Config(withBuilder: false);

        var made = await Folders(config).EnsureAsync(Agent, "opencode");

        made.Folder.ShouldBeNull();
        _git.CallsOf("init").Count().ShouldBe(1);
        Directory.Exists(Path.Combine(_root, "home")).ShouldBeFalse("nothing half-made is left, the projects folder included");
        config.Current.Agents.ContainsKey(Agent).ShouldBeFalse();
    }

    [Fact]
    public async Task A_folder_of_somebody_else_with_the_projects_name_is_not_touched()
    {
        var theirs = Path.Combine(_root, "home", "projects", "cb");
        Directory.CreateDirectory(theirs);
        File.WriteAllText(Path.Combine(theirs, "holiday.txt"), "photos");
        var config = Config(withBuilder: false);

        var made = await Folders(config).EnsureAsync(Agent, "opencode");

        made.Folder.ShouldNotBeNull();
        _git.Calls.ShouldNotContain(c => c.Dir == theirs && c.Args[0] == "init");
        Directory.EnumerateFileSystemEntries(theirs).Select(Path.GetFileName).ShouldBe(["holiday.txt"]);
        _git.Calls.ShouldContain(c => c.Dir == Path.Combine(_root, "home", "projects", "cb-repository") && c.Args[0] == "init");
    }

    [Fact]
    public async Task The_repository_the_client_started_is_used_again_for_an_agent_added_after_the_first_one_left()
    {
        var config = Config(withBuilder: false);
        var folders = Folders(config);
        await folders.EnsureAsync("coord-client-1", "opencode");
        _git.FirstCommits[Path.Combine(_root, "home", "projects", "cb", ".git")] = AgentFolders.FirstCommit;
        config.Update(c => c.Agents.Remove("coord-client-1"));

        (await folders.EnsureAsync("coord-client-2", "opencode")).Folder.ShouldNotBeNull();

        _git.CallsOf("init").Count().ShouldBe(1);
    }

    [Fact]
    public async Task On_a_computer_with_no_repository_a_wake_starts_a_run_in_a_folder_real_git_accepts_and_so_does_the_next_one()
    {
        // The set-up of CB-2377: a new computer, OpenCode the only app, no repository of the project. With the real git.
        var home = Path.Combine(_root, "home");
        using var h = new HostHarness();
        h.AddAgent("coord-client-1", app: "opencode");
        var git = new GitCli();
        h.Host.Folders = new AgentFolders(h.Config, git, Exe, null, h.Log, h.Clock, userHome: home);

        var (_, process) = await h.StartRunAsync("coord-client-1");

        var own = h.Config.Current.Agents["coord-client-1"].WorkDir.ShouldNotBeNull();
        process.Spec.WorkDir.ShouldBe(own);
        git.Run(own, "rev-parse", "--verify", "HEAD").ShouldNotBeNullOrEmpty("it has a first commit");
        git.Run(own, "status", "--porcelain").ShouldBe("", "the client's own files are not offered for a commit");
        git.Run(own, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("agent/coord-client-1-home");
        (await h.Host.Folders.EnsureAsync("coord-client-1", "opencode")).Folder.ShouldBe(own, "the next wake accepts the folder with its link file in it");
        h.Host.Folders.HealthFindings().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_folder_repaired_by_hand_is_accepted_at_the_next_wake_with_real_git()
    {
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, "notes.txt"), "mine");
        var config = Config(withBuilder: false);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "opencode" });
        var git = new GitCli();
        var folders = new AgentFolders(config, git, Exe, null, null, _clock, userHome: Path.Combine(_root, "home"));
        (await folders.EnsureAsync(Agent, "opencode")).Problem.ShouldNotBeNull();

        git.Run(own, "init").ShouldNotBeNull();

        (await folders.EnsureAsync(Agent, "opencode")).Folder.ShouldBe(own);
    }

    [Fact]
    public async Task What_waited_for_a_refused_folder_starts_by_itself_once_the_folder_is_repaired()
    {
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, "notes.txt"), "mine");
        using var h = new HostHarness();
        h.AddAgent(Agent, app: "opencode");
        h.Config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "opencode" });
        var git = new GitCli();
        h.Host.Folders = new AgentFolders(h.Config, git, Exe, null, h.Log, h.Clock, userHome: Path.Combine(_root, "home"));
        h.Api.Claims.Enqueue(FakeServerApi.Batch("f1", "CB-1", 1));
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.NeedsFolder);
        h.Host.Folders.HealthFindings().ShouldHaveSingleItem("the doctor's run while it is still refused");
        h.Api.ClaimCalls.ShouldBeEmpty("a folder still refused wakes nobody");

        git.Run(own, "init").ShouldNotBeNull();
        h.Host.Folders.HealthFindings().ShouldBeEmpty("the doctor's next run sees the repair");

        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Started.ShouldHaveSingleItem().Spec.WorkDir.ShouldBe(own);
    }

    [Fact]
    public async Task A_folder_whose_board_link_cannot_be_written_does_not_wake_its_agent_every_minute()
    {
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(Path.Combine(own, "opencode.json")); // a folder where the link file belongs
        var config = Config(withBuilder: false);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "opencode" });
        var git = new GitCli();
        git.Run(own, "init").ShouldNotBeNull();
        var folders = new AgentFolders(config, git, Exe, null, null, _clock, userHome: Path.Combine(_root, "home"));
        var woken = new List<string>();
        folders.Repaired = woken.Add;
        (await folders.EnsureAsync(Agent, "opencode")).Problem.ShouldNotBeNull().ShouldStartWith("linking ");

        folders.HealthFindings();

        woken.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("a folder")]
    [InlineData("{ not json")]
    public async Task CB3432_a_folder_that_could_not_be_linked_stays_a_finding_until_it_can_be_and_then_wakes_its_agent_once(string inTheWay)
    {
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        var file = Path.Combine(own, "opencode.json");
        if (inTheWay == "a folder") Directory.CreateDirectory(file);
        else File.WriteAllText(file, inTheWay);
        var config = Config(withBuilder: false);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "opencode" });
        var git = new GitCli();
        git.Run(own, "init").ShouldNotBeNull();
        var folders = new AgentFolders(config, git, Exe, null, null, _clock, userHome: Path.Combine(_root, "home"));
        var woken = new List<string>();
        folders.Repaired = woken.Add;
        var problem = (await folders.EnsureAsync(Agent, "opencode")).Problem.ShouldNotBeNull();
        folders.HealthFindings().ShouldHaveSingleItem().Evidence.ShouldBe(problem);
        folders.HealthFindings().ShouldHaveSingleItem("it stays, minute after minute");
        woken.ShouldBeEmpty();

        if (inTheWay == "a folder") Directory.Delete(file);
        else File.Delete(file);

        folders.HealthFindings().ShouldBeEmpty();
        folders.HealthFindings().ShouldBeEmpty();
        woken.ShouldBe([Agent], "once");
        File.Exists(file).ShouldBeFalse("the look changes nothing; the agent's wake writes the link");
        (await folders.EnsureAsync(Agent, "opencode")).Folder.ShouldBe(own);
        WorkFolderCheck.BoardLink("opencode", own, "CB").Linked.ShouldBeTrue();
    }

    [Fact]
    public async Task CB3432_a_link_that_fails_for_a_reason_the_look_does_not_know_wakes_nobody()
    {
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        var config = Config(withBuilder: false);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own, App = "opencode" });
        var git = new GitCli();
        git.Run(own, "init").ShouldNotBeNull();
        var exclude = Path.Combine(own, ".git", "info", "exclude");
        File.Delete(exclude);
        Directory.CreateDirectory(exclude); // the last step of a link: its file is written, git can't be told to leave it out
        var folders = new AgentFolders(config, git, Exe, null, null, _clock, userHome: Path.Combine(_root, "home"));
        (await folders.EnsureAsync(Agent, "opencode")).Problem.ShouldNotBeNull().ShouldStartWith("linking ");
        File.Delete(Path.Combine(own, "opencode.json")); // not linked, and the file could be written
        var woken = new List<string>();
        folders.Repaired = woken.Add;

        folders.HealthFindings().ShouldHaveSingleItem();
        folders.HealthFindings().ShouldHaveSingleItem();

        woken.ShouldBeEmpty();
    }

    [Fact]
    public void CB3432_the_look_at_the_link_files_sees_a_file_in_a_folders_place_and_a_folder_without_write_access()
    {
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        var settings = Path.Combine(own, ".claude", "settings.local.json");
        WorkFolderCheck.CanWriteLink([settings]).ShouldBeTrue("link makes the folder in between");
        Directory.EnumerateFileSystemEntries(own).ShouldBeEmpty("nothing is made by looking");
        WorkFolderCheck.CanWriteLink([settings], _ => false).ShouldBeFalse();

        File.WriteAllText(Path.Combine(own, ".claude"), "");

        WorkFolderCheck.CanWriteLink([settings]).ShouldBeFalse();
    }

    [Fact]
    public async Task A_refused_folder_is_said_once_per_reason_and_judged_by_the_boards_app_when_client_json_names_none()
    {
        // The doctor's run and the wake have to agree, or the agent is woken and refused in turns.
        var own = Path.Combine(_root, "own");
        Directory.CreateDirectory(own);
        var git = new GitCli();
        git.Run(own, "init").ShouldNotBeNull();
        var otherConfig = Path.Combine(_root, "bim-client.json");
        File.WriteAllText(otherConfig, """{ "project": "BIM" }""");
        AgentLink.Link("opencode", Agent, own, Exe, otherConfig); // not Claude Code, which is taken when no app is named
        var config = Config(withBuilder: false);
        config.Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = own });
        var folders = new AgentFolders(config, git, Exe, null, null, _clock, userHome: Path.Combine(_root, "home"));
        var said = new List<string>();
        var woken = new List<string>();
        folders.Refused += said.Add;
        folders.Repaired = woken.Add;

        (await folders.EnsureAsync(Agent, "opencode")).Problem.ShouldNotBeNull().ShouldContain("linked to the board for project BIM");
        folders.HealthFindings().ShouldHaveSingleItem("the finding stays while the folder is refused");
        await folders.EnsureAsync(Agent, "opencode");

        said.ShouldBe([$"work folder refused: {Agent}"]);
        woken.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("claude-code")]
    [InlineData("kilo-code")]
    public async Task An_app_found_after_connecting_gets_the_folder_linked_at_the_next_wake(string app)
    {
        // CB-3444: connected on a computer with no AI app, so the folder is made for "other", which has no link to write.
        var config = Config(withBuilder: false);
        var git = new GitCli();
        var folders = new AgentFolders(config, git, Exe, null, null, _clock, userHome: Path.Combine(_root, "home"));
        var own = (await folders.EnsureAsync(Agent, "other")).Folder.ShouldNotBeNull();
        (await folders.EnsureAsync(Agent, "other")).Folder.ShouldBe(own);
        WorkFolderCheck.BoardLink(app, own, "CB").Linked.ShouldBeFalse();

        _clock.Advance(TimeSpan.FromMinutes(1));
        SignInAgentApp.Record(config, Agent, app);

        (await folders.EnsureAsync(Agent, app)).Folder.ShouldBe(own);
        WorkFolderCheck.BoardLink(app, own, "CB").ShouldBe(new FolderLink(true, null, Agent));
    }

    [Fact]
    public async Task The_first_run_of_an_app_found_after_connecting_finds_the_board_link_in_its_folder()
    {
        const string agent = "coord-client-1";
        using var h = new HostHarness();
        h.AddAgent(agent, app: "opencode");
        h.Config.Update(c => c.Agents[agent] = new AgentLocalConfig { App = "other" });
        h.Host.Folders = new AgentFolders(h.Config, new GitCli(), Exe, null, h.Log, h.Clock, userHome: Path.Combine(_root, "home"));
        await h.Host.EnsureWorkFolderAsync(agent);
        var own = (await h.Host.EnsureWorkFolderAsync(agent)).Folder.ShouldNotBeNull();
        File.Exists(Path.Combine(own, "opencode.json")).ShouldBeFalse();

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        SignInAgentApp.Record(h.Config, agent, "opencode");
        var (_, process) = await h.StartRunAsync(agent);

        process.Spec.WorkDir.ShouldBe(own);
        File.Exists(Path.Combine(own, "opencode.json")).ShouldBeTrue("without the link the run has no board tools");
    }

    [Fact]
    public async Task A_folder_whose_app_did_not_change_is_not_looked_at_again_before_the_ten_minutes_are_over()
    {
        var (config, own) = Recorded();
        _git.AddRepo(_repo, _builder, own);
        config.Update(c => c.Agents[Agent].App = "opencode");
        var folders = Folders(config);
        var link = Path.Combine(own, "opencode.json");
        await folders.EnsureAsync(Agent, "opencode");
        File.Delete(link); // shows whether the folder was looked at: a check writes the missing link again

        _clock.Advance(AgentFolders.RetryAfter - TimeSpan.FromSeconds(1));
        await folders.EnsureAsync(Agent, "opencode");
        File.Exists(link).ShouldBeFalse();

        _clock.Advance(TimeSpan.FromSeconds(1));
        await folders.EnsureAsync(Agent, "opencode");
        File.Exists(link).ShouldBeTrue();
    }
}
