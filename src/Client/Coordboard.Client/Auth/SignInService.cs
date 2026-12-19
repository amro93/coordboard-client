using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Auth;

/// <summary>
/// OIDC sign-in for the person at this machine (CLIENT-API §1, SOP 31): authorization code + PKCE
/// (S256) in the system browser with the loopback redirect <c>http://127.0.0.1:{port}/callback</c>.
/// The refresh token is kept in the OS credential store; the access token only in memory.
/// </summary>
public sealed class SignInService : IDisposable
{
    public const string ClientId = "coordboard-client";
    // CB-2012: the client's limited pass (list projects, enrol a device, set up agents); the board grants nothing broader.
    public const string Scopes = "openid profile offline_access coord.client";

    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);

    private readonly IServerApi _api;
    private readonly ConfigStore _config;
    private readonly ICredentialStore _store;
    private readonly TimeProvider _clock;
    private readonly RefreshingToken _access;
    private readonly ConcurrentDictionary<string, (string Verifier, DateTimeOffset Created)> _pending = new(StringComparer.Ordinal);
    private OidcDiscovery? _discovery;
    private Uri? _discoveredFor;

    public SignInService(IServerApi api, ConfigStore config, ICredentialStore store, TimeProvider clock)
    {
        _api = api;
        _config = config;
        _store = store;
        _clock = clock;
        _access = new RefreshingToken(clock, RefreshAsync);
    }

    /// <summary>CB-292: what the local page shows once the board refused the sign-in (single logout).</summary>
    public const string SignedOutText = "Signed out";

    /// <summary>CB-292: the line under it: why, that the agents keep running, and how to sign in again.</summary>
    public const string SignedOutNotice =
        "Signed out: your board sign-in ended (you signed out of the board, or the session was ended on the Security page). " +
        "Agents keep running on this device's token. Sign in again with Sign in on this page.";

    /// <summary>
    /// CB-292: set when the board refused the refresh token (400/401 from the token endpoint, e.g. invalid_grant after
    /// single logout); cleared by the next sign-in or by signing out here. Null while signed in or never signed in.
    /// </summary>
    public string? SignedOutReason { get; private set; }

    public string RedirectUri => $"http://127.0.0.1:{_config.Current.Port}{_config.Current.LocalPrefix}/callback";

    public static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    /// <summary>Builds the authorize URL (to open in the system browser) and remembers state + verifier.</summary>
    public async Task<Uri> BeginAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_config.Current.Project) && Setup.ProjectKey.Problem(_config.Current.Project) is { } keyProblem)
        {
            throw new InvalidOperationException(keyProblem);
        }

        var discovery = await DiscoverAsync(ct);
        var (verifier, challenge) = CreatePkce();
        var state = Base64Url.Encode(RandomNumberGenerator.GetBytes(24));
        var now = _clock.GetUtcNow();
        foreach (var old in _pending.Where(p => now - p.Value.Created > PendingLifetime).Select(p => p.Key).ToList())
        {
            _pending.TryRemove(old, out _);
        }

        _pending[state] = (verifier, now);
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["scope"] = Scopes,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
        };
        // CB-1568: the organisation the connection was set up for (`--tenant`) pins the sign-in, so a wrong tenant is
        // told apart from a project key that does not exist (SOP 31, CB-181).
        if (!string.IsNullOrWhiteSpace(_config.Current.Tenant))
        {
            query["tenant"] = _config.Current.Tenant.Trim();
        }
        var qs = string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        var sep = discovery.AuthorizationEndpoint.Query.Length > 0 ? "&" : "?";
        return new Uri(discovery.AuthorizationEndpoint + sep + qs);
    }

    /// <summary>Handles the loopback callback: checks state, swaps the code for tokens, stores the refresh token.</summary>
    public async Task CompleteAsync(string code, string state, CancellationToken ct)
    {
        if (!_pending.TryRemove(state, out var pending) || _clock.GetUtcNow() - pending.Created > PendingLifetime)
        {
            throw new InvalidOperationException("Unknown or expired sign-in attempt. Start the sign-in again.");
        }

        var discovery = await DiscoverAsync(ct);
        var tokens = await _api.RequestTokenAsync(discovery.TokenEndpoint, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = ClientId,
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = pending.Verifier,
        }, ct);
        await StoreAsync(tokens, ct);
        SignedOutReason = null;
    }

    public async Task<bool> IsSignedInAsync(CancellationToken ct) =>
        _config.Current.ServerUri is { } server && await _store.GetAsync(CredentialKeys.RefreshToken(server, _config.Current.EnrolmentKey), ct) is not null;

    /// <summary>The person's access token, refreshed with the stored refresh token one minute before expiry.</summary>
    public Task<string> GetAccessTokenAsync(CancellationToken ct) => _access.GetAsync(ct);

    public async Task SignOutAsync(CancellationToken ct)
    {
        _access.Invalidate();
        SignedOutReason = null;
        if (_config.Current.ServerUri is { } server)
        {
            await _store.DeleteAsync(CredentialKeys.RefreshToken(server, _config.Current.EnrolmentKey), ct);
        }
    }

    public void Dispose() => _access.Dispose();

    private async Task<IssuedToken> RefreshAsync(CancellationToken ct)
    {
        var server = _config.Current.ServerUri ?? throw new InvalidOperationException("No server is configured.");
        var refresh = await _store.GetStringAsync(CredentialKeys.RefreshToken(server, _config.Current.EnrolmentKey), ct)
            ?? throw new NotSignedInException();
        var discovery = await DiscoverAsync(ct);
        OidcTokenResponse tokens;
        try
        {
            tokens = await _api.RequestTokenAsync(discovery.TokenEndpoint, new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = ClientId,
                ["refresh_token"] = refresh,
            }, ct);
        }
        catch (ServerApiException e) when (e.Status is 400 or 401)
        {
            // CB-292: the board refused the sign-in (invalid_grant after single logout, or the session was ended): the
            // person is signed out here too. Only the user's refresh token goes; the device key and the device and agent
            // tokens are separate, so the agents keep running. A network error or 5xx is not this: it propagates and the
            // next call retries with the same refresh token.
            _access.Invalidate();
            SignedOutReason = SignedOutNotice;
            await _store.DeleteAsync(CredentialKeys.RefreshToken(server, _config.Current.EnrolmentKey), ct);
            throw new NotSignedInException();
        }

        if (tokens.RefreshToken is { Length: > 0 } rotated)
        {
            await _store.SetStringAsync(CredentialKeys.RefreshToken(server, _config.Current.EnrolmentKey), rotated, ct);
        }

        return new IssuedToken(tokens.AccessToken, tokens.ExpiresIn);
    }

    private async Task StoreAsync(OidcTokenResponse tokens, CancellationToken ct)
    {
        var server = _config.Current.ServerUri!;
        if (tokens.RefreshToken is { Length: > 0 } refresh)
        {
            await _store.SetStringAsync(CredentialKeys.RefreshToken(server, _config.Current.EnrolmentKey), refresh, ct);
        }

        _access.Set(new IssuedToken(tokens.AccessToken, tokens.ExpiresIn));
    }

    private async Task<OidcDiscovery> DiscoverAsync(CancellationToken ct)
    {
        var server = _config.Current.ServerUri ?? throw new InvalidOperationException("Choose a server first.");
        if (_discovery is null || _discoveredFor != server)
        {
            _discovery = await _api.DiscoverAsync(ct);
            _discoveredFor = server;
        }

        return _discovery;
    }
}

public sealed class NotSignedInException() : Exception("Not signed in. Use Sign in in the local client UI.");
