using System.Text;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

public sealed class DeviceSignInTests
{
    private static ConfigStore Config(string? tenant = null) =>
        new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", Tenant = tenant, DeviceName = "muse-vm" });

    private static string Jwt(object payload)
    {
        static string Seg(object o) => Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(o)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Seg(new { alg = "none" })}.{Seg(payload)}.sig";
    }

    [Fact]
    public async Task Begins_device_authorization_with_the_project_tenant_and_device_name_hints()
    {
        var api = new FakeServerApi();
        using var signIn = new SignInService(api, Config("root"), new InMemoryCredentialStore(), new FakeTimeProvider(HostHarness.Start));
        var prompt = await signIn.BeginDeviceAsync("BIM", "muse-vm", default);

        prompt.UserCode.ShouldBe("123456789012");
        prompt.VerificationUri.ShouldBe("https://board.test/connect/verify");
        prompt.VerificationUriComplete.ShouldBe("https://board.test/connect/verify?user_code=123456789012");
        api.DeviceAuthorizationRequests.Single().Endpoint.ShouldBe(new Uri("https://board.test/connect/device"));
        var form = api.DeviceAuthorizationRequests.Single().Form;
        form["client_id"].ShouldBe("coordboard-client");
        form["scope"].ShouldBe("openid profile offline_access coord.client");
        form["project"].ShouldBe("BIM");
        form["tenant"].ShouldBe("root");
        form["device_name"].ShouldBe("muse-vm");
    }

    [Fact]
    public async Task Polls_pending_and_slow_down_then_stores_the_tokens_and_reads_the_linked_project_and_agent()
    {
        var api = new FakeServerApi();
        var waits = new List<TimeSpan>();
        var notices = new List<string>();
        var answers = new Queue<object>([
            new ServerApiException(400, "pending", "authorization_pending"),
            new ServerApiException(400, "slow", "slow_down"),
            new OidcTokenResponse(Jwt(new { project = "BIM", agent = "coord-client-1" }), 300, "refresh-device", null),
        ]);
        api.TokenResponder = _ => answers.Dequeue() switch
        {
            OidcTokenResponse ok => ok,
            ServerApiException error => throw error,
            var other => throw new InvalidOperationException(other.GetType().Name),
        };
        var store = new InMemoryCredentialStore();
        using var signIn = new SignInService(api, Config(), store, new FakeTimeProvider(HostHarness.Start),
            (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        var prompt = await signIn.BeginDeviceAsync("BIM", "muse-vm", default);
        var result = await signIn.WaitDeviceAsync(prompt, notices.Add, default);

        result.Project.ShouldBe("BIM");
        result.Agent.ShouldBe("coord-client-1");
        waits.ShouldBe([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)]);
        notices.Single().ShouldContain("waiting 10 s");
        api.TokenRequests.Count.ShouldBe(3);
        api.TokenRequests.ShouldAllBe(r => r.Form["grant_type"] == "urn:ietf:params:oauth:grant-type:device_code"
            && r.Form["device_code"] == "dev-code-1" && r.Form["client_id"] == "coordboard-client");
        (await signIn.IsSignedInAsync(default)).ShouldBeTrue();
        (await store.GetStringAsync(CredentialKeys.RefreshToken(new Uri("https://board.test"), null), default)).ShouldBe("refresh-device");
    }

    [Theory]
    [InlineData("access_denied", "denied in the browser")]
    [InlineData("expired_token", "expired")]
    [InlineData("invalid_grant", "no longer valid")]
    [InlineData("invalid_token", "no longer valid")]
    public async Task Terminal_device_errors_have_exact_codes_and_plain_messages(string code, string expected)
    {
        var api = new FakeServerApi
        {
            TokenResponder = _ => throw new ServerApiException(400, code, code),
        };
        using var signIn = new SignInService(api, Config(), new InMemoryCredentialStore(), new FakeTimeProvider(HostHarness.Start),
            (_, _) => Task.CompletedTask);
        var prompt = await signIn.BeginDeviceAsync("BIM", "muse-vm", default);
        var error = await Should.ThrowAsync<DeviceSignInException>(() => signIn.WaitDeviceAsync(prompt, null, default));
        error.ErrorCode.ShouldBe(code);
        error.Message.ShouldContain(expected);
        error.Message.ShouldContain(code);
    }

    [Fact]
    public async Task A_board_without_device_authorization_says_so_before_polling()
    {
        var api = new FakeServerApi { DiscoveryDeviceEndpoint = null };
        using var signIn = new SignInService(api, Config(), new InMemoryCredentialStore(), new FakeTimeProvider(HostHarness.Start));
        var error = await Should.ThrowAsync<InvalidOperationException>(() => signIn.BeginDeviceAsync("BIM", "muse-vm", default));
        error.Message.ShouldContain("does not offer device sign-in");
    }
}
