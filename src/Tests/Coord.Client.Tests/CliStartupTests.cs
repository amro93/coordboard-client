using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Coordboard.Client;
using Coordboard.Client.Hosting;
using Coordboard.Client.Update;

namespace Coord.Client.Tests;

/// <summary>CB-2083: the real client process prints its version or refuses an unknown option and starts nothing.</summary>
public sealed class CliStartupTests
{
    private static string ClientExe()
    {
        var name = OperatingSystem.IsWindows() ? "coordboard-client.exe" : "coordboard-client";
        var exe = Path.Combine(AppContext.BaseDirectory, name);
        File.Exists(exe).ShouldBeTrue($"expected the client apphost beside the tests at {exe}");
        return exe;
    }

    private static (int ExitCode, string StdOut, string StdErr, string Dir) Run(params string[] args)
    {
        var dir = Directory.CreateTempSubdirectory("cb-2083-").FullName;
        return RunIn(dir, Path.Combine(dir, "client.json"), args);
    }

    private static (int ExitCode, string StdOut, string StdErr, string Dir) RunIn(string dir, string configPath, string[] args)
    {
        var psi = new ProcessStartInfo(ClientExe())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = dir,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        // Never trampoline to the user's installed build and never touch the user's client.json: a temp config path is
        // all the run may know about, so anything the client starts would leave files here.
        psi.Environment[ClientBuilds.NoTrampolineVariable] = "1";
        psi.Environment["COORDBOARD_CLIENT_CONFIG"] = configPath;

        using var process = Process.Start(psi).ShouldNotBeNull();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            throw new Xunit.Sdk.XunitException($"coordboard-client {string.Join(' ', args)} did not exit within 30 s");
        }

        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult(), dir);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool IsListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, port).Wait(TimeSpan.FromMilliseconds(500)) && client.Connected;
        }
        catch (Exception ex) when (ex is SocketException or AggregateException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("version")]
    public void Version_prints_one_line_and_starts_no_client(string command)
    {
        var (exitCode, stdout, stderr, dir) = Run(command);
        try
        {
            exitCode.ShouldBe(0, stderr);
            stdout.ShouldBe(VersionCommand.Text() + Environment.NewLine);
            stderr.ShouldBeEmpty();
            Directory.EnumerateFileSystemEntries(dir).ShouldBeEmpty("the version command must start nothing and save nothing");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Unknown_option_is_refused_and_starts_no_listener()
    {
        var port = FreePort();
        var (exitCode, stdout, stderr, dir) = Run("--bogus", "--port", port.ToString());
        try
        {
            exitCode.ShouldBe(2);
            stdout.ShouldBeEmpty();
            stderr.ShouldContain("Unknown option '--bogus'");
            stderr.ShouldContain("coordboard-client help");
            Directory.EnumerateFileSystemEntries(dir).ShouldBeEmpty("a refused option must not save a config or a port");
            IsListening(port).ShouldBeFalse("a refused option must not start the client's listener");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_broken_client_json_ends_with_one_plain_line_and_the_file_is_left_as_it_was()
    {
        // CB-2611: no stack trace; the file is never overwritten.
        var dir = Directory.CreateTempSubdirectory("cb-2611-").FullName;
        var config = Path.Combine(dir, "client.json");
        File.WriteAllText(config, "{oops");
        try
        {
            var (exitCode, stdout, stderr, _) = RunIn(dir, config, ["status"]);
            exitCode.ShouldBe(2, stderr);
            stdout.ShouldBeEmpty();
            stderr.ShouldContain("is not valid JSON");
            stderr.ShouldContain(config);
            stderr.ShouldNotContain("Unhandled exception");
            stderr.ShouldNotContain("   at ");
            File.ReadAllText(config).ShouldBe("{oops");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_settings_folder_that_cannot_be_used_ends_with_one_plain_line()
    {
        // CB-2611: the settings folder is a file here, so no client can keep its lock or settings in it.
        var dir = Directory.CreateTempSubdirectory("cb-2611-").FullName;
        var blocker = Path.Combine(dir, "blocker");
        File.WriteAllText(blocker, "not a folder");
        try
        {
            var (exitCode, stdout, stderr, _) = RunIn(dir, Path.Combine(blocker, "client.json"), ["setup"]);
            exitCode.ShouldBe(2, stderr);
            stdout.ShouldBeEmpty();
            stderr.ShouldContain("The settings folder");
            stderr.ShouldNotContain("Unhandled exception");
            stderr.ShouldNotContain("   at ");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_missing_settings_folder_under_a_file_ends_with_one_plain_line_on_every_system()
    {
        // CB-2611: the folder does not exist yet and its parent is a file: setup says so and creates nothing.
        var dir = Directory.CreateTempSubdirectory("cb-2611-").FullName;
        var blocker = Path.Combine(dir, "blocker");
        File.WriteAllText(blocker, "not a folder");
        try
        {
            var (exitCode, stdout, stderr, _) = RunIn(dir, Path.Combine(blocker, "coordboard", "client.json"), ["setup"]);
            exitCode.ShouldBe(2, stderr);
            stdout.ShouldBeEmpty();
            stderr.ShouldContain("The settings folder");
            stderr.ShouldNotContain("Unhandled exception");
            stderr.ShouldNotContain("   at ");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_missing_settings_folder_under_a_read_only_folder_ends_with_one_plain_line()
    {
        // CB-2611 (fresh computer: no ~/.config/coordboard and no write access to ~/.config). Linux only: Windows has no
        // read-only bit for folders here, and a root user writes anywhere, so there the test has nothing to show.
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;
        var dir = Directory.CreateTempSubdirectory("cb-2611-").FullName;
        var readOnly = Path.Combine(dir, "config");
        Directory.CreateDirectory(readOnly);
        File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var (exitCode, stdout, stderr, _) = RunIn(dir, Path.Combine(readOnly, "coordboard", "client.json"), ["setup"]);
            exitCode.ShouldBe(2, stderr);
            stdout.ShouldBeEmpty();
            stderr.ShouldContain("The settings folder");
            stderr.ShouldNotContain("Unhandled exception");
            stderr.ShouldNotContain("   at ");
            Directory.Exists(Path.Combine(readOnly, "coordboard")).ShouldBeFalse();
        }
        finally
        {
            File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("cli", "clear-path", "kilo-code")]
    [InlineData("remove", "--project", "TWO")]
    [InlineData("merge-key", "generate", "--project", "ONE")]
    [InlineData("merge-key", "set-handle", "--project", "ONE", "--handle", "merge-one")]
    [InlineData("merge-key", "enable", "--project", "ONE")]
    [InlineData("merge-key", "disable", "--project", "ONE")]
    [InlineData("merge-key", "set-workdir", "--project", "ONE", "--dir", "/")]
    [InlineData("headless-rules", "revoke")]
    [InlineData("card-commands", "revoke", "--project", "ONE")]
    public void A_command_that_saves_ends_with_one_plain_line_in_a_read_only_settings_folder(params string[] args)
    {
        // CB-2687: client.json can be read there but not written.
        InReadOnlyFolder((dir, config) =>
        {
            var before = File.ReadAllText(config);
            var (exitCode, stdout, stderr, _) = RunIn(dir, config, args);
            exitCode.ShouldBe(2, stderr);
            stdout.ShouldBeEmpty();
            OneLine(stderr).ShouldStartWith($"The settings folder {Path.GetDirectoryName(config)} can't be used.");
            File.ReadAllText(config).ShouldBe(before);
        });
    }

    [Theory]
    [InlineData("cli", "status")]
    [InlineData("cli", "status", "all")]
    [InlineData("merge-key", "--project", "ONE")]
    [InlineData("merge-key", "status", "--project", "ONE")]
    [InlineData("headless-rules", "show")]
    [InlineData("card-commands", "show", "--project", "ONE")]
    public void A_command_that_only_reads_still_works_in_a_read_only_settings_folder(params string[] args)
    {
        InReadOnlyFolder((dir, config) =>
        {
            var (exitCode, stdout, stderr, _) = RunIn(dir, config, args);
            exitCode.ShouldBe(0, stderr);
            stdout.ShouldNotBeEmpty();
        });
    }

    [Fact]
    public void Cli_status_lists_the_apps_with_and_without_a_word_after_it()
    {
        var (exitCode, stdout, stderr, _) = Run("cli", "status");
        exitCode.ShouldBe(0, stderr);
        Apps(stdout).ShouldContain("claude-code");
        var (withWord, stdoutWithWord, stderrWithWord, _) = Run("cli", "status", "all");
        withWord.ShouldBe(0, stderrWithWord);
        Apps(stdout).ShouldBe(Apps(stdoutWithWord));

        static string[] Apps(string list) => [.. list.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(':')[0])];
    }

    [Theory]
    [InlineData("cli")]
    [InlineData("cli", "set-path")]
    [InlineData("cli", "clear-path")]
    [InlineData("cli", "install")]
    public void A_cli_command_without_its_app_prints_the_usage(params string[] args)
    {
        var (exitCode, stdout, stderr, _) = Run(args);
        exitCode.ShouldBe(2);
        stdout.ShouldBeEmpty();
        OneLine(stderr).ShouldStartWith("usage: coordboard-client cli set-path");
    }

    [Fact]
    public void Launchers_for_a_read_only_folder_end_with_one_plain_line()
    {
        InReadOnlyFolder((dir, config) =>
        {
            var folder = Path.GetDirectoryName(config)!;
            foreach (var target in new[] { folder, Path.Combine(folder, "new") })
            {
                var (exitCode, stdout, stderr, _) = RunIn(dir, Path.Combine(dir, "client.json"), ["aliases", "--dir", target]);
                exitCode.ShouldBe(2, stderr);
                stdout.ShouldBeEmpty();
                OneLine(stderr).ShouldStartWith("The launchers can't be written: ");
                stderr.ShouldContain($"Give this user write access to {target}, or pass --dir with another folder.");
            }
        });
    }

    [Fact]
    public void Launchers_for_a_folder_under_a_file_end_with_one_plain_line_on_every_system()
    {
        var dir = Directory.CreateTempSubdirectory("cb-2687-").FullName;
        var blocker = Path.Combine(dir, "blocker");
        File.WriteAllText(blocker, "not a folder");
        try
        {
            var (exitCode, stdout, stderr, _) = RunIn(dir, Path.Combine(dir, "client.json"), ["aliases", "--dir", Path.Combine(blocker, "bin")]);
            exitCode.ShouldBe(2, stderr);
            stdout.ShouldBeEmpty();
            OneLine(stderr).ShouldStartWith("The launchers can't be written: ");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string OneLine(string text)
    {
        text.TrimEnd().Split('\n').Length.ShouldBe(1, text);
        return text;
    }

    /// <summary>A settings folder that can be read but not written, with two projects in its client.json. Linux only, and not as
    /// root: see the test above.</summary>
    private static void InReadOnlyFolder(Action<string, string> test)
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;
        var dir = Directory.CreateTempSubdirectory("cb-2687-").FullName;
        var readOnly = Path.Combine(dir, "config");
        Directory.CreateDirectory(readOnly);
        var config = Path.Combine(readOnly, "client.json");
        File.WriteAllText(config, """
            {
              "server": "http://127.0.0.1:9", "project": "ONE",
              "projects": [{ "server": "http://127.0.0.1:9", "project": "TWO" }],
              "agentClis": { "kilo-code": { "path": "/nowhere/kilo" } }
            }
            """);
        File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            test(dir, config);
        }
        finally
        {
            File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_read_only_command_is_not_refused_while_a_running_client_holds_its_lock()
    {
        // CB-2611 review: a running client holds client.lock exclusively; that must not look like a broken settings folder.
        var dir = Directory.CreateTempSubdirectory("cb-2611-").FullName;
        var config = Path.Combine(dir, "client.json");
        File.WriteAllText(config, "{}");
        var held = new FileStream(ClientInstanceLock.PathFor(config), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var (_, _, stderr, _) = RunIn(dir, config, ["status"]);
            stderr.ShouldNotContain("can't be used");
            stderr.ShouldNotContain("Unhandled exception");
        }
        finally
        {
            held.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_start_waits_for_a_client_that_is_just_ending()
    {
        // CB-2611 review: the instance lock still waits for the old client to let go (an update or a restart).
        var dir = Directory.CreateTempSubdirectory("cb-2611-").FullName;
        var config = Path.Combine(dir, "client.json");
        var held = new FileStream(ClientInstanceLock.PathFor(config), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(800);
            held.Dispose();
        });
        try
        {
            using var acquired = ClientInstanceLock.TryAcquire(config, TimeSpan.FromSeconds(5));
            acquired.ShouldNotBeNull("a start must wait for a client that is ending, not refuse at once");
        }
        finally
        {
            await release;
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Unknown_option_after_known_options_is_refused()
    {
        var (exitCode, stdout, stderr, dir) = Run("--config", Path.Combine("sub", "client.json"), "--bogus");
        try
        {
            exitCode.ShouldBe(2);
            stdout.ShouldBeEmpty();
            stderr.ShouldContain("Unknown option '--bogus'");
            Directory.EnumerateFileSystemEntries(dir).ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
