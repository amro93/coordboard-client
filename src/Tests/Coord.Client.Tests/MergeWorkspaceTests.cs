using System.Net;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-97 (SOP 17 "Who can merge"): the client reports each agent's workspace to the board, and refuses an agent's
/// merge_claim locally when its folder doesn't hold the card's commits.
/// </summary>
public sealed class MergeWorkspaceTests
{
    private sealed class FakeProbe : IWorkspaceProbe
    {
        public Dictionary<string, WorkspaceFacts> Facts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Commits { get; } = new(StringComparer.OrdinalIgnoreCase);

        public WorkspaceFacts Probe(string dir) => Facts.TryGetValue(dir, out var f) ? f : new WorkspaceFacts(false, null, null);

        public bool HasCommit(string dir, string hash) => Commits.Contains(hash);

        public HashSet<string> OnTrunk { get; } = new(StringComparer.OrdinalIgnoreCase);

        public (string Branch, string Ref, string Head)? Trunk(string dir) =>
            Facts.TryGetValue(dir, out var f) && f.Repo ? ("main", "refs/heads/main", "9f9f9f9") : null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => OnTrunk.Contains(hash);
    }

    private const string Repo = @"D:\Repos\coordboard";
    private const string Empty = @"C:\Users\x\source\cb";

    private static ConfigStore Config() => new(null, new ClientConfig
    {
        Server = "https://board.test",
        Project = "CB",
        Agents =
        {
            ["claude-bell"] = new AgentLocalConfig { WorkDir = Repo },
            ["claude-builder-1"] = new AgentLocalConfig { WorkDir = Empty },
        },
    });

    private static FakeProbe Probe()
    {
        var p = new FakeProbe();
        p.Facts[Repo] = new WorkspaceFacts(true, "https://example.test/coordboard.git", "7c198ad0");
        p.Facts[Empty] = new WorkspaceFacts(false, null, null);
        return p;
    }

    [Fact]
    public async Task The_workspace_is_reported_once_and_again_only_on_a_change_or_after_the_refresh()
    {
        var api = new FakeServerApi();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-27T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var probe = Probe();
        var reporter = new WorkspaceReporter(api, new FakeDeviceTokens(), Config(), probe, clock, new ActivityLog(clock));

        await reporter.ReportAsync(["claude-bell", "claude-builder-1", "no-folder"], default);
        api.Workspaces.Select(w => (w.Handle, w.Report.Repo)).ShouldBe([("claude-bell", true), ("claude-builder-1", false)]);

        await reporter.ReportAsync(["claude-bell", "claude-builder-1"], default);
        api.Workspaces.Count.ShouldBe(2);

        probe.Facts[Empty] = new WorkspaceFacts(true, null, "abc1234");
        await reporter.ReportAsync(["claude-bell", "claude-builder-1"], default);
        api.Workspaces.Count.ShouldBe(3);
        api.Workspaces[^1].ShouldBe(("claude-builder-1", new WorkspaceReport(true, null, "abc1234")));

        clock.Advance(WorkspaceReporter.Refresh);
        await reporter.ReportAsync(["claude-bell"], default);
        api.Workspaces.Count.ShouldBe(4);
    }

    [Fact]
    public async Task Existing_empty_repo_logs_info_with_fix_message()
    {
        var api = new FakeServerApi();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-27T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var probe = Probe();
        var log = new ActivityLog(clock);
        var reporter = new WorkspaceReporter(api, new FakeDeviceTokens(), Config(), probe, clock, log);

        await reporter.ReportAsync(["claude-builder-1"], default);

        var entries = log.Snapshot();
        entries.ShouldNotContain(e => e.Kind == Coordboard.Client.Hosting.LogKinds.Error);
        var info = entries.ShouldHaveSingleItem();
        info.Kind.ShouldBe(Coordboard.Client.Hosting.LogKinds.Info);
        info.Message.ShouldContain("make a first commit to let this agent merge");
    }

