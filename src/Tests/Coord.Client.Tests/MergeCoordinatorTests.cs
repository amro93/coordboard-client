using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-662: claimed merge outcomes go back to the board (merged, already merged, conflict, verify failure).</summary>
public sealed class MergeCoordinatorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("merge-coord-").FullName;
    private readonly string _origin;
    private readonly string _work;

    public MergeCoordinatorTests()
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

    private void Branch(string name, string file, string text)
    {
        Git(_work, "checkout", "-q", "-b", name, "main");
        File.WriteAllText(Path.Combine(_work, file), text);
        Git(_work, "add", ".");
        Git(_work, "commit", "-qm", "CB-662 " + name);
        Git(_work, "push", "-q", "origin", name);
        Git(_work, "checkout", "-q", "main");
    }

    private MergeSpec Spec(string card, string source, params string[] verify) =>
        new(_work, "coord", "main", source, card, "integrator-1", verify);

    private sealed class Board(MergeSpec spec) : IMergeBoard
    {
        public string? Card; public string? Commit; public string? Conflict; public string? Verify; public string? Released; public bool Already;
        public Task<MergeTurn?> ClaimAsync(CancellationToken ct) => Task.FromResult<MergeTurn?>(new MergeTurn(spec));
        public Task MergedAsync(string card, string mergeCommit, string detail, CancellationToken ct) { Card = card; Commit = mergeCommit; return Task.CompletedTask; }
        public Task AlreadyMergedAsync(string card, string? mergeCommit, string cardSpec, CancellationToken ct) { Already = true; Commit = mergeCommit; return Task.CompletedTask; }
        public Task ConflictAsync(string card, string detail, CancellationToken ct) { Conflict = detail; return Task.CompletedTask; }
        public Task VerifyFailedAsync(string card, string detail, CancellationToken ct) { Verify = detail; return Task.CompletedTask; }
        public Task ReleaseAsync(string card, string reason, CancellationToken ct) { Released = reason; return Task.CompletedTask; }
    }

    [Fact]
    public async Task A_merged_turn_reports_the_merge_commit_to_the_board()
    {
        Branch("agent/A", "a.txt", "a\n");
        var board = new Board(Spec("CB-1", "agent/A"));
        var outcome = await new MergeCoordinator(new MergeWorker()).RunOnceAsync(board);

        outcome.ShouldBe(MergeOutcome.Merged);
        board.Card.ShouldBe("CB-1");
        board.Commit.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_repeat_turn_is_already_merged()
    {
        Branch("agent/A", "a.txt", "a\n");
        var spec = Spec("CB-1", "agent/A");
        var first = new Board(spec);
        await new MergeCoordinator(new MergeWorker()).RunOnceAsync(first);
        var second = new Board(spec);
        var outcome = await new MergeCoordinator(new MergeWorker()).RunOnceAsync(second);

        outcome.ShouldBe(MergeOutcome.AlreadyMerged);
        second.Already.ShouldBeTrue();
        second.Commit.ShouldNotBeNullOrWhiteSpace(); // CB-676: the board can record the merge it found on the target
    }

    [Fact]
    public async Task A_conflict_goes_back_to_the_builder_with_the_detail()
    {
        Git(_work, "checkout", "-q", "-b", "agent/A", "main");
        File.WriteAllText(Path.Combine(_work, "same.txt"), "a\n");
        Git(_work, "add", "."); Git(_work, "commit", "-qm", "CB-662 a"); Git(_work, "push", "-q", "origin", "agent/A");
        Git(_work, "checkout", "-q", "main");
        Git(_work, "checkout", "-q", "-b", "agent/B", "main");
        File.WriteAllText(Path.Combine(_work, "same.txt"), "b\n");
        Git(_work, "add", "."); Git(_work, "commit", "-qm", "CB-662 b"); Git(_work, "push", "-q", "origin", "agent/B");
        Git(_work, "checkout", "-q", "main");
        Git(_work, "merge", "-q", "agent/A"); Git(_work, "push", "-q", "origin", "main");
        var board = new Board(Spec("CB-2", "agent/B"));

        var outcome = await new MergeCoordinator(new MergeWorker()).RunOnceAsync(board);

        outcome.ShouldBe(MergeOutcome.Conflict);
        board.Conflict.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_failing_verify_goes_back_to_the_builder_with_the_output()
    {
        Branch("agent/A", "a.txt", "a\n");
        var board = new Board(Spec("CB-3", "agent/A", "dotnet --definitely-not-a-flag"));
        // CB-3067: the owner of this computer allowed the project's merge command.
        var allowed = new ConfigStore(null, new ClientConfig { Project = "BIM", CardCommandsAllowed = ["dotnet --definitely-not-a-flag"] });

        var outcome = await new MergeCoordinator(new MergeWorker(allowed)).RunOnceAsync(board);

        outcome.ShouldBe(MergeOutcome.VerifyFailed);
        board.Verify.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task CB3067_a_turn_with_a_merge_command_the_owner_did_not_allow_is_given_back_with_the_reason_and_nothing_is_merged()
    {
        Branch("agent/A", "a.txt", "a\n");
        var board = new Board(Spec("CB-4", "agent/A", "dotnet --version"));

        var outcome = await new MergeCoordinator(new MergeWorker()).RunOnceAsync(board);

        outcome.ShouldBe(MergeOutcome.NotAllowed);
        board.Released.ShouldNotBeNull().ShouldContain("\"dotnet --version\" is not allowed on");
        board.Released.ShouldContain("coordboard-client card-commands approve --merge");
        (board.Commit, board.Verify, board.Conflict).ShouldBe((null, null, null));
    }
}
