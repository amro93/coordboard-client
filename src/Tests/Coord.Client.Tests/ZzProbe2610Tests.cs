using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Coordboard.Client.Security;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2610 review probe, never merged: setup without a terminal and without --yes, with a value that is not valid.</summary>
public sealed class ZzProbe2610Tests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("cb-probe-").FullName;
    private readonly int _port = FreePort();

    public ZzProbe2610Tests() => File.WriteAllText(Path.Combine(_temp, "client.json"), $$"""{"port":{{_port}}}""");

    public void Dispose()
    {
        CredentialStoreFactory.CreateForCurrentOs().DeleteAsync(CredentialKeys.CliSecret(_port)).GetAwaiter().GetResult();
        Directory.Delete(_temp, recursive: true);
    }

    [Theory]
    [InlineData("no value at all", "")]
    [InlineData("server without http", "--server board.example.com --project ACP")]
    [InlineData("project key not valid", "--server http://127.0.0.1:1 --project A_B!")]
    [InlineData("app not known", "--server http://127.0.0.1:1 --project ACP --app nonsense")]
    [InlineData("server without http, with --yes", "--server board.example.com --project ACP --yes")]
    [InlineData("app not known, with --yes", "--server http://127.0.0.1:1 --project ACP --app nonsense --yes")]
    public async Task Ends_by_itself(string name, string args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _temp, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in (string[])[Path.Combine(AppContext.BaseDirectory, "coordboard-client.dll"), "setup", .. args.Split(' ', StringSplitOptions.RemoveEmptyEntries)])
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["COORDBOARD_CLIENT_CONFIG"] = Path.Combine(_temp, "client.json");
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var error = p.StandardError.ReadToEndAsync();
        var last = new Queue<string>();
        var lines = 0;
        var clock = Stopwatch.StartNew();
        // Stops reading after 5000 lines, so that a question asked for ever fills no memory.
        while (lines < 5000 && await p.StandardOutput.ReadLineAsync() is { } line)
        {
            lines++;
            last.Enqueue(line);
            if (last.Count > 6) last.Dequeue();
        }

        var ended = lines < 5000 && p.WaitForExit(30_000);
        if (!ended) p.Kill(entireProcessTree: true);
        var said = $"PROBE {name}: ended {ended}, exit {(ended ? p.ExitCode : -1)}, {lines} lines in {clock.Elapsed.TotalSeconds:0} s; last: {string.Join(" / ", last)} | error: {(await error).Trim()}";
        TestContext.Current.SendDiagnosticMessage(said);
        ended.ShouldBeTrue(said);
        p.ExitCode.ShouldNotBe(0, said);
        last.Last(l => l.Length > 0).ShouldStartWith("Guide: ", Case.Sensitive, said);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