    [Fact]
    public async Task The_preflight_refuses_an_empty_folder_and_missing_commits_and_lets_a_ready_folder_through()
    {
        var api = new FakeServerApi { MergeCommitsResult = new MergeCommits("CB-64", ["7c198ad"]) };
        var probe = Probe();
        var preflight = new MergePreflight(api, new FakeDeviceTokens(), Config(), probe, new ActivityLog(new FakeTimeProvider()));

        (await preflight.CheckAsync("claude-builder-1", "CB-64", default))!.ShouldContain("is not a git repository with commits");
        (await preflight.CheckAsync("unknown-agent", null, default))!.ShouldContain("has no workspace folder set");

        var missing = await preflight.CheckAsync("claude-bell", "CB-64", default);
        missing!.ShouldContain("doesn't have 7c198ad, which merging CB-64 needs");
        api.MergeCommitCalls.ShouldContain(("claude-bell", "CB-64"));

        probe.Commits.Add("7c198ad");
        (await preflight.CheckAsync("claude-bell", "CB-64", default)).ShouldBeNull();
    }

    [Fact]
    public async Task A_stale_hash_in_an_old_hand_over_note_does_not_block_the_merge_when_the_card_commit_is_there()
    {
        // CB-425 (live, CB-316): the first hand-over named a guessed hash (3e6b2e1) that never existed; the rework named
        // the real one (91901e1). The board lists both, and the notes can't be edited.
        var api = new FakeServerApi { MergeCommitsResult = new MergeCommits("CB-316", ["91901e1", "3e6b2e1"]) };
        var probe = Probe();
        probe.Commits.Add("91901e1");
        var log = new ActivityLog(new FakeTimeProvider());
        var preflight = new MergePreflight(api, new FakeDeviceTokens(), Config(), probe, log);

        (await preflight.CheckAsync("claude-bell", "CB-316", default)).ShouldBeNull();
        log.Snapshot().ShouldContain(e => e.Message.Contains("3e6b2e1") && e.Message.Contains("CB-316"));

        // None of the listed commits there: the folder really lacks the builder's work.
        probe.Commits.Remove("91901e1");
        (await preflight.CheckAsync("claude-bell", "CB-316", default))!.ShouldContain("doesn't have 91901e1, 3e6b2e1, which merging CB-316 needs");
    }

