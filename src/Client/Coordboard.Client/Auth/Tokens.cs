using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Auth;

/// <summary>
/// A cached access token that is fetched again one minute before it expires. Concurrent callers
/// share one fetch (single flight).
/// </summary>
public sealed class RefreshingToken(TimeProvider clock, Func<CancellationToken, Task<IssuedToken>> fetch) : IDisposable
{
    public static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    // The token and its end in one reference, so a reader never sees the one without the other.
    private sealed record Held(IssuedToken Token, DateTimeOffset ExpiresAt);

    private volatile Held? _held;

    public DateTimeOffset? ExpiresAt => _held?.ExpiresAt;

    /// <summary>The token held now, or null when there is none or it ends within a minute.</summary>
    public IssuedToken? Current => _held is { } held && clock.GetUtcNow() < held.ExpiresAt - RefreshBefore ? held.Token : null;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (TryCurrent() is { } t)
        {
            return t;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (TryCurrent() is { } again)
            {
                return again;
            }

            var issued = await fetch(ct);
            Set(issued);
            return issued.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token; with <paramref name="refused"/> only when it is still that one (not when it was renewed since).</summary>
    public void Invalidate(string? refused = null)
    {
        if (_held is { } held && (refused is null || string.Equals(held.Token.AccessToken, refused, StringComparison.Ordinal)))
        {
            Interlocked.CompareExchange(ref _held, null, held);
        }
    }

    /// <summary>Whether this is the token held now.</summary>
    public bool Holds(string token) => string.Equals(_held?.Token.AccessToken, token, StringComparison.Ordinal);

    /// <summary>Seeds a token obtained elsewhere (e.g. from the authorization-code exchange).</summary>
    public void Set(IssuedToken issued)
    {
        ArgumentNullException.ThrowIfNull(issued);
        _held = new Held(issued, clock.GetUtcNow().AddSeconds(issued.ExpiresIn));
    }

    public void Dispose() => _gate.Dispose();

    private string? TryCurrent() => Current?.AccessToken;
}

public interface IDeviceTokenSource
{
    Task<string> GetAsync(CancellationToken ct);

    void Invalidate();
}

public interface IAgentTokenSource
{
    Task<string> GetAsync(string handle, Guid sessionId, CancellationToken ct);

    void Invalidate(string handle, Guid sessionId);

    /// <summary>Drops every cached token of the agent (revoke control): the next wake fetches a fresh one.</summary>
    void Revoke(string handle);

    /// <summary>CB-1965: the session ended or was replaced: its agent token and its task tokens are dropped.</summary>
    void EndSession(string handle, Guid sessionId);

    /// <summary>CB-1969: the run on this card ended: its task token is dropped (each turn has its own).</summary>
    void EndTask(string handle, string cardKey);

    /// <summary>CB-491: mints (and caches per enrolment) a per-task agent token for this turn.</summary>
    Task<TaskToken> MintForTurnAsync(string handle, Guid sessionId, string cardKey, CancellationToken ct);

    /// <summary>CB-491: returns the cached per-task token for this enrolment, handle and card, if any.</summary>
    TaskToken? CurrentTaskToken(string project, string handle, string cardKey);

    /// <summary>CB-491: stores a per-task token minted during claim for this enrolment and session.</summary>
    void SeedTaskToken(string project, string handle, Guid sessionId, TaskToken token);
}

/// <summary>
/// Device JWT (15 min) obtained with a signed 60-second assertion (CLIENT-API §3). CB-1965: this class only fetches it; the
/// token itself is kept by the <see cref="TokenProvider"/>. Without one (a one-shot command) it brings its own.
/// </summary>
public sealed class DeviceTokenSource : IDeviceTokenSource
{
    private readonly IServerApi _api;
    private readonly ConfigStore _config;
    private readonly DeviceKeys _keys;
    private readonly TimeProvider _clock;
    private readonly TokenProvider _tokens;

    public DeviceTokenSource(IServerApi api, ConfigStore config, DeviceKeys keys, TimeProvider clock, TokenProvider? tokens = null)
    {
        _api = api;
        _config = config;
        _keys = keys;
        _clock = clock;
        _tokens = tokens ?? new TokenProvider(clock);
        _tokens.Use(TokenKind.Device, (_, ct) => FetchAsync(ct));
    }

    public Task<string> GetAsync(CancellationToken ct) => _tokens.GetAsync(TokenKind.Device, TokenScope.None, ct).AsTask();

    public void Invalidate() => _tokens.Invalidate(TokenKind.Device, TokenScope.None);

