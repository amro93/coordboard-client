using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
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
        { "commands", "coordboard/local/7788/cli-secret", "coordboard/local/cli-secret/7788" },
    };

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Each_secret_gets_its_new_name_and_keeps_its_old_one(string which, string oldName, string newName)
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
        (await store.GetAsync(newName)).ShouldBe(secret);
        (await vault.GetAsync(name)).ShouldBe(secret);
    }

    [Fact]
    public async Task A_start_deletes_nothing_and_a_second_one_writes_nothing()
    {
        var store = new SpyStore();
        var vault = new CredentialVault(store);
        var names = CredentialNameMove.NamesOf(Config());
        foreach (var n in names) await store.SetAsync(n.OldName, [7]);
        store.Changes.Clear();
        await vault.CopyOldNamesAsync(names);
        store.Changes.ShouldBe(names.Select(n => $"set {n.Name}"));
        store.Changes.Clear();

        (await vault.CopyOldNamesAsync(names)).Done.ShouldBeEmpty();

        store.Changes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_new_secret_goes_to_both_names_the_old_one_first()
    {
        // The old name counts: a stop between the two writes must leave the newer secret under it.
        var store = new SpyStore();
        var vault = new CredentialVault(store);
        var name = NameOf("sign-in");
        await vault.SetAsync(name, [1]);
        store.Changes.ShouldBe([$"set {name.OldName}", $"set {name.Name}"]);
    }

    [Fact]
    public async Task A_secret_that_has_only_its_new_name_is_still_found()
    {
        // Test builds before CB-2926 deleted the old names.
        var store = new InMemoryCredentialStore();
        var name = NameOf("device key");
        await store.SetAsync(name.Name, [1]);
        var vault = new CredentialVault(store);
        await vault.CopyOldNamesAsync([name]);
        (await vault.GetAsync(name)).ShouldBe([1]);
    }

    [Theory]
    [InlineData("sign-in")]
    [InlineData("sign-in of another project")]
    public async Task Signing_out_in_an_older_client_signs_the_updated_one_out_too(string which)
    {
        var store = new InMemoryCredentialStore();
        var name = NameOf(which);
        var updated = new CredentialVault(store);
        await updated.SetAsync(name, [1]);
        await new OlderVault(store).DeleteAsync(name);

        (await updated.GetAsync(name)).ShouldBeNull();
        await updated.CopyOldNamesAsync([name]); // the next start
        store.Keys.ShouldBeEmpty("no usable sign-in stays behind");
    }

    [Theory]
    [InlineData("sign-in")]
    [InlineData("sign-in of another project")]
    [InlineData("device key")]
    [InlineData("agent")]
    [InlineData("agent of another project")]
    [InlineData("merge")]
    [InlineData("kilo")]
    [InlineData("page")]
    public async Task An_older_and_an_updated_client_of_one_person_always_see_the_same_secret(string which)
    {
        // CB-2926: the store belongs to the person. The older client knows only the old name, before, during and after the update.
        var store = new InMemoryCredentialStore();
        var older = new OlderVault(store);
        var name = NameOf(which);
        await older.SetAsync(name, [1]);

        var updated = new CredentialVault(store);
        await updated.CopyOldNamesAsync([name]);
        (await older.GetAsync(name)).ShouldBe([1], "the update takes nothing away");
        await older.SetAsync(name, [2]);
        (await updated.GetAsync(name)).ShouldBe([2], "what the older client renews counts at once, without a restart");
        await updated.SetAsync(name, [3]);
        (await older.GetAsync(name)).ShouldBe([3]);
        (await updated.DeleteAsync(name)).ShouldBeTrue();
        (await older.GetAsync(name)).ShouldBeNull();

        await updated.SetAsync(name, [4]); // new, first stored by the updated client
        (await older.GetAsync(name)).ShouldBe([4]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_clients_with_their_own_port_and_folder_keep_the_page_link_and_the_sign_in_when_one_is_updated(bool olderStartedFirst)
    {
        var dir = Directory.CreateTempSubdirectory("cb2926-");
        try
        {
            ConfigStore Folder(string name, int port, string project) => new(Path.Combine(dir.FullName, name, "client.json"),
                new ClientConfig { Server = "https://board.test", Project = project, Port = port });
            var store = new InMemoryCredentialStore();
            var older = new OlderVault(store);
            var updated = new CredentialVault(store);
            var olderConfig = Folder("older", 7801, "IAM");
            var updatedConfig = Folder("updated", 7802, "BIM");
            async Task<string> StartOlder() => (await LocalAdmin.LoadOrCreateAsync(older, 7801)).SignInLink(7801);
            async Task<string> StartUpdated()
            {
                (await updated.CopyOldNamesAsync(CredentialNameMove.NamesOf(updatedConfig.Current))).Failed.ShouldBeEmpty();
                return (await LocalAdmin.LoadOrCreateAsync(updated, 7802)).SignInLink(7802);
            }

            var firstLink = olderStartedFirst ? await StartOlder() : null;
            var updatedLink = await StartUpdated();
            firstLink ??= await StartOlder();

            // The board takes each sign-in once and answers with the next one.
            var valid = "sign-in-1";
            var api = new FakeServerApi
            {
                TokenResponder = form =>
                {
                    form["refresh_token"].ShouldBe(valid, "a used sign-in is refused, and the person is signed out");
                    valid = $"sign-in-{int.Parse(valid.Split('-')[^1], System.Globalization.CultureInfo.InvariantCulture) + 1}";
                    return new OidcTokenResponse("at", 300, valid, null);
                },
            };
            await older.SetStringAsync(CredentialKeys.RefreshToken(Board), valid);
            var clock = new FakeTimeProvider(Start);
            var olderSignIn = new SignInService(api, olderConfig, older, clock);
            var updatedSignIn = new SignInService(api, updatedConfig, updated, clock);
            for (var i = 0; i < 3; i++)
            {
                await updatedSignIn.GetAccessTokenAsync(default);
                await olderSignIn.GetAccessTokenAsync(default);
                clock.Advance(TimeSpan.FromMinutes(5));
            }

            (await StartOlder()).ShouldBe(firstLink, "the older client's page still opens after a restart");
            (await StartUpdated()).ShouldBe(updatedLink);
            (await olderSignIn.IsSignedInAsync(default)).ShouldBeTrue();
            // The way back: the updated client's older build finds the same secrets.
            (await LocalAdmin.LoadOrCreateAsync(older, 7802)).SignInLink(7802).ShouldBe(updatedLink);
            (await new SignInService(api, updatedConfig, older, clock).GetAccessTokenAsync(default)).ShouldBe("at");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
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
        store.Keys.ShouldBe([CredentialKeys.PageSecret.OldName, CredentialKeys.PageSecret.Name], ignoreOrder: true);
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
            (await store.GetAsync(name.Name)).ShouldBe(secret);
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

    /// <summary>A client from before CB-1968: it knows only the old names.</summary>
    private sealed class OlderVault(ICredentialStore store) : ICredentialVault
    {
        public string StoreName => store.Name;

        public Task<byte[]?> GetAsync(CredentialName name, CancellationToken ct = default) => store.GetAsync(name.OldName, ct);

        public Task SetAsync(CredentialName name, byte[] secret, CancellationToken ct = default) => store.SetAsync(name.OldName, secret, ct);

        public Task<bool> DeleteAsync(CredentialName name, CancellationToken ct = default) => store.DeleteAsync(name.OldName, ct);

        public Task<CredentialMove> CopyOldNamesAsync(IEnumerable<CredentialName> names, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string?> CheckAsync(TimeSpan? timeout = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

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
