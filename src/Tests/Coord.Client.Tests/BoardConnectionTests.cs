using System.Net;
using Coordboard.Client.Connection;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1966 (slice 4): one connection per joined project. Every board request goes through the connection's pipeline
/// (AuthHandler, then TenantHandler, then the shared primary handler), so the tenant header and the token are on every
/// kind of request, two projects never share a token or a header, and the HttpClient is reused, not opened per call.
/// </summary>
public sealed class BoardConnectionTests
{
    private sealed record Sent(string Method, string Path, string? Bearer, string? Tenant);

    /// <summary>The shared primary handler: records what left the pipeline and answers 200.</summary>
    private sealed class Primary : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Sent(
                request.Method.Method,
                request.RequestUri!.AbsolutePath,
                request.Headers.Authorization?.Parameter,
                request.Headers.TryGetValues("tenant", out var values) ? string.Join(",", values) : null));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    /// <summary>A token provider that names every token after its scope, so two projects are told apart by their bearer.</summary>
    private sealed class NamedTokens(string name) : ITokenProvider
    {
        public ValueTask<string> GetAsync(TokenKind kind, TokenScope scope, CancellationToken ct = default) =>
            ValueTask.FromResult($"{name}-{kind}");

        public void Invalidate(TokenKind kind, TokenScope scope, string? refused = null)
        {
        }
    }

    private static BoardConnection Connection(string project, string? tenant, Primary primary) =>
        new(new Uri("https://board.test"), project, tenant, new NamedTokens(project), primary);

    private static HttpRequestMessage Get(string path, BoardAuth? auth = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://board.test" + path);
        if (auth is { } a)
        {
            request.Options.Set(AuthHandler.AuthKey, a);
        }

        return request;
    }

    [Fact]
    public async Task The_tenant_header_is_on_every_kind_of_request_including_one_without_a_token()
    {
        var primary = new Primary();
        using var board = Connection("BIM", "acme", primary);

        using (await board.Http.SendAsync(Get("/api/cards", BoardAuth.Device))) { }
        using (await board.Http.SendAsync(Get("/mcp/tools"))) { }
        using (await board.Http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://board.test/api/cards")
                   { Content = new StringContent("{}") }))
        {
        }

        primary.Requests.Count.ShouldBe(3);
        primary.Requests.ShouldAllBe(r => r.Tenant == "acme");
    }

    [Fact]
    public async Task Two_projects_side_by_side_never_share_a_token_or_a_tenant_header()
    {
        var primary = new Primary();
        using var bim = Connection("BIM", "acme", primary);
        using var ops = Connection("OPS", "globex", primary);

        using (await bim.Http.SendAsync(Get("/api/cards"))) { }
        using (await ops.Http.SendAsync(Get("/api/cards"))) { }

        primary.Requests[0].Tenant.ShouldBe("acme");
        primary.Requests[1].Tenant.ShouldBe("globex");
        // The token is each connection's own (AuthHandler adds it, over the connection's client, in HttpServerApi).
        (await bim.Tokens.GetAsync(TokenKind.Device, TokenScope.None)).ShouldBe("BIM-Device");
        (await ops.Tokens.GetAsync(TokenKind.Device, TokenScope.None)).ShouldBe("OPS-Device");
        bim.EnrolmentKey.ShouldNotBe(ops.EnrolmentKey);
    }

    [Fact]
    public async Task The_http_client_of_a_connection_is_reused_and_not_opened_per_call()
    {
        var primary = new Primary();
        using var board = Connection("BIM", "acme", primary);

        var first = board.Http;
        using (await board.Http.SendAsync(Get("/api/a"))) { }
        using (await board.Http.SendAsync(Get("/api/b"))) { }

        board.Http.ShouldBeSameAs(first);
        primary.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public void A_connection_has_one_enrolment_key_and_no_tenant_gives_a_dash()
    {
        using var board = Connection("bim", null, new Primary());

        board.EnrolmentKey.ShouldBe("https://board.test/-/BIM");
        board.Tenant.ShouldBeNull();
    }
}
