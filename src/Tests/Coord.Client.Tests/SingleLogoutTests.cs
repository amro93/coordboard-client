using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-292: single logout. When the board refuses the user's refresh token (400 invalid_grant or 401 from the token
/// endpoint) the client records that the person is signed out: the user's refresh token goes, the local page says
/// "Signed out" and how to sign in again. The device key and device/agent tokens are untouched, so the agents keep
/// running. A network error or 5xx is not a sign-out.
/// </summary>
public sealed class SingleLogoutTests
{
    private static readonly Uri Server = new("https://board.test");

    [Theory]
    [InlineData(400, "invalid_grant")]
    [InlineData(401, "invalid_client")]
    public async Task A_refused_refresh_signs_the_person_out_and_keeps_the_device_key(int status, string error)
    {
        using var h = await Harness.CreateAsync();
        h.Api.TokenResponder = _ => throw new ServerApiException(status, error);

        await Should.ThrowAsync<NotSignedInException>(() => h.SignIn.GetAccessTokenAsync(default));

        (await h.SignIn.IsSignedInAsync(default)).ShouldBeFalse();
        (await h.Store.GetStringAsync(CredentialKeys.RefreshToken(Server))).ShouldBeNull();
        h.SignIn.SignedOutReason.ShouldBe(SignInService.SignedOutNotice);
        h.SignIn.SignedOutReason!.ShouldStartWith("Signed out");
        h.SignIn.SignedOutReason.ShouldContain("Agents keep running");
        h.SignIn.SignedOutReason.ShouldContain("Sign in again with Sign in");
        (await h.Keys.LoadAsync(CredentialKeys.DeviceKey(Server, "BIM"))).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_server_error_on_refresh_is_not_a_sign_out()
    {
        using var h = await Harness.CreateAsync();
        h.Api.TokenResponder = _ => throw new ServerApiException(503, "the board is restarting");

        (await Should.ThrowAsync<ServerApiException>(() => h.SignIn.GetAccessTokenAsync(default))).Status.ShouldBe(503);

        (await h.SignIn.IsSignedInAsync(default)).ShouldBeTrue();
        (await h.Store.GetStringAsync(CredentialKeys.RefreshToken(Server))).ShouldBe("refresh");
        h.SignIn.SignedOutReason.ShouldBeNull();

        // The next call retries with the same refresh token and succeeds.
        h.Api.TokenResponder = f => new OidcTokenResponse("user-at-2", 300, null, null);
        (await h.SignIn.GetAccessTokenAsync(default)).ShouldBe("user-at-2");
        h.Api.TokenRequests.Select(r => r.Form["refresh_token"]).ShouldBe(["refresh", "refresh"]);
    }

    [Fact]
    public async Task A_network_error_on_refresh_is_not_a_sign_out()
    {
        using var h = await Harness.CreateAsync();
        h.Api.TokenResponder = _ => throw new HttpRequestException("connection refused");

        await Should.ThrowAsync<HttpRequestException>(() => h.SignIn.GetAccessTokenAsync(default));

        (await h.SignIn.IsSignedInAsync(default)).ShouldBeTrue();
        (await h.Store.GetStringAsync(CredentialKeys.RefreshToken(Server))).ShouldBe("refresh");
        h.SignIn.SignedOutReason.ShouldBeNull();
    }

    [Fact]
    public async Task A_refused_refresh_leaves_the_device_token_and_the_device_status_alone()
    {
        using var h = await Harness.CreateAsync();
        h.Api.DeviceResponder = _ => new DeviceInfo("approved", "PC", "fp", HostHarness.Start);
        (await h.DeviceTokens.GetAsync(default)).ShouldNotBeNullOrEmpty();
        var issued = h.Api.DeviceTokenAttempts;

        h.Api.TokenResponder = _ => throw new ServerApiException(400, "invalid_grant");
        await Should.ThrowAsync<NotSignedInException>(() => h.SignIn.GetAccessTokenAsync(default));

        // The cached device token is still served (not invalidated) and the device stays approved on it.
        await h.DeviceTokens.GetAsync(default);
        h.Api.DeviceTokenAttempts.ShouldBe(issued);
        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Approved);
        h.Device.LastError.ShouldBeNull();

        // A fresh device token is still issued from the device key after the cached one runs out.
        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.DeviceTokens.GetAsync(default);
        h.Api.DeviceTokenAttempts.ShouldBe(issued + 1);
    }

