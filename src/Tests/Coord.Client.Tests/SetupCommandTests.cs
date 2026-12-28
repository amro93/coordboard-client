using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Coordboard.Client.Security;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2610: <c>coordboard-client setup</c> as an AI agent runs it: the real program without a terminal (nothing on
/// standard input, output to a pipe). It has to end by itself, with an exit code and a text that say how it went.
/// </summary>
public sealed class SetupCommandTests : IDisposable
{
    private const string Guide = "Guide: https://coordboard.com/setup-guide";

    private readonly string _temp = Directory.CreateTempSubdirectory("cb-setup-").FullName;
    private readonly int _port = FreePort();

    public SetupCommandTests()
    {
        // Its own config and port: never those of a client that really runs on this computer.
        File.WriteAllText(Path.Combine(_temp, "client.json"), $$"""{"port":{{_port}}}""");
        WriteKeyStore(_temp);
    }

    /// <summary>On Linux: a key store for one test only, in <paramref name="folder"/>. The client needs one, and a build machine has no keyring.</summary>
    internal static void WriteKeyStore(string folder)
    {
        if (!OperatingSystem.IsLinux()) return;
        var tool = Path.Combine(folder, "secret-tool");
        File.WriteAllText(tool, """
            #!/bin/sh
            f="$FAKE_KEYS/$(printf '%s' "$*" | sed 's/.*account //' | tr -c 'A-Za-z0-9\n' _)"
            case "$1" in store) cat > "$f";; lookup) [ -f "$f" ] && cat "$f";; clear) rm -f "$f";; esac

            """.Replace("\r\n", "\n", StringComparison.Ordinal));
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            // A refused setup leaves the secret of the test's own port in the real key store.
            CredentialVault.ForCurrentOs().DeleteAsync(CredentialKeys.CliSecret(_port)).GetAwaiter().GetResult();
        }

        Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public async Task Without_a_terminal_setup_ends_by_itself_and_reports_a_board_it_cannot_reach()
    {
        SkipOnMac();
        var (exit, output, _) = await RunAsync("--server", $"http://127.0.0.1:{FreePort()}", "--project", "ACP", "--folder", Path.Combine(_temp, "repo"), "--yes");

        exit.ShouldBe(1, output);
        output.ShouldContain("Step 6 of 6: Check");
        output.ShouldContain("Sign-in failed: ");
        output.ShouldContain("Setup did not finish: step 2 (Board and sign-in)");
        output.ShouldNotContain("Press Ctrl+C");
        output.TrimEnd().ShouldEndWith(Guide);
    }

    [Fact]
    public async Task A_missing_board_address_ends_setup_with_a_fix()
    {
        SkipOnMac();
        var (exit, output, _) = await RunAsync("--yes");

        exit.ShouldBe(2, output);
        output.ShouldContain("A board server URL is required");
        output.ShouldContain("Fix: name the board: coordboard-client setup --server");
        output.TrimEnd().ShouldEndWith(Guide);
    }

    [Fact]
    public async Task An_unknown_option_is_refused_before_anything_starts()
    {
        var (exit, output, error) = await RunAsync("--projct", "ACP", "--yes");

        exit.ShouldBe(2, output);
        output.ShouldBeEmpty();
        error.ShouldContain("Unknown option '--projct'. Did you mean --project?");
        error.ShouldContain("Fix: ");
        error.TrimEnd().ShouldEndWith(Guide);
    }

    [Theory]
    [InlineData("--server board.example.com --project ACP", "--server must be")]
    [InlineData("--server http://127.0.0.1:1 --project A_B!", "--project: ")]
    [InlineData("--server http://127.0.0.1:1 --project ACP --app nonsense", "--app must be one of")]
    [InlineData("--server http://127.0.0.1:1 --project ACP --folder my-project", "--folder must be a full path")]
    public async Task A_value_that_is_not_valid_ends_setup_also_without_yes(string args, string cause)
    {
        var (exit, output, error) = await RunAsync(args.Split(' '));

        exit.ShouldBe(2, output);
        error.ShouldStartWith(cause);
        error.TrimEnd().ShouldEndWith(Guide);
    }

    [Fact]
    public async Task A_client_json_with_a_value_that_is_not_valid_ends_setup_too()
    {
        SkipOnMac();
        await File.WriteAllTextAsync(Path.Combine(_temp, "client.json"), $$"""{"port":{{_port}},"server":"https://board.test","project":"A_B!"}""");

        var (exit, output, _) = await RunAsync();

        exit.ShouldBe(2, output[..Math.Min(output.Length, 4000)]);
        output.TrimEnd().ShouldEndWith(Guide);
    }

    [Fact]
    public async Task A_client_that_runs_already_is_no_success()
    {
        SkipOnMac();
        // What a running client answers on its port to somebody without the page's secret.
        using var running = new HttpListener();
        running.Prefixes.Add($"http://127.0.0.1:{_port}/");
        running.Start();
        var answering = Task.Run(async () =>
        {
            while (true)
            {
                var c = await running.GetContextAsync();
                c.Response.StatusCode = 401;
                await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("open the sign-in link the client printed"));
                c.Response.Close();
            }
        });

        var (exit, output, error) = await RunAsync("--server", "https://board.test", "--project", "ACP", "--yes");

        exit.ShouldBe(2, output);
        error.ShouldContain("Setup did nothing");
        error.ShouldContain("Fix: stop the running client");
        error.TrimEnd().ShouldEndWith(Guide);
        running.Stop();
        await Should.ThrowAsync<Exception>(answering);
    }

    private static void SkipOnMac() => Assert.SkipWhen(OperatingSystem.IsMacOS(), "the login keychain may ask the person at the computer");

    private async Task<(int Exit, string Output, string Error)> RunAsync(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _temp, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in (string[])[Path.Combine(AppContext.BaseDirectory, "coordboard-client.dll"), "setup", .. args])
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["COORDBOARD_CLIENT_CONFIG"] = Path.Combine(_temp, "client.json");
        psi.Environment["FAKE_KEYS"] = _temp;
        psi.Environment["PATH"] = _temp + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await p.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            Assert.Fail($"setup was still running after 2 minutes:\n{await output}");
        }

        return (p.ExitCode, await output, await error);
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
