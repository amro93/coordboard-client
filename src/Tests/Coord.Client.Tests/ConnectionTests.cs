using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1958 spike: the token provider and the auth handler. A board call that asks for its token (BoardBearer) gets it from
/// the provider, and the one 401 rule (invalidate, fetch again, send once more) lives in AuthHandler, not in the callers.
/// </summary>
public sealed class ConnectionTests
{
    private sealed record Sent(HttpMethod Method, string Path, string? Bearer, string? Body);

    /// <summary>Answers each request from a script and records what was sent (the bearer and body as they left).</summary>
    private sealed class Board(Func<int, HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Sent(request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.Parameter, body));
            return answer(Requests.Count - 1, request);
        }
    }

    /// <summary>A device token source that issues a new token after each invalidation.</summary>
    private sealed class CountingDeviceTokens : IDeviceTokenSource
    {
        public int Invalidations;
        public int Fetches;

        public Task<string> GetAsync(CancellationToken ct)
        {
            Fetches++;
            return Task.FromResult($"device-{Invalidations + 1}");
        }

        public void Invalidate() => Invalidations++;
    }

    private static ConfigStore Config() =>
        new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });

    private static HttpServerApi Api(HttpMessageHandler board, ITokenProvider? tokens) =>
        new(new HttpClient(board), Config(), TimeSpan.FromMilliseconds(1), tokens: tokens);

    private static TokenProvider Provider(IDeviceTokenSource device) => new(device, new FakeAgentTokens());

    private static HttpResponseMessage Token(string value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(new IssuedToken(value, 600)) };

    private static HttpResponseMessage Status(HttpStatusCode status) =>
        new(status) { Content = new StringContent("""{"detail":"refused"}""") };

    [Fact]
    public async Task A_deferred_bearer_is_sent_as_the_device_token_never_as_the_placeholder()
    {
        var board = new Board((_, _) => Token("agent-1"));
        var device = new CountingDeviceTokens();

        var issued = await Api(board, Provider(device)).GetAgentTokenAsync(BoardBearer.Device, "BIM", "claude-web-1", Guid.NewGuid(), ["coord.*"], default);

        issued.AccessToken.ShouldBe("agent-1");
        board.Requests.Single().Bearer.ShouldBe("device-1");
        board.Requests.ShouldAllBe(r => !BoardBearer.IsDeferred(r.Bearer));
    }

    [Fact]
    public async Task A_401_invalidates_the_token_and_sends_the_same_body_once_more_with_a_fresh_one()
    {
        var board = new Board((i, _) => i == 0 ? Status(HttpStatusCode.Unauthorized) : Token("agent-2"));
        var device = new CountingDeviceTokens();
        var session = Guid.NewGuid();

        var issued = await Api(board, Provider(device)).GetAgentTokenAsync(BoardBearer.Device, "BIM", "claude-web-1", session, ["coord.*"], default);

        issued.AccessToken.ShouldBe("agent-2");
        device.Invalidations.ShouldBe(1);
        board.Requests.Select(r => r.Bearer).ShouldBe(["device-1", "device-2"]);
        board.Requests[1].Body.ShouldBe(board.Requests[0].Body);
        board.Requests[1].Body!.ShouldContain(session.ToString());
    }

    [Fact]
    public async Task A_second_401_reaches_the_caller_without_a_third_send()
    {
        var board = new Board((_, _) => Status(HttpStatusCode.Unauthorized));
        var device = new CountingDeviceTokens();

        var e = await Should.ThrowAsync<ServerApiException>(() =>
            Api(board, Provider(device)).GetAgentTokenAsync(BoardBearer.Device, "BIM", "claude-web-1", Guid.NewGuid(), ["coord.*"], default));

        e.IsUnauthorized.ShouldBeTrue();
        board.Requests.Count.ShouldBe(2);
        device.Invalidations.ShouldBe(1);
    }

    [Fact]
    public async Task A_caller_given_token_is_sent_as_before_and_its_401_is_the_callers()
    {
        var board = new Board((_, _) => Status(HttpStatusCode.Unauthorized));
        var device = new CountingDeviceTokens();

        await Should.ThrowAsync<ServerApiException>(() =>
            Api(board, Provider(device)).GetAgentTokenAsync("hand-set", "BIM", "claude-web-1", Guid.NewGuid(), ["coord.*"], default));

        board.Requests.Single().Bearer.ShouldBe("hand-set");
        device.Fetches.ShouldBe(0);
        device.Invalidations.ShouldBe(0);
    }

    [Fact]
    public async Task A_deferred_bearer_without_a_token_provider_is_refused_before_anything_is_sent()
    {
        var board = new Board((_, _) => Token("never"));

        await Should.ThrowAsync<InvalidOperationException>(() =>
            Api(board, tokens: null).GetAgentTokenAsync(BoardBearer.Device, "BIM", "claude-web-1", Guid.NewGuid(), ["coord.*"], default));

        board.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_retried_5xx_read_keeps_its_token_on_every_attempt()
    {
        var board = new Board((i, _) => i == 0
            ? Status(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DeviceInfo("approved", "PC", "fp", null)) });
        var device = new CountingDeviceTokens();

        var info = await Api(board, Provider(device)).GetDeviceAsync(BoardBearer.Device, "BIM", Guid.NewGuid(), default);

        info.Status.ShouldBe("approved");
        board.Requests.Select(r => r.Bearer).ShouldBe(["device-1", "device-1"]);
    }

    [Fact]
    public async Task The_agent_token_path_end_to_end_recovers_from_an_expired_device_token()
    {
        // The vertical path of the spike: AgentTokenSource → HttpServerApi → AuthHandler → TokenProvider → device source.
        var board = new Board((i, _) => i == 0 ? Status(HttpStatusCode.Unauthorized) : Token("agent-jwt"));
        var device = new CountingDeviceTokens();
        var source = new AgentTokenSource(Api(board, Provider(device)), Config(), new FakeTimeProvider(HostHarness.Start));

        (await source.GetAsync("claude-web-1", Guid.NewGuid(), default)).ShouldBe("agent-jwt");
        (await source.GetAsync("claude-web-1", Guid.NewGuid(), default)).ShouldBe("agent-jwt");

        device.Invalidations.ShouldBe(1);
        board.Requests.Select(r => r.Bearer).ShouldBe(["device-1", "device-2", "device-2"]);
    }

    [Fact]
    public async Task A_request_without_board_auth_passes_through_untouched()
    {
        var board = new Board((_, _) => Status(HttpStatusCode.Unauthorized));
        var device = new CountingDeviceTokens();
        using var client = new HttpClient(new AuthHandler(Provider(device)) { InnerHandler = board });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://board.test/x");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "own");

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        board.Requests.Single().Bearer.ShouldBe("own");
        device.Fetches.ShouldBe(0);
    }

    [Fact]
    public async Task The_token_provider_maps_each_kind_to_its_source()
    {
        var device = new CountingDeviceTokens();
        var agents = new FakeAgentTokens();
        var provider = new TokenProvider(device, agents);
        var session = Guid.NewGuid();

        (await provider.GetAsync(TokenKind.Device, TokenScope.None)).ShouldBe("device-1");
        (await provider.GetAsync(TokenKind.Agent, TokenScope.ForAgent("claude-web-1", session))).ShouldBe("agent-jwt-claude-web-1-0");
        provider.Invalidate(TokenKind.Device, TokenScope.None);
        provider.Invalidate(TokenKind.Agent, TokenScope.ForAgent("claude-web-1", session));

        device.Invalidations.ShouldBe(1);
        agents.Invalidations.ShouldBe(1);
        await Should.ThrowAsync<ArgumentException>(async () => await provider.GetAsync(TokenKind.Agent, TokenScope.None));
        await Should.ThrowAsync<NotSupportedException>(async () => await provider.GetAsync(TokenKind.Task, TokenScope.ForTask("claude-web-1", session, "CB-1")));
        await Should.ThrowAsync<InvalidOperationException>(async () => await provider.GetAsync(TokenKind.SignIn, TokenScope.None));
    }
}
