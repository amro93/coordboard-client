using System.Collections.Concurrent;
using Coordboard.Client.Auth;
using Coordboard.Client.Server;

namespace Coordboard.Client.Connection;

/// <summary>CB-1958: the kinds of board token the client holds. One provider hands out all of them.</summary>
public enum TokenKind
{
    /// <summary>The device JWT (15 min), from a signed device assertion.</summary>
    Device,

    /// <summary>An agent JWT (10 min) per (handle, session).</summary>
    Agent,

    /// <summary>A per-card task token (CB-491) per (handle, card).</summary>
    Task,

    /// <summary>The signed-in person's OIDC access token.</summary>
    SignIn,
}

/// <summary>CB-1958: what a token is for. Device and sign-in tokens need no scope.</summary>
public readonly record struct TokenScope(string? Handle = null, Guid Session = default, string? Card = null)
{
    public static readonly TokenScope None;

    public static TokenScope ForAgent(string handle, Guid session) => new(handle, session);

    public static TokenScope ForTask(string handle, Guid session, string card) => new(handle, session, card.Trim().ToUpperInvariant());
}

/// <summary>
/// CB-1958: the one place the client gets a board token. Callers name the kind and scope; the provider caches, refreshes
/// one minute before expiry (single flight) and is told about a refusal through <see cref="Invalidate"/>. The one 401
/// rule (invalidate, fetch again, retry once) lives in <see cref="AuthHandler"/>, not in the callers.
/// </summary>
public interface ITokenProvider
{
    ValueTask<string> GetAsync(TokenKind kind, TokenScope scope, CancellationToken ct = default);

    /// <summary>
    /// The board refused the token (401): the next <see cref="GetAsync"/> fetches a fresh one. With <paramref name="refused"/>
    /// only that token is dropped: of ten calls refused at once, the first renews it and the other nine keep the new one.
    /// </summary>
    void Invalidate(TokenKind kind, TokenScope scope, string? refused = null);
}

/// <summary>How a kind of token is fetched: the scope names whose, the board answers with the token and its lifetime.</summary>
public delegate Task<IssuedToken> TokenFetch(TokenScope scope, CancellationToken ct);

/// <summary>
/// CB-1965: the one store of the client's board tokens (computer, agent, task and sign-in). Every token is a
/// <see cref="RefreshingToken"/>: fetched again one minute before it ends, with one fetch at a time. The sources
/// (<see cref="DeviceTokenSource"/>, <see cref="AgentTokenSource"/>, <see cref="SignInService"/>) only say how their kind is
/// fetched (<see cref="Use"/>); none of them keeps a token itself.
/// </summary>
public sealed class TokenProvider(TimeProvider clock) : ITokenProvider
{
    private readonly ConcurrentDictionary<TokenKind, TokenFetch> _fetch = new();
    private readonly ConcurrentDictionary<(TokenKind Kind, TokenScope Scope), RefreshingToken> _tokens = new();

    // CB-1823: the client's own reports (ACP failure, context reset, compaction, errored runs, ACP permission requests) that
    // have no agent session passed Guid.Empty, which the board refuses ("sessionId is required"). They use a client-side
    // session per agent instead. The board ends it when the agent's next real session claims; then the refresh is refused
    // ("ended or revoked") and a fresh client-side session replaces it (one retry).
    private readonly ConcurrentDictionary<string, Guid> _clientSessions = new(StringComparer.Ordinal);

    /// <summary>How many tokens are kept: it must not grow with the number of runs.</summary>
    public int Count => _tokens.Count;

    /// <summary>Says how a kind of token is fetched. Its source calls this once, when it is made.</summary>
    public void Use(TokenKind kind, TokenFetch fetch) => _fetch[kind] = fetch;

    public async ValueTask<string> GetAsync(TokenKind kind, TokenScope scope, CancellationToken ct = default)
    {
        if (kind != TokenKind.Agent || scope.Session != Guid.Empty)
        {
            try
            {
                return await Entry(kind, scope).GetAsync(ct).ConfigureAwait(false);
            }
            catch (ServerApiException e) when (scope.Session != Guid.Empty && AgentTokenSource.IsEndedSession(e))
            {
                EndSession(Handle(scope), scope.Session); // nothing is kept for a session the board has ended
                throw;
            }
        }

        var handle = Handle(scope);
        var client = _clientSessions.GetOrAdd(handle, _ => Guid.NewGuid());
        try
        {
            return await Entry(kind, TokenScope.ForAgent(handle, client)).GetAsync(ct).ConfigureAwait(false);
        }
        catch (ServerApiException e) when (AgentTokenSource.IsEndedSession(e))
        {
            DropClientSession(handle, client);
            var fresh = _clientSessions.GetOrAdd(handle, _ => Guid.NewGuid());
            return await Entry(kind, TokenScope.ForAgent(handle, fresh)).GetAsync(ct).ConfigureAwait(false);
        }
    }