    [Fact]
    public async Task The_proxy_answers_a_refused_merge_claim_itself_and_forwards_other_calls()
    {
        var api = new FakeServerApi { MergeCommitsResult = new MergeCommits("CB-64", ["7c198ad"]) };
        var calls = 0;
        var handler = new Handler(() =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{}}""", Encoding.UTF8, "application/json") };
        });
        var config = Config();
        var tokens = new LocalTokenRegistry();
        var log = new ActivityLog(new FakeTimeProvider());
        var proxy = new McpProxy(new HttpClient(handler), config, tokens, new FakeAgentTokens(), new LoopDetector(), log,
            new MergePreflight(api, new FakeDeviceTokens(), config, Probe(), log));
        var token = tokens.Issue(new AgentBinding("CB", "claude-builder-1", Guid.NewGuid(), Guid.NewGuid()));

        var refused = await Send(proxy, token, """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"merge_claim","arguments":{"card":"CB-64"}}}""");
        calls.ShouldBe(0);
        refused.ShouldContain("\"id\":7");
        refused.ShouldContain("\"isError\":true");
        refused.ShouldContain("merge_claim was not sent");

        await Send(proxy, token, """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"board_inbox","arguments":{}}}""");
        calls.ShouldBe(1);
    }

    [Fact]
    public void The_git_probe_tells_an_empty_repository_from_one_with_commits()
    {
        var empty = Directory.CreateTempSubdirectory("cb97-empty-").FullName;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", ["init", "-q", empty]) { UseShellExecute = false })!.WaitForExit();
            var probe = new GitWorkspaceProbe();
            probe.Probe(empty).Repo.ShouldBeFalse();
            probe.Probe(Path.Combine(empty, "missing")).Repo.ShouldBeFalse();

            // This test runs inside the coordboard repository, which has commits.
            var here = probe.Probe(AppContext.BaseDirectory);
            here.Repo.ShouldBeTrue();
            probe.HasCommit(AppContext.BaseDirectory, here.Head!).ShouldBeTrue();
            probe.HasCommit(AppContext.BaseDirectory, "0000000000000000000000000000000000000000").ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(empty, true);
        }
    }

    [Fact]
    public async Task The_trunk_check_reports_only_cards_whose_commits_are_all_on_main_and_only_once()
    {
        var api = new FakeServerApi();
        api.TrunkCandidates.Add(new TrunkCandidate("CB-97", ["8c470b7", "867fa27"]));
        api.TrunkCandidates.Add(new TrunkCandidate("CB-35", ["2cccc83", "abcdef1"]));
        var probe = Probe();
        foreach (var h in new[] { "8c470b7", "867fa27", "2cccc83", "abcdef1" }) probe.Commits.Add(h);
        probe.OnTrunk.UnionWith(["8c470b7", "867fa27", "2cccc83"]); // abcdef1 is on a branch, not on main
        var verifier = new TrunkVerifier(api, new FakeDeviceTokens(), Config(), probe, new ActivityLog(new FakeTimeProvider()));

        // claude-builder-1's empty folder is skipped; claude-bell's repository does the check.
        await verifier.VerifyAsync(["claude-builder-1", "claude-bell"], default);
        api.OnTrunk.Single().ShouldBe(("claude-bell", api.OnTrunk[0].Report));
        api.OnTrunk[0].Report.Card.ShouldBe("CB-97");
        api.OnTrunk[0].Report.Trunk.ShouldBe("main");
        api.OnTrunk[0].Report.Commits.ShouldBe(["8c470b7", "867fa27"]);

        await verifier.VerifyAsync(["claude-bell"], default);
        api.OnTrunk.Count.ShouldBe(1);

        // Once the branch commit lands on main, CB-35 is reported too.
        probe.OnTrunk.Add("abcdef1");
        await verifier.VerifyAsync(["claude-bell"], default);
        api.OnTrunk.Select(o => o.Report.Card).ShouldBe(["CB-97", "CB-35"]);
    }

    [Fact]
    public void The_git_probe_finds_the_trunk_and_tells_a_commit_on_it_from_one_on_a_branch()
    {
        var dir = Directory.CreateTempSubdirectory("cb99-repo-").FullName;
        string Git(params string[] args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-C", dir, "-c", "user.email=t@example.test", "-c", "user.name=t", "-c", "commit.gpgsign=false" }.Concat(args)) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return output.Trim();
        }

        try
        {
            Git("init", "-q", "-b", "main");
            Git("commit", "-q", "--allow-empty", "-m", "on main");
            var onMain = Git("rev-parse", "HEAD");
            Git("checkout", "-q", "-b", "feature");
            Git("commit", "-q", "--allow-empty", "-m", "on a branch");
            var onBranch = Git("rev-parse", "HEAD");

            var probe = new GitWorkspaceProbe();
            var trunk = probe.Trunk(dir)!.Value;
            (trunk.Branch, trunk.Ref, trunk.Head).ShouldBe(("main", "refs/heads/main", onMain));
            probe.IsOnTrunk(dir, onMain, trunk.Ref).ShouldBeTrue();
            probe.IsOnTrunk(dir, onBranch, trunk.Ref).ShouldBeFalse();
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond());
    }

    private static async Task<string> Send(McpProxy proxy, string token, string json)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/mcp";
        ctx.Request.QueryString = new QueryString("?project=CB");
        ctx.Request.ContentType = "application/json";
        ctx.Request.Headers.Authorization = $"Bearer {token}";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        ctx.Response.Body = new MemoryStream();
        await proxy.HandleAsync(ctx);
        return Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
    }
}
