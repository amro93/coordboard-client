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
        using var http = Client(port);
        var output = new StringWriter();
        var error = new StringWriter();

        var code = await (command switch
        {
            "alerts" => AlertsCommand.RunAsync(http, all: false, json: false, output, error),
            "update" => UpdateCommand.RunAsync(http, output, error),
            "cli install" => CliCommand.InstallAsync(http, "codex", output, error),
            "status" => StatusCommand.RunAsync(http, ["claude-x"], new ClientConfig(), output, error),
            "acp-check" => AcpCheckCommand.RunAsync(http, "claude-x", output, error),
            "doctor" => Coordboard.Client.Doctor.DoctorCommand.RunAsync(http, [], output, error),
            _ => Coordboard.Client.Doctor.DoctorCommand.RunAsync(http, ["restart", "claude-x"], output, error),
        });

        code.ShouldBe(3);
        error.ToString().Trim().ShouldBe($"coordboard-client is not running on port {port}: start it first{why}.");
        output.ToString().ShouldBeEmpty();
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
        var credentials = new InMemoryCredentialStore();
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
