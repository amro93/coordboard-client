using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3068: whatever fails after a supervised turn, the run ends: the agent isn't running, its slot is free and the board gets
/// one run report. Before, the agent stayed "running" with no program until the client was started again.
/// </summary>
public sealed class RunAlwaysEndsTests : IDisposable
{
    private const string Handle = "claude-web-1";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb-run-ends-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try
        {
            if (!Directory.Exists(_dir)) return;
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a temp folder that stays is no reason to fail
        }
    }

    [Fact]
    public async Task A_board_that_gives_no_answer_after_the_turn_does_not_keep_the_run_open()
    {
        using var h = Supervised(null);
        h.Api.RunStepFailure = to => to == "checking" ? new TaskCanceledException("no answer in 60 s") : null;

        var run = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        run.Result.ShouldBe(RunResults.Ok);
        ShouldHaveEnded(h, run);
        h.Host.Find(Handle)!.Card.ShouldNotBeNull(); // it stays at running; the next wake continues it
        h.Api.Runs.Count.ShouldBe(1);

        // The agent can work again.
        h.Api.RunStepFailure = null;
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1))).Result.ShouldBe(RunResults.Ok);
    }

    [Fact]
    public async Task A_work_folder_that_can_not_be_closed_does_not_keep_the_run_open()
    {
        var repo = Path.Combine(_dir, "repo");
        var root = Path.Combine(_dir, "worktrees");
        NewRepository(repo);
        using var h = Supervised(c =>
        {
            c.WorktreesRoot = root;
            c.Agents[Handle].WorkDir = repo;
        }, worktrees: true);
        // The agent says it is blocked: the client then notes that in the state file of the work folder.
        h.Api.CardRuns = _ => new CardRunDto("BIM-1", "doing", "active", 4, "checking", h.Config.Current.DeviceId!.Value.ToString(), 0, 3,
            new AgentReportDto("blocked", "needs a key", 4, DateTimeOffset.UtcNow));
        h.Api.RunStepFailure = to =>
        {
            if (to != "checking") return null;
            // A folder in the place of the file: writing it fails on every system.
            var state = Directory.GetFiles(Path.Combine(root, "state"), "*.json", SearchOption.AllDirectories).Single();
            File.Delete(state);
            Directory.CreateDirectory(state);
            return null;
        };

        var run = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        h.Api.Blocks.ShouldHaveSingleItem(); // the card was blocked before the folder failed
        h.Log.Snapshot(_ => true, 100).ShouldContain(e => e.Message.StartsWith("a step of the run failed", StringComparison.Ordinal));
        run.Result.ShouldBe(RunResults.Ok);  // the program's own end counts
        ShouldHaveEnded(h, run);
        h.Api.Runs.Count.ShouldBe(1);
    }

    /// <summary>
    /// CB-3178: the check right after the turn can't reach the board. The next wake checks the card again without a turn, and
    /// must look at the work itself: in the card's worktree, or in the agent's folder where there are no worktrees.
    /// </summary>
    [Theory]
    [InlineData(true, "docs/leak.md", "nudging")]
    [InlineData(false, "docs/leak.md", "nudging")]
    [InlineData(true, "src/a.txt", "verifying")]
    [InlineData(false, "src/a.txt", "verifying")]
    public async Task CB3178_a_card_checked_again_on_the_next_wake_goes_through_the_gates(bool worktrees, string changed, string expected)
    {
        var repo = Path.Combine(_dir, "repo");
        var root = Path.Combine(_dir, "worktrees");
        NewRepository(repo);
        if (!worktrees) Git(repo, "checkout", "-b", "agent/BIM-1");
        using var h = Supervised(c =>
        {
            c.WorktreesRoot = root;
            c.Agents[Handle].WorkDir = repo;
        }, worktrees);
        var device = h.Config.Current.DeviceId!.Value.ToString();
        var folder = worktrees ? Path.Combine(root, "wt", "BIM", "repo", "BIM-1-f4") : repo;
        const string Spec = """{"allowedPaths":["src/"],"forbiddenPaths":[],"verify":{},"acceptance":[]}""";
        var (step, claimed, fails) = ("running", true, true);
        h.Api.ClaimFactory = _ =>
        {
            var batch = FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), "BIM-1") with
            {
                CurrentCard = new CurrentCard("BIM-1", "Card", "In progress", null, 4, step, true, device),
                CardClaimed = claimed,
            };
            claimed = false;
            return batch;
        };
        h.Api.CardRuns = _ => step == "checking" && fails
            ? throw new ServerApiException(503, "board busy")
            : new CardRunDto("BIM-1", "doing", "active", 4, step, device, 0, 3, new AgentReportDto("done", "built", 4, DateTimeOffset.UtcNow), Spec);
        h.Api.RunStepFailure = to =>
        {
            if (to == "checking") // the turn is over: this is what the agent committed in it
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, changed))!);
                File.WriteAllText(Path.Combine(folder, changed), "work\n");
                Git(folder, "add", ".");
                Git(folder, "-c", "user.email=test@example.com", "-c", "user.name=Test User", "commit", "-m", "work");
            }

            step = to;
            return null;
        };
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        step.ShouldBe("checking"); // the first check could not run
        fails = false;

        (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.NothingNew);

        step.ShouldBe(expected);
        h.Runner.Started.Count.ShouldBe(1); // checked without a turn
        h.Api.Blocks.ShouldBeEmpty();
        var agent = h.Host.Find(Handle)!;
        if (expected == "nudging")
        {
            agent.NudgePrompt.ShouldNotBeNull().ShouldContain("docs/leak.md");
        }
        else if (worktrees)
        {
            Directory.Exists(folder).ShouldBeFalse(); // closed as after a first check, and its commits are in the repository
            Git(repo, "rev-parse", "--verify", "refs/heads/agent/BIM-1");
        }
    }

    private static HostHarness Supervised(Action<ClientConfig>? more, bool worktrees = false)
    {
        var h = new HostHarness(c =>
        {
            c.Agents[Handle] = new AgentLocalConfig { Supervised = true };
            more?.Invoke(c);
        }, worktrees: worktrees);
        h.AddAgent();
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), "BIM-1") with
        {
            CurrentCard = new CurrentCard("BIM-1", "Card", "In progress", null, 4, "running", true, h.Config.Current.DeviceId!.Value.ToString()),
            CardClaimed = true,
        };
        return h;
    }

    private static void ShouldHaveEnded(HostHarness h, RunRecord run)
    {
        run.EndedAt.ShouldNotBeNull();
        h.Host.Find(Handle)!.Running.ShouldBeFalse();
        h.Slots.Running().Values.Sum().ShouldBe(0);
    }

    private static void NewRepository(string dir)
    {
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(dir, "README.md"), "init\n");
        Git(dir, "add", ".");
        Git(dir, "-c", "user.email=test@example.com", "-c", "user.name=Test User", "commit", "-m", "initial");
    }

    private static void Git(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!;
        var error = git.StandardError.ReadToEnd();
        git.WaitForExit();
        git.ExitCode.ShouldBe(0, error);
    }
}