    private async Task<IssuedToken> FetchAsync(CancellationToken ct)
    {
        var cfg = _config.Current;
        var server = cfg.ServerUri ?? throw new InvalidOperationException("No server is configured.");
        var deviceId = cfg.DeviceId ?? throw new InvalidOperationException("This device is not enrolled.");
        using var key = await _keys.LoadAsync(CredentialKeys.DeviceKey(server, cfg.Project!), ct)
            ?? throw new InvalidOperationException("The device key is missing from the credential store; enrol again.");
        var assertion = Jws.DeviceAssertion(key, deviceId, server, _clock.GetUtcNow());
        return await _api.GetDeviceTokenAsync(deviceId, assertion, ct);
    }
}

/// <summary>
/// Agent JWTs (10 min) per (agent, session) and task tokens (CB-491) per card (CLIENT-API §6). CB-1965: this class only
/// fetches them; they are kept by the <see cref="TokenProvider"/>. The device token these calls are sent with comes from the
/// connection (<see cref="BoardBearer.Device"/>): the API's AuthHandler adds it and owns the 401 rule (CB-1958).
/// </summary>
public sealed class AgentTokenSource : IAgentTokenSource
{
    private static readonly string[] Scopes = ["coord.*"];
    private readonly IServerApi _api;
    private readonly ConfigStore _config;
    private readonly TokenProvider _tokens;

    public AgentTokenSource(IServerApi api, ConfigStore config, TimeProvider clock, TokenProvider? tokens = null)
    {
        _api = api;
        _config = config;
        _tokens = tokens ?? new TokenProvider(clock);
        _tokens.Use(TokenKind.Agent, (scope, ct) => api.GetAgentTokenAsync(BoardBearer.Device, config.Current.Project!, scope.Handle!, scope.Session, Scopes, ct));
        _tokens.Use(TokenKind.Task, async (scope, ct) => await MintAsync(scope.Handle!, scope.Session, scope.Card!, ct).ConfigureAwait(false));
    }

    public Task<string> GetAsync(string handle, Guid sessionId, CancellationToken ct) =>
        _tokens.GetAsync(TokenKind.Agent, TokenScope.ForAgent(handle, sessionId), ct).AsTask();

    /// <summary>CB-1823: the board refused a token because the session was ended or revoked.</summary>
    public static bool IsEndedSession(ServerApiException e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.ErrorCode is SessionEndedCode or SessionRevokedCode
            || (e.Status is 400 or 409 && e.Message.Contains("ended or revoked", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>CB-3489: a newer session took this one's place; the client may ask again with a new session id.</summary>
    public const string SessionEndedCode = "session_ended";

    /// <summary>CB-3489: the agent was cut off on purpose; the client never renews it by itself.</summary>
    public const string SessionRevokedCode = "session_revoked";

    /// <summary>
    /// CB-3489: whether the session may be renewed. Only the board's own code says so: an older board answers "ended or
    /// revoked" for both, and a revoked agent must stay out.
    /// </summary>
    public static bool MayRenew(ServerApiException e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.ErrorCode == SessionEndedCode;
    }

    public void Invalidate(string handle, Guid sessionId) => _tokens.Invalidate(TokenKind.Agent, TokenScope.ForAgent(handle, sessionId));

    public void EndSession(string handle, Guid sessionId) => _tokens.EndSession(handle, sessionId);

    public void EndTask(string handle, string cardKey) => _tokens.EndTask(handle, cardKey);

    public void Revoke(string handle) => _tokens.Revoke(handle);

    public async Task<TaskToken> MintForTurnAsync(string handle, Guid sessionId, string cardKey, CancellationToken ct)
    {
        var project = _config.Current.Project!;
        var minted = await MintAsync(handle, sessionId, cardKey, ct);
        SeedTaskToken(project, handle, sessionId, minted);
        return minted;
    }

    public TaskToken? CurrentTaskToken(string project, string handle, string cardKey) =>
        IsCurrentProject(project) ? _tokens.CurrentTask(handle, cardKey) : null;

    public void SeedTaskToken(string project, string handle, Guid sessionId, TaskToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (IsCurrentProject(project))
        {
            _tokens.SeedTask(handle, sessionId, token);
        }
    }

    private Task<TaskToken> MintAsync(string handle, Guid sessionId, string cardKey, CancellationToken ct) =>
        _api.GetTaskTokenAsync(BoardBearer.Device, _config.Current.Project!, handle, cardKey, sessionId, ct);

    private bool IsCurrentProject(string project) =>
        _config.Current is { ServerUri: not null, Project: { Length: > 0 } configured } && string.Equals(configured, project, StringComparison.OrdinalIgnoreCase);
}
