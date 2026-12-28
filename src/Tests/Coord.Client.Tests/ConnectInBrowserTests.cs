using System.Net;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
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
/// CB-3675: on a person's own computer the browser opens the board's page and one press there connects it. A computer that has
/// its agents is never given another one, and a sign-in has one end.
/// </summary>
public sealed class ConnectInBrowserTests : IAsyncLifetime
{
    private static readonly ConnectRequest Bim = new("https://board.test", "BIM", null);

    private readonly FakeTimeProvider _clock = new(HostHarness.Start);
    private readonly FakeServerApi _api = new();
    private readonly FakeBrowser _browser = new();
    private readonly string _root = Directory.CreateTempSubdirectory("cb3675-").FullName;
    private readonly ConfigStore _config = new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceName = "Ana's laptop" });
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string? _agent = "coord-client-1"; // what the press makes; null: the board made none

    private DeviceConnect Connect => _app.Services.GetRequiredService<DeviceConnect>();

    public async ValueTask InitializeAsync()
    {
        _api.TokenResponder = form => form["grant_type"] == "refresh_token"
            ? throw new ServerApiException(400, "the sign-in ended", "invalid_grant")
            : form.ContainsKey("device_code")
            ? throw new ServerApiException(400, "pending", "authorization_pending") // nobody approves a short code here
            : new OidcTokenResponse(ConnectAgainTests.Jwt(_agent is null ? new { project = "BIM" } : new { project = "BIM", agent = _agent }), 300, "refresh-1", null);
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = _config,
            CredentialStore = CredentialVault.InMemory(),
            ServerApi = _api,
            EnrolmentServerApi = _ => _api,
            Browser = _browser,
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
    public async Task One_press_enrols_the_computer_and_gives_it_the_agent_the_board_made()
    {
        var asked = await Connect.AskAsync(Bim);
        asked.State.ShouldBe(DeviceConnect.Waiting);
        asked.Way.ShouldBe(ConnectWays.Browser);
        asked.UserCode.ShouldBeNull();
        _browser.Pages.ShouldBe([asked.AuthorizeUrl!]);
        Query(asked)["connect"].ShouldBe("agent");
        Query(asked)["device_name"].ShouldBe("Ana's laptop");
        _config.Current.DeviceId.ShouldBeNull(); // nothing before the press

        using var back = await PressAsync(asked);

        back.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var end = Connect.Read(asked.Id, 0)!;
        end.State.ShouldBe(DeviceConnect.Connected);
        end.Agent.ShouldBe("coord-client-1");
        _config.Current.DeviceId.ShouldNotBeNull();
        _api.ToolCalls.Count(c => c.Tool == "agent_save").ShouldBe(1);
        _api.DeviceAuthorizationRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_same_answer_a_forged_one_and_one_of_a_replaced_page_do_nothing()
    {
        var first = await Connect.AskAsync(Bim);
        using (var forged = await _http.GetAsync("/callback?code=x&state=made-up", TestContext.Current.CancellationToken))
        {
            (await forged.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("Unknown or expired sign-in attempt");
        }

        var byCode = await Connect.AskAsync(Bim with { Way = ConnectWays.Code });
        byCode.Way.ShouldBe(ConnectWays.Code);
        byCode.UserCode.ShouldNotBeNull();
        using (var replaced = await PressAsync(first)) replaced.StatusCode.ShouldBe(HttpStatusCode.OK); // the failure page

        var again = await Connect.AskAsync(Bim with { Way = ConnectWays.Browser });
        using (var pressed = await PressAsync(again)) pressed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        using (var twice = await PressAsync(again)) twice.StatusCode.ShouldBe(HttpStatusCode.OK);

        _api.ToolCalls.Count(c => c.Tool == "agent_save").ShouldBe(1);
    }

    [Fact]
    public async Task Asking_again_while_the_page_is_open_opens_the_same_page()
    {
        var first = await Connect.AskAsync(Bim);
        var second = await Connect.AskAsync(Bim);

        second.Id.ShouldBe(first.Id);
        second.Reused.ShouldBeTrue();
        _browser.Pages.ShouldBe([first.AuthorizeUrl!, first.AuthorizeUrl!]);
    }

    [Fact]
    public async Task Cancelled_or_not_pressed_in_time_it_says_so_and_the_next_one_starts_fresh()
    {
        var first = await Connect.AskAsync(Bim);
        using (var cancelled = await _http.GetAsync($"/callback?error=access_denied&state={Query(first)["state"]}", TestContext.Current.CancellationToken))
        {
            // CB-3795: the person did it: no guesses about what may be wrong.
            var page = await cancelled.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            page.ShouldContain("You cancelled it on the board's page. Nothing was connected.");
            page.ShouldContain("press <strong>Sign in to coordboard</strong>");
            page.ShouldNotContain("Likely causes");
            page.ShouldNotContain("project key");
            page.ShouldNotContain("failed");
        }

        Connect.Read(first.Id, 0)!.State.ShouldBe(DeviceConnect.Failed);

        var second = await Connect.AskAsync(Bim);
        second.Id.ShouldNotBe(first.Id);
        for (var i = 0; Connect.Read(second.Id, 0)!.State == DeviceConnect.Waiting && i < 300; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Connect.Read(second.Id, 0)!.Lines[^1].Text.ShouldContain("Nobody pressed the button");
        _config.Current.DeviceId.ShouldBeNull();
    }

    [Fact]
    public async Task A_connected_computer_is_not_asked_again_and_a_lost_sign_in_makes_no_agent()
    {
        using (var pressed = await PressAsync(await Connect.AskAsync(Bim))) pressed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var device = _config.Current.DeviceId!.Value;
        // As after a restart of the client: only the board knows the agents.
        _api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "coord-client-1", "Agent", "fake", null, [], false, false, null));
        _clock.Advance(TimeSpan.FromMinutes(3)); // the pass is still good

        var connected = await Connect.AskAsync(Bim);
        connected.State.ShouldBe(DeviceConnect.Connected);
        connected.Lines.Single().Text.ShouldContain("already connected to project BIM with agent coord-client-1");
        _browser.Pages.Count.ShouldBe(1);

        // The board ended the sign-in: the way back names this computer, on both ways, and asks for no agent.
        _clock.Advance(TimeSpan.FromHours(1));
        _agent = null;
        var again = await Connect.AskAsync(Bim);
        Query(again)["computer"].ShouldBe(device.ToString());
        Query(again)["connect"].ShouldBeNull();
        await Connect.AskAsync(Bim with { Way = ConnectWays.Code });
        _api.DeviceAuthorizationRequests.Single().Form["computer"].ShouldBe(device.ToString());

        var last = await Connect.AskAsync(Bim with { Way = ConnectWays.Browser });
        using (var pressed = await PressAsync(last)) pressed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        Connect.Read(last.Id, 0)!.Lines[^1].Text.ShouldContain("This computer keeps its agents");
        _config.Current.DeviceId.ShouldBe(device);
        _api.ToolCalls.Count(c => c.Tool == "agent_save").ShouldBe(1);
    }

    /// <summary>CB-3795: for two minutes after connecting, Sign in answered "nothing to do" to somebody who had signed out.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the board's list doesn't have the new agent yet
    public async Task Right_after_connecting_sign_out_and_sign_in_start_a_sign_in_and_make_no_second_agent(bool listed)
    {
        using (var pressed = await PressAsync(await Connect.AskAsync(Bim))) pressed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var device = _config.Current.DeviceId!.Value;
        if (listed) _api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "coord-client-1", "Agent", "fake", null, [], false, false, null));
        _clock.Advance(TimeSpan.FromSeconds(20));
        (await Connect.AskAsync(Bim)).State.ShouldBe(DeviceConnect.Connected, "still signed in: nothing to do");

        await _app.Services.GetRequiredService<Coordboard.Client.Auth.SignInService>().SignOutAsync(TestContext.Current.CancellationToken);
        _agent = null; // as the board answers for a computer it knows
        var again = await Connect.AskAsync(Bim);

        again.State.ShouldBe(DeviceConnect.Waiting);
        Query(again)["computer"].ShouldBe(device.ToString());
        Query(again)["connect"].ShouldBeNull();
        using (var pressed = await PressAsync(again)) pressed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        Connect.Read(again.Id, 0)!.Lines[^1].Text.ShouldContain("This computer keeps its agents");
        _config.Current.DeviceId.ShouldBe(device);
        _api.ToolCalls.Count(c => c.Tool == "agent_save").ShouldBe(1);
    }

    [Fact]
    public async Task A_computer_the_board_removed_comes_back_as_a_new_one()
    {
        using (var pressed = await PressAsync(await Connect.AskAsync(Bim))) pressed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var before = _config.Current.DeviceId;
        _clock.Advance(TimeSpan.FromHours(1));
        _api.DeviceResponder = _ => new DeviceInfo("revoked", "PC", "fp", null);
        _agent = "coord-client-2";

        using (var pressed = await PressAsync(await Connect.AskAsync(Bim))) pressed.StatusCode.ShouldBe(HttpStatusCode.Redirect);

        _config.Current.DeviceId.ShouldNotBeNull();
        _config.Current.DeviceId.ShouldNotBe(before);
    }

    [Fact]
    public async Task The_local_page_uses_the_browser_or_the_code_the_person_picks()
    {
        _http.DefaultRequestHeaders.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        var ct = TestContext.Current.CancellationToken;

        // The cloud script posts nothing and reads the address.
        using var bare = await _http.PostAsync("/api/local/signin", null, ct);
        bare.StatusCode.ShouldBe(HttpStatusCode.OK, await bare.Content.ReadAsStringAsync(ct));
        JsonElement.Parse(await bare.Content.ReadAsStringAsync(ct)).GetProperty("authorizeUrl").GetString()!.ShouldStartWith("https://board.test/connect/authorize?");

        using var code = await _http.PostAsync("/api/local/signin?code=true", null, ct);
        var shown = JsonElement.Parse(await code.Content.ReadAsStringAsync(ct));
        shown.GetProperty("way").GetString().ShouldBe("code");
        shown.GetProperty("userCode").GetString().ShouldNotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("DISPLAY=:0", true, true)]
    [InlineData("WAYLAND_DISPLAY=wayland-0", true, true)]
    [InlineData("WSL_DISTRO_NAME=Ubuntu", true, true)]
    [InlineData("", true, false)]
    [InlineData("", false, true)]
    [InlineData("DISPLAY=:0;SSH_CONNECTION=1.2.3.4 5 6.7.8.9 22", true, false)]
    [InlineData("SSH_TTY=/dev/ttys001", false, false)]
    [InlineData("DISPLAY=:0;COORDBOARD_NO_BROWSER=1", true, false)]
    public void A_browser_opens_only_where_the_person_can_see_it(string environment, bool linux, bool expected)
    {
        var env = environment.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e => e.Split('=', 2)).ToDictionary(e => e[0], e => e[1]);
        SystemBrowserLauncher.HasScreen(env.GetValueOrDefault, linux).ShouldBe(expected);
    }

    private static System.Collections.Specialized.NameValueCollection Query(ConnectProgress asked) =>
        System.Web.HttpUtility.ParseQueryString(asked.AuthorizeUrl!.Query);

    /// <summary>The browser comes back from the board's page after the press.</summary>
    private Task<HttpResponseMessage> PressAsync(ConnectProgress asked) =>
        _http.GetAsync($"/callback?code=the-code&state={Uri.EscapeDataString(Query(asked)["state"]!)}", TestContext.Current.CancellationToken);
}
