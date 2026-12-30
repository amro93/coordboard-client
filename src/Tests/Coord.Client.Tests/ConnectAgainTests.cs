using System.Net;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3224: <c>connect</c> from another terminal window while a client runs. Every approved code makes an agent on the board,
/// so there must never be two codes that can both be approved, and none for a computer that has its agent.
/// The two real processes are in <see cref="ConnectAgainCommandTests"/>.
/// </summary>
public sealed class ConnectAgainTests : IAsyncLifetime
{
    private static readonly ConnectRequest Bim = new("https://board.test", "BIM", null);

    private readonly FakeTimeProvider _clock = new(HostHarness.Start);
    private readonly FakeServerApi _api = new();
    private readonly string _root = Directory.CreateTempSubdirectory("cb3224-").FullName;
    private readonly ConfigStore _config = new(null, new ClientConfig { Server = "https://board.test", Project = "BIM" });
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private int _codes;
    private volatile string? _approved; // the device code a person approved

    public async ValueTask InitializeAsync()
    {
        _api.DeviceAuthorizationResponder = () =>
        {
            var n = Interlocked.Increment(ref _codes);
            return new DeviceAuthorizationResponse($"dev-{n}", $"CODE-{n}", "https://board.test/connect/verify", null, 600, 5);
        };
        _api.TokenResponder = form => form.GetValueOrDefault("device_code") is { } code && code != _approved
            ? throw new ServerApiException(400, "pending", "authorization_pending")
            : new OidcTokenResponse(Jwt(new { project = "BIM", agent = "coord-client-1" }), 300, "refresh-device", null);
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = _config,
            CredentialStore = CredentialVault.InMemory(),
            ServerApi = _api,
            EnrolmentServerApi = _ => _api,
            Browser = new FakeBrowser(opens: false), // the short code: the browser way is in ConnectInBrowserTests
            StateStore = new AgentStateStore(Path.Combine(_root, AgentStateStore.FileName)),
            Clock = _clock,
            ProcessRunner = new FakeProcessRunner(),
            CliFind = _ => null,
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        _http = _app.GetTestClient();
        _http.BaseAddress = new Uri("http://127.0.0.1:7788");
        _http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, "cli-secret");
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public async Task After_the_code_expired_a_second_connect_gives_a_new_one_and_its_approval_links_the_agent()
    {
        var first = await FirstWindowAsync(Bim);
        await PassAsync(TimeSpan.FromMinutes(11), () => first.Any(l => l.Error));
        first.Last().Text.ShouldBe("Sign-in failed: The code expired before it was approved (expired_token). " + Coordboard.Client.Auth.SignInService.NewCode);

        var exit = await ConnectAsync(Bim, onPoll: () => _approved = "dev-2");

        exit.ShouldBe(0, _error.ToString());
        _output.ToString().ShouldContain("Enter this code: CODE-2");
        _output.ToString().ShouldContain("Connected: project BIM, agent coord-client-1");
        _codes.ShouldBe(2);
        _api.ToolCalls.Count(c => c.Tool == "agent_save").ShouldBe(1);
        _config.Current.DeviceId.ShouldNotBeNull();
    }

    /// <summary>CB-2893: the code is good for 10 minutes; the setup wizard once stopped waiting after 5.</summary>
    [Fact]
    public async Task The_setup_wizard_still_waits_after_five_minutes_and_takes_the_approval()
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var signIn = new ClientSetupBackend(_app.Services, _config).SignInAsync(code: true, lines.Enqueue, TestContext.Current.CancellationToken);
        await PassAsync(TimeSpan.FromMinutes(6), () => lines.Contains("Enter this code: CODE-1"));
        signIn.IsCompleted.ShouldBeFalse();

        _approved = "dev-1";
        await PassAsync(TimeSpan.Zero, () => signIn.IsCompleted);

