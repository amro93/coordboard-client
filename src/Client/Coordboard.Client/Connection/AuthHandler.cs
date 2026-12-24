using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;

namespace Coordboard.Client.Connection;

/// <summary>CB-1958: which token a board request is sent with (set on the request, read by <see cref="AuthHandler"/>).</summary>
public readonly record struct BoardAuth(TokenKind Kind, TokenScope Scope)
{
    public static readonly BoardAuth Device = new(TokenKind.Device, TokenScope.None);

    public static BoardAuth Agent(string handle, Guid session) => new(TokenKind.Agent, TokenScope.ForAgent(handle, session));
}

/// <summary>
/// CB-1958 (migration bridge): a bearer that is not a token but asks the connection for one. It lets a caller move to
/// <see cref="ITokenProvider"/> + <see cref="AuthHandler"/> without changing the ~50 <c>IServerApi</c> signatures that take
/// a <c>string deviceToken</c> today: the caller passes <see cref="Device"/> instead of fetching the token itself, and
/// <c>HttpServerApi</c> turns it into a <see cref="BoardAuth"/> on the request. It is never sent: without a token provider
/// <c>HttpServerApi</c> refuses it. Removed when slice 6 drops the token parameters (see the CB-1958 plan).
/// </summary>
public static class BoardBearer
{
    private const string Prefix = "cb-deferred:";
    private const string AgentPrefix = Prefix + "agent:";

    /// <summary>Send this call with the project's device token, and let the connection handle a 401.</summary>
    public const string Device = Prefix + "device";

    /// <summary>CB-1965: send this call with the agent's token for this session, and let the connection handle a 401.</summary>
    public static string Agent(string handle, Guid session) => $"{AgentPrefix}{session:N}:{handle}";

    public static bool IsDeferred([NotNullWhen(true)] string? bearer) =>
        bearer is not null && bearer.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool TryParse(string? bearer, out BoardAuth auth)
    {
        auth = default;
        if (!IsDeferred(bearer))
        {
            return false;
        }

        if (string.Equals(bearer, Device, StringComparison.Ordinal))
        {
            auth = BoardAuth.Device;
            return true;
        }

        if (bearer.StartsWith(AgentPrefix, StringComparison.Ordinal)
            && bearer[AgentPrefix.Length..].Split(':', 2) is [var session, { Length: > 0 } handle] && Guid.TryParseExact(session, "N", out var id))
        {
            auth = BoardAuth.Agent(handle, id);
            return true;
        }

        throw new ArgumentException($"Unknown deferred bearer '{bearer}'.", nameof(bearer));
    }
}

/// <summary>
/// CB-1958: adds the bearer to a board request that carries a <see cref="BoardAuth"/> and owns the one 401 rule: on a
/// 401 the token is invalidated, a fresh one fetched and the request sent once more (a 401 means the board did nothing,
/// so the resend is safe for any method). A second 401 is returned to the caller. Requests without a
/// <see cref="BoardAuth"/> pass through untouched (their caller set the header, e.g. a sign-in or an agent's own token).
/// </summary>
public sealed class AuthHandler(ITokenProvider tokens) : DelegatingHandler
{
    public static readonly HttpRequestOptionsKey<BoardAuth> AuthKey = new("coordboard.auth");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Options.TryGetValue(AuthKey, out var auth))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (request.Content is not null)
        {
            // Buffered once, so the resend after a 401 sends the same bytes.
            await request.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        }

        var token = await tokens.GetAsync(auth.Kind, auth.Scope, cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || auth.Kind == TokenKind.Agent)
        {
            return response;
        }

        response.Dispose();
        tokens.Invalidate(auth.Kind, auth.Scope, token);
        var fresh = await tokens.GetAsync(auth.Kind, auth.Scope, cancellationToken).ConfigureAwait(false);
        // A copy: a message cannot be sent twice through an HttpClient (the bridge's inner sender is one).
        var again = await RequestCopy.CloneAsync(request, cancellationToken).ConfigureAwait(false);
        again.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fresh);
        return await base.SendAsync(again, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// CB-1958 (migration bridge): the end of the auth pipeline until slice 4 builds it on IHttpClientFactory: it forwards to
/// the shared board <see cref="HttpClient"/> (its handler keeps the CB-1101 connect timeout and TCP keepalive).
/// </summary>
internal sealed class HttpClientSender(HttpClient http) : HttpMessageHandler
{
    public static readonly HttpRequestOptionsKey<HttpCompletionOption> CompletionKey = new("coordboard.completion");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        http.SendAsync(request,
            request.Options.TryGetValue(CompletionKey, out var option) ? option : HttpCompletionOption.ResponseContentRead,
            cancellationToken);
}

/// <summary>CB-1958: a copy of a request for a resend (headers, options and buffered content).</summary>
internal static class RequestCopy
{
    public static async Task<HttpRequestMessage> CloneAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var clone = new HttpRequestMessage(req.Method, req.RequestUri) { Version = req.Version, VersionPolicy = req.VersionPolicy };
        foreach (var header in req.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var option in req.Options)
        {
            ((IDictionary<string, object?>)clone.Options)[option.Key] = option.Value;
        }

        if (req.Content is not null)
        {
            var bytes = await req.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            clone.Content = new ByteArrayContent(bytes);
            foreach (var header in req.Content.Headers)
            {
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return clone;
    }
}
