using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coord.Client.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-676: the client turns a merge turn into a merge only when the machine setting is on and the board names the device;
/// the push credential is resolved into the push process only and no agent sees it.
/// </summary>
public sealed class MergeLoopTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("merge-loop-").FullName;
    private readonly string _origin;
    private readonly string _work;
    private readonly string _tip;

    private const string Secret = "AUTHORIZATION: bearer cb-merge-secret";

    public MergeLoopTests()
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
        Git(_work, "checkout", "-q", "-b", "agent/builder", "main");
        File.WriteAllText(Path.Combine(_work, "card.txt"), "the card\n");
        Git(_work, "add", ".");
        Git(_work, "commit", "-qm", "CB-1: build the thing");
        Git(_work, "push", "-q", "origin", "agent/builder");
        _tip = GitOut(_work, "rev-parse", "HEAD").Trim();
        Git(_work, "checkout", "-q", "main");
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

    private sealed class DeviceTokens : IDeviceTokenSource
    {
        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult("device-token");
        public void Invalidate() { }
    }

    private static async Task<InMemoryCredentialStore> StoreAsync()
    {
        var store = new InMemoryCredentialStore();
        await store.SetStringAsync(CredentialKeys.MergeCredential("BIM", "merge-1"), Secret);
        return store;
    }

    private (MergeLoop Loop, FakeServerApi Server, ConfigStore Config) Build(bool enabled, InMemoryCredentialStore credentials)
    {
        var config = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            DeviceId = Guid.NewGuid(),
            MergeWorker = new MergeWorkerConfig { Enabled = enabled, WorkDir = _work, CredentialHandle = "merge-1", PollSeconds = 30 },
        });
        var server = new FakeServerApi
        {
            MergeQueue = new MergeWorkerQueue("CB-1", "Build the thing", true, null, "coord", "main"),
            MergeTurn = new MergeWorkerTurn("turn-1", "CB-1", "Build the thing", "coord", "main", "agent/builder",
                [_tip], [], "merge-1", DateTimeOffset.UtcNow.AddMinutes(20)),
        };
        var board = new MergeBoardApi(server, new DeviceTokens(), config, credentials);
        var loop = new MergeLoop(new MergeCoordinator(new MergeWorker()), board, config, NullLogger<MergeLoop>.Instance);
        return (loop, server, config);
    }

    [Fact]
    public async Task Off_by_default_nothing_merges_even_when_the_board_names_this_device()
    {
        var (loop, server, _) = Build(enabled: false, await StoreAsync());

        var outcome = await loop.RunOnceAsync(default);

        outcome.ShouldBeNull();
        server.MergeClaims.ShouldBeEmpty();
        server.MergeDone.ShouldBeEmpty();
        GitOut(_work, "fetch", "-q", "origin");
        GitOut(_work, "rev-list", "--count", "origin/main").Trim().ShouldBe("1"); // only the base
    }

    [Fact]
    public async Task An_enabled_device_merges_and_the_board_gets_the_merge_commit()
    {
        var (loop, server, _) = Build(enabled: true, await StoreAsync());

        var outcome = await loop.RunOnceAsync(default);

        outcome.ShouldBe(MergeOutcome.Merged);
        server.MergeClaims.ShouldBe(["merge-1"]);
        var done = server.MergeDone.ShouldHaveSingleItem();
        done.Card.ShouldBe("CB-1");
        done.Commit.ShouldNotBeNullOrWhiteSpace();
        done.Rebased.ShouldNotBeNull();
        done.Rebased.ShouldContain(_tip[..7]);
        done.Gate.ShouldBe("not_run"); // no verify commands: the batch gate covers it
        GitOut(_work, "fetch", "-q", "origin");
        GitOut(_work, "rev-list", "--count", "origin/main").Trim().ShouldBe("2");
        server.MergeDone.Select(d => d.Commit).ShouldNotContain(Secret);
    }

    [Fact]
    public async Task A_source_that_is_not_the_approved_tip_never_pushes_and_releases_the_turn()
    {
        var config = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            MergeWorker = new MergeWorkerConfig { Enabled = true, WorkDir = _work, CredentialHandle = "merge-1" },
        });
        var credentials = await StoreAsync();
        var server = new FakeServerApi
        {
            MergeQueue = new MergeWorkerQueue("CB-1", "Build the thing", true, null, "coord", "main"),
            // The approved range names an unrelated commit: the branch adds a commit outside it.
            MergeTurn = new MergeWorkerTurn("turn-1", "CB-1", "Build the thing", "coord", "main", "agent/builder",
                [new string('a', 40)], [], "merge-1", DateTimeOffset.UtcNow.AddMinutes(20)),
        };
        var loop = new MergeLoop(new MergeCoordinator(new MergeWorker()),
            new MergeBoardApi(server, new DeviceTokens(), config, credentials), config, NullLogger<MergeLoop>.Instance);

        var outcome = await loop.RunOnceAsync(default);

        outcome.ShouldBeNull();
        server.MergeReleases.ShouldHaveSingleItem().Reason.ShouldContain("approved");
        server.MergeDone.ShouldBeEmpty();
        GitOut(_work, "fetch", "-q", "origin");
        GitOut(_work, "rev-list", "--count", "origin/main").Trim().ShouldBe("1");
    }

    [Fact]
    public void The_credential_never_prints_itself()
    {
        var spec = new MergeSpec(_work, "coord", "main", "agent/builder", "CB-1", "merge-worker", [], Credential: new MergeCredential(Secret));

        spec.ToString().ShouldNotContain(Secret);
        spec.Credential!.ToString().ShouldNotContain(Secret);
    }
}

