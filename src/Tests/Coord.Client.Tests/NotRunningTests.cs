using System.Net;
using System.Net.Sockets;
using Coordboard.Client;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1638: a command whose client (or, for <c>link</c>, whose board) does not listen ends with one plain line and a non-zero
/// exit code, never with a stack trace. A client that ran before leaves its CLI secret behind, so the call itself fails.
/// </summary>
public sealed class NotRunningTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb1638-").FullName;

    /// <summary>A port nothing listens on: taken from the system and given back.</summary>
    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static HttpClient Client(int port) => new() { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

    [Theory]
    [InlineData("alerts", "")]
    [InlineData("update", " (the running client updates itself)")]
    [InlineData("cli install", " (the PO's approval and the install run through it)")]
    [InlineData("status", "")]
    [InlineData("acp-check", "")]
    [InlineData("doctor", " (the doctor runs inside it)")]
    [InlineData("doctor restart", " (the doctor runs inside it)")]
    public async Task A_command_that_asks_the_running_client_says_that_nothing_listens(string command, string why)
    {
        var port = ClosedPort();

        var (code, output, error) = await RunAsync(command, port);

        code.ShouldBe(3);
        error.ShouldBe($"coordboard-client is not running on port {port}: start it first{why}.");
        output.ShouldBeEmpty();
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(string command, int port)
    {
        using var http = Client(port);
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await (command switch
        {
            "alerts" => AlertsCommand.RunAsync(http, all: false, json: false, output, error),
            "alerts --json" => AlertsCommand.RunAsync(http, all: false, json: true, output, error),
            "update" => UpdateCommand.RunAsync(http, output, error),
            "cli install" => CliCommand.InstallAsync(http, "codex", output, error),
            "status" => StatusCommand.RunAsync(http, ["claude-x"], new ClientConfig(), output, error),
            "status of all" => StatusCommand.RunAsync(http, [], new ClientConfig(), output, error),
            "acp-check" => AcpCheckCommand.RunAsync(http, "claude-x", output, error),
            "doctor" => Coordboard.Client.Doctor.DoctorCommand.RunAsync(http, [], output, error),
            "doctor --json" => Coordboard.Client.Doctor.DoctorCommand.RunAsync(http, ["--json"], output, error),
            "doctor --fix" => Coordboard.Client.Doctor.DoctorCommand.RunAsync(http, ["--fix"], output, error),
            "doctor restart" => Coordboard.Client.Doctor.DoctorCommand.RunAsync(http, ["restart", "claude-x"], output, error),
            _ => ConnectCommand.RunAsync(http, new ConnectRequest(null, null, null), output, error),
        });
        return (code, output.ToString(), error.ToString().Trim());
    }

    public static MatrixTheoryData<string, string> OtherAnswers => new(
        ["alerts", "alerts --json", "update", "cli install", "status", "status of all", "acp-check", "doctor", "doctor --json", "doctor --fix", "doctor restart", "connect"],
        ["200 page", "404 page", "200 text", "200 json", "200 list"]);

    /// <summary>
    /// CB-2904: another program on the port answers every path with its own page (a development server does), or with JSON of
    /// its own. The command names that in one line; it printed the page or ended with a stack trace.
    /// </summary>
    [Theory]
    [MemberData(nameof(OtherAnswers))]
    public async Task A_command_says_that_another_program_answers(string command, string kind)
    {
        var (status, type, body) = kind switch
        {
            "200 page" => ("200 OK", "text/html; charset=utf-8", "<!doctype html><html><body>My shop</body></html>"),
            "404 page" => ("404 Not Found", "text/html", "<!doctype html><html><body>My shop</body></html>"),
            "200 text" => ("200 OK", "text/plain", "hi"),
            "200 json" => ("200 OK", "application/json", "{\"ok\":true}"),
            _ => ("200 OK", "application/json", "[1]"),
        };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var program = AnswerAsync(listener, $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}", stop.Token);

        var (code, output, error) = await RunAsync(command, port);

        await stop.CancelAsync();
        await program;
        code.ShouldBe(3);
        error.ShouldBe($"another program answers on port {port}, not coordboard-client.");
        output.ShouldBeEmpty();
    }

    /// <summary>CB-2708: a terminal that can't open the keyring reads no key, whether the client runs or not.</summary>
    [Theory]
    [InlineData("status", "")]
    [InlineData("doctor", " (the doctor runs inside it)")]
    public async Task Without_the_key_a_command_says_not_running_only_when_nothing_listens(string command, string why)
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var client = AnswerAsClientAsync(listener, stop.Token);

        var (code, running) = await WithoutKeyAsync(command, port, ct);

        code.ShouldBe(3);
        running.ShouldStartWith($"coordboard-client is running on port {port}, but its key can't be read from the keyring (in-memory) in this terminal.");
        running.ShouldNotContain("not running");
        running.ShouldNotContain("start it first");
        if (OperatingSystem.IsLinux()) running.ShouldContain("grep ^DBUS_SESSION_BUS_ADDRESS=");

        await stop.CancelAsync();
        await client;
        listener.Stop();
        (code, var stopped) = await WithoutKeyAsync(command, port, ct);

        code.ShouldBe(3);
        stopped.ShouldBe($"coordboard-client is not running on port {port}: start it first{why}.");
    }

    [Fact]
    public async Task Without_the_key_the_message_fits_the_system_and_what_listens()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var client = AnswerAsClientAsync(listener, stop.Token);

        (await LocalClientMessage.NoKeyAsync(port, credentials: CredentialVault.InMemory(), linux: true, ct: ct)).ShouldContain(LocalClientMessage.TakeBus);
        LocalClientMessage.TakeBus.ShouldBe(@"export $(tr '\0' '\n' < /proc/$(pgrep -o -x coordboard-clie)/environ | grep ^DBUS_SESSION_BUS_ADDRESS=)");
        var elsewhere = await LocalClientMessage.NoKeyAsync(port, credentials: CredentialVault.InMemory(), linux: false, ct: ct);
        elsewhere.ShouldContain("Unlock the keyring");
        elsewhere.ShouldNotContain("DBUS");

        await stop.CancelAsync();
        await client;
        using var other = new CancellationTokenSource();
        var program = AnswerAsync(listener, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nhi", other.Token);
        (await LocalClientMessage.NoKeyAsync(port, credentials: CredentialVault.InMemory(), ct: ct))
            .ShouldStartWith($"something listens on port {port} but does not answer as coordboard-client");
        await other.CancelAsync();
        await program;
    }

    private async Task<(int Code, string Error)> WithoutKeyAsync(string command, int port, CancellationToken ct)
    {
        var config = new ConfigStore(Path.Combine(_root, "client.json"));
        config.Update(c => c.Port = port);
        var output = new StringWriter();
        var error = new StringWriter();
        var code = command == "status"
            ? await StatusCommand.ExecuteAsync([], config, output, error, ct, CredentialVault.InMemory())
            : await Coordboard.Client.Doctor.DoctorCommand.ExecuteAsync([], config, output, error, ct, CredentialVault.InMemory());
        output.ToString().ShouldBeEmpty();
        return (code, error.ToString().Trim());
    }

    /// <summary>What the running client answers a caller without its secret.</summary>
    private static Task AnswerAsClientAsync(TcpListener listener, CancellationToken ct)
    {
        const string Body = "Open the sign-in link the client printed at start.";
        return AnswerAsync(listener, $"HTTP/1.1 401 Unauthorized\r\nContent-Length: {Body.Length}\r\nConnection: close\r\n\r\n{Body}", ct);
    }

    private static async Task AnswerAsync(TcpListener listener, string response, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                using var caller = await listener.AcceptTcpClientAsync(ct);
                var stream = caller.GetStream();
                var rest = new byte[4096];
                _ = await stream.ReadAsync(rest, ct);
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(response), ct);
                // A request's body can come after its headers: closing with it unread resets the connection on Windows,
                // and the caller loses the answer.
                caller.Client.Shutdown(SocketShutdown.Send);
                try
                {
                    while (await stream.ReadAsync(rest, ct) > 0)
                    {
                    }
                }
                catch (IOException)
                {
                    // The caller closed first.
                }
            }
        }
        catch (Exception e) when (ct.IsCancellationRequested && e is OperationCanceledException or SocketException or IOException)
        {
            // The test stops this client. Windows can report the stopped accept as a SocketException (operation aborted).
        }
    }

    [Fact]
    public async Task A_client_that_answers_with_an_error_is_not_called_not_running()
    {
        using var http = Client(80);
        LocalClientMessage.NoAnswer(new HttpRequestException("500 (Internal Server Error)", null, HttpStatusCode.InternalServerError), http)
            .ShouldBe("the client did not answer: 500 (Internal Server Error)");
        http.Timeout = TimeSpan.FromSeconds(15);
        LocalClientMessage.NoAnswer(new TaskCanceledException(), http).ShouldBe("the client did not answer within 15 s");

        // Ctrl+C is not a missing answer.
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        LocalClientMessage.IsNoAnswer(new TaskCanceledException(), stopped.Token).ShouldBeFalse();
    }

    [Fact]
    public async Task Link_names_the_board_that_does_not_answer_and_writes_nothing()
    {
        var board = new Uri($"http://127.0.0.1:{ClosedPort()}");
        var folder = Path.Combine(_root, "claude-x");
        Directory.CreateDirectory(folder);
        var configPath = Path.Combine(_root, "client.json");
        var config = new ConfigStore(configPath);
        config.Update(c =>
        {
            c.Server = board.ToString();
            c.Project = "BIM";
            c.DeviceId = Guid.NewGuid();
        });
        var before = await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken);
        var credentials = CredentialVault.InMemory();
        using (var key = DeviceKeys.Generate())
            await new DeviceKeys(credentials).SaveAsync(CredentialKeys.DeviceKey(config.Current.ServerUri!, "BIM"), key, TestContext.Current.CancellationToken);
        var git = new FakeGit();
        git.AddRepo(folder);

        var (code, error) = await WithErrorAsync(() => LinkCommand.ExecuteAsync(
            ["claude-x", "--app", "claude", "--folder", folder], config, configPath, configGiven: true, TestContext.Current.CancellationToken, git, credentials));

        code.ShouldBe(3);
        error.ShouldContain($"The board at {config.Current.Server} can't be reached");
        error.ShouldContain("Nothing was linked or written");
        error.ShouldNotContain("   at ");
        Directory.EnumerateFileSystemEntries(folder).ShouldBeEmpty();
        (await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken)).ShouldBe(before);
    }

    private static async Task<(int Code, string Error)> WithErrorAsync(Func<Task<int>> run)
    {
        var old = Console.Error;
        var error = new StringWriter();
        Console.SetError(error);
        try
        {
            return (await run(), error.ToString());
        }
        finally
        {
            Console.SetError(old);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
