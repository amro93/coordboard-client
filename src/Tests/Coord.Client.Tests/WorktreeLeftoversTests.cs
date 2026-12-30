using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-363: changes a stopped run left in the agent's worktree are kept as a WIP commit on its branch (never on the
/// trunk), and the next run's prompt names the commit and the files. Runs real git in a temporary repository.
/// </summary>
public sealed class WorktreeLeftoversTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb363-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitCli _git = new();

    public WorktreeLeftoversTests()
    {
        Directory.CreateDirectory(_dir);
        Git("init", "-q", "-b", "main");
        Git("config", "user.email", "test@example.invalid");
        Git("config", "user.name", "test");
        Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "one\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "first");
    }

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_dir, recursive: true);
    }

    private string Git(params string[] args) =>
        _git.Run(_dir, args) ?? throw new InvalidOperationException("git " + string.Join(' ', args) + " failed");

    private void Dirty()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "two\n");
        File.WriteAllText(Path.Combine(_dir, "new.txt"), "new\n");
    }

    [Fact]
    public void A_dirty_agent_branch_gets_one_WIP_commit_and_the_prompt_names_it()
    {
        Git("switch", "-q", "-c", "agent/claude-web-1");
        Dirty();
        var runId = Guid.NewGuid();

        var left = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", runId, "loop detected");

        left.ShouldNotBeNull();
        left.Commit.ShouldNotBeNull();
        left.Branch.ShouldBe("agent/claude-web-1");
        left.Files.ShouldBe(["a.txt", "new.txt"], ignoreOrder: true);
        Git("status", "--porcelain").ShouldBeEmpty("nothing is lost and nothing is left uncommitted");
        Git("log", "-1", "--format=%s").ShouldBe($"WIP CB-12 (left by run {runId}, stopped: loop detected)");
        Git("rev-parse", "HEAD").ShouldBe(left.Commit);
        Git("rev-parse", "main").ShouldNotBe(left.Commit, "the trunk is not touched");
        var note = left.PromptNote();
        note.ShouldContain(left.Commit[..12]);
        note.ShouldContain("new.txt");
        note.ShouldContain("agent/claude-web-1");
    }

    [Fact]
    public void Link_backups_and_files_holding_a_secret_are_never_committed_and_the_prompt_names_them()
    {
        // CB-453: a link backup of an HTTP .mcp.json holds the agent's MCP secret since CB-334.
        Git("switch", "-q", "-c", "agent/claude-web-1");
        Dirty();
        File.WriteAllText(Path.Combine(_dir, ".mcp.json.bak-78e5029"), """{"mcpServers":{"coordboard":{"type":"http","headers":{"Authorization":"Bearer cbs_secret"}}}}""");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "token cbs_Q2hlY2tUaGlzU2VjcmV0 for later\n"); // an innocent name, a secret inside
        File.WriteAllText(Path.Combine(_dir, ".env.local"), "KEY=1\n");
        Directory.CreateDirectory(Path.Combine(_dir, "web"));
        File.WriteAllText(Path.Combine(_dir, "web", "playwright.me.local.config.ts"), "export default {};\n");

        var left = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", Guid.NewGuid(), "stopped");

        left.ShouldNotBeNull();
        left.Commit.ShouldNotBeNull();
        left.Files.ShouldBe(["a.txt", "new.txt"], ignoreOrder: true);
        left.Skipped.ShouldNotBeNull();
        left.Skipped.ShouldBe([".mcp.json.bak-78e5029", "notes.txt", ".env.local", "web/playwright.me.local.config.ts"], ignoreOrder: true);
        Git("show", "--name-only", "--format=", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldBe(["a.txt", "new.txt"], ignoreOrder: true);
        Git("log", "-p", "-1").ShouldNotContain("cbs_");
        var note = left.PromptNote();
        note.ShouldContain("Not committed, looks like local config or holds a secret: ");
        note.ShouldContain(".mcp.json.bak-78e5029");
        // The skipped files stay in the folder, untracked.
        File.Exists(Path.Combine(_dir, ".mcp.json.bak-78e5029")).ShouldBeTrue();
    }

    [Fact]
    public void Source_that_only_mentions_a_header_is_committed_and_a_config_holding_a_real_token_is_not()
    {
        // Review CB-453: the content check looks for a secret value, and tracked source is judged by its name only.
        File.WriteAllText(Path.Combine(_dir, "Proxy.cs"), "// v1\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "source");
        Git("switch", "-q", "-c", "agent/claude-web-1");
        File.WriteAllText(Path.Combine(_dir, "Proxy.cs"),
            "request.Headers.Authorization = new(\"Bearer\", token); // \"Authorization: Bearer <token>\", prefix cbs_\n");
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"headers\":{\"Authorization\":\"Bearer cbs_Q2hlY2tUaGlzU2VjcmV0VmFsdWU\"}}");

        var left = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", Guid.NewGuid(), "stopped");

        left.ShouldNotBeNull();
        left.Commit.ShouldNotBeNull();
        left.Files.ShouldBe(["Proxy.cs"]);
        left.Skipped.ShouldBe(["settings.json"]);
    }

    [Fact]
    public void A_rename_is_committed_on_both_sides()
    {
        Git("switch", "-q", "-c", "agent/claude-web-1");
        Git("mv", "a.txt", "b.txt");

        var left = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", Guid.NewGuid(), "stopped");

        left.ShouldNotBeNull();
        left.Commit.ShouldNotBeNull();
        left.Files.ShouldBe(["b.txt"]);
        Git("status", "--porcelain").ShouldBeEmpty("the old path's removal is committed too");
        File.Exists(Path.Combine(_dir, "a.txt")).ShouldBeFalse();
    }

    [Fact]
    public void A_folder_with_only_local_config_left_gets_no_commit()
    {
        Git("switch", "-q", "-c", "agent/claude-web-1");
        File.WriteAllText(Path.Combine(_dir, "kilo.json.bak-compaction"), "{}");
        var head = Git("rev-parse", "HEAD");

        var left = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", Guid.NewGuid(), "stopped");

        left.ShouldNotBeNull();
        left.Commit.ShouldBeNull();
        left.Why.ShouldBe("only local config was left (nothing to keep)");
        left.Skipped.ShouldBe(["kilo.json.bak-compaction"]);
        Git("rev-parse", "HEAD").ShouldBe(head);
    }

    private void Put(string path, string text)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Theory]
    [InlineData(".claude/settings.local.json", "{\"permissions\":{\"allow\":[\"Bash(git status)\"]}}")]
    [InlineData(".claude/settings.local.json.before-20261228-142231", "{}")]
    [InlineData(".mcp.json", "{\"mcpServers\":{\"coordboard\":{}}}")]
    [InlineData("kilo.json", "{\"model\":\"a/b\"}")]
    [InlineData("opencode.json", "{\"mcp\":{\"coordboard\":{}}}")]
    [InlineData(".gemini/settings.json", "{\"mcpServers\":{\"coordboard\":{}}}")]
    [InlineData(".codex/config.toml", "[mcp_servers.coordboard]\n")]
    public void A_file_the_client_wrote_itself_is_no_leftover_of_a_run(string path, string text)
    {
        // CB-3708: a new agent's first run was told to look at the command rules, asked for a command to do so and stood 2 minutes.
        Put(path, text);
        new WorktreeLeftovers(_git).Keep(_dir, null, null, null).ShouldBeNull("on the trunk, where a new project's folder is");

        Git("switch", "-q", "-c", "agent/claude-web-1");
        var head = Git("rev-parse", "HEAD");
        new WorktreeLeftovers(_git).Keep(_dir, "CB-12", Guid.NewGuid(), "stopped").ShouldBeNull();
        Git("rev-parse", "HEAD").ShouldBe(head);
        File.Exists(Path.Combine(_dir, path)).ShouldBeTrue();
    }

    [Fact]
    public void Work_and_a_secret_beside_the_clients_own_file_are_kept_and_named_as_before()
    {
        Git("switch", "-q", "-c", "agent/claude-web-1");
        Put(".claude/settings.local.json", "{}");
        Put(".env", "KEY=1\n");

        var secret = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", Guid.NewGuid(), "stopped");
        secret.ShouldNotBeNull();
        secret.Commit.ShouldBeNull();
        secret.Skipped.ShouldBe([".claude/settings.local.json", ".env"], ignoreOrder: true);

        Dirty();
        var work = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", Guid.NewGuid(), "stopped");
        work.ShouldNotBeNull();
        work.Commit.ShouldNotBeNull();
        work.Files.ShouldBe(["a.txt", "new.txt"], ignoreOrder: true);
        work.Skipped.ShouldBe([".claude/settings.local.json", ".env"], ignoreOrder: true);
    }

    [Fact]
    public void An_app_setting_without_the_board_server_or_one_the_repository_tracks_is_work()
    {
        // These names also belong to the project; the client's own copy is untracked and names the board server.
        Put("opencode.json", "{\"mcp\":{\"coordboard\":{}}}");
        Git("add", "-A");
        Git("commit", "-q", "-m", "setting");
        Git("switch", "-q", "-c", "agent/claude-web-1");
        Put("opencode.json", "{\"mcp\":{\"coordboard\":{\"enabled\":true}}}");
        Put(".gemini/settings.json", "{\"theme\":\"dark\"}");

        var left = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", Guid.NewGuid(), "stopped");

        left.ShouldNotBeNull();
        left.Commit.ShouldNotBeNull();
        left.Files.ShouldBe(["opencode.json", ".gemini/settings.json"], ignoreOrder: true);
    }

    [Fact]
    public async Task The_first_run_of_a_new_agent_is_not_told_of_a_stopped_run()
    {
        Put(".claude/settings.local.json", "{\"permissions\":{\"allow\":[\"Bash(git status)\"]}}");
        using var h = new HostHarness(cfg => cfg.Agents["claude-web-1"] = new AgentLocalConfig { WorkDir = _dir, App = "fake" });
        h.AddAgent();

        var (_, process) = await h.StartRunAsync();

        h.Api.Wips.ShouldBeEmpty();
        (process.Spec.StdIn ?? string.Join(' ', process.Spec.Args)).ShouldNotContain("A previous run stopped");
    }

    [Theory]
    [InlineData(".mcp.json", true)]
    [InlineData(".mcp.json.bak-before-77823bd", true)]
    [InlineData("kilo.json.bak-interactive", true)]
    [InlineData("config/app.bak", true)]
    [InlineData(".env", true)]
    [InlineData(".claude/settings.local.json", true)]
    [InlineData("src/Program.cs", false)]
    [InlineData("docs/user/approvals.md", false)]
    public void Local_config_is_known_by_its_name(string path, bool local) =>
        WorktreeLeftovers.LooksLocal(_dir, path).ShouldBe(local);

    [Fact]
    public void A_clean_folder_or_one_that_is_not_a_repository_gives_nothing()
    {
        new WorktreeLeftovers(_git).Keep(_dir, "CB-12", null, null).ShouldBeNull();
        new WorktreeLeftovers(_git).Keep(Path.Combine(_dir, "missing"), "CB-12", null, null).ShouldBeNull();
        new WorktreeLeftovers(_git).Keep(null, "CB-12", null, null).ShouldBeNull();
    }

    [Fact]
    public void The_trunk_is_never_committed_to_but_the_prompt_still_names_the_files()
    {
        Dirty();
        var head = Git("rev-parse", "HEAD");

        var left = new WorktreeLeftovers(_git).Keep(_dir, "CB-12", null, "time limit");

        left.ShouldNotBeNull();
        left.Commit.ShouldBeNull();
        left.Why!.ShouldContain("main");
        Git("rev-parse", "HEAD").ShouldBe(head);
        Git("status", "--porcelain").ShouldNotBeEmpty("the changes stay where they are");
        left.PromptNote().ShouldContain("NOT committed");
    }

    [Fact]
    public void A_detached_head_is_never_committed_to()
    {
        Git("switch", "-q", "--detach");
        Dirty();

        var left = new WorktreeLeftovers(_git).Keep(_dir, null, null, null);

        left.ShouldNotBeNull();
        left.Commit.ShouldBeNull();
        left.Why!.ShouldContain("detached");
    }

    [Fact]
    public async Task The_next_run_starts_with_the_note_and_the_board_hears_about_the_commit()
    {
        Git("switch", "-q", "-c", "agent/claude-web-1");
        Dirty();
        using var h = new HostHarness(cfg => cfg.Agents["claude-web-1"] = new AgentLocalConfig { WorkDir = _dir, App = "fake" });
        h.AddAgent();

        var (_, process) = await h.StartRunAsync();

        var wip = h.Api.Wips.ShouldHaveSingleItem();
        wip.Handle.ShouldBe("claude-web-1");
        wip.Wip.Branch.ShouldBe("agent/claude-web-1");
        wip.Wip.Commit.ShouldBe(Git("rev-parse", "HEAD"));
        (process.Spec.StdIn ?? string.Join(' ', process.Spec.Args)).ShouldStartWith("A previous run stopped with uncommitted changes.");
    }
}
