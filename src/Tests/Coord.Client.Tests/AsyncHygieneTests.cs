using System.Diagnostics;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// Async hygiene (Phase 8): the app takes an awaited LocalAdmin instead of blocking at build; a child that floods stderr
/// is drained concurrently (GitCli with a flooding helper and FakeAgent "stderr_flood"); kills wait for exit.
/// </summary>
public sealed class AsyncHygieneTests
{
    private sealed class CountingStore : ICredentialStore
    {
        public int Reads;
        public int Writes;

        public string Name => "counting";

        public Task<byte[]?> GetAsync(string key, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult<byte[]?>(null);
        }

        public Task SetAsync(string key, byte[] secret, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Writes);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(false);
    }

    private static WebApplication BuildApp(ClientOverrides o) => ClientApp.Build([], o);

    [Fact]
    public async Task Building_the_app_uses_the_given_admin_without_touching_the_credential_store()
    {
        var store = new CountingStore();
        var admin = new LocalAdmin("admin-secret", "cli-secret");
        var app = BuildApp(new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig()),
            CredentialStore = new CredentialVault(store),
            Admin = admin,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await using (app)
        {
            app.Services.GetRequiredService<LocalAdmin>().ShouldBeSameAs(admin);
            store.Reads.ShouldBe(0, "LocalAdmin.LoadOrCreateAsync is awaited by Program, not blocked on in ClientApp.Build");
        }
    }

    [Fact]
    public async Task Building_without_an_admin_does_not_block_on_the_credential_store()
    {
        var store = new CountingStore();
        var app = BuildApp(new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig()),
            CredentialStore = new CredentialVault(store),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await using (app)
        {
            var admin = app.Services.GetRequiredService<LocalAdmin>();
            admin.CliSecret.ShouldNotBeNullOrEmpty();
            store.Reads.ShouldBe(0);
        }
    }

    [Fact]
    public void GitCli_drains_a_child_that_floods_stderr_and_still_reads_stdout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "uses a #!/bin/sh helper");
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("cb-git-flood-").FullName;
        try
        {
            var helper = Path.Combine(dir, "flood-git");
            // 3000 lines (~400 KB) on stderr, more than a pipe buffer; stdout is a short answer.
            File.WriteAllText(helper, "#!/bin/sh\ni=0\nwhile [ $i -lt 3000 ]; do echo \"flood $i xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\" >&2; i=$((i+1)); done\necho ok\n");
            File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var watch = Stopwatch.StartNew();
            var output = new GitCli(TimeSpan.FromSeconds(15), helper).Run(dir, "status");

            output.ShouldBe("ok");
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "stderr is drained while the child writes");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GitCli_kills_and_reaps_a_helper_that_hangs_past_its_timeout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "uses a #!/bin/sh helper");
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("cb-git-hang-").FullName;
        try
        {
            var helper = Path.Combine(dir, "hang-git");
            var pidFile = Path.Combine(dir, "pid");
            File.WriteAllText(helper, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep 30\n");
            File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var watch = Stopwatch.StartNew();
            new GitCli(TimeSpan.FromMilliseconds(300), helper).Run(dir, "status").ShouldBeNull();

            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
            var pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            var gone = false;
            for (var i = 0; i < 60 && !gone; i++)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    Thread.Sleep(50);
                }
                catch (ArgumentException)
                {
                    gone = true;
                }
            }

            gone.ShouldBeTrue($"the killed helper (pid {pid}) is still running");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
