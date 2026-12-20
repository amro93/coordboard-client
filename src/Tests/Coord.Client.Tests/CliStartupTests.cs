using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Coordboard.Client;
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
        psi.Environment["COORDBOARD_CLIENT_CONFIG"] = Path.Combine(dir, "client.json");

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
