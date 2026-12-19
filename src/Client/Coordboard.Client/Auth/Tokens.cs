using System.Collections.Concurrent;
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
    private string? _token;
    private DateTimeOffset _expiresAt;

    public DateTimeOffset? ExpiresAt => _token is null ? null : _expiresAt;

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
            _token = issued.AccessToken;
            _expiresAt = clock.GetUtcNow().AddSeconds(issued.ExpiresIn);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate() => _token = null;

    /// <summary>Seeds a token obtained elsewhere (e.g. from the authorization-code exchange).</summary>
    public void Set(IssuedToken issued)
    {
        _expiresAt = clock.GetUtcNow().AddSeconds(issued.ExpiresIn);
        _token = issued.AccessToken;
    }

    public void Dispose() => _gate.Dispose();

    private string? TryCurrent()
    {
        var token = _token;
        return token is not null && clock.GetUtcNow() < _expiresAt - RefreshBefore ? token : null;
    }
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

    /// <summary>CB-491: mints (and caches per enrolment) a per-task agent token for this turn.</summary>
    Task<TaskToken> MintForTurnAsync(string handle, Guid sessionId, string cardKey, CancellationToken ct);

    /// <summary>CB-491: returns the cached per-task token for this enrolment, handle and card, if any.</summary>
    TaskToken? CurrentTaskToken(string project, string handle, string cardKey);

    /// <summary>CB-491: stores a per-task token minted during claim for this enrolment.</summary>
    void SeedTaskToken(string project, string handle, TaskToken token);
}

/// <summary>Device JWT (15 min) obtained with a signed 60-second assertion (CLIENT-API §3).</summary>
public sealed class DeviceTokenSource : IDeviceTokenSource, IDisposable
{
    private readonly IServerApi _api;
    private readonly ConfigStore _config;
    private readonly DeviceKeys _keys;
    private readonly TimeProvider _clock;
    private readonly RefreshingToken _token;

    public DeviceTokenSource(IServerApi api, ConfigStore config, DeviceKeys keys, TimeProvider clock)
    {
        _api = api;
        _config = config;
        _keys = keys;
        _clock = clock;
        _token = new RefreshingToken(clock, FetchAsync);
    }

    public Task<string> GetAsync(CancellationToken ct) => _token.GetAsync(ct);

    public void Invalidate() => _token.Invalidate();

    public void Dispose() => _token.Dispose();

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
/// Agent JWTs (10 min) per (agent, session), refreshed one minute before expiry (CLIENT-API §6). CB-1958: the device token
/// these calls are sent with comes from the connection (<see cref="BoardBearer.Device"/>): the API's AuthHandler adds it
/// and owns the 401 rule (invalidate, fetch again, send once more) that used to be copied here twice.
/// </summary>
public sealed class AgentTokenSource(IServerApi api, ConfigStore config, TimeProvider clock) : IAgentTokenSource
{
    private static readonly string[] Scopes = ["coord.*"];
    private readonly ConcurrentDictionary<(string Handle, Guid Session), RefreshingToken> _tokens = new();
    private readonly ConcurrentDictionary<(string Server, string Project, string Handle, string CardKey), (TaskToken Token, DateTimeOffset ExpiresAt)> _taskTokens = new();

    // CB-1823: the client's own reports (ACP failure, context reset, compaction, errored runs, ACP permission requests) that
    // have no agent session passed Guid.Empty, which the board refuses ("sessionId is required"). They use a client-side
    // session per agent instead. The board ends it when the agent's next real session claims; then the refresh is refused
    // ("ended or revoked") and a fresh client-side session replaces it (one retry).
    private readonly ConcurrentDictionary<string, Guid> _clientSessions = new(StringComparer.Ordinal);