        (await signIn).ShouldBe(new SetupSignIn(true, "coord-client-1"));
        _codes.ShouldBe(1);
    }

    /// <summary>CB-3795: every place says its own way to a new code: a terminal the command, the client's page has a button.</summary>
    [Fact]
    public async Task A_code_that_is_over_names_the_command_in_a_terminal_and_not_on_the_clients_page()
    {
        var asked = await _app.Services.GetRequiredService<DeviceConnect>().AskAsync(Bim);

        (await ConnectAsync(Bim)).ShouldBe(1); // joins the open code, which nobody approves

        _error.ToString().Trim().ShouldBe("Sign-in failed: The code expired before it was approved (expired_token). " + Coordboard.Client.Auth.SignInService.NewCode);
        var onThePage = _app.Services.GetRequiredService<DeviceConnect>().Read(asked.Id, 0)!;
        onThePage.CodeOver.ShouldBeTrue();
        onThePage.Lines[^1].Text.ShouldBe("Sign-in failed: The code expired before it was approved (expired_token).");
    }

    [Fact]
    public async Task While_the_code_is_valid_a_second_connect_shows_the_same_code_and_both_windows_see_the_approval()
    {
        var first = await FirstWindowAsync(Bim);

        var exit = await ConnectAsync(Bim, onPoll: () => _approved = "dev-1");

        exit.ShouldBe(0, _error.ToString());
        _output.ToString().ShouldContain("The code from before is still valid:");
        _output.ToString().ShouldContain("Enter this code: CODE-1");
        _codes.ShouldBe(1);
        _api.ToolCalls.Count(c => c.Tool == "agent_save").ShouldBe(1);
        first.ShouldContain(l => l.Text.StartsWith("Connected: project BIM", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_computer_that_has_its_agent_gets_no_code()
    {
        await FirstWindowAsync(Bim);
        await ConnectAsync(Bim, onPoll: () => _approved = "dev-1");

        // Right after the approval, before the client's loop read the agent from the board ...
        (await ConnectAsync(Bim)).ShouldBe(0);
        _output.ToString().ShouldContain("This computer is already connected to project BIM with agent coord-client-1");

        // ... and later, when only the board's list tells it.
        _clock.Advance(TimeSpan.FromHours(1));
        _app.Services.GetRequiredService<AgentHost>().SyncAgents([new AgentInfo(Guid.NewGuid(), "coord-client-1", "Agent", "fake", null, ["web"], false, false, null)]);
        (await ConnectAsync(Bim)).ShouldBe(0);
        _codes.ShouldBe(1);
    }

    [Fact]
    public async Task Without_a_project_named_the_computer_that_just_got_its_agent_gets_no_code_either()
    {
        var any = new ConnectRequest("https://board.test", null, null);
        _config.Update(c => c.Project = null);
        await FirstWindowAsync(any);
        (await ConnectAsync(any, onPoll: () => _approved = "dev-1")).ShouldBe(0, _error.ToString());
        _config.Current.Project.ShouldBe("BIM"); // the approval named it

        (await ConnectAsync(any)).ShouldBe(0);

        _output.ToString().ShouldContain("This computer is already connected to project BIM with agent coord-client-1");
        _codes.ShouldBe(1);
    }

    [Fact]
    public async Task An_agent_that_was_taken_off_this_computer_does_not_block_a_new_code()
    {
        await FirstWindowAsync(Bim);
        await ConnectAsync(Bim, onPoll: () => _approved = "dev-1");
        _clock.Advance(TimeSpan.FromHours(1)); // the board lists no agent for this computer

        (await ConnectAsync(Bim, onPoll: () => _approved = "dev-2")).ShouldBe(0, _error.ToString());

        _codes.ShouldBe(2);
    }

    [Fact]
    public async Task Two_windows_at_the_same_time_get_one_code()
    {
        var connect = _app.Services.GetRequiredService<DeviceConnect>();

        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => connect.AskAsync(Bim))));

        _codes.ShouldBe(1);
        answers.Select(a => a.Id).Distinct().Count().ShouldBe(1);
        answers.Count(a => !a.Reused).ShouldBe(1);
    }

    [Fact]
    public async Task A_code_that_was_denied_or_could_not_be_made_leaves_the_way_free_for_the_next_one()
    {
        var answers = _api.DeviceAuthorizationResponder;
        _api.DeviceAuthorizationResponder = () => throw new HttpRequestException("the board is away");
        (await ConnectAsync(Bim)).ShouldBe(1);
        _error.ToString().ShouldContain("Sign-in failed: the board is away");

        _api.DeviceAuthorizationResponder = answers;
        (await ConnectAsync(Bim, onPoll: () => _approved = "dev-1")).ShouldBe(0, _error.ToString());
    }

    [Fact]
    public async Task A_code_for_another_project_ends_the_open_one()
    {
        var first = await FirstWindowAsync(Bim);
        _config.Update(c => c.Projects.Add(new EnrolmentConfig { Server = "https://board.test", Project = "WEB" }));

        var web = await _app.Services.GetRequiredService<DeviceConnect>().AskAsync(new ConnectRequest("https://board.test", "WEB", null));

        web.State.ShouldBe(DeviceConnect.Waiting);
        _api.DeviceAuthorizationRequests.Last().Form["project"].ShouldBe("WEB");
        await PassAsync(TimeSpan.Zero, () => first.Any(l => l.Error));
        first.Last().Text.ShouldContain("A later connect took its place");
    }

    [Fact]
    public async Task A_project_or_board_the_client_does_not_serve_gets_no_code()
    {
        (await ConnectAsync(new ConnectRequest("https://other.test", "BIM", null))).ShouldBe(1);
        (await ConnectAsync(new ConnectRequest("https://board.test", "NOPE", null))).ShouldBe(1);

        _error.ToString().ShouldContain("This client does not serve NOPE on https://board.test");
        _codes.ShouldBe(0);
    }

    [Fact]
    public async Task A_client_from_before_this_command_is_named_with_every_step()
    {
        using var older = new HttpClient(new Answer(HttpStatusCode.Unauthorized)) { BaseAddress = new Uri("http://127.0.0.1:7788") };

        (await ConnectCommand.RunAsync(older, Bim, _output, _error, ct: TestContext.Current.CancellationToken)).ShouldBe(1);

        _error.ToString().ShouldContain("press Ctrl+C in the client's window, then run the same connect command again");
    }

    [Theory]
    [InlineData("POST", "/api/local/connect")]
    [InlineData("GET", "/api/local/connect/7a1d1f0e-3b1c-4d58-9a86-0d2d6a1f0b11")]
    public async Task Another_program_without_the_command_secret_gets_no_code(string method, string path)
    {
        using var stranger = _app.GetTestClient();
        stranger.BaseAddress = _http.BaseAddress;
        using var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") req.Content = new StringContent(JsonSerializer.Serialize(Bim), Encoding.UTF8, "application/json");

        using var answer = await stranger.SendAsync(req, TestContext.Current.CancellationToken);

        answer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _codes.ShouldBe(0);
    }

    /// <summary>The window the client itself was started in: its lines, as they come.</summary>
    private async Task<System.Collections.Concurrent.ConcurrentQueue<ConnectLine>> FirstWindowAsync(ConnectRequest request)
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<ConnectLine>();
        await _app.Services.GetRequiredService<DeviceConnect>().RunHereAsync(request, lines.Enqueue);
        return lines;
    }

    /// <summary>The command in another window; each poll passes the board's interval.</summary>
    private Task<int> ConnectAsync(ConnectRequest request, Action? onPoll = null)
    {
        var polls = 0;
        return ConnectCommand.RunAsync(_http, request, _output, _error, async (_, ct) =>
        {
            (++polls).ShouldBeLessThan(500, _output.ToString());
            onPoll?.Invoke();
            _clock.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10, ct);
        }, TestContext.Current.CancellationToken);
    }

    private async Task PassAsync(TimeSpan time, Func<bool> until)
    {
        for (var passed = TimeSpan.Zero; passed < time; passed += TimeSpan.FromSeconds(5))
        {
            _clock.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }

        for (var i = 0; !until() && i < 500; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        until().ShouldBeTrue();
    }

    internal static string Jwt(object payload)
    {
        static string Seg(object o) => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Seg(new { alg = "none" })}.{Seg(payload)}.sig";
    }

    private sealed class Answer(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }
}
