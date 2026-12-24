using System.Diagnostics;
using System.Security.Cryptography;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2910: the move to the new names (CB-1968) in the real Windows Credential Manager, with everything a client keeps there:
/// update, rollback, update again, a second start and the clean-up. The older build is played by the store itself under the
/// old names. Only on a Windows build machine, never on somebody's computer, and under a prefix of its own.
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
        if (!OperatingSystem.IsWindows() || !OnABuildMachine) return;
        var store = new WindowsCredentialStore(_prefix);
        foreach (var name in CredentialNameMove.NamesOf(Config()))
        {
            store.DeleteAsync(name.OldName).GetAwaiter().GetResult();
            store.DeleteAsync(name.Name).GetAwaiter().GetResult();
        }
    }

    private static bool OnABuildMachine => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is "true";

    [Fact]
    public async Task Everything_a_client_saved_survives_update_rollback_and_update_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && OnABuildMachine, "only on a Windows build machine: it writes to the real Credential Manager");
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

        // 2. Going back within the waiting time: the older build finds everything, the renewed sign-in too, and renews it again.
        await OlderShouldHoldAsync("after the rollback");
        saved[signIn] = RandomNumberGenerator.GetBytes(900);
        await older.SetAsync(signIn.OldName, saved[signIn], ct);

        // 3. The update again: only what the older build changed is copied. A second start copies nothing.
        (await new CredentialVault(new WindowsCredentialStore(_prefix)).CopyOldNamesAsync(names, ct)).Done.ShouldBe([signIn]);
        var second = await new CredentialVault(new WindowsCredentialStore(_prefix)).CopyOldNamesAsync(names, ct);
        second.Done.ShouldBeEmpty();
        second.Failed.ShouldBeEmpty();
        await ShouldHoldAsync("after the second update");

        // 4. The old names stay for the waiting time, and go after it.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        List<string> log = [];
        var cleanUp = CredentialNameMove.DeleteOldNamesWhenSafeAsync(new CredentialVault(new WindowsCredentialStore(_prefix)), Config, null, false, clock, log.Add, ct);
        clock.Advance(CredentialNameMove.DeleteAfter - TimeSpan.FromSeconds(1));
        cleanUp.IsCompleted.ShouldBeFalse();
        await OlderShouldHoldAsync("just before the clean-up");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await cleanUp).ShouldBeTrue();
        log.Count(l => l.EndsWith("old name removed", StringComparison.Ordinal)).ShouldBe(names.Count, string.Join('\n', log));
        await ShouldHoldAsync("after the clean-up");
        foreach (var name in names) (await older.GetAsync(name.OldName, ct)).ShouldBeNull($"an older build finds nothing any more: {name.OldName}");

        // Credential Manager's own list: the new names only, no part of a longer secret left over.
        Listed().ShouldBe(names.Select(n => n.Name), ignoreOrder: true);
        foreach (var name in names) (await updated.DeleteAsync(name, ct)).ShouldBeTrue();
        Listed().ShouldBeEmpty();
    }
}