    public void Invalidate(TokenKind kind, TokenScope scope, string? refused = null)
    {
        if (kind == TokenKind.Agent && scope.Session == Guid.Empty)
        {
            // CB-1823: an invalidated client-side session is not reused: the next report starts a fresh one.
            var handle = Handle(scope);
            if (_clientSessions.TryGetValue(handle, out var client)
                && (refused is null || !_tokens.TryGetValue((kind, TokenScope.ForAgent(handle, client)), out var held) || held.Holds(refused)))
            {
                DropClientSession(handle, client);
            }

            return;
        }

        if (_tokens.TryGetValue((kind, scope), out var token))
        {
            token.Invalidate(refused);
        }
    }

    /// <summary>Keeps a token that was obtained elsewhere (a claim's task token, the sign-in's first access token).</summary>
    public void Seed(TokenKind kind, TokenScope scope, IssuedToken token) => Entry(kind, scope).Set(token);

    /// <summary>CB-491: keeps the task token of this turn; an older one of the same agent and card goes.</summary>
    public void SeedTask(string handle, Guid session, TaskToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var scope = TokenScope.ForTask(handle, session, token.CardKey);
        Drop(k => k.Scope != scope && IsTask(k, handle, scope.Card!));
        Seed(TokenKind.Task, scope, token);
    }

    /// <summary>CB-491: the task token of the agent and card, or null when there is none or it ends within a minute.</summary>
    public TaskToken? CurrentTask(string handle, string card)
    {
        var key = _tokens.Keys.FirstOrDefault(k => IsTask(k, handle, card.Trim()));
        return key.Kind == TokenKind.Task && _tokens.TryGetValue(key, out var held) ? held.Current as TaskToken : null;
    }

    /// <summary>CB-1969: drops the agent's task token for the card.</summary>
    public void EndTask(string handle, string card) => Drop(k => IsTask(k, handle, card.Trim()));

    private static bool IsTask((TokenKind Kind, TokenScope Scope) key, string handle, string card) =>
        key.Kind == TokenKind.Task && string.Equals(key.Scope.Handle, handle, StringComparison.OrdinalIgnoreCase)
        && string.Equals(key.Scope.Card, card, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The session ended or was replaced: its agent token and its task tokens are dropped. Dropped tokens are not disposed:
    /// a fetch still on its way ends normally, only nobody keeps its answer.
    /// </summary>
    public void EndSession(string handle, Guid session)
    {
        if (session != Guid.Empty)
        {
            Drop(k => k.Scope.Session == session && string.Equals(k.Scope.Handle, handle, StringComparison.Ordinal));
        }
    }

    /// <summary>Drops every token of the agent at once (revoke): the next wake fetches a fresh one.</summary>
    public void Revoke(string handle)
    {
        _clientSessions.TryRemove(handle, out _);
        Drop(k => string.Equals(k.Scope.Handle, handle, StringComparison.Ordinal));
    }

    private void Drop(Func<(TokenKind Kind, TokenScope Scope), bool> which)
    {
        foreach (var key in _tokens.Keys.Where(which).ToList())
        {
            _tokens.TryRemove(key, out _);
        }
    }

    private void DropClientSession(string handle, Guid session)
    {
        _clientSessions.TryRemove(new KeyValuePair<string, Guid>(handle, session));
        _tokens.TryRemove((TokenKind.Agent, TokenScope.ForAgent(handle, session)), out _);
    }

    private RefreshingToken Entry(TokenKind kind, TokenScope scope)
    {
        if (kind is TokenKind.Agent or TokenKind.Task)
        {
            Handle(scope);
        }

        return _tokens.GetOrAdd((kind, scope), key => new RefreshingToken(clock, ct =>
            _fetch.TryGetValue(key.Kind, out var fetch)
                ? fetch(key.Scope, ct)
                : throw new InvalidOperationException($"CB-1965: no source for a {key.Kind} token here.")));
    }

    private static string Handle(TokenScope scope) =>
        scope.Handle ?? throw new ArgumentException("An agent token needs a handle.", nameof(scope));
}

/// <summary>
/// CB-1958: resolves the project's <see cref="ITokenProvider"/> on first use. The board API is built before the token
/// sources (which call it), so it takes this instead of the provider itself.
/// </summary>
internal sealed class DeferredTokenProvider(Func<ITokenProvider> resolve) : ITokenProvider
{
    private readonly Lazy<ITokenProvider> _inner = new(resolve);

    public ValueTask<string> GetAsync(TokenKind kind, TokenScope scope, CancellationToken ct = default) =>
        _inner.Value.GetAsync(kind, scope, ct);

    public void Invalidate(TokenKind kind, TokenScope scope, string? refused = null) => _inner.Value.Invalidate(kind, scope, refused);
}
