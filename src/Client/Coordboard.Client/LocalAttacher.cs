using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// CB-331: the attach of <c>coordboard-client mcp</c>, kept alive for the whole life of the stdio server. It reads the
/// client's CLI secret on every attempt (the secret changes when the client restarts), waits for a client that is not
/// running yet, takes over an earlier session of the agent once at start, and re-attaches without taking over when its
/// local token stops working. It never takes over again on its own, so two sessions of one agent can't keep stealing
/// the attach from each other.
/// </summary>
public sealed class LocalAttacher : IAsyncDisposable
{
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    private readonly string _handle;
    private readonly string _name;
    private readonly string _prefix;
    private readonly TextWriter _log;
    private readonly Func<CancellationToken, Task<string?>> _secret;
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (Guid RunId, string Url, string Token)? _current;
    private DateTimeOffset _lastTry = DateTimeOffset.MinValue;
    private string? _lastReason;
    private bool _restartLogged;
    private bool _final;

    public LocalAttacher(int port, string handle, TextWriter log)
        : this(handle, log,
            async ct => await CredentialStoreFactory.CreateForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false),
            new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"), Timeout = TimeSpan.FromSeconds(30) },
            TimeProvider.System)
    {
    }

    /// <summary>For tests: the secret source, the client's local API and the clock.</summary>
    public LocalAttacher(string handle, TextWriter log, Func<CancellationToken, Task<string?>> secret, HttpClient localApi, TimeProvider clock)
    {
        // CB-342: "PROJECT/handle" attaches to an agent of another project this client serves.
        var address = Config.AgentAddress.Parse(handle);
        _handle = address.Handle;
        _name = address.ToString();
        _prefix = address.Prefix;
        _log = log;
        _secret = secret;
        _http = localApi;
        _clock = clock;
    }

    /// <summary>The exit code reported when the run ends (on dispose).</summary>
    public int ExitCode { get; set; }

    public bool Attached => _current is not null;

    /// <summary>Why the last attach failed (null after a success).</summary>
    public string? LastReason => _lastReason;

    /// <summary>CB-697: the app that started this server (sent with each attach so the client can refuse a stray app).</summary>
    public McpLauncher? Launcher { get; set; }

    /// <summary>
    /// CB-1304: the folder this server (and the app session above it) runs in, sent with each attach so the client can
    /// refuse a session in the trunk of the repository the agent has its own worktree of.
    /// </summary>
    public string WorkDir { get; set; } = Environment.CurrentDirectory;

    /// <summary>
    /// CB-697: the client refused this server for good (another app started it): no attempt is made again for the life of
    /// this process, and every call is answered with <see cref="LastReason"/>.
    /// </summary>
    public bool RefusedForGood => _final;

    /// <summary>
    /// Attaches, retrying while the client is not running or not reachable, for at most <paramref name="wait"/>.
    /// A refusal that retrying can't fix (not homed here, already attached by another session) ends the wait.
    /// </summary>
    public async Task<bool> TryAttachAsync(bool takeover, TimeSpan wait, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await AttachLockedAsync(takeover, wait, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The current connection for a call. <paramref name="renew"/>: the local token was refused, so attach again
    /// (without taking over). Without one, a new attempt is made at most every few seconds.
    /// </summary>
    public async Task<(string Url, string Token)?> ConnectionAsync(bool renew, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (renew)
            {
                _current = null; // our run was ended (taken over, or the client restarted and released it)
                if (!_restartLogged)
                {
                    await _log.WriteLineAsync(
                        $"{_handle}: the coordboard client restarted; re-attaching (this app stays up)").ConfigureAwait(false);
                    _restartLogged = true;
                }

                // CB-81: the client may take a while to listen again. Keep trying for 30 s, so a call made just after the
                // restart succeeds without the app being restarted; the token is read again on every attempt.
                await AttachLockedAsync(takeover: false, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }
            else if (_current is null && _clock.GetUtcNow() - _lastTry >= RetryEvery)
            {
                await AttachLockedAsync(takeover: false, TimeSpan.Zero, ct).ConfigureAwait(false);
            }

            return _current is { } c ? (c.Url, c.Token) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> AttachLockedAsync(bool takeover, TimeSpan wait, CancellationToken ct)
    {
        var until = _clock.GetUtcNow() + wait;
        var delay = TimeSpan.FromMilliseconds(500);
        while (true)
        {
            _lastTry = _clock.GetUtcNow();
            var (done, retry) = await AttemptAsync(takeover, ct).ConfigureAwait(false);
            if (done)
            {
                return true;
            }

            if (!retry || _clock.GetUtcNow() + delay > until)
            {
                return false;
            }

            await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(4).Ticks));
        }
    }

    private async Task<(bool Done, bool Retry)> AttemptAsync(bool takeover, CancellationToken ct)
    {
        if (_final)
        {
            return (false, false);
        }

        var secret = await _secret(ct).ConfigureAwait(false);
        if (secret is null)
        {
            return Fail("the coordboard client is not running on this device", retry: true);
        }

        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _prefix + "/api/local/attach")
            {
                Content = JsonContent.Create(new AttachRequest(_handle, Environment.ProcessId, takeover, Agents.AttachVia.Mcp, $"coordboard-client mcp {_name}",
                    LauncherApp: Launcher?.App, LauncherProcess: Launcher?.Process, LauncherPid: Launcher?.Pid, WorkDir: WorkDir)),
            };
            request.Headers.Add(LocalAdmin.CliHeader, secret);
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            return Fail($"the coordboard client is not reachable ({e.Message})", retry: true);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                var info = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
                _current = (info.GetProperty("runId").GetGuid(), info.GetProperty("mcpUrl").GetString()!, info.GetProperty("token").GetString()!);
                _lastReason = null;
                _restartLogged = false;
                await _log.WriteLineAsync($"{_handle} attached{(takeover ? " (took over any earlier session)" : "")}; board tools through {_current.Value.Url}").ConfigureAwait(false);
                // CB-528: say when the client also runs this agent headless (its work there is not in this chat).
                if (info.TryGetProperty("notice", out var notice) && notice.ValueKind == JsonValueKind.String)
                {
                    await _log.WriteLineAsync(notice.GetString()).ConfigureAwait(false);
                }
                return (true, false);
            }

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Conflict && FinalRefusal(body) is { } final)
            {
                // CB-697: another app started this server; CB-1304: this session runs in the trunk, not the agent's
                // worktree. Final for this process, never retried with takeover.
                _final = true;
                return Fail(final, retry: false);
            }

            // 401/403: the CLI secret is stale (the client restarted between reading it and calling): read it again.
            var retry = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or >= HttpStatusCode.InternalServerError;
            return Fail($"attach refused ({(int)response.StatusCode}): {body}", retry);
        }
    }

    /// <summary>
    /// The detail of a refusal retrying can't fix: CB-697 wrong app (<see cref="AttachRefusals.WrongApp"/>) or CB-1304 wrong
    /// folder (<see cref="AttachRefusals.WrongFolder"/>); else null.
    /// </summary>
    private static string? FinalRefusal(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String && title.GetString() is AttachRefusals.WrongApp or AttachRefusals.WrongFolder
                && root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String
                ? detail.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private (bool, bool) Fail(string reason, bool retry)
    {
        if (reason != _lastReason)
        {
            _log.WriteLine(reason);
        }

        _lastReason = reason;
        return (false, retry);
    }

    public async ValueTask DisposeAsync()
    {
        if (_current is { } c)
        {
            try
            {
                var secret = await _secret(CancellationToken.None).ConfigureAwait(false);
                if (secret is not null)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, $"{_prefix}/api/local/attach/{c.RunId}/end")
                    {
                        Content = JsonContent.Create(new DetachRequest(ExitCode)),
                    };
                    request.Headers.Add(LocalAdmin.CliHeader, secret);
                    using var _ = await _http.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (HttpRequestException)
            {
                // The client is gone: it releases the run when it sees this process is gone.
            }
        }

        _http.Dispose();
        _gate.Dispose();
    }
}

/// <summary>CB-697: the app above a <c>coordboard-client mcp</c> server: its app key (null when unknown), process name and pid.</summary>
public sealed record McpLauncher(string? App, string Process, int Pid);