    [Fact]
    public async Task Signing_in_again_clears_the_signed_out_notice()
    {
        using var h = await Harness.CreateAsync();
        h.Api.TokenResponder = _ => throw new ServerApiException(400, "invalid_grant");
        await Should.ThrowAsync<NotSignedInException>(() => h.SignIn.GetAccessTokenAsync(default));
        h.SignIn.SignedOutReason.ShouldNotBeNull();

        h.Api.TokenResponder = null;
        var url = await h.SignIn.BeginAsync(default);
        var state = System.Web.HttpUtility.ParseQueryString(url.Query)["state"]!;
        await h.SignIn.CompleteAsync("the-code", state, default);

        h.SignIn.SignedOutReason.ShouldBeNull();
        (await h.SignIn.IsSignedInAsync(default)).ShouldBeTrue();
    }

    [Fact]
    public async Task The_local_page_shows_signed_out_with_the_way_to_sign_in_again()
    {
        var api = new FakeServerApi();
        var store = CredentialVault.InMemory();
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(Server, "BIM"), key);
        }

        await store.SetStringAsync(CredentialKeys.RefreshToken(Server), "refresh");
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = Server.ToString(), Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = store,
            ServerApi = api,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            CliFind = _ => null,
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<Coordboard.Client.Agents.CliInstall>>([]),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");

        var before = await StateAsync(client);
        before.GetProperty("signedIn").GetBoolean().ShouldBeTrue();
        before.GetProperty("signInState").GetString().ShouldBe("Signed in");

        api.TokenResponder = _ => throw new ServerApiException(400, "invalid_grant");
        await Should.ThrowAsync<NotSignedInException>(() => app.Services.GetRequiredService<SignInService>().GetAccessTokenAsync(default));

        var after = await StateAsync(client);
        after.GetProperty("signedIn").GetBoolean().ShouldBeFalse();
        after.GetProperty("signInState").GetString().ShouldBe("Signed out");
        after.GetProperty("signInNotice").GetString()!.ShouldContain("Sign in again with Sign in on this page");
        // The page renders lastError under the device card: the notice reaches it without a page change.
        after.GetProperty("lastError").GetString().ShouldBe(SignInService.SignedOutNotice);
    }

    private static async Task<JsonElement> StateAsync(HttpClient client)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/local/state");
        req.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        using var res = await client.SendAsync(req);
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("device");
    }

    private sealed class Harness : IDisposable
    {
        private Harness()
        {
            Config = new ConfigStore(null, new ClientConfig { Server = Server.ToString(), Project = "BIM", DeviceId = Guid.NewGuid() });
            Keys = new DeviceKeys(Store);
            DeviceTokens = new DeviceTokenSource(Api, Config, Keys, Clock);
            SignIn = new SignInService(Api, Config, Store, Clock);
            Device = new DeviceService(Api, Config, SignIn, Keys, DeviceTokens, Clock, new ActivityLog(Clock));
        }

        public FakeServerApi Api { get; } = new();
        public CredentialVault Store { get; } = CredentialVault.InMemory();
        public FakeTimeProvider Clock { get; } = new(HostHarness.Start);
        public ConfigStore Config { get; }
        public DeviceKeys Keys { get; }
        public DeviceTokenSource DeviceTokens { get; }
        public SignInService SignIn { get; }
        public DeviceService Device { get; }

        public static async Task<Harness> CreateAsync()
        {
            var h = new Harness();
            using var key = DeviceKeys.Generate();
            await h.Keys.SaveAsync(CredentialKeys.DeviceKey(Server, "BIM"), key);
            await h.Store.SetStringAsync(CredentialKeys.RefreshToken(Server), "refresh");
            return h;
        }

        public void Dispose()
        {
            DeviceTokens.Dispose();
            SignIn.Dispose();
        }
    }
}
