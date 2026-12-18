using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

public sealed class WorktreeManagerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "cb-wt-test-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
                catch { /* best effort */ }
            }
        }
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(50);
            }
        }
    }

    private sealed class FakeDiskProbe(double? used) : IDiskSpaceProbe
    {
        public double? UsedPercent(string path) => used;
    }

    private (WorktreeManager Manager, FakeTimeProvider Clock, ConfigStore Config, string OriginRepo, string BaseCommit) Setup(double? diskPct = 25.0, IReadOnlyDictionary<string, string>? gitEnv = null)
    {
        var origin = Path.Combine(_tempDir, "origin-repo");
        var wtRoot = Path.Combine(_tempDir, "wt-root");
        Directory.CreateDirectory(origin);
        Git(origin, "init", "-b", "main");
        Git(origin, "config", "user.email", "test@example.com");
        Git(origin, "config", "user.name", "Test User");
        File.WriteAllText(Path.Combine(origin, "README.md"), "init\n");
        Git(origin, "add", ".");
        Git(origin, "commit", "-m", "initial");
        var baseCommit = Git(origin, "rev-parse", "HEAD");

        var cfgPath = Path.Combine(_tempDir, "client.json");
        var cfgStore = new ConfigStore(cfgPath);
        cfgStore.Update(c =>
        {
            c.Tenant = "acme";
            c.Project = "CB";
            c.WorktreesRoot = wtRoot;
        });
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var log = new ActivityLog(clock);
        var mgr = new WorktreeManager(cfgStore, clock, log, new FakeDiskProbe(diskPct), gitEnv: gitEnv);
        return (mgr, clock, cfgStore, origin, baseCommit);
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(dir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    [Fact]
    public async Task Three_supervised_cards_on_one_repo_run_in_three_worktrees_at_once()
    {
        var (mgr, _, _, origin, baseCommit) = Setup();

        var specs = new[]
        {
            new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-101", 1, baseCommit),
            new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-102", 1, baseCommit),
            new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-103", 1, baseCommit),
        };

        var paths = await Task.WhenAll(specs.Select(s => mgr.EnsureAsync(s)));
        paths.Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(3);

        for (int i = 0; i < specs.Length; i++)
        {
            var wt = paths[i];
            Directory.Exists(wt).ShouldBeTrue();
            wt.ShouldContain(Path.Combine("wt", "CB", "coordboard", $"{specs[i].CardKey}-f1"));
            Git(wt, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe($"agent/{specs[i].CardKey}");
            Git(wt, "rev-parse", "HEAD").ShouldBe(baseCommit);
        }
    }

    [Fact]
    public async Task Reclaimed_card_with_next_fence_reuses_its_branch_and_removes_old_worktree()
    {
        var (mgr, _, _, origin, baseCommit) = Setup();
        var s1 = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-201", 1, baseCommit);
        var wt1 = await mgr.EnsureAsync(s1);
        File.WriteAllText(Path.Combine(wt1, "work.txt"), "fence 1 work\n");
        Git(wt1, "config", "user.email", "test@example.com");
        Git(wt1, "config", "user.name", "Test User");
        Git(wt1, "add", "work.txt");
        Git(wt1, "commit", "-m", "CB-201: wip from fence 1");
        var commit1 = Git(wt1, "rev-parse", "HEAD");

        var s2 = s1 with { Fence = 2 };
        var wt2 = await mgr.EnsureAsync(s2);

        Directory.Exists(wt1).ShouldBeFalse();
        Directory.Exists(wt2).ShouldBeTrue();
        Git(wt2, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe("agent/CB-201");
        Git(wt2, "rev-parse", "HEAD").ShouldBe(commit1);
        File.ReadAllText(Path.Combine(wt2, "work.txt")).ShouldContain("fence 1 work");
    }

    [Fact]
    public async Task Removing_a_worktree_unlinks_a_junction_and_never_empties_its_target()
    {
        // CB-506 (integrator fix): git worktree remove --force follows a junction and deletes the target's files.
        if (!OperatingSystem.IsWindows()) return;
        var (mgr, _, _, origin, baseCommit) = Setup();
        var shared = Path.Combine(_tempDir, "shared-node-modules");
        Directory.CreateDirectory(Path.Combine(shared, "react"));
        File.WriteAllText(Path.Combine(shared, "react", "index.js"), "keep me\n");

        var s1 = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-251", 1, baseCommit);
        var wt1 = await mgr.EnsureAsync(s1);
        var link = Path.Combine(wt1, "node_modules");
        var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, shared }) psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi)!)
        {
            await p.WaitForExitAsync();
            p.ExitCode.ShouldBe(0);
        }
        File.Exists(Path.Combine(link, "react", "index.js")).ShouldBeTrue();

        // The reclaim at the next fence removes the old worktree.
        var wt2 = await mgr.EnsureAsync(s1 with { Fence = 2 });

        Directory.Exists(wt1).ShouldBeFalse();
        Directory.Exists(wt2).ShouldBeTrue();
        File.ReadAllText(Path.Combine(shared, "react", "index.js")).ShouldBe("keep me\n");
    }

    [Fact]
    public async Task Janitor_removes_orphan_older_than_6h_and_alerts_over_80_percent_disk()
    {
        var (mgr, clock, _, origin, baseCommit) = Setup(diskPct: 85.5);
        var live = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-301", 1, baseCommit);
        var orphan = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-302", 1, baseCommit);
        var wtLive = await mgr.EnsureAsync(live);
        var wtOrphan = await mgr.EnsureAsync(orphan);

        // Advance 7 hours (> 6 h orphan threshold)
        clock.Advance(TimeSpan.FromHours(7));

        var report = await mgr.RunJanitorAsync([new ActiveLeaseKey("CB", "coordboard", "CB-301", 1)]);
        report.RemovedWorktrees.ShouldBe(1);
        report.DiskAlert.ShouldBeTrue();
        report.DiskUsedPercent.ShouldBe(85.5);

        Directory.Exists(wtLive).ShouldBeTrue();
        Directory.Exists(wtOrphan).ShouldBeFalse();
    }

    [Fact]
    public async Task Lifecycle_by_outcome_handles_done_blocked_72h_and_failed_14d()
    {
        var (mgr, clock, _, origin, baseCommit) = Setup();

        var doneSpec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-401", 1, baseCommit);
        var blockedSpec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-402", 1, baseCommit);
        var failedSpec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-403", 1, baseCommit);
        var cancelledSpec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-404", 1, baseCommit);

        var wtDone = await mgr.EnsureAsync(doneSpec);
        var wtBlocked = await mgr.EnsureAsync(blockedSpec);
        var wtFailed = await mgr.EnsureAsync(failedSpec);
        var wtCancelled = await mgr.EnsureAsync(cancelledSpec);

        await mgr.CompleteAsync(doneSpec, WorktreeOutcome.Done);
        await mgr.CompleteAsync(blockedSpec, WorktreeOutcome.Blocked);
        await mgr.CompleteAsync(failedSpec, WorktreeOutcome.Failed);
        await mgr.CompleteAsync(cancelledSpec, WorktreeOutcome.Cancelled);

        Directory.Exists(wtDone).ShouldBeFalse();
        Directory.Exists(wtBlocked).ShouldBeTrue(); // kept for 72h
        Directory.Exists(wtFailed).ShouldBeFalse();
        Directory.Exists(wtCancelled).ShouldBeFalse();

        // After 10 hours: blocked worktree is STILL kept (< 72h)
        clock.Advance(TimeSpan.FromHours(10));
        var r1 = await mgr.RunJanitorAsync();
        r1.RemovedWorktrees.ShouldBe(0);
        Directory.Exists(wtBlocked).ShouldBeTrue();

        // After 73 hours total: blocked worktree is removed; failed/cancelled branches still kept (< 14 days)
        clock.Advance(TimeSpan.FromHours(63));
        var r2 = await mgr.RunJanitorAsync();
        r2.RemovedWorktrees.ShouldBe(1);
        r2.PrunedBranches.ShouldBe(0);
        Directory.Exists(wtBlocked).ShouldBeFalse();

        // After 15 days total: failed & cancelled branches are pruned
        clock.Advance(TimeSpan.FromDays(12));
        var r3 = await mgr.RunJanitorAsync();
        r3.PrunedBranches.ShouldBe(2);
    }

    [Fact]
    public async Task SyncBranchToSource_brings_committed_hash_into_source_repo_for_handover()
    {
        var (mgr, _, _, origin, baseCommit) = Setup();
        var spec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-501", 1, baseCommit, SourceRepoDir: origin);
        var wt = await mgr.EnsureAsync(spec);
        File.WriteAllText(Path.Combine(wt, "feature.txt"), "hello\n");
        Git(wt, "config", "user.email", "test@example.com");
        Git(wt, "config", "user.name", "Test User");
        Git(wt, "add", "feature.txt");
        Git(wt, "commit", "-m", "CB-501: implement feature");
        var hash = Git(wt, "rev-parse", "HEAD");

        (await mgr.SyncBranchToSourceAsync(spec)).ShouldBeTrue();
        Git(origin, "cat-file", "-e", hash + "^{commit}");
        Git(origin, "rev-parse", "refs/heads/agent/CB-501").ShouldBe(hash);
    }

    [Fact]
    public async Task Janitor_commits_uncommitted_changes_before_removing_orphan_worktree()
    {
        var (mgr, clock, _, origin, baseCommit) = Setup();
        var spec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-502", 1, baseCommit, SourceRepoDir: origin);
        var wt = await mgr.EnsureAsync(spec);
        Git(wt, "config", "user.email", "test@example.com");
        Git(wt, "config", "user.name", "Test User");
        File.WriteAllText(Path.Combine(wt, "wip.txt"), "unsaved work\n");

        clock.Advance(TimeSpan.FromHours(7));
        var report = await mgr.RunJanitorAsync();
        report.RemovedWorktrees.ShouldBe(1);
        Directory.Exists(wt).ShouldBeFalse();

        // Uncommitted file was saved as a WIP commit on agent/CB-502 and synced back to origin
        var branchTip = Git(origin, "rev-parse", "refs/heads/agent/CB-502");
        branchTip.ShouldNotBe(baseCommit);
        Git(origin, "show", $"{branchTip}:wip.txt").ShouldContain("unsaved work");
    }

    [Fact]
    public async Task CompleteAsync_cancelled_commits_uncommitted_changes_and_syncs_to_source_repo()
    {
        var (mgr, _, _, origin, baseCommit) = Setup();
        var spec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-503", 1, baseCommit, SourceRepoDir: origin);
        var wt = await mgr.EnsureAsync(spec);
        Git(wt, "config", "user.email", "test@example.com");
        Git(wt, "config", "user.name", "Test User");
        File.WriteAllText(Path.Combine(wt, "partial.txt"), "mid-edit work\n");

        await mgr.CompleteAsync(spec, WorktreeOutcome.Cancelled);
        Directory.Exists(wt).ShouldBeFalse();

        var branchTip = Git(origin, "rev-parse", "refs/heads/agent/CB-503");
        branchTip.ShouldNotBe(baseCommit);
        Git(origin, "show", $"{branchTip}:partial.txt").ShouldContain("mid-edit work");
    }

    [Fact]
    public void Bare_mirror_is_shared_within_tenant_and_isolated_across_tenants()
    {
        var (mgr, _, _, origin, _) = Setup();
        var mTenantAProj1 = mgr.MirrorPath("tenant-a", "coordboard", origin);
        var mTenantAProj2 = mgr.MirrorPath("tenant-a", "coordboard", origin);
        var mTenantBProj1 = mgr.MirrorPath("tenant-b", "coordboard", origin);

        mTenantAProj1.ShouldBe(mTenantAProj2);
        mTenantAProj1.ShouldNotBe(mTenantBProj1);
    }

    [Fact]
    public async Task Safe_bareRepository_explicit_does_not_stop_ensure_sync_complete_or_the_janitor()
    {
        // CB-623: with safe.bareRepository=explicit git refuses to discover the bare mirror implicitly.
        var env = new Dictionary<string, string>
        {
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "safe.bareRepository",
            ["GIT_CONFIG_VALUE_0"] = "explicit",
        };
        var (mgr, _, _, origin, baseCommit) = Setup(gitEnv: env);
        var spec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-623", 1, BaseCommit: baseCommit, SourceRepoDir: origin);

        var wt = await mgr.EnsureAsync(spec);
        Directory.Exists(wt).ShouldBeTrue();
        Git(wt, "config", "user.email", "test@example.com");
        Git(wt, "config", "user.name", "Test User");
        File.WriteAllText(Path.Combine(wt, "fenced.txt"), "explicit mirror\n");
        Git(wt, "add", "fenced.txt");
        Git(wt, "commit", "-m", "CB-623: explicit mirror");
        var tip = Git(wt, "rev-parse", "HEAD");

        (await mgr.SyncBranchToSourceAsync(spec)).ShouldBeTrue();
        Git(origin, "rev-parse", "refs/heads/agent/CB-623").ShouldBe(tip);

        await mgr.CompleteAsync(spec, WorktreeOutcome.Done);
        Directory.Exists(wt).ShouldBeFalse();

        var report = await mgr.RunJanitorAsync();
        report.DiskAlert.ShouldBeFalse();
    }
}
