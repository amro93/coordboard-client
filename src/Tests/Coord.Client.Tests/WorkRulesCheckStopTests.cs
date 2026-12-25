using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>CB-2493 (review by claude-cloud-1): a check that waits for its turn, and a check that is stopped.</summary>
public sealed class WorkRulesCheckStopTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb2493s").FullName;
    private readonly HostHarness _h;
    private readonly SlowApp _app = new();
    private readonly WorkRulesService _service;

    public WorkRulesCheckStopTests()
    {
        _h = new HostHarness(c =>
        {
            foreach (var a in new[] { "claude-a", "claude-b" }) c.Agents[a] = new AgentLocalConfig { WorkDir = Path.Combine(_root, a), App = "claude-code" };
            c.WorkRulesFingerprint = WorkRules.Fingerprint([]); // the yes, given before
        }, claudeHome: Path.Combine(_root, "no-home"));
        foreach (var a in new[] { "claude-a", "claude-b" })
        {
            var dir = Path.Combine(_root, a);
            Git(_root, "init", "-q", "-b", "main", dir);
            File.WriteAllText(Path.Combine(dir, "package-lock.json"), "{}");
            Git(dir, "add", "-A");
            Git(dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-qm", "x");
            _h.AddAgent(a, app: "claude-code");
        }

        _service = new(_h.Host, _h.Config, new GitCli(TimeSpan.FromSeconds(60)), _app, new AdapterFactory(_h.Config), _h.Log, _h.Clock, claudeHome: Path.Combine(_root, "no-home"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_that_waited_its_turn_writes_nothing_without_the_yes_to_the_list_of_now(bool anotherList)
    {
        var first = Task.Run(() => _service.CheckAsync("claude-a", CancellationToken.None));
        await Until(() => _app.Started.Count == 1);
        var second = Task.Run(() => _service.CheckAsync("claude-b", CancellationToken.None));
        await Until(() => _service.Readiness("claude-b").Items.Any(i => i.Reason == "being checked now"));
        if (anotherList) _h.Config.Update(c => c.WorkRulesFingerprint = "another list");
        else _service.Revoke("PO").Status.ShouldBe("done");

        _app.Started[0].ExitWith(0);
        await Until(() => second.IsCompleted || _app.Started.Count == 2);
        if (_app.Started.Count == 2) _app.Started[1].ExitWith(0);
        await first;

        (await second).Status.ShouldBe("refused");
        File.Exists(Path.Combine(_root, "claude-b", ".claude", "settings.local.json")).ShouldBeFalse();
        _app.Started.Count.ShouldBe(1, "no run without the yes");
    }

    [Theory]
    [InlineData("the client stops")]
    [InlineData("the device is revoked")]
    [InlineData("a person's stop")]
    [InlineData("the agent left this computer")]
    public async Task What_stops_an_agent_ends_its_check_and_puts_the_folder_back(string how)
    {
        var folder = Path.Combine(_root, "claude-a");
        _h.Config.Update(c => c.Agents["claude-a"].FirstCheckDue = true);
        var check = Task.Run(() => _service.CheckAsync("claude-a", CancellationToken.None));
        await Until(() => _app.Started.Count == 1);
        Git(folder, "branch", "--show-current").ShouldStartWith("agent/claude-a-check-");

        switch (how)
        {
            case "the client stops": await _h.Host.ShutdownAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken); break;
            case "the device is revoked": _h.Host.StopAll("device revoked"); break;
            case "a person's stop": _h.Host.StopAgent("claude-a", kill: false).ShouldBeTrue(); break;
            default: _h.Host.SyncAgents([]); break;
        }

        await Until(() => check.IsCompleted);
        (await check).ShouldBe(new BoardCommandOutcome("failed", "the check was stopped"));
        _app.Started[0].Killed.ShouldBeTrue();
        Git(folder, "branch", "--show-current").Trim().ShouldBe("main");
        Git(folder, "branch", "--list", "*-check-*").Trim().ShouldBeEmpty();
        _h.Config.Current.Agents["claude-a"].FirstCheckDue.ShouldBeTrue("nothing was proved");
        if (how == "the client stops") return;
        if (how == "the agent left this computer") _h.AddAgent("claude-a", app: "claude-code");
        using var again = new CancellationTokenSource();
        _h.Host.TryBeginCheck("claude-a", again).ShouldBeNull("the agent and its run slot are free again");
        _h.Host.EndCheck("claude-a");
    }

    [Fact]
    public async Task A_stop_ends_an_installation_too()
    {
        _h.Config.Update(c => (c.WorkRulesFingerprint, c.WorkRulesCommands) = (WorkRules.Fingerprint(["npm ci"]), ["npm ci"]));
        var install = Task.Run(() => _service.InstallPackagesAsync("claude-a", CancellationToken.None));
        await Until(() => _app.Started.Count == 1);

        _h.Host.StopAgent("claude-a", kill: false).ShouldBeTrue();

        await Until(() => install.IsCompleted);
        (await install).Detail.ShouldStartWith("the installation was stopped before its end");
        _app.Started[0].Killed.ShouldBeTrue();
    }

    private static async Task Until(Func<bool> done)
    {
        var w = Stopwatch.StartNew();
        while (!done())
        {
            w.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private static string Git(string dir, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo("git", ["-C", dir, .. args]) { RedirectStandardOutput = true, UseShellExecute = false })!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0);
        return output;
    }

    public void Dispose()
    {
        _service.Dispose();
        _h.Dispose();
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>An app that runs until something ends it.</summary>
    private sealed class SlowApp : IProcessRunner
    {
        private readonly List<FakeProcess> _started = [];

        public IReadOnlyList<FakeProcess> Started
        {
            get
            {
                lock (_started) return [.. _started];
            }
        }

        public IAgentProcess Start(ProcessSpec spec)
        {
            var p = new FakeProcess(spec);
            lock (_started) _started.Add(p);
            return p;
        }
    }
}
