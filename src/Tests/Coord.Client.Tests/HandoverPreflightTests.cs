using System.Diagnostics;
using System.Net;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1262 (retro action of CB-1171, decisions #94/#95): an agent's hand-over to code review goes through only when the
/// commits its note names are on GitHub (origin), so the review and the merge never wait on the builder's device.
/// </summary>
public sealed class HandoverPreflightTests
{
    private const string Repo = @"D:\Repos\coordboard-worktrees\claude-bell-cb1";
    private const string Pushed = "4a4d481c";
    private const string Unpushed = "ae9f7e6c";
    private const string Unknown = "0badc0de";
    /// <summary>CB-2640: a commit this folder has and origin has, which is not in the branch's history (a joint run's commit).</summary>
    private const string Joint = "c0ffee15";
    /// <summary>CB-2866: a commit of another work (another repository's or agent's) this folder has, which origin lacks and which is not in this branch's history.</summary>
    private const string Foreign = "beefcafe";

    private sealed class FakeProbe : IWorkspaceProbe
    {
        /// <summary>CB-2866: the folder's HEAD; by default the agent's own unpushed commit, so its history holds that commit.</summary>
        public string HeadHash { get; set; } = Unpushed;

        public WorkspaceFacts Probe(string dir) => new(dir == Repo, dir == Repo ? "https://example.test/coordboard.git" : null, dir == Repo ? HeadHash : null);

        /// <summary>CB-2866: the local branches (name to tip); the agent's own branch is at its unpushed commit by default.</summary>
        public Dictionary<string, string> Locals { get; } = new(StringComparer.Ordinal) { ["agent/claude-bell-cb1"] = Unpushed };

        /// <summary>CB-2866: the local branches whose tip has the commit in its history.</summary>
        public IEnumerable<string>? AgentBranchesContaining(string dir, string hash) =>
            Locals.Keys.Where(k => Contains(dir, k, hash) is true).ToList();

        public bool HasCommit(string dir, string hash) => hash is Pushed or Unpushed or Joint or Foreign;

        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;

        public string? Branch(string dir) => "agent/claude-bell-cb1";

        public bool? IsOnRemote(string dir, string hash) => hash switch
        {
            Pushed or Joint => true,
            Unpushed or Foreign => false,
            _ => null,
        };

        /// <summary>CB-1598: origin's branches and their tips (a missing key: origin has no such branch).</summary>
        public Dictionary<string, string> Remote { get; } = new(StringComparer.Ordinal) { ["agent/claude-bell-cb1"] = Pushed + "00000000" };

        public bool Reachable { get; set; } = true;

        public string? RemoteBranchTip(string dir, string branch) => !Reachable ? null : Remote.GetValueOrDefault(branch, "");

        /// <summary>
        /// A tip has itself and <see cref="Older"/> in its history; a local branch name stands for its tip; the unpushed
        /// commit's history holds the pushed one (the agent's branch is built on it). Joint and Foreign are not in it.
        /// </summary>
        public bool? Contains(string dir, string tip, string hash)
        {
            var at = Locals.GetValueOrDefault(tip, tip);
            return at.StartsWith(hash, StringComparison.OrdinalIgnoreCase)
                   || hash == Older
                   || hash == Pushed && at.StartsWith(Unpushed, StringComparison.OrdinalIgnoreCase);
        }
    }

    private const string Older = "5eedbeef";

    private static ConfigStore Config() => new(null, new ClientConfig
    {
        Server = "https://board.test",
        Project = "CB",
        Agents =
        {
            ["claude-bell"] = new AgentLocalConfig { WorkDir = Repo },
            ["kilo-dev"] = new AgentLocalConfig(),
        },
    });

    private static HandoverPreflight Preflight(FakeProbe? probe = null) => new(Config(), probe ?? new FakeProbe(), new ActivityLog(new FakeTimeProvider()));

    // ---- CB-1598: the branch the note names must be on origin ----

    [Fact]
    public void A_note_names_its_branches_but_not_another_repositorys_or_a_remote_tracking_ref()
    {
        HandoverPreflight.Branches("Hand-over: 4a4d481c on agent/kilo-xu-1-home. Also coordboard-client:agent/kilo-xu-1-CB-1567, " +
                                   "rebased onto origin/main; old branch (agent/claude-bell-cb1), refs/remotes/origin/agent/x")
            .ShouldBe(["agent/kilo-xu-1-home", "agent/claude-bell-cb1"]);
    }

    [Fact]
    public void The_agents_own_branch_missing_on_origin_refuses_the_hand_over_even_for_a_commit_this_folder_lacks()
    {
        // CB-1569/CB-1573: "commit c48ab804 on agent/kilo-xu-1-home"; origin had no agent/kilo-xu-1* branch.
        var refusal = Preflight().Check("claude-bell", "CB-1", $"Hand-over: {Unknown} on agent/claude-bell-home");

        refusal.ShouldNotBeNull();
        refusal.ShouldStartWith("CB-1: branch agent/claude-bell-home is not on GitHub (origin)");
        refusal.ShouldContain("git push origin agent/claude-bell-home");
        refusal.ShouldContain("git ls-remote origin agent/claude-bell-home");
        refusal.ShouldEndWith("task_update was not sent.");
    }

    [Fact]
    public void A_branch_on_origin_at_an_older_tip_than_the_named_commit_refuses_the_hand_over()
    {
        var probe = new FakeProbe();
        probe.Remote["agent/claude-bell-cb1"] = Older + "00000000";

        var refusal = Preflight(probe).Check("claude-bell", "CB-1", $"Hand-over: {Pushed} on agent/claude-bell-cb1");

        refusal.ShouldNotBeNull();
        refusal.ShouldContain($"branch agent/claude-bell-cb1 on GitHub (origin) is at {Older}, which does not have {Pushed}");
        refusal.ShouldContain("never force");
    }

    [Fact]
    public void A_named_tip_on_origin_passes_even_when_the_note_also_names_a_joint_run_commit()
    {
        // CB-2640 (CB-2342): the tip is the commit handed over; the joint run's commit is named too, and is not in the tip's history.
        var refusal = Preflight().Check("claude-bell", "CB-1", $"Hand-over: {Pushed} on agent/claude-bell-cb1; the joint run was {Joint}");

        refusal.ShouldBeNull();
    }

    [Fact]
    public void An_older_tip_still_refuses_when_the_note_also_names_a_joint_run_commit()
    {
        var probe = new FakeProbe();
        probe.Remote["agent/claude-bell-cb1"] = Older + "00000000";

        var refusal = Preflight(probe).Check("claude-bell", "CB-1", $"Hand-over: {Pushed} on agent/claude-bell-cb1; joint run {Joint}");

        refusal.ShouldNotBeNull();
        refusal.ShouldContain($"branch agent/claude-bell-cb1 on GitHub (origin) is at {Older}, which does not have {Pushed}");
        refusal.ShouldNotContain(Joint); // CB-2866: the joint run's commit is other work's, not named
    }

    [Fact]
    public void A_commit_named_without_a_branch_is_refused_when_the_folder_moved_on_to_another_branch()
    {
        // CB-2866: HEAD is another card's commit; the agent's own branch (agent/claude-bell-cb1) holds the unpushed one.
        var probe = new FakeProbe { HeadHash = Joint };

        var refusal = Preflight(probe).Check("claude-bell", "CB-1", $"Hand-over: {Unpushed}");

        refusal.ShouldNotBeNull();
        refusal.ShouldStartWith($"CB-1: commit {Unpushed} is not on GitHub (origin) yet");
    }

    [Theory]
    [InlineData("Hand-over: " + Pushed + " on agent/claude-bell-cb1")]                              // the pushed tip
    [InlineData("Hand-over: " + Older + " on agent/claude-bell-cb1 (older, in the tip's history)")]  // in the history
    [InlineData("Hand-over: " + Unknown + " on agent/kilo-dev-cb2 (another agent's branch)")]          // not this agent's
    [InlineData("Hand-over: " + Unknown + " on coordboard-client:agent/claude-bell-cb9")]             // another repository
    public void A_branch_the_check_cannot_fault_goes_through(string note) =>
        Preflight().Check("claude-bell", "CB-1", note).ShouldBeNull();

    [Fact]
    public void Origin_unreachable_lets_the_hand_over_through()
    {
        var probe = new FakeProbe { Reachable = false };

        Preflight(probe).Check("claude-bell", "CB-1", $"Hand-over: {Unknown} on agent/claude-bell-home").ShouldBeNull();
    }

    [Fact]
    public void A_note_names_hashes_but_never_counts_or_words()
    {
        HandoverPreflight.Hashes("Hand-over: ae9f7e6c on agent/claude-bell-cb1 (pushed), rebased onto bef6cd57; Coord.Tests 1829 passed, " +
                                 "Architecture 81/81, 2170 passed; full 4a4d481ca396b1f2bf5eb4e93d3bdc8fcf4979a2; facade, decade, 12345678")
            .ShouldBe(["ae9f7e6c", "bef6cd57", "4a4d481ca396b1f2bf5eb4e93d3bdc8fcf4979a2"]);
        HandoverPreflight.Hashes("no code, Coord.Tests 1777 passed").ShouldBeEmpty();
    }

    [Fact]
    public void A_commit_that_is_not_on_origin_refuses_the_hand_over_and_says_how_to_push()
    {
        var refusal = Preflight().Check("claude-bell", "CB-1", $"Hand-over: {Pushed} and {Unpushed} on agent/claude-bell-cb1");

        refusal.ShouldNotBeNull();
        refusal.ShouldStartWith($"CB-1: commit {Unpushed} is not on GitHub (origin) yet");
        refusal.ShouldNotContain(Pushed);
        refusal.ShouldContain("git push origin agent/claude-bell-cb1");
        refusal.ShouldContain("never force");
        refusal.ShouldEndWith("task_update was not sent.");
    }

    [Fact]
    public void A_refusal_names_only_the_agents_own_unpushed_commits_not_a_commit_of_other_work()
    {
        // CB-2866: the own commit is refused and named alone; the foreign commit this folder has (not in the branch's history) is not.
        var refusal = Preflight().Check("claude-bell", "CB-1", $"Hand-over: {Unpushed} on agent/claude-bell-cb1; the other repository's commit {Foreign}");

        refusal.ShouldNotBeNull();
        refusal.ShouldStartWith($"CB-1: commit {Unpushed} is not on GitHub (origin) yet");
        refusal.ShouldNotContain(Foreign);
    }

    [Fact]
    public void A_commit_of_other_work_that_origin_lacks_never_refuses_when_the_branch_tip_is_on_origin()
    {
        // CB-2866: a commit this folder has that origin lacks, named with the pushed tip of the agent's own branch, lets it through.
        Preflight().Check("claude-bell", "CB-1", $"Hand-over: {Pushed} on agent/claude-bell-cb1; joint run {Foreign}").ShouldBeNull();
    }

    [Theory]
    [InlineData("claude-bell", "Hand-over: " + Pushed + " on agent/claude-bell-cb1")]        // on origin
    [InlineData("claude-bell", "Hand-over: " + Unknown + " (another device's commit)")]    // can't tell: let the board decide
    [InlineData("claude-bell", "no code; docs only")]                                      // no hash
    [InlineData("claude-bell", null)]
    [InlineData("kilo-dev", "Hand-over: " + Unpushed)]                                     // no work folder on this device
    [InlineData("someone-else", "Hand-over: " + Unpushed)]                                 // not an agent of this device
    public void What_the_client_cannot_show_to_be_unpushed_goes_through(string handle, string? note) =>
        Preflight().Check(handle, "CB-1", note).ShouldBeNull();

    [Fact]
    public async Task The_proxy_answers_an_unpushed_hand_over_itself_and_forwards_the_rest()
    {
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
            handover: new HandoverPreflight(config, new FakeProbe(), log));
        var token = tokens.Issue(new AgentBinding("CB", "claude-bell", Guid.NewGuid(), Guid.NewGuid()));

        string Update(int id, string status, string hash) =>
            System.Text.Json.JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                method = "tools/call",
                @params = new { name = "task_update", arguments = new { key = "CB-1", status, note = "Hand-over: " + hash, release_note = "x" } },
            });

        var refused = await Send(proxy, token, Update(7, "code_review", Unpushed));
        calls.ShouldBe(0);
        refused.ShouldContain("\"id\":7");
        refused.ShouldContain("\"isError\":true");
        refused.ShouldContain("task_update was not sent");

        await Send(proxy, token, Update(8, "code_review", Pushed));     // pushed: the board decides
        calls.ShouldBe(1);
        await Send(proxy, token, Update(9, "todo", Unpushed));          // not a hand-over
        calls.ShouldBe(2);
    }

    [Fact]
    public void The_git_probe_sees_a_commit_on_origin_only_once_it_is_pushed()
    {
        var root = Directory.CreateTempSubdirectory("cb1262-").FullName;
        try
        {
            var origin = Path.Combine(root, "origin.git");
            var work = Path.Combine(root, "work");
            Git(root, "init", "-q", "--bare", origin);
            Git(root, "clone", "-q", origin, work);
            Git(work, "config", "user.email", "t@example.test");
            Git(work, "config", "user.name", "t");
            Git(work, "checkout", "-q", "-b", "agent/claude-bell-cb1");
            File.WriteAllText(Path.Combine(work, "a.txt"), "a");
            Git(work, "add", "a.txt");
            Git(work, "commit", "-q", "-m", "CB-1: first");
            var first = Git(work, "rev-parse", "HEAD");
            File.WriteAllText(Path.Combine(work, "b.txt"), "b");
            Git(work, "add", "b.txt");
            Git(work, "commit", "-q", "-m", "CB-1: second");
            var second = Git(work, "rev-parse", "HEAD");
            var probe = new GitWorkspaceProbe();

            probe.IsOnRemote(work, second).ShouldBe(false);             // only on this device
            Git(work, "push", "-q", "origin", "agent/claude-bell-cb1");
            probe.IsOnRemote(work, second).ShouldBe(true);              // the branch tip
            probe.IsOnRemote(work, first[..8]).ShouldBe(true);          // in the branch's history, by its short hash
            probe.IsOnRemote(work, "0badc0de0badc0de").ShouldBeNull(); // not in this folder: can't tell
            // CB-1598: the branch's tip on origin, read live; a branch origin lacks is "".
            probe.RemoteBranchTip(work, "agent/claude-bell-cb1").ShouldBe(second);
            probe.RemoteBranchTip(work, "agent/claude-bell-never-pushed").ShouldBe("");
            probe.Contains(work, second, first).ShouldBe(true);
            probe.Contains(work, first, second).ShouldBe(false);
            probe.Contains(work, second, "0badc0de0badc0de").ShouldBeNull();

            // CB-1262 review: origin has hundreds of branches (686 on the day); the check costs a fixed few git calls, not one
            // or two per branch. 300 branches on origin, then an unpushed commit and an earlier pushed one.
            Git(work, "update-ref", "--stdin", Enumerable.Range(0, 300).Select(i => $"create refs/heads/many-{i:000} {first}").ToArray());
            Git(work, "push", "-q", "origin", "refs/heads/many-*:refs/heads/many-*");
            File.WriteAllText(Path.Combine(work, "c.txt"), "c");
            Git(work, "add", "c.txt");
            Git(work, "commit", "-q", "-m", "CB-1: third, not pushed");
            var third = Git(work, "rev-parse", "HEAD");
            // CB-1762 (CB-1749): the budget is counted in this machine's own git calls, timed here, not in seconds: a loaded
            // machine slows the probe and the yardstick alike. A call per branch would be about 300 x 2 = 600 calls.
            var yardstick = Stopwatch.StartNew();
            for (var i = 0; i < 3; i++) Git(work, "rev-parse", "--verify", "HEAD");
            var oneCall = yardstick.Elapsed / 3;
            var clock = Stopwatch.StartNew();
            probe.IsOnRemote(work, third).ShouldBe(false);
            probe.IsOnRemote(work, first).ShouldBe(true);
            clock.Elapsed.ShouldBeLessThan(oneCall * 60 + TimeSpan.FromSeconds(1));
            Git(work, "remote", "remove", "origin");
            probe.IsOnRemote(work, second).ShouldBeNull();              // no origin: can't tell
            probe.RemoteBranchTip(work, "agent/claude-bell-cb1").ShouldBeNull(); // no origin: can't tell
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void The_git_refusal_names_only_the_own_unpushed_commit_and_goes_through_once_it_is_pushed()
    {
        // CB-2866 (point 3): a real repository with its own origin. The agent's own commit is unpushed; another local branch
        // holds a commit of other work that origin lacks, and it is not named. Once the own branch is pushed, the hand-over goes through.
        var root = Directory.CreateTempSubdirectory("cb2866-").FullName;
        try
        {
            var origin = Path.Combine(root, "origin.git");
            var work = Path.Combine(root, "work");
            Git(root, "init", "-q", "--bare", origin);
            Git(root, "clone", "-q", origin, work);
            Git(work, "config", "user.email", "t@example.test");
            Git(work, "config", "user.name", "t");
            Git(work, "checkout", "-q", "-b", "agent/claude-bell-cb1");
            CommitFile(work, "a.txt", "CB-1: first");
            Git(work, "push", "-q", "origin", "agent/claude-bell-cb1");
            var own = CommitFile(work, "b.txt", "CB-1: own, not pushed");
            Git(work, "checkout", "-q", "-b", "joint-work", "HEAD~1");
            var other = CommitFile(work, "c.txt", "CB-3: other work, not pushed");
            Git(work, "checkout", "-q", "agent/claude-bell-cb1");
            var preflight = new HandoverPreflight(ConfigFor(work), new GitWorkspaceProbe(), new ActivityLog(new FakeTimeProvider()));

            var refusal = preflight.Check("claude-bell", "CB-1", $"Hand-over: {own} and {other} on agent/claude-bell-cb1");

            refusal.ShouldNotBeNull();
            refusal.ShouldStartWith($"CB-1: commit {own} is not on GitHub (origin) yet");
            refusal.ShouldNotContain(other);

            Git(work, "push", "-q", "origin", "agent/claude-bell-cb1");
            preflight.Check("claude-bell", "CB-1", $"Hand-over: {own} on agent/claude-bell-cb1").ShouldBeNull();
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void A_check_with_many_own_branches_asks_git_a_fixed_number_of_times()
    {
        // CB-2866 (review): a commit of other work is asked of every agent branch; one call per branch took minutes on a
        // real board repository. With 300 own branches the whole check stays within the budget of a few git calls.
        var root = Directory.CreateTempSubdirectory("cb2866-many-").FullName;
        try
        {
            var origin = Path.Combine(root, "origin.git");
            var work = Path.Combine(root, "work");
            Git(root, "init", "-q", "--bare", origin);
            Git(root, "clone", "-q", origin, work);
            Git(work, "config", "user.email", "t@example.test");
            Git(work, "config", "user.name", "t");
            Git(work, "checkout", "-q", "-b", "agent/claude-bell-cb1");
            CommitFile(work, "a.txt", "CB-1: first");
            Git(work, "push", "-q", "origin", "agent/claude-bell-cb1");
            var first = Git(work, "rev-parse", "HEAD");
            var own = CommitFile(work, "b.txt", "CB-1: own, not pushed");
            Git(work, "checkout", "-q", "-b", "joint-work", first);
            var other = CommitFile(work, "c.txt", "CB-3: other work, not pushed");
            Git(work, "checkout", "-q", "agent/claude-bell-cb1");
            Git(work, "update-ref", "--stdin", Enumerable.Range(0, 300).Select(i => $"create refs/heads/agent/claude-bell-many-{i:000} {first}").ToArray());
            var preflight = new HandoverPreflight(ConfigFor(work), new GitWorkspaceProbe(), new ActivityLog(new FakeTimeProvider()));

            var yardstick = Stopwatch.StartNew();
            for (var i = 0; i < 3; i++) Git(work, "rev-parse", "--verify", "HEAD");
            var oneCall = yardstick.Elapsed / 3;
            var clock = Stopwatch.StartNew();
            var refusal = preflight.Check("claude-bell", "CB-1", $"Hand-over: {own} and {other} on agent/claude-bell-cb1");
            clock.Elapsed.ShouldBeLessThan(oneCall * 60 + TimeSpan.FromSeconds(1));

            refusal.ShouldNotBeNull();
            refusal.ShouldStartWith($"CB-1: commit {own} is not on GitHub (origin) yet");
            refusal.ShouldNotContain(other);
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }

    private static ConfigStore ConfigFor(string dir) => new(null, new ClientConfig
    {
        Server = "https://board.test",
        Project = "CB",
        Agents = { ["claude-bell"] = new AgentLocalConfig { WorkDir = dir } },
    });

    /// <summary>Writes a file, commits it and returns the new HEAD.</summary>
    private static string CommitFile(string dir, string file, string message)
    {
        File.WriteAllText(Path.Combine(dir, file), file);
        Git(dir, "add", file);
        Git(dir, "commit", "-q", "-m", message);
        return Git(dir, "rev-parse", "HEAD");
    }

    private static string Git(string dir, params string[] args) => Git(dir, args, stdin: null);

    /// <summary>git with <paramref name="stdin"/> lines on its input (update-ref --stdin).</summary>
    private static string Git(string dir, string command, string flag, string[] stdin) => Git(dir, [command, flag], stdin);

    private static string Git(string dir, string[] args, string[]? stdin)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin is not null, UseShellExecute = false, WorkingDirectory = dir };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        if (stdin is not null)
        {
            foreach (var line in stdin) p.StandardInput.Write(line + "\n"); // LF: git reads a CR as part of the line
            p.StandardInput.Close();
        }
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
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
