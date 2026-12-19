using Coordboard.Client.Auth;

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

    public static TokenScope ForTask(string handle, Guid session, string card) => new(handle, session, card);
}

/// <summary>
/// CB-1958: the one place the client gets a board token. Callers name the kind and scope; the provider caches, refreshes
/// one minute before expiry (single flight) and is told about a refusal through <see cref="Invalidate"/>. The one 401
/// rule (invalidate, fetch again, retry once) lives in <see cref="AuthHandler"/>, not in the callers.
/// </summary>
public interface ITokenProvider
{
    ValueTask<string> GetAsync(TokenKind kind, TokenScope scope, CancellationToken ct = default);

    /// <summary>The board refused the token (401): the next <see cref="GetAsync"/> fetches a fresh one.</summary>
    void Invalidate(TokenKind kind, TokenScope scope);
}

/// <summary>
/// CB-1958 spike: <see cref="ITokenProvider"/> over the token sources that work today (<see cref="IDeviceTokenSource"/>,
/// <see cref="IAgentTokenSource"/>, <see cref="SignInService"/>). Their caches move in here in a later slice (see
/// docs/dev/cb1958-cb1957-client-connections-and-acp.md); the callers already ask this one interface.
/// </summary>
public sealed class TokenProvider(IDeviceTokenSource device, IAgentTokenSource agents, SignInService? signIn = null) : ITokenProvider
{
    public async ValueTask<string> GetAsync(TokenKind kind, TokenScope scope, CancellationToken ct = default)
    {
        switch (kind)
        {
            case TokenKind.Device:
                return await device.GetAsync(ct).ConfigureAwait(false);
            case TokenKind.Agent:
                return await agents.GetAsync(Handle(scope), scope.Session, ct).ConfigureAwait(false);
            case TokenKind.Task:
                // Task tokens are minted per turn by the claim path (IAgentTokenSource.MintForTurnAsync) and cached per
                // enrolment; they move in here with their cache in slice 3, not before (minting here would mint per call).
                throw new NotSupportedException("CB-1958: task tokens come from IAgentTokenSource until slice 3.");
            case TokenKind.SignIn:
                var person = signIn ?? throw new InvalidOperationException("Sign-in is not available here.");
                return await person.GetAccessTokenAsync(ct).ConfigureAwait(false);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    public void Invalidate(TokenKind kind, TokenScope scope)
    {
        switch (kind)
        {
            case TokenKind.Device:
                device.Invalidate();
                break;
            case TokenKind.Agent:
                agents.Invalidate(Handle(scope), scope.Session);
                break;
            // Task tokens are minted per turn (never cached across a refusal) and the sign-in token is refreshed by its
            // own refresh token: neither has a cache to drop yet (a later slice moves both caches in here).
            case TokenKind.Task:
            case TokenKind.SignIn:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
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

    public void Invalidate(TokenKind kind, TokenScope scope) => _inner.Value.Invalidate(kind, scope);
}