    public async Task<string> GetAsync(string handle, Guid sessionId, CancellationToken ct)
    {
        if (sessionId != Guid.Empty)
        {
            return await TokenFor(handle, sessionId).GetAsync(ct);
        }

        var client = _clientSessions.GetOrAdd(handle, _ => Guid.NewGuid());
        try
        {
            return await TokenFor(handle, client).GetAsync(ct);
        }
        catch (ServerApiException e) when (IsEndedSession(e))
        {
            DropClientSession(handle, client);
            return await TokenFor(handle, _clientSessions.GetOrAdd(handle, _ => Guid.NewGuid())).GetAsync(ct);
        }
    }

    /// <summary>CB-1823: the board refused a token because the session was ended or revoked.</summary>
    public static bool IsEndedSession(ServerApiException e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.Status is 400 or 409 && e.Message.Contains("ended or revoked", StringComparison.OrdinalIgnoreCase);
    }

    private RefreshingToken TokenFor(string handle, Guid sessionId) =>
        _tokens.GetOrAdd((handle, sessionId), key => new RefreshingToken(clock, c =>
            api.GetAgentTokenAsync(BoardBearer.Device, config.Current.Project!, key.Handle, key.Session, Scopes, c)));

    private void DropClientSession(string handle, Guid session)
    {
        _clientSessions.TryRemove(new KeyValuePair<string, Guid>(handle, session));
        if (_tokens.TryRemove((handle, session), out var t))
        {
            t.Dispose();
        }
    }

    public void Invalidate(string handle, Guid sessionId)
    {
        if (sessionId == Guid.Empty)
        {
            // CB-1823: an invalidated client-side session is not reused: the next report starts a fresh one.
            if (_clientSessions.TryGetValue(handle, out var client))
            {
                DropClientSession(handle, client);
            }

            return;
        }

        if (_tokens.TryGetValue((handle, sessionId), out var t))
        {
            t.Invalidate();
        }
    }

    public void Revoke(string handle)
    {
        foreach (var key in _tokens.Keys.Where(k => string.Equals(k.Handle, handle, StringComparison.Ordinal)).ToList())
        {
            if (_tokens.TryRemove(key, out var t))
            {
                t.Dispose();
            }
        }

        foreach (var key in _taskTokens.Keys.Where(k => string.Equals(k.Handle, handle, StringComparison.Ordinal)).ToList())
        {
            _taskTokens.TryRemove(key, out _);
        }
    }

    public async Task<TaskToken> MintForTurnAsync(string handle, Guid sessionId, string cardKey, CancellationToken ct)
    {
        var cfg = config.Current;
        var project = cfg.Project!;
        var minted = await api.GetTaskTokenAsync(BoardBearer.Device, project, handle, cardKey, sessionId, ct);
        SeedTaskToken(project, handle, minted);
        return minted;
    }

    public TaskToken? CurrentTaskToken(string project, string handle, string cardKey)
    {
        var key = TaskKey(project, handle, cardKey);
        if (key is null || !_taskTokens.TryGetValue(key.Value, out var entry))
        {
            return null;
        }

        if (clock.GetUtcNow() >= entry.ExpiresAt - RefreshingToken.RefreshBefore)
        {
            _taskTokens.TryRemove(key.Value, out _);
            return null;
        }

        return entry.Token;
    }

    public void SeedTaskToken(string project, string handle, TaskToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (TaskKey(project, handle, token.CardKey) is { } key)
        {
            _taskTokens[key] = (token, clock.GetUtcNow().AddSeconds(token.ExpiresIn));
        }
    }

    private (string Server, string Project, string Handle, string CardKey)? TaskKey(string project, string handle, string cardKey)
    {
        var cfg = config.Current;
        var server = cfg.ServerUri?.GetLeftPart(UriPartial.Authority);
        var configuredProject = cfg.Project;
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(configuredProject)
            || !string.Equals(configuredProject, project, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return (server.ToLowerInvariant(), configuredProject.ToUpperInvariant(), handle.Trim().ToLowerInvariant(), cardKey.Trim().ToUpperInvariant());
    }
}
