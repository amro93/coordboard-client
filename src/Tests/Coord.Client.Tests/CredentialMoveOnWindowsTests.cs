using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Coordboard.Client.Config;
using Coordboard.Client.Security;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2911: the copy of the saved secrets to their new names (CB-1968) in the real Windows Credential Manager, with everything
/// a client keeps there: update, rollback, update again, a second start, a sign-out in an older client and the removal. The
/// older build is played by the store itself under the old names, which stay (CB-2926). Only on a Windows machine that GitHub
/// lends for one run, never on somebody's computer, and under a prefix of its own.
/// </summary>
public sealed class CredentialMoveOnWindowsTests : IDisposable
{
    private readonly string _prefix = $"coordboard-test-{Guid.NewGuid():N}:";

    private static ClientConfig Config()
    {
        var config = new ClientConfig { Server = "https://board.test", Project = "BIM" };
        config.MergeWorker.CredentialHandle = "merge-1";
        config.Agents["claude-1"] = new AgentLocalConfig { App = "claude-code" };
        config.Agents["kilo-1"] = new AgentLocalConfig { App = "kilo-code" };
        return config;
    }

    /// <summary>The names Credential Manager itself lists under this test's prefix, with the parts of long secrets (#1, #2).</summary>
    private List<string> Listed()
    {
        using var p = Process.Start(new ProcessStartInfo("cmdkey.exe", ["/list"]) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        var lines = p.StandardOutput.ReadToEnd().Split('\n');
        p.WaitForExit();
        return [.. lines.Where(l => l.Contains(_prefix, StringComparison.Ordinal)).Select(l => l[(l.IndexOf(_prefix, StringComparison.Ordinal) + _prefix.Length)..].Trim())];
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows() || !OnGitHubsMachine) return;
        RemoveAllAsync().GetAwaiter().GetResult();
        Listed().ShouldBeEmpty("the test leaves nothing in Credential Manager");
    }

    /// <summary>
    /// Removes whatever is listed under this test's prefix, also a part of a long secret whose first part is not there: a test
    /// may have ended in the middle of a write. Each entry is made a short secret of its own first, which the store can delete.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task RemoveAllAsync()
    {
        var store = new WindowsCredentialStore(_prefix);
        foreach (var name in Listed())
        {
            await store.SetAsync(name, []);
            await store.DeleteAsync(name);
        }
    }

    /// <summary>
    /// A machine of GitHub's own, for one run. Three variables together, which its runner sets: one that somebody has set on
    /// their own computer is not enough, and neither is a runner that a person installed (that one is "self-hosted").
    /// </summary>
    private static bool OnGitHubsMachine =>
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is "true"
        && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") is "github-hosted"
        && Environment.GetEnvironmentVariable("GITHUB_RUN_ID") is { Length: > 0 };

    private const string OnlyThere = "only on GitHub's own Windows machines: it writes to the real Credential Manager";

    [Fact]
    public async Task The_clean_up_of_these_tests_also_removes_a_part_without_its_first_part()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && OnGitHubsMachine, OnlyThere);
        if (!OperatingSystem.IsWindows()) return;
        var store = new WindowsCredentialStore(_prefix);
        await store.SetAsync("long", RandomNumberGenerator.GetBytes(5000), TestContext.Current.CancellationToken);
        await store.SetAsync("half#1", RandomNumberGenerator.GetBytes(100), TestContext.Current.CancellationToken); // as after a write that was cut off
        Listed().Count.ShouldBeGreaterThan(2);

        await RemoveAllAsync();

        Listed().ShouldBeEmpty();
    }

    [Fact]
    public async Task Everything_a_client_saved_survives_update_rollback_and_update_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && OnGitHubsMachine, OnlyThere);
        if (!OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var older = new WindowsCredentialStore(_prefix); // the build before CB-1968: the same store, the old names
        var names = CredentialNameMove.NamesOf(Config());
        names.Count.ShouldBe(8); // page, sign-in, device key, merge, and an agent secret and a Kilo password for two agents
        var signIn = CredentialKeys.RefreshToken(new Uri("https://board.test"));
        // The sign-in is long enough to be split over several entries.
        var saved = names.ToDictionary(n => n, n => RandomNumberGenerator.GetBytes(n == signIn ? 5000 : 138));
        foreach (var (name, secret) in saved) await older.SetAsync(name.OldName, secret, ct);
        Listed().Count.ShouldBeGreaterThan(names.Count, "Credential Manager itself lists every name, and the parts of the long one");

        async Task ShouldHoldAsync(string when)
        {
            var client = new CredentialVault(new WindowsCredentialStore(_prefix));
            foreach (var (name, secret) in saved) (await client.GetAsync(name, ct)).ShouldBe(secret, $"{when}: {name}");
        }

        async Task OlderShouldHoldAsync(string when)
        {
            foreach (var (name, secret) in saved) (await older.GetAsync(name.OldName, ct)).ShouldBe(secret, $"{when}: {name.OldName}");
        }

        // 1. The update: the first start copies all of it. The client renews its sign-in, as it does all the time.
        var updated = new CredentialVault(new WindowsCredentialStore(_prefix));
        var copied = await updated.CopyOldNamesAsync(names, ct);
        copied.Failed.ShouldBeEmpty();
        copied.Done.ShouldBe(names, ignoreOrder: true);
        saved[signIn] = RandomNumberGenerator.GetBytes(4200);
        await updated.SetAsync(signIn, saved[signIn], ct);
        await ShouldHoldAsync("after the update");

        // 2. Going back: the older build finds everything, the renewed sign-in too, and renews it again.
        await OlderShouldHoldAsync("after the rollback");
        saved[signIn] = RandomNumberGenerator.GetBytes(900);
        await older.SetAsync(signIn.OldName, saved[signIn], ct);

        // 3. The update again: only what the older build changed is copied. A second start copies nothing.
        (await new CredentialVault(new WindowsCredentialStore(_prefix)).CopyOldNamesAsync(names, ct)).Done.ShouldBe([signIn]);
        var second = await new CredentialVault(new WindowsCredentialStore(_prefix)).CopyOldNamesAsync(names, ct);
        second.Done.ShouldBeEmpty();
        second.Failed.ShouldBeEmpty();
        await ShouldHoldAsync("after the second update");

        // 4. Both names are there, each once: no part is left of the longer sign-ins from before.
        Listed().ShouldBe(names.SelectMany(n => new[] { n.OldName, n.Name }), ignoreOrder: true);

        // 5. Signed out in the older build: the next start doesn't bring the sign-in back by its new name. The rest stays.
        (await older.DeleteAsync(signIn.OldName, ct)).ShouldBeTrue();
        saved.Remove(signIn);
        var third = new CredentialVault(new WindowsCredentialStore(_prefix));
        (await third.CopyOldNamesAsync(names, ct)).Failed.ShouldBeEmpty();
        (await third.GetAsync(signIn, ct)).ShouldBeNull();
        await ShouldHoldAsync("after the sign-out");
        await OlderShouldHoldAsync("after the sign-out");
        Listed().ShouldBe(saved.Keys.SelectMany(n => new[] { n.OldName, n.Name }), ignoreOrder: true);

        // 6. Removing a secret removes it under both names.
        foreach (var name in saved.Keys) (await third.DeleteAsync(name, ct)).ShouldBeTrue();
        Listed().ShouldBeEmpty();
    }
}
