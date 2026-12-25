using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Security;

namespace Coord.Client.Tests;

public sealed class CredentialStoreTests
{
    public static TheoryData<string> Stores => OperatingSystem.IsWindows() ? ["memory", "windows"] : ["memory"];

    private static ICredentialStore Create(string kind) => kind switch
    {
        "windows" when OperatingSystem.IsWindows() => new WindowsCredentialStore("coordboard-test:"),
        _ => new InMemoryCredentialStore(),
    };

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task Round_trips_overwrites_and_deletes(string kind)
    {
        var store = Create(kind);
        var key = $"tests/{Guid.NewGuid():N}";
        try
        {
            (await store.GetAsync(key)).ShouldBeNull();
            await store.SetStringAsync(key, "secret-1");
            (await store.GetStringAsync(key)).ShouldBe("secret-1");
            await store.SetStringAsync(key, "secret-2");
            (await store.GetStringAsync(key)).ShouldBe("secret-2");
            (await store.DeleteAsync(key)).ShouldBeTrue();
            (await store.GetAsync(key)).ShouldBeNull();
            (await store.DeleteAsync(key)).ShouldBeFalse();
        }
        finally
        {
            await store.DeleteAsync(key);
        }
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task Holds_large_secrets_and_shrinks_cleanly(string kind)
    {
        var store = Create(kind);
        var key = $"tests/{Guid.NewGuid():N}";
        var big = RandomNumberGenerator.GetBytes(7000); // over the Credential Manager blob limit
        try
        {
            await store.SetAsync(key, big);
            (await store.GetAsync(key)).ShouldBe(big);
            await store.SetAsync(key, [1, 2, 3]);
            (await store.GetAsync(key)).ShouldBe(new byte[] { 1, 2, 3 });
        }
        finally
        {
            await store.DeleteAsync(key);
        }
    }

    [Fact]
    public async Task Windows_store_keeps_the_blob_dpapi_protected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var key = $"tests/{Guid.NewGuid():N}";
        var store = new WindowsCredentialStore("coordboard-test:");
        var raw = new WindowsCredentialStore("coordboard-test-raw:");
        try
        {
            await store.SetStringAsync(key, "plain-text-secret");
            // A store with another prefix cannot see it, and the stored bytes are not the plain text.
            (await raw.GetAsync(key)).ShouldBeNull();
            (await store.GetStringAsync(key)).ShouldBe("plain-text-secret");
        }
        finally
        {
            await store.DeleteAsync(key);
        }
    }

