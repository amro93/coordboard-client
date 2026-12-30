using System.Diagnostics;
using System.Text.RegularExpressions;
using Coordboard.Client.Hosting;

namespace Coord.Client.Tests;

public sealed class ClientInstanceLockTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"coordboard-lock-{Guid.NewGuid():N}");

    private string Config => Path.Combine(_dir, "client.json");

    [Fact]
    public void A_second_start_with_the_same_config_does_not_get_the_lock()
    {
        using var first = ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero);
        first.ShouldNotBeNull();
        first.Path.ShouldBe(Path.Combine(_dir, ClientInstanceLock.FileName));

        ClientInstanceLock.TryAcquire(Config, TimeSpan.FromMilliseconds(300)).ShouldBeNull();
    }

    [Fact]
    public void The_lock_is_free_again_once_the_client_lets_go()
    {
        ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero)!.Dispose();
        using var again = ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero);
        again.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_start_waits_for_a_client_that_is_handing_over()
    {
        var first = ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero)!;
        var release = Task.Run(async () =>
        {
            await Task.Delay(300);
            first.Dispose();
        });

        using var next = ClientInstanceLock.TryAcquire(Config, TimeSpan.FromSeconds(5));
        await release;
        next.ShouldNotBeNull();
    }

    [Fact]
    public void Clients_with_different_configs_run_side_by_side()
    {
        using var a = ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero);
        using var b = ClientInstanceLock.TryAcquire(Path.Combine(_dir, "other", "client.json"), TimeSpan.Zero);
        a.ShouldNotBeNull();
        b.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_crashed_client_frees_the_lock_for_a_start_that_already_waits()
    {
        // CB-1255: a killed process never disposes anything; the OS lets go of its lock. Another process holds it here.
        Directory.CreateDirectory(_dir);
        var path = ClientInstanceLock.PathFor(Config);
        ProcessStartInfo hold;
        if (OperatingSystem.IsWindows())
        {
            hold = new ProcessStartInfo("powershell", ["-NoProfile", "-NonInteractive", "-Command",
                $"$f = [IO.File]::Open('{path}', 'OpenOrCreate', 'ReadWrite', 'None'); Write-Output locked; Start-Sleep 120"]);
        }
        else
        {
            Assert.SkipWhen(!File.Exists("/usr/bin/flock") && !File.Exists("/bin/flock"), "flock (util-linux) is not installed here");
            hold = new ProcessStartInfo("flock", ["-x", path, "-c", "echo locked; sleep 120"]);
        }

        hold.RedirectStandardOutput = true;
        hold.UseShellExecute = false;
        using var holder = Process.Start(hold)!;
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            (await holder.StandardOutput.ReadLineAsync(patience.Token))?.Trim().ShouldBe("locked");
            ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero).ShouldBeNull();

            var crash = Task.Run(async () =>
            {
                await Task.Delay(300);
                holder.Kill(entireProcessTree: true);
            });
            using var next = ClientInstanceLock.TryAcquire(Config, TimeSpan.FromSeconds(20));
            await crash;
            next.ShouldNotBeNull();
        }
        finally
        {
            if (!holder.HasExited)
            {
                holder.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    public void Only_a_start_of_the_client_comes_as_far_as_the_store_check_and_the_lock()
    {
        // CB-1255: a run, mcp or wait the client starts itself must never wait for the lock its own client holds.
        var source = File.ReadAllText(ProgramSource());
        var others = Regex.Matches(source, @"^\s*case ""([a-z-]+)""", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        foreach (var command in new[] { "run", "mcp", "link", "wait", "status", "update" })
        {
            others.ShouldContain(command);
        }

        others.ShouldAllBe(c => c != "serve" && c != "setup" && c != "connect" && c != "enroll");
        var refusesOthers = source.LastIndexOf("else if (command is not (\"serve\" or \"setup\"))", StringComparison.Ordinal);
        var storeCheck = source.IndexOf("startupCredentials.CheckAsync()", StringComparison.Ordinal);
        var takesLock = source.IndexOf("ClientInstanceLock.TryAcquire(", StringComparison.Ordinal);
        refusesOthers.ShouldBeGreaterThan(source.LastIndexOf("    case \"", StringComparison.Ordinal));
        storeCheck.ShouldBeGreaterThan(refusesOthers);
        takesLock.ShouldBeGreaterThan(storeCheck);
    }

    private static string ProgramSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Client", "Coordboard.Client", "Program.cs");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("src/Client/Coordboard.Client/Program.cs above the test folder");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
