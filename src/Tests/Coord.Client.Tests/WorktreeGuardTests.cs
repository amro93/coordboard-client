using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

public sealed class WorktreeGuardTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "cb-wtg-test-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (!Directory.Exists(_tempDir)) return;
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
        for (int i = 0; i < 3; i++)
        {
            try { Directory.Delete(_tempDir, recursive: true); return; }
            catch { Thread.Sleep(50); }
        }
    }

    private (WorktreeManager Manager, string Origin, string BaseCommit, string Root) Setup()
    {
        var origin = Path.Combine(_tempDir, "origin-repo");
        var wtRoot = Path.Combine(_tempDir, "wt-root");
        Directory.CreateDirectory(origin);
        RunGit(origin, null, "init", "-b", "main");
        RunGit(origin, null, "config", "user.email", "test@example.com");
        RunGit(origin, null, "config", "user.name", "Test User");
        File.WriteAllText(Path.Combine(origin, "README.md"), "init\n");
        RunGit(origin, null, "add", ".");
        RunGit(origin, null, "commit", "-m", "initial");
        var (code, head, _) = RunGit(origin, null, "rev-parse", "HEAD");
        code.ShouldBe(0);

        var cfgStore = new ConfigStore(Path.Combine(_tempDir, "client.json"));
        cfgStore.Update(c => { c.Tenant = "acme"; c.Project = "CB"; c.WorktreesRoot = wtRoot; });
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var mgr = new WorktreeManager(cfgStore, clock, new ActivityLog(clock));
        return (mgr, origin, head, wtRoot);
    }

    private static (int Code, string Out, string Err) RunGit(string dir, Dictionary<string, string>? env, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(dir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null)
        {
            foreach (var (k, v) in env) psi.Environment[k] = v;
        }
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd().Trim();
        var stderr = p.StandardError.ReadToEnd().Trim();
        p.WaitForExit();
        return (p.ExitCode, stdout, stderr);
    }

    [Fact]
    public async Task Git_push_from_a_worktree_fails()
    {
        var (mgr, origin, baseCommit, _) = Setup();
        var spec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-601", 1, baseCommit);
        var wt = await mgr.EnsureAsync(spec);

        var (code, _, err) = RunGit(wt, null, "push", "origin", "agent/CB-601");
        code.ShouldNotBe(0);
        err.ShouldContain("Pushing is disabled for agent worktrees");
    }

    [Fact]
    public async Task Commit_outside_allowed_paths_is_refused_and_inside_allowed_paths_succeeds()
    {
        var (mgr, origin, baseCommit, _) = Setup();
        var spec = new WorktreeSpec("acme", "CB", "coordboard", origin, "CB-602", 1, baseCommit);
        var wt = await mgr.EnsureAsync(spec);
        RunGit(wt, null, "config", "user.email", "test@example.com");
        RunGit(wt, null, "config", "user.name", "Test User");

        var env = new Dictionary<string, string> { ["BOARD_ALLOWED_PATHS"] = "src/**:docs/**" };

        Directory.CreateDirectory(Path.Combine(wt, "secrets"));
        File.WriteAllText(Path.Combine(wt, "secrets", "key.txt"), "secret\n");
        RunGit(wt, null, "add", "secrets/key.txt");
        var (badCode, _, badErr) = RunGit(wt, env, "commit", "-m", "CB-602: outside allowed");
        badCode.ShouldNotBe(0);
        badErr.ShouldContain("Files outside allowed paths");
        badErr.ShouldContain("secrets/key.txt");

        RunGit(wt, null, "reset", "HEAD", "--", "secrets/key.txt");
        Directory.CreateDirectory(Path.Combine(wt, "src"));
        File.WriteAllText(Path.Combine(wt, "src", "app.cs"), "// ok\n");
        RunGit(wt, null, "add", "src/app.cs");
        var (okCode, _, okErr) = RunGit(wt, env, "commit", "-m", "CB-602: inside allowed");
        okCode.ShouldBe(0, okErr);
    }

    [Fact]
    public async Task Per_cli_deny_lists_and_read_only_hooks_are_installed_per_worktree()
    {
        var (mgr, origin, baseCommit, root) = Setup();
        var spec = new WorktreeSpec("acme", "OTHER", "coordboard", origin, "CB-603", 1, baseCommit);
        var wt = await mgr.EnsureAsync(spec);

        var prePush = Path.Combine(root, "hooks", "pre-push");
        var preCommit = Path.Combine(root, "hooks", "pre-commit");
        File.Exists(prePush).ShouldBeTrue();
        File.Exists(preCommit).ShouldBeTrue();
        File.GetAttributes(prePush).HasFlag(FileAttributes.ReadOnly).ShouldBeTrue();
        File.GetAttributes(preCommit).HasFlag(FileAttributes.ReadOnly).ShouldBeTrue();

        var claude = File.ReadAllText(Path.Combine(wt, ".claude", "settings.json"));
        claude.ShouldContain("Bash(git push:*)");
        claude.ShouldContain("Bash(git reset --hard:*)");
        claude.ShouldContain("Bash(git branch -D:*)");
        claude.ShouldContain("Bash(git checkout main:*)");
        claude.ShouldContain("Bash(git worktree:*)");
        claude.ShouldContain("Bash(git config:*)");

        var codexToml = File.ReadAllText(Path.Combine(wt, ".codex", "config.toml"));
        codexToml.ShouldContain("workspace-write");
        var codexRules = File.ReadAllText(Path.Combine(wt, ".codex", "rules", "coordboard-deny.rules"));
        codexRules.ShouldContain("\"git\", \"push\"");
        codexRules.ShouldContain("forbidden");

        var kilo = File.ReadAllText(Path.Combine(wt, "kilo.json"));
        kilo.ShouldContain("git push*");
        kilo.ShouldContain("deny");

        // Guard files must not dirty git status
        var (stCode, stOut, _) = RunGit(wt, null, "status", "--porcelain");
        stCode.ShouldBe(0);
        stOut.ShouldBeEmpty();
    }
}
