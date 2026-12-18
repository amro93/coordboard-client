using System.Diagnostics;
using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-511 (C14/C15): merges are serialized per repository/target, carry distinct trailers, and are idempotent.</summary>
public sealed class MergeWorkerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("merge-worker-").FullName;
    private readonly string _origin;
    private readonly string _work;

    public MergeWorkerTests()
    {
        _origin = Path.Combine(_root, "origin.git");
        _work = Path.Combine(_root, "work");
        Git(_root, "init", "--bare", "-b", "main", _origin);
        Git(_root, "clone", "-q", _origin, _work);
        Git(_work, "config", "user.email", "test@example.com");
        Git(_work, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(_work, "base.txt"), "base\n");
        Git(_work, "add", ".");
        Git(_work, "commit", "-qm", "base");
        Git(_work, "push", "-q", "origin", "main");
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, p.StandardError.ReadToEnd());
    }

    private static string GitOut(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, p.StandardError.ReadToEnd());
        return output;
    }

    private static string GitIn(string dir, string input, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(input);
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, p.StandardError.ReadToEnd());
        return output;
    }

    private void Branch(string name, string file)
    {
        Git(_work, "checkout", "-q", "-b", name, "main");
        File.WriteAllText(Path.Combine(_work, file), name + "\n");
        Git(_work, "add", ".");
        Git(_work, "commit", "-qm", "CB-511 " + name);
        Git(_work, "push", "-q", "origin", name);
        Git(_work, "checkout", "-q", "main");
    }

    private MergeSpec Spec(string card, string branch) =>
        new(_work, "coord", "main", branch, card, "integrator-1", []);

    [Fact]
    public async Task C14_three_merges_at_once_are_serialized_with_distinct_trailers()
    {
        Branch("agent/A", "a.txt");
        Branch("agent/B", "b.txt");
        Branch("agent/C", "c.txt");
        var worker = new MergeWorker();

        var results = await Task.WhenAll(
            worker.MergeAsync(Spec("CB-1", "agent/A")),
            worker.MergeAsync(Spec("CB-2", "agent/B")),
            worker.MergeAsync(Spec("CB-3", "agent/C")));

        results.ShouldAllBe(r => r.Outcome == MergeOutcome.Merged);
        Git(_work, "fetch", "-q", "origin");
        GitOut(_work, "rev-list", "--count", "origin/main").Trim().ShouldBe("4"); // base + three squashes
        var log = GitOut(_work, "log", "--format=%B", "-n", "3", "origin/main");
        log.ShouldContain("Board-Task: CB-1:");
        log.ShouldContain("Board-Task: CB-2:");
        log.ShouldContain("Board-Task: CB-3:");
        var subjects = GitOut(_work, "log", "--format=%s", "-n", "3", "origin/main").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        subjects.ShouldAllBe(s => s.StartsWith("CB-", StringComparison.Ordinal));
var lastBody = GitOut(_work, "log", "--format=%B", "-n", "1", "origin/main");
        var parsed = GitIn(_work, lastBody, "interpret-trailers", "--parse");
        parsed.ShouldContain("Board-Task: CB-");
        parsed.ShouldContain("Board-Agent: integrator-1");
    }

    [Fact]
    public async Task A_lock_file_held_by_another_process_reports_locked_out()
    {
        Branch("agent/A", "a.txt");
        // A unique repository name: the lock file is per repository and target branch, and other tests must not wait on it.
        var spec = new MergeSpec(_work, "coord-lock-" + Guid.NewGuid().ToString("N"), "main", "agent/A", "CB-9", "integrator-1", []);
        var path = MergeWorker.LockFilePath(spec);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var worker = new MergeWorker { LockTimeout = TimeSpan.FromMilliseconds(300) };

        var result = await worker.MergeAsync(spec);

        result.Outcome.ShouldBe(MergeOutcome.LockedOut);
        result.Detail.ShouldContain("another client process");
    }

    [Fact]
    public async Task The_push_credential_is_never_written_to_disk_or_left_in_this_process()
    {
        Branch("agent/A", "a.txt");
        const string header = "AUTHORIZATION: basic Y2ItdGVzdC1zZWNyZXQ=";
        var spec = Spec("CB-10", "agent/A") with { Credential = new MergeCredential(header) };

        var result = await new MergeWorker().MergeAsync(spec);

        result.Outcome.ShouldBe(MergeOutcome.Merged);
        Environment.GetEnvironmentVariable("GIT_CONFIG_VALUE_0").ShouldBeNull();
        Environment.GetEnvironmentVariable("GIT_CONFIG_KEY_0").ShouldBeNull();
        var hits = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(f =>
            {
                try { return File.ReadAllText(f).Contains(header, StringComparison.Ordinal); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            })
            .ToList();
        hits.ShouldBeEmpty();
    }

    [Fact]
    public async Task C15_a_run_after_the_push_is_already_merged_and_adds_no_commit()
    {
        Branch("agent/A", "a.txt");
        var worker = new MergeWorker();
        var spec = Spec("CB-1", "agent/A");

        (await worker.MergeAsync(spec)).Outcome.ShouldBe(MergeOutcome.Merged);
        var second = await worker.MergeAsync(spec);

        second.Outcome.ShouldBe(MergeOutcome.AlreadyMerged);
        Git(_work, "fetch", "-q", "origin");
        GitOut(_work, "rev-list", "--count", "origin/main").Trim().ShouldBe("2"); // base + one squash
    }
}
