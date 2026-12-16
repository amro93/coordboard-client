using Coordboard.Client.Config;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1304: the trunk's .mcp.json linked claude-main, so every Claude session opened in the trunk attached as claude-main
/// with takeover and took it over; its real session then got the 409. <c>link</c> refuses a repository's main checkout
/// when the repository has worktrees (or another agent works in it), unless <c>--force</c>. Git is a fake.
/// </summary>
public sealed class TrunkLinkTests : IDisposable
{
    private const string Agent = "claude-main";
    private readonly string _root = Directory.CreateTempSubdirectory("cb1304-").FullName;
    private readonly string _trunk;
    private readonly string _worktree;
    private readonly string _configPath;
    private readonly FakeGit _git = new();

    public TrunkLinkTests()
    {
        _trunk = Path.Combine(_root, "coordboard");
        _worktree = Path.Combine(_root, "coordboard-claude-main");
        _configPath = Path.Combine(_root, "client.json");
        Directory.CreateDirectory(_trunk);
        Directory.CreateDirectory(_worktree);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private Task<int> LinkAsync(string folder, params string[] more) =>
        LinkCommand.ExecuteAsync([Agent, "--app", "claude", "--folder", folder, .. more], new ConfigStore(_configPath), _configPath, configGiven: true, git: _git);

    private bool Linked(string folder) => File.Exists(Path.Combine(folder, ".mcp.json"));

    [Fact]
    public void Classify_tells_the_main_checkout_from_its_worktrees()
    {
        _git.AddRepo(_trunk, _worktree);

        var trunk = GitCheckout.Classify(_git, _trunk);
        var worktree = GitCheckout.Classify(_git, _worktree);
        var none = GitCheckout.Classify(_git, _root);

        trunk.ShouldBe(trunk with { Repo = true, Main = true, MainTop = _trunk, Worktrees = 1 });
        trunk.IsTrunkWithWorktrees.ShouldBeTrue();
        worktree.Main.ShouldBeFalse();
        worktree.MainTop.ShouldBe(_trunk);
        worktree.SameRepo(trunk).ShouldBeTrue();
        none.ShouldBe(GitCheckoutInfo.None);
        GitCheckout.RepoName(worktree).ShouldBe("coordboard");
    }

    [Fact]
    public async Task A_trunk_with_worktrees_is_refused_with_the_text_and_nothing_is_written()
    {
        _git.AddRepo(_trunk, _worktree);
        new ConfigStore(_configPath).Update(c => c.Agents[Agent] = new AgentLocalConfig { WorkDir = _worktree, App = "claude-code" });

        var (refusal, _) = LinkCommand.TrunkCheck(_git, _trunk, Agent, new ConfigStore(_configPath).Current.Agents, force: false);
        var code = await LinkAsync(_trunk);

        refusal.ShouldBe($"{_trunk} is the main checkout of coordboard, not an agent's worktree: every session opened there would attach as {Agent} and take it over (CB-1304). " +
            $"Run link from {Agent}'s own worktree ({_worktree}), or pass --force to link the trunk anyway.");
        code.ShouldBe(2);
        Linked(_trunk).ShouldBeFalse();
        new ConfigStore(_configPath).Current.Agents[Agent].WorkDir.ShouldBe(_worktree);
    }

    [Fact]
    public void The_worktree_clause_is_left_out_when_the_agent_has_no_recorded_folder()
    {
        _git.AddRepo(_trunk, _worktree);

        var (refusal, _) = LinkCommand.TrunkCheck(_git, _trunk, Agent, new Dictionary<string, AgentLocalConfig>(), force: false);

        refusal.ShouldNotBeNull().ShouldEndWith($"Run link from {Agent}'s own worktree, or pass --force to link the trunk anyway.");
    }

    [Fact]
    public void A_trunk_another_agent_works_in_is_refused_even_with_no_worktree_listed()
    {
        // No worktree is listed, but another agent's recorded folder is in the same repository (its common git dir).
        var other = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(other);
        _git.Repos[_trunk] = (_trunk, Path.Combine(_trunk, ".git"));
        _git.Repos[other] = (_trunk, Path.Combine(_trunk, ".git"));
        var agents = new Dictionary<string, AgentLocalConfig> { ["claude-builder"] = new() { WorkDir = other } };

        LinkCommand.TrunkCheck(_git, _trunk, Agent, agents, force: false).Refusal.ShouldNotBeNull();
    }

    [Fact]
    public async Task Force_links_the_trunk_anyway()
    {
        _git.AddRepo(_trunk, _worktree);

        var code = await LinkAsync(_trunk, "--force");

        code.ShouldBe(0);
        Linked(_trunk).ShouldBeTrue();
        new ConfigStore(_configPath).Current.Agents[Agent].WorkDir.ShouldBe(_trunk);
    }

    [Fact]
    public async Task A_worktree_links()
    {
        _git.AddRepo(_trunk, _worktree);

        (await LinkAsync(_worktree)).ShouldBe(0);

        Linked(_worktree).ShouldBeTrue();
        LinkCommand.TrunkCheck(_git, _worktree, Agent, new Dictionary<string, AgentLocalConfig>(), force: false).ShouldBe((null, null));
    }

    [Fact]
    public async Task A_folder_outside_git_links()
    {
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);

        (await LinkAsync(plain)).ShouldBe(0);

        Linked(plain).ShouldBeTrue();
        LinkCommand.TrunkCheck(_git, plain, Agent, new Dictionary<string, AgentLocalConfig>(), force: false).ShouldBe((null, null));
    }

    [Fact]
    public async Task A_repository_with_only_one_checkout_links_with_a_warning()
    {
        _git.AddRepo(_trunk);

        var (refusal, warning) = LinkCommand.TrunkCheck(_git, _trunk, Agent, new Dictionary<string, AgentLocalConfig>(), force: false);
        var code = await LinkAsync(_trunk);

        refusal.ShouldBeNull();
        warning.ShouldNotBeNull().ShouldStartWith($"Warning: {_trunk} is the main checkout of coordboard.");
        warning.ShouldContain("link each agent from its own worktree");
        code.ShouldBe(0);
        Linked(_trunk).ShouldBeTrue();
    }
}
