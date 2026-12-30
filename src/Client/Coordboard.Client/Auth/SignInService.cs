using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Auth;

/// <summary>
/// OIDC sign-in for the person at this machine (CLIENT-API §1, SOP 31): authorization code + PKCE
/// (S256) in the system browser with the loopback redirect <c>http://127.0.0.1:{port}/callback</c>.
/// The refresh token is kept in the OS credential store; the access token only in memory.
/// </summary>
public sealed class SignInService
{
    public const string ClientId = "coordboard-client";
    // CB-2012: the client's limited pass (list projects, enrol a device, set up agents); the board grants nothing broader.
    public const string Scopes = "openid profile offline_access coord.client";

    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);

    private readonly IServerApi _api;
    private readonly ConfigStore _config;
    private readonly ICredentialVault _store;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TokenProvider _tokens; // CB-1965: keeps the access token; this class only fetches it
    private readonly ConcurrentDictionary<string, (string Verifier, DateTimeOffset Created)> _pending = new(StringComparer.Ordinal);
    private OidcDiscovery? _discovery;
    private Uri? _discoveredFor;

    public SignInService(IServerApi api, ConfigStore config, ICredentialVault store, TimeProvider clock,
        Func<TimeSpan, CancellationToken, Task>? delay = null, TokenProvider? tokens = null)
    {
        _api = api;
        _config = config;
        _store = store;
        _clock = clock;
        _delay = delay ?? ((wait, ct) => Task.Delay(wait, clock, ct));
        _tokens = tokens ?? new TokenProvider(clock);
        _tokens.Use(TokenKind.SignIn, (_, ct) => RefreshAsync(ct));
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

    public string RedirectUri => $"http://127.0.0.1:{_config.LocalPort}{_config.Current.LocalPrefix}/callback";

    public static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    /// <summary>
    /// Builds the authorize URL (to open in the browser of this computer) and remembers state + verifier. CB-3675: the board
    /// shows a page there and answers only after the person pressed its button; the press gives this computer its agent, or,
    /// with <paramref name="computer"/> (one that has its agents), only signs it in again.
    /// </summary>
    public async Task<BrowserSignInPrompt> BeginBrowserAsync(string? project, string? deviceName, Guid? computer, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(project) && Setup.ProjectKey.Problem(project) is { } keyProblem)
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

        if (!string.IsNullOrWhiteSpace(project)) query["project"] = project.Trim();
        if (!string.IsNullOrWhiteSpace(deviceName)) query["device_name"] = deviceName.Trim();
        query["installation"] = Installation();
        if (computer is { } known) query["computer"] = known.ToString();
        else query["connect"] = "agent";
        var qs = string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        var sep = discovery.AuthorizationEndpoint.Query.Length > 0 ? "&" : "?";
        return new BrowserSignInPrompt(new Uri(discovery.AuthorizationEndpoint + sep + qs), state, now + PendingLifetime);
    }

    /// <summary>
    /// CB-4139: this installation's own id (<see cref="ClientConfig.Installation"/>), made once and saved before the board is
    /// asked: a client that stops right after the approval sends the same one on its retry and gets the agent of that approval.
    /// </summary>
    private string Installation()
    {
        static bool Fits(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 80; // the board keeps no more
        return Fits(_config.Current.Installation)
            ? _config.Current.Installation!
            : _config.Update(c =>
            {
                if (!Fits(c.Installation)) c.Installation = Guid.NewGuid().ToString("N");
            }).Installation!;
    }

    /// <summary>An attempt that another one replaced: an answer that still comes for it is refused.</summary>
    public void Forget(string state) => _pending.TryRemove(state, out _);

    /// <summary>Handles the loopback callback: checks state, swaps the code for tokens, stores the refresh token.</summary>
    public async Task<DeviceSignInResult> CompleteAsync(string code, string state, CancellationToken ct)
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
        var (project, agent) = ReadDeviceLinkClaims(tokens.AccessToken);
        return new DeviceSignInResult(project, agent);
    }

    // ---- CB-2168 / CB-2137: RFC 8628 device authorization for a headless/remote machine -------------------------

    /// <summary>
    /// Starts a device authorization: the board answers a URL and a short code the person approves in any browser.
    /// CB-3675: with <paramref name="computer"/> the approval signs that computer in again and makes no agent.
    /// </summary>
    public async Task<DeviceSignInPrompt> BeginDeviceAsync(string? project, string? deviceName, CancellationToken ct, Guid? computer = null)
    {
        if (!string.IsNullOrWhiteSpace(project) && Setup.ProjectKey.Problem(project) is { } keyProblem)
            throw new InvalidOperationException(keyProblem);
        var discovery = await DiscoverAsync(ct);
        if (discovery.DeviceAuthorizationEndpoint is not { } deviceEndpoint)
            throw new InvalidOperationException("This board does not offer device sign-in (no device_authorization_endpoint in OIDC discovery). Update the board or sign in in the browser.");
        var form = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = Scopes,
        };
        if (!string.IsNullOrWhiteSpace(project)) form["project"] = project.Trim();
        if (!string.IsNullOrWhiteSpace(_config.Current.Tenant)) form["tenant"] = _config.Current.Tenant.Trim();
        if (!string.IsNullOrWhiteSpace(deviceName)) form["device_name"] = deviceName.Trim();
        form["installation"] = Installation();
        if (computer is { } known) form["computer"] = known.ToString();
        var answer = await _api.RequestDeviceAuthorizationAsync(deviceEndpoint, form, ct);
        var now = _clock.GetUtcNow();
        return new DeviceSignInPrompt(answer.DeviceCode, answer.UserCode, answer.VerificationUri, answer.VerificationUriComplete,
            now.AddSeconds(Math.Max(1, answer.ExpiresIn)), Math.Max(0, answer.Interval));
    }

    /// <summary>
    /// CB-3224: what to do for a new code in a terminal window where <c>connect</c> ran. The board's setup wizard says the same
    /// (steps.json, step "client"). CB-3795: not part of the reason itself, as the client's page and the setup wizard have their own way.
    /// </summary>
    public const string NewCode = "For a new code, open a new terminal window and run the same connect command there; the client keeps running.";

    /// <summary>CB-2374: the longest pause between two tries while the board can't be reached.</summary>
    private static readonly TimeSpan MaxOutagePause = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Polls the token endpoint until approved, obeying interval and slow_down; stores the refresh token and returns the
    /// linked claims. CB-2374: a board that can't be reached (a deploy restarts it) does not end the wait: the code is
    /// still valid, so the client tries again with a growing pause until the code expires.
    /// </summary>
    public async Task<DeviceSignInResult> WaitDeviceAsync(DeviceSignInPrompt prompt, Action<string>? notice, CancellationToken ct)
    {
        var discovery = await DiscoverAsync(ct);
        var interval = prompt.IntervalSeconds;
        TimeSpan? outagePause = null; // null while the board answers
        while (_clock.GetUtcNow() < prompt.ExpiresAt)
        {
            OidcTokenResponse tokens;
            try
            {
                tokens = await _api.RequestTokenAsync(discovery.TokenEndpoint, new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["client_id"] = ClientId,
                    ["device_code"] = prompt.DeviceCode,
                }, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && IsOutage(e))
            {
                if (outagePause is null)
                {
                    notice?.Invoke("The board can't be reached right now; the client keeps trying until the code expires.");
                }

                // Never shorter than the interval the board asked for.
                var shortest = TimeSpan.FromSeconds(Math.Max(1, interval));
                var longest = shortest > MaxOutagePause ? shortest : MaxOutagePause;
                var pause = outagePause is { } last ? last * 2 : shortest;
                outagePause = pause < longest ? pause : longest;
                var left = prompt.ExpiresAt - _clock.GetUtcNow();
                if (left > TimeSpan.Zero) await _delay(outagePause.Value < left ? outagePause.Value : left, ct);
                continue;
            }
            catch (ServerApiException e) when (e.ErrorCode == "authorization_pending")
            {
                outagePause = null;
                if (interval > 0) await _delay(TimeSpan.FromSeconds(interval), ct);
                continue;
            }
            catch (ServerApiException e) when (e.ErrorCode == "slow_down")
            {
                outagePause = null;
                interval += 5;
                notice?.Invoke($"The board asked to poll slower; waiting {interval} s.");
                if (interval > 0) await _delay(TimeSpan.FromSeconds(interval), ct);
                continue;
            }
            catch (ServerApiException e) when (e.ErrorCode is "access_denied" or "expired_token" or "invalid_grant" or "invalid_token")
            {
                var message = e.ErrorCode switch
                {
                    "access_denied" => "The sign-in was denied in the browser (access_denied).",
                    "expired_token" => "The code expired before it was approved (expired_token).",
                    _ => $"The code is no longer valid ({e.ErrorCode}).",
                };
                throw new DeviceSignInException(e.ErrorCode, message);
            }

            await StoreAsync(tokens, ct);
            SignedOutReason = null;
            var (project, agent) = ReadDeviceLinkClaims(tokens.AccessToken);
            return new DeviceSignInResult(project, agent);
        }

        throw new DeviceSignInException("expired_token", "The code expired before it was approved (expired_token).");
    }

    /// <summary>CB-2374: no answer from the board itself: no connection, a timeout, or a 5xx (from it or a proxy in front).</summary>
    private static bool IsOutage(Exception e) => e switch
    {
        ServerApiException s => s.Status is 408 or >= 500,
        HttpRequestException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    private static (string? Project, string? Agent) ReadDeviceLinkClaims(string accessToken)
    {
        try
        {
            var parts = accessToken.Split('.');
            if (parts.Length < 2) return (null, null);
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload += (payload.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            string? Get(string name) => doc.RootElement.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            return (Get("project"), Get("agent"));
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return (null, null);
        }
    }

    public async Task<bool> IsSignedInAsync(CancellationToken ct) =>
        _config.Current.ServerUri is { } server && await _store.GetAsync(CredentialKeys.RefreshToken(server, _config.Current.EnrolmentKey), ct) is not null;

    /// <summary>The person's access token, refreshed with the stored refresh token one minute before expiry.</summary>
    public Task<string> GetAccessTokenAsync(CancellationToken ct) => _tokens.GetAsync(TokenKind.SignIn, TokenScope.None, ct).AsTask();

    public async Task SignOutAsync(CancellationToken ct)
    {
        _tokens.Invalidate(TokenKind.SignIn, TokenScope.None);
        SignedOutReason = null;
        if (_config.Current.ServerUri is { } server)
        {
            await _store.DeleteAsync(CredentialKeys.RefreshToken(server, _config.Current.EnrolmentKey), ct);
        }
    }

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
            _tokens.Invalidate(TokenKind.SignIn, TokenScope.None);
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

        _tokens.Seed(TokenKind.SignIn, TokenScope.None, new IssuedToken(tokens.AccessToken, tokens.ExpiresIn));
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

/// <summary>CB-3675: the board's page for this computer's own browser, and the attempt it answers.</summary>
public sealed record BrowserSignInPrompt(Uri Url, string State, DateTimeOffset ExpiresAt);

/// <summary>CB-2168: the device code and URL the person approves in any browser (RFC 8628).</summary>
public sealed record DeviceSignInPrompt(string DeviceCode, string UserCode, string VerificationUri, string? VerificationUriComplete,
    DateTimeOffset ExpiresAt, int IntervalSeconds);

/// <summary>The project and new agent the approval linked to this device (access-token claims).</summary>
public sealed record DeviceSignInResult(string? Project, string? Agent);

/// <summary>CB-2168: a terminal device sign-in error (exact RFC code plus a plain message).</summary>
public sealed class DeviceSignInException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}
