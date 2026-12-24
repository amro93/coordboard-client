using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Update;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>CB-1968: one way to the OS store, one name scheme, and the move from the names older clients used.</summary>
public sealed class CredentialVaultTests
{
    private static readonly Uri Board = new("https://board.test");
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
    private const string Extra = "https://board.test/acme/CB2";

    private static CredentialName NameOf(string which) => which switch
    {
        "sign-in" => CredentialKeys.RefreshToken(Board),
        "sign-in of another project" => CredentialKeys.RefreshToken(Board, Extra),
        "device key" => CredentialKeys.DeviceKey(Board, "BIM"),
        "agent" => CredentialKeys.AgentMcpSecret("claude-1"),
        "agent of another project" => CredentialKeys.AgentMcpSecret("claude-1", Extra),
        "merge" => CredentialKeys.MergeCredential("BIM", "merge-1"),
        "kilo" => CredentialKeys.KiloSessionPassword("BIM", "kilo-1"),
        "page" => CredentialKeys.PageSecret,
        "commands" => CredentialKeys.CliSecret(7788),
        _ => throw new ArgumentOutOfRangeException(nameof(which)),
    };

    public static TheoryData<string, string, string> Names => new()
    {
        { "sign-in", "coordboard/board.test/refresh-token", "coordboard/board.test/refresh-token/-" },
        { "sign-in of another project", "coordboard/enrolment/board.test_acme_CB2/refresh-token", "coordboard/board.test_acme_CB2/refresh-token/-" },
        { "device key", "coordboard/board.test/BIM/device-key", "coordboard/board.test_BIM/device-key/-" },
        { "agent", "coordboard/local/agent-mcp-secret/claude-1", "coordboard/local/agent-secret/claude-1" },
        { "agent of another project", "coordboard/local/board.test_acme_CB2/agent-mcp-secret/claude-1", "coordboard/board.test_acme_CB2/agent-secret/claude-1" },
        { "merge", "merge-cred:BIM:merge-1", "coordboard/local_BIM/merge-credential/merge-1" },
        { "kilo", "coordboard/local/kilo-session/BIM/kilo-1", "coordboard/local_BIM/kilo-password/kilo-1" },
        { "page", "local-admin-secret", "coordboard/local/page-secret/-" },
    };

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Each_old_name_moves_to_its_new_one(string which, string oldName, string newName)
    {
        var name = NameOf(which);
        name.OldName.ShouldBe(oldName);
        name.Name.ShouldBe(newName);
        var store = new InMemoryCredentialStore();
        var vault = new CredentialVault(store);
        var secret = RandomNumberGenerator.GetBytes(138);
        await store.SetAsync(oldName, secret);

        (await vault.GetAsync(name)).ShouldBe(secret, "readable by its old name before the move");
        store.Keys.ShouldBe([oldName], "a read writes nothing");
        (await vault.CopyOldNamesAsync([name])).Done.ShouldBe([name]);
        store.Keys.ShouldBe([oldName, newName], ignoreOrder: true);
        (await vault.DeleteOldNamesAsync([name])).Done.ShouldBe([name]);

        store.Keys.ShouldBe([newName]);
        (await vault.GetAsync(name)).ShouldBe(secret);
    }

    [Fact]
    public void The_commands_secret_has_both_names_for_one_release()
    {
        var name = NameOf("commands");
        name.OldName.ShouldBe("coordboard/local/7788/cli-secret");
        name.Name.ShouldBe("coordboard/local/cli-secret/7788");
        name.KeepsOldName.ShouldBeTrue();
    }

