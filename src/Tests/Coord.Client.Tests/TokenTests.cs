using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

public sealed class TokenTests
{
    private static ConfigStore Config(Guid? deviceId = null) =>
        new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = deviceId ?? Guid.NewGuid() });

    [Fact]
    public async Task Refreshing_token_is_reused_until_one_minute_before_expiry()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var fetches = 0;
        using var token = new RefreshingToken(clock, _ => Task.FromResult(new IssuedToken($"t{++fetches}", 600)));

        (await token.GetAsync(default)).ShouldBe("t1");
        clock.Advance(TimeSpan.FromSeconds(539));
        (await token.GetAsync(default)).ShouldBe("t1");
        clock.Advance(TimeSpan.FromSeconds(1)); // 540 s = expiry − 60 s
        (await token.GetAsync(default)).ShouldBe("t2");
        fetches.ShouldBe(2);
    }

    [Fact]
    public async Task Refreshing_token_single_flight_for_concurrent_callers()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var fetches = 0;
        var gate = new TaskCompletionSource();
        using var token = new RefreshingToken(clock, async _ =>
        {
            Interlocked.Increment(ref fetches);
            await gate.Task;
            return new IssuedToken("t", 600);
        });

        var all = Enumerable.Range(0, 10).Select(_ => token.GetAsync(default)).ToList();
        gate.SetResult();
        (await Task.WhenAll(all)).ShouldAllBe(t => t == "t");
        fetches.ShouldBe(1);
    }

    [Fact]
    public async Task Invalidate_forces_a_new_fetch()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var n = 0;
        using var token = new RefreshingToken(clock, _ => Task.FromResult(new IssuedToken($"t{++n}", 600)));
        await token.GetAsync(default);
        token.Invalidate();
        (await token.GetAsync(default)).ShouldBe("t2");
    }

    [Fact]
    public async Task Agent_tokens_are_per_session_refreshed_before_expiry_and_dropped_on_revoke()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var api = new FakeServerApi();
        var source = new AgentTokenSource(api, new FakeDeviceTokens(), Config(), clock);
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();

        var a = await source.GetAsync("claude-web-1", s1, default);
        (await source.GetAsync("claude-web-1", s1, default)).ShouldBe(a);
        var b = await source.GetAsync("claude-web-1", s2, default);
        b.ShouldNotBe(a);
        api.AgentTokenCalls.Count.ShouldBe(2);

        clock.Advance(TimeSpan.FromSeconds(541)); // 10-minute token, refreshed 1 min early
        (await source.GetAsync("claude-web-1", s1, default)).ShouldNotBe(a);
        api.AgentTokenCalls.Count.ShouldBe(3);

        source.Revoke("claude-web-1");
        await source.GetAsync("claude-web-1", s1, default);
        api.AgentTokenCalls.Count.ShouldBe(4);
    }

    [Fact]
    public async Task Agent_token_retries_once_with_a_new_device_token_after_401()
    {
        var api = new FakeServerApi();
        var device = new FakeDeviceTokens();
        var failures = 1;
        api.AgentTokenFailure = _ => failures-- > 0 ? new ServerApiException(401, "expired") : null;
        var source = new AgentTokenSource(api, device, Config(), new FakeTimeProvider(HostHarness.Start));

        (await source.GetAsync("claude-web-1", Guid.NewGuid(), default)).ShouldStartWith("agent-jwt");
        device.Invalidations.ShouldBe(1);
    }

    [Fact]
    public async Task Device_token_uses_a_60_second_es256_assertion_signed_by_the_stored_key()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var store = new InMemoryCredentialStore();
        var keys = new DeviceKeys(store);
        var deviceId = Guid.NewGuid();
        var config = Config(deviceId);
        using var key = DeviceKeys.Generate();
        await keys.SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        var api = new FakeServerApi();
        using var source = new DeviceTokenSource(api, config, keys, clock);

        (await source.GetAsync(default)).ShouldBe("device-1");
        (await source.GetAsync(default)).ShouldBe("device-1");
        clock.Advance(TimeSpan.FromMinutes(14)); // 15-minute token → refreshed at 14 min
        (await source.GetAsync(default)).ShouldBe("device-2");

        Jws.VerifyEs256(api.DeviceAssertions[0], key, out var p).ShouldBeTrue();
        p.GetProperty("iss").GetString().ShouldBe(deviceId.ToString());
        p.GetProperty("sub").GetString().ShouldBe(deviceId.ToString());
        p.GetProperty("aud").GetString().ShouldBe("https://board.test/api/v1/coord/devices/token");
        (p.GetProperty("exp").GetInt64() - p.GetProperty("iat").GetInt64()).ShouldBe(60);
        Jws.VerifyEs256(api.DeviceAssertions[1], key, out var p2).ShouldBeTrue();
        p2.GetProperty("jti").GetString().ShouldNotBe(p.GetProperty("jti").GetString());

        using var other = DeviceKeys.Generate();
        Jws.VerifyEs256(api.DeviceAssertions[0], other, out _).ShouldBeFalse();
    }

    [Fact]
    public void Rotation_proof_is_signed_with_the_new_key()
    {
        using var newKey = DeviceKeys.Generate();
        var id = Guid.NewGuid();
        var proof = Jws.RotationProof(newKey, id, HostHarness.Start);
        Jws.VerifyEs256(proof, newKey, out var p).ShouldBeTrue();
        p.GetProperty("deviceId").GetString().ShouldBe(id.ToString());
        p.GetProperty("iat").GetInt64().ShouldBe(HostHarness.Start.ToUnixTimeSeconds());
        p.TryGetProperty("jti", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task Sign_in_uses_pkce_s256_and_keeps_the_refresh_token_only_in_the_credential_store()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var api = new FakeServerApi();
        var store = new InMemoryCredentialStore();
        var config = Config();
        using var signIn = new SignInService(api, config, store, clock);

        var url = await signIn.BeginAsync(default);
        var q = System.Web.HttpUtility.ParseQueryString(url.Query);
        url.GetLeftPart(UriPartial.Path).ShouldBe("https://board.test/connect/authorize");
        q["client_id"].ShouldBe("coordboard-client");
        q["redirect_uri"].ShouldBe("http://127.0.0.1:7788/callback");
        q["scope"].ShouldBe("openid profile offline_access coord.client");
        q["code_challenge_method"].ShouldBe("S256");
        q["response_type"].ShouldBe("code");

        await signIn.CompleteAsync("the-code", q["state"]!, default);
        var form = api.TokenRequests.Single().Form;
        form["grant_type"].ShouldBe("authorization_code");
        form["code"].ShouldBe("the-code");
        var challenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"])));
        challenge.ShouldBe(q["code_challenge"]);

        (await store.GetStringAsync(CredentialKeys.RefreshToken(new Uri("https://board.test")))).ShouldBe("refresh-1");
        (await signIn.IsSignedInAsync(default)).ShouldBeTrue();
        (await signIn.GetAccessTokenAsync(default)).ShouldBe("user-at");
    }

    [Fact]
    public async Task Sign_in_refuses_an_unknown_state()
    {
        using var signIn = new SignInService(new FakeServerApi(), Config(), new InMemoryCredentialStore(), new FakeTimeProvider());
        await signIn.BeginAsync(default);
        await Should.ThrowAsync<InvalidOperationException>(() => signIn.CompleteAsync("code", "forged-state", default));
    }

    [Fact]
    public async Task User_token_is_refreshed_with_the_stored_refresh_token_and_the_rotated_one_is_stored()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var api = new FakeServerApi();
        var store = new InMemoryCredentialStore();
        var key = CredentialKeys.RefreshToken(new Uri("https://board.test"));
        await store.SetStringAsync(key, "refresh-old");
        api.TokenResponder = f => f["grant_type"] == "refresh_token" && f["refresh_token"] == "refresh-old"
            ? new OidcTokenResponse("user-at-2", 300, "refresh-new", null)
            : throw new ServerApiException(400, "invalid_grant");
        using var signIn = new SignInService(api, Config(), store, clock);

        (await signIn.GetAccessTokenAsync(default)).ShouldBe("user-at-2");
        (await store.GetStringAsync(key)).ShouldBe("refresh-new");
    }

    [Fact]
    public async Task Without_a_refresh_token_the_person_is_not_signed_in()
    {
        using var signIn = new SignInService(new FakeServerApi(), Config(), new InMemoryCredentialStore(), new FakeTimeProvider());
        (await signIn.IsSignedInAsync(default)).ShouldBeFalse();
        await Should.ThrowAsync<NotSignedInException>(() => signIn.GetAccessTokenAsync(default));
    }

    [Fact]
    public async Task Task_token_is_re_minted_for_turn_and_retries_once_after_401()
    {
        var api = new FakeServerApi();
        var device = new FakeDeviceTokens();
        var failures = 1;
        api.TaskTokenFailure = _ => failures-- > 0 ? new ServerApiException(401, "expired") : null;
        var source = new AgentTokenSource(api, device, Config(), new FakeTimeProvider(HostHarness.Start));
        var session = Guid.NewGuid();

        var first = await source.MintForTurnAsync("claude-web-1", session, "CB-491", default);
        device.Invalidations.ShouldBe(1);
        source.CurrentTaskToken("BIM", "claude-web-1", "CB-491").ShouldBe(first);

        var second = await source.MintForTurnAsync("claude-web-1", session, "CB-491", default);
        second.ShouldNotBe(first);
        source.CurrentTaskToken("BIM", "claude-web-1", "CB-491").ShouldBe(second);
        api.TaskTokenCalls.Count.ShouldBe(2);
    }

    private static string Base64UrlEncode(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
