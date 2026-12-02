using System.Collections.Concurrent;
using Coordboard.Client.Config;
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

/// <summary>Agent JWTs (10 min) per (agent, session), refreshed one minute before expiry (CLIENT-API §6).</summary>
public sealed class AgentTokenSource(IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, TimeProvider clock) : IAgentTokenSource
{
    private static readonly string[] Scopes = ["coord.*"];
    private readonly ConcurrentDictionary<(string Handle, Guid Session), RefreshingToken> _tokens = new();
    private readonly ConcurrentDictionary<(string Server, string Project, string Handle, string CardKey), (TaskToken Token, DateTimeOffset ExpiresAt)> _taskTokens = new();

    public Task<string> GetAsync(string handle, Guid sessionId, CancellationToken ct)
    {
        var token = _tokens.GetOrAdd((handle, sessionId), key => new RefreshingToken(clock, async c =>
        {
            var device = await deviceTokens.GetAsync(c);
            try
            {
                return await api.GetAgentTokenAsync(device, config.Current.Project!, key.Handle, key.Session, Scopes, c);
            }
            catch (ServerApiException e) when (e.IsUnauthorized)
            {
                deviceTokens.Invalidate();
                device = await deviceTokens.GetAsync(c);
                return await api.GetAgentTokenAsync(device, config.Current.Project!, key.Handle, key.Session, Scopes, c);
            }
        }));
        return token.GetAsync(ct);
    }

    public void Invalidate(string handle, Guid sessionId)
    {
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
        var device = await deviceTokens.GetAsync(ct);
        TaskToken minted;
        try
        {
            minted = await api.GetTaskTokenAsync(device, project, handle, cardKey, sessionId, ct);
        }
        catch (ServerApiException e) when (e.IsUnauthorized)
        {
            deviceTokens.Invalidate();
            device = await deviceTokens.GetAsync(ct);
            minted = await api.GetTaskTokenAsync(device, project, handle, cardKey, sessionId, ct);
        }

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