    [Fact]
    public async Task A_stop_between_copy_and_delete_loses_nothing_and_the_next_start_finishes()
    {
        var store = new InMemoryCredentialStore();
        var name = NameOf("device key");
        await store.SetAsync(name.OldName, [1, 2, 3]);
        await new CredentialVault(store).CopyOldNamesAsync([name]); // and the client stops here

        var next = new CredentialVault(store);
        (await next.GetAsync(name)).ShouldBe([1, 2, 3]);
        (await next.CopyOldNamesAsync([name])).Done.ShouldBeEmpty("already copied");
        (await next.DeleteOldNamesAsync([name])).Done.ShouldBe([name]);
        store.Keys.ShouldBe([name.Name]);
        (await next.GetAsync(name)).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task A_second_start_writes_and_deletes_nothing()
    {
        var store = new SpyStore();
        var vault = new CredentialVault(store);
        var names = CredentialNameMove.NamesOf(Config());
        foreach (var n in names) await store.SetAsync(n.OldName, [7]);
        await vault.CopyOldNamesAsync(names);
        await vault.DeleteOldNamesAsync(names);
        store.Changes.Clear();

        var copied = await vault.CopyOldNamesAsync(names);
        var deleted = await vault.DeleteOldNamesAsync(names);

        store.Changes.ShouldBeEmpty();
        copied.Done.ShouldBeEmpty();
        deleted.Done.ShouldBeEmpty();
    }

    [Fact]
    public async Task While_the_old_name_is_there_a_new_secret_goes_to_both()
    {
        // An update that rolls back starts the older build, which reads the old name: a sign-in renewed meanwhile must be there.
        var store = new InMemoryCredentialStore();
        var vault = new CredentialVault(store);
        var name = NameOf("sign-in");
        await store.SetAsync(name.OldName, [1]);
        await vault.CopyOldNamesAsync([name]);
        await vault.SetAsync(name, [2]);
        (await store.GetAsync(name.OldName)).ShouldBe([2]);
        (await store.GetAsync(name.Name)).ShouldBe([2]);

        await vault.DeleteOldNamesAsync([name]);
        await vault.SetAsync(name, [3]);
        store.Keys.ShouldBe([name.Name], "the old name does not come back");
    }

    [Fact]
    public async Task What_the_older_build_renewed_after_a_rollback_wins_at_the_next_update()
    {
        var store = new InMemoryCredentialStore();
        var vault = new CredentialVault(store);
        var name = NameOf("device key");
        await store.SetAsync(name.OldName, [1]);
        await vault.CopyOldNamesAsync([name]);
        await store.SetAsync(name.OldName, [2]); // the older build, running again, renewed its key

        (await vault.DeleteOldNamesAsync([name])).Failed.ShouldBe([name], "never deletes a secret the new name does not hold");
        (await store.GetAsync(name.OldName)).ShouldBe([2]);
        await vault.CopyOldNamesAsync([name]);
        (await vault.GetAsync(name)).ShouldBe([2]);
    }

    [Fact]
    public async Task Update_rollback_sign_in_renewed_by_the_old_build_and_update_again_keeps_the_newest_sign_in()
    {
        var store = new InMemoryCredentialStore();
        var name = NameOf("sign-in");
        await store.SetStringAsync(name.OldName, "sign-in-1");

        var firstUpdate = new CredentialVault(store);
        await firstUpdate.CopyOldNamesAsync([name]);
        await firstUpdate.SetStringAsync(name, "sign-in-2"); // renewed by the new build before the rollback
        (await store.GetStringAsync(name.OldName)).ShouldBe("sign-in-2", "the old build finds the newest sign-in");

        await store.SetStringAsync(name.OldName, "sign-in-3"); // the old build runs again and renews it

        var secondUpdate = new CredentialVault(store);
        await secondUpdate.CopyOldNamesAsync([name]);
        (await secondUpdate.GetStringAsync(name)).ShouldBe("sign-in-3");
        await secondUpdate.DeleteOldNamesAsync([name]);
        store.Keys.ShouldBe([name.Name]);
        (await secondUpdate.GetStringAsync(name)).ShouldBe("sign-in-3");
    }

    [Fact]
    public async Task A_store_that_does_not_keep_the_copy_keeps_the_old_name()
    {
        var name = NameOf("device key");
        var other = NameOf("page");
        var store = new SpyStore { Refuse = key => key == name.Name };
        await store.SetAsync(name.OldName, [1]);
        await store.SetAsync(other.OldName, [2]);
        var vault = new CredentialVault(store);

        var move = await vault.CopyOldNamesAsync([name, other]);
        move.Failed.ShouldBe([name]);
        move.Done.ShouldBe([other], "one that fails stops no other");
        (await vault.DeleteOldNamesAsync([name, other])).Failed.ShouldBe([name]);
        (await vault.GetAsync(name)).ShouldBe([1]);
    }

    [Fact]
    public async Task Deleting_a_secret_removes_both_names()
    {
        var store = new InMemoryCredentialStore();
        var vault = new CredentialVault(store);
        var name = NameOf("sign-in");
        await store.SetAsync(name.OldName, [1]);
        await vault.CopyOldNamesAsync([name]);
        (await vault.DeleteAsync(name)).ShouldBeTrue();
        store.Keys.ShouldBeEmpty();
        (await vault.DeleteAsync(name)).ShouldBeFalse();
    }

    [Fact]
    public async Task Two_clients_on_two_ports_keep_their_own_commands_secret_and_none_for_7788()
    {
        var store = new InMemoryCredentialStore();
        var vault = new CredentialVault(store);
        var a = await LocalAdmin.LoadOrCreateAsync(vault, 7801);
        var b = await LocalAdmin.LoadOrCreateAsync(vault, 7802);

        a.CliSecret.ShouldNotBe(b.CliSecret);
        a.Secret.ShouldBe(b.Secret, "one page secret per user of the computer");
        store.Keys.ShouldNotContain(k => k.Contains("7788"));
        await vault.DeleteAsync(CredentialKeys.CliSecret(7801)); // the first client stops
        (await vault.GetStringAsync(CredentialKeys.CliSecret(7802))).ShouldBe(b.CliSecret);
        // A helper an older build started reads the old name.
        (await store.GetStringAsync("coordboard/local/7802/cli-secret")).ShouldBe(b.CliSecret);
        (await store.GetStringAsync("coordboard/local/7801/cli-secret")).ShouldBeNull();
    }

    [Fact]
    public async Task The_link_a_second_start_prints_needs_no_commands_secret()
    {
        var store = new InMemoryCredentialStore();
        var vault = new CredentialVault(store);
        (await LocalAdmin.LoadOrCreatePageSecretAsync(vault)).ShouldBe(await LocalAdmin.LoadOrCreatePageSecretAsync(vault));
        store.Keys.ShouldBe([CredentialKeys.PageSecret.Name]);
    }

    [Fact]
    public void The_names_to_move_cover_every_project_and_agent_of_client_json()
    {
        var names = CredentialNameMove.NamesOf(Config());
        names.ShouldBe(
        [
            CredentialKeys.PageSecret,
            CredentialKeys.RefreshToken(Board),
            CredentialKeys.DeviceKey(Board, "BIM"),
            CredentialKeys.AgentMcpSecret("claude-1"),
            CredentialKeys.KiloSessionPassword("BIM", "claude-1"),
            CredentialKeys.MergeCredential("BIM", "merge-1"),
            CredentialKeys.RefreshToken(Board, Extra),
            CredentialKeys.DeviceKey(Board, "CB2"),
            CredentialKeys.AgentMcpSecret("kilo-1", Extra),
            CredentialKeys.KiloSessionPassword("CB2", "kilo-1"),
            CredentialKeys.MergeCredential("CB2", "merge-1"),
        ], ignoreOrder: true);
        names.Select(n => n.Name).ShouldBeUnique();
        CredentialNameMove.NamesOf(new ClientConfig()).ShouldBe([CredentialKeys.PageSecret]);
    }

    [Theory]
    [InlineData(null, true)] // started by hand: no update can roll back
    [InlineData(ClientUpdateOutcomes.Updated, true)]
    [InlineData(ClientUpdateOutcomes.RolledBack, false)]
    [InlineData("earlier", false)] // only the outcome of an earlier update is there
    [InlineData("missing", false)]
    public async Task The_old_names_go_only_when_no_update_can_roll_back(string? update, bool removed)
    {
        var dir = Directory.CreateTempSubdirectory("cb1968-");
        try
        {
            var pointer = Path.Combine(dir.FullName, ClientBuilds.FileName);
            var clock = new FakeTimeProvider(Start);
            if (update is not null and not "missing")
            {
                var last = new ClientUpdateOutcome("a", "b", update == "earlier" ? ClientUpdateOutcomes.Updated : update, null,
                    Start + (update == "earlier" ? TimeSpan.FromDays(-1) : TimeSpan.FromSeconds(20)));
                ClientBuilds.Write(pointer, new ClientBuildPointer(dir.FullName, null, last));
            }

            var store = new InMemoryCredentialStore();
            var vault = new CredentialVault(store);
            var name = CredentialKeys.DeviceKey(Board, "BIM");
            await store.SetAsync(name.OldName, Encoding.UTF8.GetBytes("s3cret"));
            await vault.CopyOldNamesAsync([name]);
            List<string> log = [];

            var task = CredentialNameMove.DeleteOldNamesWhenSafeAsync(vault, Config, pointer, update is not null, clock, log.Add, TestContext.Current.CancellationToken);
            clock.Advance(UpdateApplier.StartTimeout);
            task.IsCompleted.ShouldBeFalse("the update helper may still roll back");
            store.Keys.ShouldContain(name.OldName);
            clock.Advance(CredentialNameMove.DeleteAfter);

            (await task).ShouldBe(removed);
            store.Keys.Contains(name.OldName).ShouldBe(!removed);
            (await vault.GetStringAsync(name)).ShouldBe("s3cret");
            log.ShouldBe(removed ? [$"credential {name.Name}: old name removed"] : []);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task The_move_works_on_the_real_store_of_this_os()
    {
        if (!OperatingSystem.IsWindows()) return; // the macOS and Linux checks have no unlocked keyring
        var store = new WindowsCredentialStore("coordboard-test:");
        var vault = new CredentialVault(store);
        var name = CredentialKeys.DeviceKey(new Uri($"https://{Guid.NewGuid():N}.test"), "BIM");
        var secret = RandomNumberGenerator.GetBytes(5000); // split over several entries
        try
        {
            await store.SetAsync(name.OldName, secret);
            (await vault.CopyOldNamesAsync([name])).Failed.ShouldBeEmpty();
            (await vault.DeleteOldNamesAsync([name])).Done.ShouldBe([name]);
            (await store.GetAsync(name.OldName)).ShouldBeNull();
            (await vault.GetAsync(name)).ShouldBe(secret);
        }
        finally
        {
            await vault.DeleteAsync(name);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_helper_that_repeats_the_secret_in_its_error_does_not_leak_it(bool mac)
    {
        var secret = Encoding.UTF8.GetBytes("s3cret-value");
        var encoded = Convert.ToBase64String(secret);
        var runner = new EchoRunner($"error: cannot store {encoded}");
        ICredentialStore store = mac ? new MacKeychainCredentialStore(runner) : new SecretToolCredentialStore(runner);
        var e = await Should.ThrowAsync<InvalidOperationException>(() => store.SetAsync("k", secret));
        e.ToString().ShouldNotContain(encoded);
        e.Message.ShouldContain("cannot store");
    }

    [Fact]
    public async Task The_kilo_password_is_added_to_every_request_and_shown_nowhere()
    {
        AuthenticationHeaderValue? sent = null;
        using var http = KiloHttp.Client(47800, "pw-1", TimeSpan.FromSeconds(5), new Answer(r => sent = r.Headers.Authorization));
        (await http.GetAsync(new Uri("/session", UriKind.Relative), TestContext.Current.CancellationToken)).Dispose();

        sent!.Scheme.ShouldBe("Basic");
        Encoding.UTF8.GetString(Convert.FromBase64String(sent.Parameter!)).ShouldBe("kilo:pw-1");
        http.BaseAddress.ShouldBe(new Uri("http://127.0.0.1:47800"));
        http.DefaultRequestHeaders.Authorization.ShouldBeNull();
    }

    [Fact]
    public void Only_the_vault_reaches_the_os_store_and_only_one_place_builds_the_kilo_header()
    {
        var client = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "Client", "Coordboard.Client"));
        if (!Directory.Exists(client)) return; // a test build run away from its sources
        string[] outside = ["ICredentialStore", "CredentialStoreFactory", "WindowsCredentialStore", "MacKeychainCredentialStore", "SecretToolCredentialStore"];
        var separator = Path.DirectorySeparatorChar;
        var sources = Directory.EnumerateFiles(client, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}"))
            .Select(f => (File: Path.GetRelativePath(client, f), Text: File.ReadAllText(f))).ToList();

        sources.ShouldNotBeEmpty();
        sources.Where(s => !s.File.StartsWith("Security", StringComparison.Ordinal) && outside.Any(s.Text.Contains)).Select(s => s.File).ShouldBeEmpty();
        sources.Where(s => s.Text.Contains("\"kilo:", StringComparison.Ordinal)).Select(s => s.File).ShouldBe([Path.Combine("Agents", "KiloHttp.cs")]);
    }

    private static string Here([CallerFilePath] string path = "") => path;

    private static ClientConfig Config() => new()
    {
        Server = "https://board.test",
        Project = "BIM",
        Agents = { ["claude-1"] = new AgentLocalConfig() },
        MergeWorker = new MergeWorkerConfig { CredentialHandle = "merge-1" },
        Projects = [new EnrolmentConfig { Server = "https://board.test", Tenant = "acme", Project = "CB2", Agents = { ["kilo-1"] = new AgentLocalConfig() } }],
    };

    private sealed class SpyStore : ICredentialStore
    {
        private readonly InMemoryCredentialStore _inner = new();

        public List<string> Changes { get; } = [];

        public Func<string, bool> Refuse { get; init; } = _ => false;

        public string Name => "spy";

        public Task<byte[]?> GetAsync(string key, CancellationToken ct = default) => _inner.GetAsync(key, ct);

        public Task SetAsync(string key, byte[] secret, CancellationToken ct = default)
        {
            if (Refuse(key)) throw new InvalidOperationException("full");
            Changes.Add($"set {key}");
            return _inner.SetAsync(key, secret, ct);
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
        {
            Changes.Add($"delete {key}");
            return _inner.DeleteAsync(key, ct);
        }
    }

    private sealed class EchoRunner(string error) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> args, string? stdin, CancellationToken ct) =>
            Task.FromResult(new CommandResult(1, "", error));
    }

    private sealed class Answer(Action<HttpRequestMessage> seen) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
