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

    // ---- CB-2374: the board is away for a moment (a deploy restarts it) while the code waits for its approval --------

    public static TheoryData<string> Outages => ["connection", "timeout", "500", "502", "503", "504"];

    private static Exception Outage(string kind) => kind switch
    {
        "connection" => new HttpRequestException("An error occurred while sending the request."),
        "timeout" => new TaskCanceledException("The operation was canceled."),
        _ => new ServerApiException(int.Parse(kind, System.Globalization.CultureInfo.InvariantCulture), $"POST /connect/token → {kind}: Bad Gateway"),
    };

    /// <summary>A sign-in whose pauses move the clock, so a code really expires while it waits.</summary>
    private static (SignInService SignIn, List<TimeSpan> Waits) WithClock(FakeServerApi api, ICredentialStore? store = null)
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var waits = new List<TimeSpan>();
        return (new SignInService(api, Config(), store ?? new InMemoryCredentialStore(), clock, (wait, _) =>
        {
            waits.Add(wait);
            clock.Advance(wait);
            return Task.CompletedTask;
        }), waits);
    }

    private static Func<IReadOnlyDictionary<string, string>, OidcTokenResponse> Answers(params object[] answers)
    {
        var queue = new Queue<object>(answers);
        return _ => queue.Dequeue() switch
        {
            OidcTokenResponse ok => ok,
            Exception error => throw error,
            var other => throw new InvalidOperationException(other.GetType().Name),
        };
    }

    private static OidcTokenResponse Approved() => new(Jwt(new { project = "BIM", agent = "coord-client-1" }), 300, "refresh-device", null);

    private static ServerApiException Pending() => new(400, "pending", "authorization_pending");

    [Theory]
    [MemberData(nameof(Outages))]
    public async Task A_board_that_is_away_for_a_moment_does_not_end_the_wait_and_the_same_code_connects(string kind)
    {
        var api = new FakeServerApi { TokenResponder = Answers(Pending(), Outage(kind), Outage(kind), Outage(kind), Outage(kind), Outage(kind), Pending(), Approved()) };
        var (signIn, waits) = WithClock(api);
        using var _ = signIn;
        var notices = new List<string>();
        var prompt = await signIn.BeginDeviceAsync("BIM", "muse-vm", default);

        var result = await signIn.WaitDeviceAsync(prompt, notices.Add, default);

        result.Agent.ShouldBe("coord-client-1");
        api.DeviceAuthorizationRequests.Count.ShouldBe(1); // no new code
        api.TokenRequests.ShouldAllBe(r => r.Form["device_code"] == "dev-code-1");
        // the pause grows up to 30 s and is the normal one again once the board answers
        waits.Select(w => w.TotalSeconds).ShouldBe([5, 5, 10, 20, 30, 30, 5]);
        notices.Single().ShouldContain("The board can't be reached");
        notices.Single().ShouldContain("keeps trying until the code expires");
    }

    [Fact]
    public async Task Each_outage_is_told_once()
    {
        var api = new FakeServerApi { TokenResponder = Answers(Outage("502"), Outage("502"), Pending(), Outage("connection"), Approved()) };
        var (signIn, _) = WithClock(api);
        using var __ = signIn;
        var notices = new List<string>();

        await signIn.WaitDeviceAsync(await signIn.BeginDeviceAsync("BIM", "muse-vm", default), notices.Add, default);

        notices.Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_pause_is_never_shorter_than_the_interval_the_board_asked_for()
    {
        var slow = new ServerApiException(400, "slow", "slow_down");
        var api = new FakeServerApi { TokenResponder = Answers(slow, slow, slow, slow, slow, slow, Outage("502"), Outage("502"), Approved()) };
        var (signIn, waits) = WithClock(api);
        using var _ = signIn;

        await signIn.WaitDeviceAsync(await signIn.BeginDeviceAsync("BIM", "muse-vm", default), null, default);

        waits.TakeLast(3).Select(w => w.TotalSeconds).ShouldBe([35, 35, 35]);
    }

    [Fact]
    public async Task A_board_that_stays_away_ends_the_wait_when_the_code_expires_with_the_usual_message()
    {
        var api = new FakeServerApi { TokenResponder = _ => throw Outage("connection") };
        var (signIn, waits) = WithClock(api);
        using var _ = signIn;
        var prompt = await signIn.BeginDeviceAsync("BIM", "muse-vm", default);

        var error = await Should.ThrowAsync<DeviceSignInException>(() => signIn.WaitDeviceAsync(prompt, null, default));

        error.ErrorCode.ShouldBe("expired_token");
        error.Message.ShouldBe("The code expired before it was approved (expired_token). Run connect again for a new code.");
        waits.Aggregate(TimeSpan.Zero, (sum, w) => sum + w).ShouldBe(prompt.ExpiresAt - HostHarness.Start); // never past the expiry
    }

    [Fact]
    public async Task A_refusal_after_an_outage_and_an_unknown_refusal_still_end_the_wait()
    {
        var denied = new FakeServerApi { TokenResponder = Answers(Outage("503"), new ServerApiException(400, "denied", "access_denied")) };
        var (signIn, _) = WithClock(denied);
        using var __ = signIn;
        (await Should.ThrowAsync<DeviceSignInException>(async () =>
            await signIn.WaitDeviceAsync(await signIn.BeginDeviceAsync("BIM", "muse-vm", default), null, default))).ErrorCode.ShouldBe("access_denied");

        var refused = new FakeServerApi { TokenResponder = _ => throw new ServerApiException(400, "no", "invalid_client") };
        var (other, _) = WithClock(refused);
        using var ___ = other;
        await Should.ThrowAsync<ServerApiException>(async () =>
            await other.WaitDeviceAsync(await other.BeginDeviceAsync("BIM", "muse-vm", default), null, default));
        refused.TokenRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Stopping_the_client_ends_the_wait_and_is_not_an_outage()
    {
        using var stop = new CancellationTokenSource();
        var api = new FakeServerApi { TokenResponder = _ => { stop.Cancel(); throw new OperationCanceledException(stop.Token); } };
        var (signIn, _) = WithClock(api);
        using var __ = signIn;
        var notices = new List<string>();
        var prompt = await signIn.BeginDeviceAsync("BIM", "muse-vm", default);

        await Should.ThrowAsync<OperationCanceledException>(() => signIn.WaitDeviceAsync(prompt, notices.Add, stop.Token));
        api.TokenRequests.Count.ShouldBe(1);
        notices.ShouldBeEmpty();
    }

    /// <summary>The real HTTP layer: a dropped connection and a proxy's HTML 502 are outages, not answers.</summary>
    [Fact]
    public async Task Over_HTTP_a_dropped_connection_and_a_proxy_502_are_waited_out()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            HttpResponseMessage Json(string body, int status = 200) =>
                new((System.Net.HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (request.RequestUri!.AbsolutePath != "/connect/token")
                return request.RequestUri.AbsolutePath.EndsWith("/device", StringComparison.Ordinal)
                    ? Json("""{"device_code":"d1","user_code":"1234","verification_uri":"https://board.test/v","expires_in":600,"interval":5}""")
                    : Json("""{"issuer":"https://board.test/","authorization_endpoint":"https://board.test/connect/authorize","token_endpoint":"https://board.test/connect/token","device_authorization_endpoint":"https://board.test/connect/device"}""");
            return ++calls switch
            {
                1 => Json("""{"error":"authorization_pending"}""", 400),
                2 => throw new HttpRequestException("An error occurred while sending the request.", new IOException("The response ended prematurely.")),
                3 => new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway) { Content = new StringContent("<html>502 Bad Gateway</html>") },
                _ => Json($$"""{"access_token":"{{Jwt(new { project = "BIM", agent = "a1" })}}","expires_in":300}"""),
            };
        }));
        var config = Config();
        var clock = new FakeTimeProvider(HostHarness.Start);
        using var signIn = new SignInService(new HttpServerApi(http, config, retryBase: TimeSpan.FromMilliseconds(1)), config,
            new InMemoryCredentialStore(), clock, (wait, _) => { clock.Advance(wait); return Task.CompletedTask; });
        var notices = new List<string>();

        var result = await signIn.WaitDeviceAsync(await signIn.BeginDeviceAsync("BIM", "muse-vm", default), notices.Add, default);

        result.Agent.ShouldBe("a1");
        calls.ShouldBe(4);
        notices.Count.ShouldBe(1);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}
