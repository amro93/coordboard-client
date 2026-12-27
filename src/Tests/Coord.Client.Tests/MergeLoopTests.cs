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

    private static async Task<CredentialVault> StoreAsync()
    {
        var store = CredentialVault.InMemory();
        await store.SetStringAsync(CredentialKeys.MergeCredential("BIM", "merge-1"), Secret);
        return store;
    }

    private (MergeLoop Loop, FakeServerApi Server, ConfigStore Config) Build(bool enabled, CredentialVault credentials)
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
        var board = new MergeBoardApi(server, config, credentials);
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
            new MergeBoardApi(server, config, credentials), config, NullLogger<MergeLoop>.Instance);

        var outcome = await loop.RunOnceAsync(default);

        outcome.ShouldBeNull();
        server.MergeReleases.ShouldHaveSingleItem().Reason.ShouldContain("approved");
        server.MergeDone.ShouldBeEmpty();
        GitOut(_work, "fetch", "-q", "origin");
        GitOut(_work, "rev-list", "--count", "origin/main").Trim().ShouldBe("1");
    }

    /// <summary>CB-3067: a merge worker whose project has merge commands; <paramref name="shown"/>: a board that shows them in the queue.</summary>
    private async Task<(MergeLoop Loop, FakeServerApi Server, ConfigStore Config, CardCommandLedger Ledger)> WithCommandsAsync(
        bool shown, string[] commands, params string[] allowed)
    {
        var config = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            DeviceId = Guid.NewGuid(),
            DeviceName = "Build box",
            CardCommandsAllowed = [.. allowed],
            MergeWorker = new MergeWorkerConfig { Enabled = true, WorkDir = _work, CredentialHandle = "merge-1", PollSeconds = 30 },
        });
        var server = new FakeServerApi
        {
            MergeQueue = new MergeWorkerQueue("CB-1", "Build the thing", true, null, "coord", "main", shown ? commands : null),
            MergeTurn = new MergeWorkerTurn("turn-1", "CB-1", "Build the thing", "coord", "main", "agent/builder",
                [_tip], commands, "merge-1", DateTimeOffset.UtcNow.AddMinutes(20)),
        };
        var ledger = new CardCommandLedger();
        var board = new MergeBoardApi(server, config, await StoreAsync(), ledger);
        return (new MergeLoop(new MergeCoordinator(new MergeWorker(config)), board, config, NullLogger<MergeLoop>.Instance), server, config, ledger);
    }

    // This test's own file, inside its own folder (removed with it): one name shared by every test stayed behind after the
    // test that runs the command, and the tests that expect no run then failed, depending on their order.
    private string Marker => Path.Combine(_root, "cb3067-merge-ran.txt");

    private string Marks => $"echo ran>>{Marker}";

    [Fact]
    public async Task CB3067_a_merge_command_that_is_not_allowed_here_claims_no_turn_runs_nothing_and_pushes_nothing()
    {
        var (loop, server, config, ledger) = await WithCommandsAsync(shown: true, [Marks]);

        (await loop.RunOnceAsync(default)).ShouldBeNull();
        (await loop.RunOnceAsync(default)).ShouldBeNull(); // the next poll: still nothing claimed and given back

        server.MergeClaims.ShouldBeEmpty();
        server.MergeReleases.ShouldBeEmpty();
        server.MergeDone.ShouldBeEmpty();
        File.Exists(Marker).ShouldBeFalse();
        GitOut(_work, "fetch", "-q", "origin");
        GitOut(_work, "rev-list", "--count", "origin/main").Trim().ShouldBe("1"); // only the base
        var waiting = ledger.Waiting(config.Current).ShouldHaveSingleItem();
        waiting.Card.ShouldBe(CardCommandLedger.MergeKey);
        waiting.Commands.ShouldBe([new CardCommand("merge[1]", Marks)]);
    }

    [Fact]
    public async Task CB3067_an_older_board_shows_the_commands_only_with_the_turn_it_is_given_back_once_with_the_reason()
    {
        var (loop, server, _, _) = await WithCommandsAsync(shown: false, [Marks]);

        (await loop.RunOnceAsync(default)).ShouldBeNull();
        (await loop.RunOnceAsync(default)).ShouldBeNull();
        (await loop.RunOnceAsync(default)).ShouldBeNull();

        server.MergeClaims.ShouldBe(["merge-1"]); // once, not at every poll
        var release = server.MergeReleases.ShouldHaveSingleItem();
        release.Card.ShouldBe("CB-1");
        release.Reason.ShouldContain("is not allowed on Build box");
        release.Reason.ShouldContain("coordboard-client card-commands approve --merge");
        server.MergeDone.ShouldBeEmpty();
        File.Exists(Marker).ShouldBeFalse();
        GitOut(_work, "fetch", "-q", "origin");
        GitOut(_work, "rev-list", "--count", "origin/main").Trim().ShouldBe("1");
    }

    [Fact]
    public async Task CB3067_after_the_owners_yes_the_merge_runs_its_commands_and_pushes()
    {
        var (loop, server, config, ledger) = await WithCommandsAsync(shown: true, ["git --version"]);
        (await loop.RunOnceAsync(default)).ShouldBeNull();
        server.MergeClaims.ShouldBeEmpty();

        config.Update(c => c.CardCommandsAllowed = ["git --version"]); // card-commands approve --merge, typed by the owner

        (await loop.RunOnceAsync(default)).ShouldBe(MergeOutcome.Merged);
        server.MergeDone.ShouldHaveSingleItem().Gate.ShouldBe("green");
        ledger.Waiting(config.Current).ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3067_the_merge_worker_itself_refuses_before_it_touches_the_repository()
    {
        // Whoever calls the worker, and whatever the caller checked: a folder that does not exist would fail the fetch.
        var spec = new MergeSpec(Path.Combine(_work, "no-such-folder"), "coord", "main", "agent/builder", "CB-1", "merge-worker", [Marks]);

        var none = await new MergeWorker().MergeAsync(spec);
        var other = await new MergeWorker(new ConfigStore(null, new ClientConfig { Project = "BIM", CardCommandsAllowed = [Marks + " "] })).MergeAsync(spec);

        none.Outcome.ShouldBe(MergeOutcome.NotAllowed);
        other.Outcome.ShouldBe(MergeOutcome.NotAllowed);
        none.Detail.ShouldStartWith("merge[1]: ");
        File.Exists(Marker).ShouldBeFalse();
    }

    [Fact]
    public void The_credential_never_prints_itself()
    {
        var spec = new MergeSpec(_work, "coord", "main", "agent/builder", "CB-1", "merge-worker", [], Credential: new MergeCredential(Secret));

        spec.ToString().ShouldNotContain(Secret);
        spec.Credential!.ToString().ShouldNotContain(Secret);
    }
}