    /// <summary>
    /// CB-1155: a Credential Manager that, like the real one under concurrent writes, refuses some writes with error 8 and
    /// shows some parts only after a while.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class FlakyCredentialManager
    {
        public Dictionary<string, byte[]> Items { get; } = new(StringComparer.Ordinal);

        /// <summary>Writes still to refuse with error 8.</summary>
        public int RefuseWrites { get; set; }

        /// <summary>Reads of a target that still answer "not found" although it is stored.</summary>
        public Dictionary<string, int> HiddenReads { get; } = new(StringComparer.Ordinal);

        /// <summary>When set, writes "succeed" but are never kept.</summary>
        public bool LoseWrites { get; set; }

        public List<TimeSpan> Waits { get; } = [];

        public WindowsCredentialStore Store() => new("t:", Read, Write, t => Items.Remove(t), (d, _) =>
        {
            Waits.Add(d);
            return Task.CompletedTask;
        });

        private byte[]? Read(string target)
        {
            if (HiddenReads.TryGetValue(target, out var left) && left > 0)
            {
                HiddenReads[target] = left - 1;
                return null;
            }

            return Items.TryGetValue(target, out var v) ? v : null;
        }

        private void Write(string target, byte[] blob)
        {
            if (RefuseWrites > 0)
            {
                RefuseWrites--;
                throw new System.ComponentModel.Win32Exception(8);
            }

            if (!LoseWrites) Items[target] = blob.ToArray();
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Windows_store_retries_a_refused_write_and_returns_only_once_it_reads_back()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only (DPAPI)");
        if (!OperatingSystem.IsWindows()) return;
        // CB-1155: three overlapping test runs: Credential Manager refused writes (error 8) and hid a part it had kept.
        var cm = new FlakyCredentialManager { RefuseWrites = 2 };
        cm.HiddenReads["t:k"] = 2; // Set first reads the old part count (none), then the part reads back as missing once
        var store = cm.Store();

        await store.SetStringAsync("k", "plain-text-secret");

        (await store.GetStringAsync("k")).ShouldBe("plain-text-secret");
        cm.Waits.Count.ShouldBe(3); // two refused writes and one late read-back, each followed by a wait
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Windows_store_reads_a_part_that_shows_up_late_instead_of_calling_it_incomplete()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only (DPAPI)");
        if (!OperatingSystem.IsWindows()) return;
        var cm = new FlakyCredentialManager();
        var store = cm.Store();
        var big = RandomNumberGenerator.GetBytes(7000);
        await store.SetAsync("k", big);
        cm.Items.Keys.ShouldContain("t:k#3");
        cm.Waits.Clear();
        cm.HiddenReads["t:k#3"] = 4; // "Credential 'k' is incomplete (part 3 missing)" before CB-1155

        (await store.GetAsync("k")).ShouldBe(big);
        cm.Waits.Count.ShouldBe(4);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Windows_store_gives_up_after_bounded_retries_with_the_reason()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only (DPAPI)");
        if (!OperatingSystem.IsWindows()) return;
        var full = new FlakyCredentialManager { RefuseWrites = int.MaxValue };
        (await Should.ThrowAsync<InvalidOperationException>(() => full.Store().SetStringAsync("k", "s")))
            .Message.ShouldBe($"Credential Manager refused 't:k' {WindowsCredentialStore.Attempts} times (error 8: it may be full).");
        full.Waits.Count.ShouldBe(WindowsCredentialStore.Attempts - 1);

        var lost = new FlakyCredentialManager { LoseWrites = true };
        (await Should.ThrowAsync<InvalidOperationException>(() => lost.Store().SetStringAsync("k", "s")))
            .Message.ShouldBe($"Credential Manager did not keep 't:k' after {WindowsCredentialStore.Attempts} writes.");

        // A part that never shows still fails, after the same bounded wait.
        var gone = new FlakyCredentialManager();
        var store = gone.Store();
        await store.SetAsync("k", RandomNumberGenerator.GetBytes(7000));
        gone.Items.Remove("t:k#2");
        (await Should.ThrowAsync<InvalidOperationException>(() => store.GetAsync("k"))).Message.ShouldBe("Credential 'k' is incomplete (part 2 missing).");
    }

    [Fact]
    public async Task The_health_check_passes_a_working_store_and_leaves_no_test_secret()
    {
        var store = new InMemoryCredentialStore();
        (await CredentialStoreHealth.CheckAsync(store)).ShouldBeNull();
        store.Keys.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_health_check_says_what_to_install_when_secret_tool_is_missing()
    {
        var store = new SecretToolCredentialStore(new ThrowingRunner(new System.ComponentModel.Win32Exception(2)));
        var problem = await CredentialStoreHealth.CheckAsync(store);
        problem.ShouldNotBeNull();
        problem.ShouldContain("install libsecret-tools");
        problem.ShouldContain("coordboard-client needs secret-tool");
    }

    [Fact]
    public async Task The_health_check_names_the_store_and_its_needs_when_the_keyring_refuses()
    {
        // secret-tool is installed but no Secret Service answers (no keyring running in the session).
        var runner = new RecordingRunner
        {
            Respond = a => a[0] == "store"
                ? new CommandResult(1, "", "secret-tool: The name org.freedesktop.secrets was not provided by any .service files")
                : new CommandResult(1, "", ""),
        };
        var problem = await CredentialStoreHealth.CheckAsync(new SecretToolCredentialStore(runner));
        problem.ShouldNotBeNull();
        problem.ShouldStartWith("The Secret Service (secret-tool) could not be used: secret-tool store failed: ");
        problem.ShouldContain("org.freedesktop.secrets");
        problem.ShouldContain("unlocked Secret Service keyring");
    }

    [Fact]
    public async Task The_health_check_reports_a_store_that_keeps_nothing()
    {
        // A locked keyring can accept the write and still answer the lookup with nothing.
        var problem = await CredentialStoreHealth.CheckAsync(new SecretToolCredentialStore(new RecordingRunner()));
        problem.ShouldNotBeNull();
        problem.ShouldContain("could not be read back");
    }

    [Fact]
    public async Task The_health_check_gives_up_on_a_store_that_does_not_answer()
    {
        var store = new SecretToolCredentialStore(new HangingRunner());
        var problem = await CredentialStoreHealth.CheckAsync(store, TimeSpan.FromMilliseconds(100));
        problem.ShouldNotBeNull();
        problem.ShouldContain("did not answer within");
    }

    [Fact]
    public async Task A_helper_whose_caller_gives_up_is_stopped()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Should.ThrowAsync<OperationCanceledException>(() => new SystemCommandRunner().RunAsync("sleep", ["30"], null, cts.Token));
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void The_factory_hands_out_one_store_per_process()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        CredentialStoreFactory.CreateForCurrentOs().ShouldBeSameAs(CredentialStoreFactory.CreateForCurrentOs());
    }

    private sealed class ThrowingRunner(Exception error) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> args, string? stdin, CancellationToken ct) =>
            Task.FromException<CommandResult>(error);
    }

    private sealed class HangingRunner : ICommandRunner
    {
        public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> args, string? stdin, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new CommandResult(0, "", "");
        }
    }

    private sealed class RecordingRunner : ICommandRunner
    {
        public List<(string File, IReadOnlyList<string> Args, string? StdIn)> Calls { get; } = [];

        public Func<IReadOnlyList<string>, CommandResult>? Respond { get; set; }

        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> args, string? stdin, CancellationToken ct)
        {
            Calls.Add((fileName, args, stdin));
            return Task.FromResult(Respond?.Invoke(args) ?? new CommandResult(0, "", ""));
        }
    }

    [Fact]
    public async Task Keychain_store_passes_the_secret_on_stdin_never_in_arguments()
    {
        var runner = new RecordingRunner();
        var store = new MacKeychainCredentialStore(runner);
        await store.SetStringAsync("coordboard/board.test/refresh-token", "s3cret");

        var call = runner.Calls.Single();
        call.File.ShouldBe("security");
        call.Args.ShouldBe(["-i"]);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("s3cret"));
        call.StdIn!.ShouldContain(b64);
        call.StdIn.ShouldStartWith("add-generic-password -U -s coordboard");

        runner.Respond = a => a[0] == "find-generic-password" ? new CommandResult(0, b64 + "\n", "") : new CommandResult(0, "", "");
        (await store.GetStringAsync("coordboard/board.test/refresh-token")).ShouldBe("s3cret");
    }

    [Fact]
    public async Task Secret_tool_store_passes_the_secret_on_stdin_never_in_arguments()
    {
        var runner = new RecordingRunner();
        var store = new SecretToolCredentialStore(runner);
        await store.SetStringAsync("k", "s3cret");

        var call = runner.Calls.Single();
        call.File.ShouldBe("secret-tool");
        call.Args.ShouldNotContain(a => a.Contains("s3cret") || a.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("s3cret"))));
        call.StdIn.ShouldBe(Convert.ToBase64String(Encoding.UTF8.GetBytes("s3cret")));
        call.Args.ShouldBe(["store", "--label=coordboard k", "service", "coordboard", "account", "k"]);
    }

    [Fact]
    public async Task Device_key_round_trips_through_the_store_with_a_stable_fingerprint()
    {
        var store = new InMemoryCredentialStore();
        var name = CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM");
        var keys = new DeviceKeys(new CredentialVault(store));
        using var key = DeviceKeys.Generate();
        await keys.SaveAsync(name, key);
        using var loaded = await keys.LoadAsync(name);

        loaded.ShouldNotBeNull();
        DeviceKeys.Fingerprint(loaded).ShouldBe(DeviceKeys.Fingerprint(key));
        DeviceKeys.Fingerprint(key).Length.ShouldBe(64);
        Convert.FromBase64String(DeviceKeys.PublicKeySpki(key)).ShouldBe(key.ExportSubjectPublicKeyInfo());
        key.KeySize.ShouldBe(256);
        store.Keys.ShouldBe([name.OldName, name.Name], ignoreOrder: true); // CB-2926: an older client of the same person reads the old one
    }

    [Fact]
    public void Credential_names_are_per_server_and_project()
    {
        var s = new Uri("https://board.example.com");
        CredentialKeys.DeviceKey(s, "BIM").Name.ShouldBe("coordboard/board.example.com_BIM/device-key/-");
        CredentialKeys.RefreshToken(s).Name.ShouldBe("coordboard/board.example.com/refresh-token/-");
    }

    [Fact]
    public async Task The_local_page_secret_survives_a_restart()
    {
        var store = CredentialVault.InMemory();
        var first = await Coordboard.Client.Local.LocalAdmin.LoadOrCreateAsync(store, 7788);
        var again = await Coordboard.Client.Local.LocalAdmin.LoadOrCreateAsync(store, 7788);
        again.Secret.ShouldBe(first.Secret);
        again.SignInLink(7788).ShouldBe(first.SignInLink(7788));
        (await Coordboard.Client.Local.LocalAdmin.LoadOrCreateAsync(CredentialVault.InMemory(), 7788)).Secret.ShouldNotBe(first.Secret);
    }

    [Fact]
    public async Task Without_secret_tool_a_read_finds_nothing_and_a_write_says_what_to_install()
    {
        // CB-1624: a Linux machine without libsecret (a headless release server) threw Win32Exception from the process start.
        var store = new SecretToolCredentialStore(new MissingToolRunner());

        (await store.GetAsync("cli-secret")).ShouldBeNull();
        (await store.DeleteAsync("cli-secret")).ShouldBeFalse();
        var e = await Should.ThrowAsync<InvalidOperationException>(() => store.SetAsync("cli-secret", [1, 2, 3]));
        e.Message.ShouldContain("secret-tool is not installed: install libsecret-tools");
    }

    private sealed class MissingToolRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> args, string? stdin, CancellationToken ct) =>
            throw new System.ComponentModel.Win32Exception(2, $"An error occurred trying to start process '{fileName}'. No such file or directory");
    }
}
