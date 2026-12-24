using System.Net;
using System.Net.Http.Json;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1965: the token provider is the one store of the client's board tokens. Each is renewed a minute before it ends, by one
/// fetch at a time, and a session that ends leaves nothing behind.
/// </summary>
public sealed class TokenProviderTests
{
    private const string Agent = "claude-web-1";

    private readonly FakeTimeProvider _clock = new(HostHarness.Start);

    private static ConfigStore Config() =>
        new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });

    /// <summary>A provider whose every kind is fetched here: the tokens are numbered in the order they were fetched.</summary>
    private (TokenProvider Tokens, List<(TokenKind Kind, TokenScope Scope)> Fetched) Counting(Func<Task>? wait = null)
    {
        var tokens = new TokenProvider(_clock);
        var fetched = new List<(TokenKind, TokenScope)>();
        foreach (var kind in Enum.GetValues<TokenKind>())
        {
            tokens.Use(kind, async (scope, _) =>
            {
                int n;
                lock (fetched)
                {
                    fetched.Add((kind, scope));
                    n = fetched.Count;
                }

                await (wait?.Invoke() ?? Task.CompletedTask);
                return new IssuedToken($"{kind}-{n}", 600);
            });
        }

        return (tokens, fetched);
    }

    private static TokenScope ScopeOf(TokenKind kind, Guid session) => kind switch
    {
        TokenKind.Agent => TokenScope.ForAgent(Agent, session),
        TokenKind.Task => TokenScope.ForTask(Agent, session, "CB-1"),
        _ => TokenScope.None,
    };

    [Theory]
    [InlineData(TokenKind.Device)]
    [InlineData(TokenKind.Agent)]
    [InlineData(TokenKind.Task)]
    [InlineData(TokenKind.SignIn)]
    public async Task Ten_calls_at_the_same_moment_cause_one_fetch_of_each_kind(TokenKind kind)
    {
        var gate = new TaskCompletionSource();
        var (tokens, fetched) = Counting(() => gate.Task);
        var scope = ScopeOf(kind, Guid.NewGuid());

        var calls = Enumerable.Range(0, 10).Select(_ => tokens.GetAsync(kind, scope).AsTask()).ToList();
        gate.SetResult();

        (await Task.WhenAll(calls)).ShouldAllBe(t => t == $"{kind}-1");
        fetched.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(TokenKind.Device)]
    [InlineData(TokenKind.Agent)]
    [InlineData(TokenKind.Task)]
    [InlineData(TokenKind.SignIn)]
    public async Task Each_kind_is_renewed_one_minute_before_it_ends(TokenKind kind)
    {
        var (tokens, _) = Counting();
        var scope = ScopeOf(kind, Guid.NewGuid());

        (await tokens.GetAsync(kind, scope)).ShouldBe($"{kind}-1");
        _clock.Advance(TimeSpan.FromSeconds(539));
        (await tokens.GetAsync(kind, scope)).ShouldBe($"{kind}-1");
        _clock.Advance(TimeSpan.FromSeconds(1)); // 540 of 600 s
        (await tokens.GetAsync(kind, scope)).ShouldBe($"{kind}-2");
    }

    [Fact]
    public async Task Ten_calls_refused_with_the_same_token_renew_it_once()
    {
        // Each of the ten learns of the 401 at its own time: a late one must not drop the token that was just renewed.
        var (tokens, fetched) = Counting();
        var scope = TokenScope.ForAgent(Agent, Guid.NewGuid());
        var refused = await tokens.GetAsync(TokenKind.Agent, scope);

        for (var i = 0; i < 10; i++)
        {
            tokens.Invalidate(TokenKind.Agent, scope, refused);
            (await tokens.GetAsync(TokenKind.Agent, scope)).ShouldBe("Agent-2");
        }

        fetched.Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_number_of_kept_tokens_is_the_same_after_100_sessions_as_after_one()
    {
        var api = new FakeServerApi();
        var tokens = new TokenProvider(_clock);
        var source = new AgentTokenSource(api, Config(), _clock, tokens);

        async Task SessionAsync(int n)
        {
            var session = Guid.NewGuid();
            await source.GetAsync(Agent, session, default);
            await source.MintForTurnAsync(Agent, session, $"CB-{n}", default);
            source.EndSession(Agent, session);
        }

        await SessionAsync(1);
        var after = tokens.Count;
        for (var n = 2; n <= 100; n++)
        {
            await SessionAsync(n);
        }

        tokens.Count.ShouldBe(after);
        after.ShouldBe(0, "a session that ended keeps nothing");
        api.AgentTokenCalls.Count.ShouldBe(100);
    }

    [Fact]
    public async Task Ending_a_session_leaves_the_agents_other_session_and_other_agents_alone()
    {
        var (tokens, fetched) = Counting();
        var (ended, open) = (Guid.NewGuid(), Guid.NewGuid());
        await tokens.GetAsync(TokenKind.Agent, TokenScope.ForAgent(Agent, ended));
        await tokens.GetAsync(TokenKind.Task, TokenScope.ForTask(Agent, ended, "CB-1"));
        await tokens.GetAsync(TokenKind.Agent, TokenScope.ForAgent(Agent, open));
        await tokens.GetAsync(TokenKind.Agent, TokenScope.ForAgent("claude-web-2", ended));

        tokens.EndSession(Agent, ended);

        tokens.Count.ShouldBe(2);
        (await tokens.GetAsync(TokenKind.Agent, TokenScope.ForAgent(Agent, open))).ShouldBe("Agent-3");
        (await tokens.GetAsync(TokenKind.Agent, TokenScope.ForAgent("claude-web-2", ended))).ShouldBe("Agent-4");
        fetched.Count.ShouldBe(4);
    }

    [Fact]
    public async Task Revoke_drops_all_tokens_of_the_agent_at_once_and_no_others()
    {
        var api = new FakeServerApi();
        var tokens = new TokenProvider(_clock);
        var source = new AgentTokenSource(api, Config(), _clock, tokens);
        var session = Guid.NewGuid();
        await source.GetAsync(Agent, session, default);
        await source.GetAsync(Agent, Guid.NewGuid(), default);
        await source.GetAsync(Agent, Guid.Empty, default); // the client's own reports
        await source.MintForTurnAsync(Agent, session, "CB-1", default);
        var other = await source.GetAsync("claude-web-2", session, default);

        source.Revoke(Agent);

        tokens.Count.ShouldBe(1);
        source.CurrentTaskToken("BIM", Agent, "CB-1").ShouldBeNull();
        (await source.GetAsync("claude-web-2", session, default)).ShouldBe(other);
        api.AgentTokenCalls.Count.ShouldBe(4);
        await source.GetAsync(Agent, session, default);
        api.AgentTokenCalls.Count.ShouldBe(5);
    }

    [Fact]
    public async Task A_token_the_board_refuses_for_an_ended_session_is_not_kept()
    {
        var api = new FakeServerApi { AgentTokenSessionFailure = _ => new ServerApiException(400, "this session was ended or revoked: start a fresh session") };
        var tokens = new TokenProvider(_clock);
        var source = new AgentTokenSource(api, Config(), _clock, tokens);

        await Should.ThrowAsync<ServerApiException>(() => source.GetAsync(Agent, Guid.NewGuid(), default));

        tokens.Count.ShouldBe(0);
    }

    [Fact]
    public async Task The_three_sources_keep_their_tokens_in_the_one_store()
    {
        var api = new FakeServerApi();
        var store = new InMemoryCredentialStore();
        var config = Config();
        var keys = new DeviceKeys(store);
        using var key = DeviceKeys.Generate();
        await keys.SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        await store.SetStringAsync(CredentialKeys.RefreshToken(new Uri("https://board.test")), "refresh-1");
        var tokens = new TokenProvider(_clock);
        var device = new DeviceTokenSource(api, config, keys, _clock, tokens);
        var agents = new AgentTokenSource(api, config, _clock, tokens);
        var person = new SignInService(api, config, store, _clock, tokens: tokens);
        var session = Guid.NewGuid();

        (await tokens.GetAsync(TokenKind.Device, TokenScope.None)).ShouldBe(await device.GetAsync(default));
        (await tokens.GetAsync(TokenKind.Agent, TokenScope.ForAgent(Agent, session))).ShouldBe(await agents.GetAsync(Agent, session, default));
        (await tokens.GetAsync(TokenKind.SignIn, TokenScope.None)).ShouldBe(await person.GetAccessTokenAsync(default));
        var task = await tokens.GetAsync(TokenKind.Task, TokenScope.ForTask(Agent, session, "cb-1"));
        agents.CurrentTaskToken("BIM", Agent, "CB-1")!.AccessToken.ShouldBe(task);
        tokens.Count.ShouldBe(4);
    }

    [Fact]
    public async Task An_agents_bearer_is_sent_as_its_token_and_a_401_renews_it_once()
    {
        // AgentWaiter's call: it hands on the bearer, the connection does the rest.
        var sent = new List<string?>();
        var board = new Answers(request =>
        {
            sent.Add(request.Headers.Authorization?.Parameter);
            return sent.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"detail":"expired"}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { info = "x" }) };
        });
        var (tokens, fetched) = Counting();
        var session = Guid.NewGuid();
        using var http = new HttpClient(board);
        var api = new HttpServerApi(http, Config(), TimeSpan.FromMilliseconds(1), tokens: tokens);

        await Record.ExceptionAsync(() => api.CallToolAsync(BoardBearer.Agent(Agent, session), "BIM", "board_wait", new { seconds = 1 }, default));

        sent.ShouldBe(["Agent-1", "Agent-2"]);
        fetched.ShouldAllBe(f => f.Kind == TokenKind.Agent && f.Scope == TokenScope.ForAgent(Agent, session));
    }

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}
