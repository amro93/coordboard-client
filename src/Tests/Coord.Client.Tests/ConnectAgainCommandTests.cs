using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Security;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3224 with the real program, as a new owner meets it: <c>connect</c> in one window, its code runs out, and the same
/// command in a second window while the first one still runs. The board is a small stand-in on this computer.
/// </summary>
public sealed class ConnectAgainCommandTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("cb-again-").FullName;
    private readonly int _port = SetupCommandTests.FreePort();
    private readonly int _boardPort = SetupCommandTests.FreePort();
    private readonly HttpListener _board = new();
    private readonly ConcurrentQueue<string> _calls = new();
    private int _codes;
    private volatile string? _approved;

    public ConnectAgainCommandTests()
    {
        File.WriteAllText(Path.Combine(_temp, "client.json"), $$"""{"port":{{_port}}}""");
        SetupCommandTests.WriteKeyStore(_temp);
        _board.Prefixes.Add($"http://127.0.0.1:{_boardPort}/");
        _board.Start();
        _ = Task.Run(ServeAsync);
    }

    private Uri Board => new($"http://127.0.0.1:{_boardPort}");

    public void Dispose()
    {
        _board.Stop();
        if (OperatingSystem.IsWindows())
        {
            // The real key store: only what this test's own port and board put there.
            var vault = CredentialVault.ForCurrentOs();
            foreach (var name in (CredentialName[])[CredentialKeys.CliSecret(_port), CredentialKeys.RefreshToken(Board), CredentialKeys.DeviceKey(Board, "ACP")])
            {
                vault.DeleteAsync(name).GetAwaiter().GetResult();
            }
        }

        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // best effort: the killed client may still hold its state file for a moment
        }
    }

    [Fact]
    public async Task The_same_command_in_a_second_window_gives_a_new_code_and_its_approval_connects_the_first_client()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "the login keychain may ask the person at the computer");
        using var first = Start();
        try
        {
            await first.SeesAsync("Enter this code: CODE-1");
            await first.SeesAsync("The code expired before it was approved");
            first.Text.ShouldContain("open a new terminal window and run the same connect command there");

            using var second = Start();
            await second.SeesAsync("Enter this code: CODE-2");
            _approved = "dev-2";
            await second.SeesAsync("Connected: project ACP, agent coord-client-1");
            (await second.ExitAsync()).ShouldBe(0, second.Text);

            second.Text.ShouldContain("coordboard-client is already running");
            second.Text.ShouldNotContain("listening on"); // no second client
            first.Process.HasExited.ShouldBeFalse(first.Text);
            _calls.Count(c => c.EndsWith("/devices/enroll", StringComparison.Ordinal)).ShouldBe(1);
            _calls.Count(c => c.EndsWith("/tools/agent_save", StringComparison.Ordinal)).ShouldBe(1);

            // Once more: this computer has its agent, so no code that could make another one.
            using var third = Start();
            (await third.ExitAsync()).ShouldBe(0, third.Text);
            third.Text.ShouldContain("This computer is already connected to project ACP with agent coord-client-1");
            _codes.ShouldBe(2);
        }
        finally
        {
            if (!first.Process.HasExited) first.Process.Kill(entireProcessTree: true);
            await first.Process.WaitForExitAsync(CancellationToken.None);
        }
    }

    private Window Start()
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _temp, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in (string[])[Path.Combine(AppContext.BaseDirectory, "coordboard-client.dll"), "connect", "--server", Board.ToString(), "--project", "ACP"])
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["COORDBOARD_CLIENT_CONFIG"] = Path.Combine(_temp, "client.json");
        psi.Environment["COORDBOARD_NO_BROWSER"] = "1";
        psi.Environment["FAKE_KEYS"] = _temp;
        psi.Environment["PATH"] = _temp + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        return new Window(Process.Start(psi)!);
    }

    private async Task ServeAsync()
    {
        while (_board.IsListening)
        {
            HttpListenerContext c;
            try
            {
                c = await _board.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            using var reader = new StreamReader(c.Request.InputStream);
            var form = await reader.ReadToEndAsync();
            var path = c.Request.Url!.AbsolutePath;
            _calls.Enqueue($"{c.Request.HttpMethod} {path}");
            var (status, body) = AnswerTo(path, form);
            c.Response.StatusCode = status;
            c.Response.ContentType = "application/json";
            try
            {
                await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body)));
                c.Response.Close();
            }
            catch (HttpListenerException)
            {
                // the client went away
            }
        }
    }

    private (int Status, object Body) AnswerTo(string path, string form)
    {
        var board = Board.ToString().TrimEnd('/');
        switch (path)
        {
            case "/.well-known/openid-configuration":
                return (200, new { authorization_endpoint = $"{board}/a", token_endpoint = $"{board}/connect/token", device_authorization_endpoint = $"{board}/connect/device" });
            case "/connect/device":
                var n = Interlocked.Increment(ref _codes);
                return (200, new { device_code = $"dev-{n}", user_code = $"CODE-{n}", verification_uri = $"{board}/connect/verify", expires_in = n == 1 ? 3 : 120, interval = 1 });
            case "/connect/token":
                return form.Contains("device_code=", StringComparison.Ordinal) && (_approved is not { } code || !form.Contains(code, StringComparison.Ordinal))
                    ? (400, new { error = "authorization_pending" })
                    : (200, new { access_token = ConnectAgainTests.Jwt(new { project = "ACP", agent = "coord-client-1" }), expires_in = 300, refresh_token = "r" });
            case var p when p.EndsWith("/devices/enroll", StringComparison.Ordinal):
                return (200, new { deviceId = Guid.Parse("11111111-2222-3333-4444-555555555555"), status = "approved", fingerprint = "fp" });
            case var p when p.EndsWith("/tools/agent_save", StringComparison.Ordinal):
                return (200, new { text = "ok" });
            default:
                return (404, new { status = 404, detail = "not in this stand-in" });
        }
    }

    /// <summary>One terminal window: the program and everything it printed.</summary>
    private sealed class Window : IDisposable
    {
        private readonly StringBuilder _text = new();

        public Window(Process process)
        {
            Process = process;
            process.StandardInput.Close();
            process.OutputDataReceived += (_, e) => Add(e.Data);
            process.ErrorDataReceived += (_, e) => Add(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        public Process Process { get; }

        public string Text
        {
            get
            {
                lock (_text) return _text.ToString();
            }
        }

        public async Task SeesAsync(string text)
        {
            for (var i = 0; !Text.Contains(text, StringComparison.Ordinal); i++)
            {
                (i < 600).ShouldBeTrue($"'{text}' did not come within a minute:\n{Text}");
                await Task.Delay(100);
            }
        }

        public async Task<int> ExitAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await Process.WaitForExitAsync(limit.Token);
            return Process.ExitCode;
        }

        public void Dispose()
        {
            if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            Process.Dispose();
        }

        private void Add(string? line)
        {
            if (line is null) return;
            lock (_text) _text.AppendLine(line);
        }
    }
}
