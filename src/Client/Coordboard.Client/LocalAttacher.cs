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

    // Empty until Name (CB-4427): an mcp server without a handle learns its agent after the sign-in.
    private string _handle = "";
    private string _name = "";
    private string _prefix = "";
    private readonly TextWriter _log;
    private readonly Func<int?, CancellationToken, Task<string?>> _secret;
    private readonly Func<int>? _port;
    private readonly Func<int, CancellationToken, Task<int?>>? _otherClient;
    private readonly Func<int?>? _runningPort;
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (Guid RunId, string Url, string Token, int? Port)? _current;
    private (int Tried, int? Other, DateTimeOffset At)? _otherSeen;
    private DateTimeOffset _lastTry = DateTimeOffset.MinValue;
    private volatile string? _lastReason;
    private bool _restartLogged;
    private bool _final;

    public LocalAttacher(int port, string handle, TextWriter log)
        : this(() => port, handle, log)
    {
    }

    /// <summary>
    /// CB-3462: the port is asked for again at every attempt, so a session started before the client moved to another port
    /// (or before it ran at all) finds it where it listens now. <paramref name="otherClient"/>: given the port that did not
    /// answer, the port a coordboard client does answer on, or null; the reason then names both.
    /// <paramref name="runningPort"/>: the port of the client that runs with this config, or null
    /// (<see cref="UnreachableAsync"/>). CB-4427: a null <paramref name="handle"/> is given later (<see cref="Name"/>).
    /// </summary>
    public LocalAttacher(Func<int> port, string? handle, TextWriter log, Func<int, CancellationToken, Task<int?>>? otherClient = null,
        Func<int, CancellationToken, Task<string?>>? secret = null, HttpClient? localApi = null, TimeProvider? clock = null,
        Func<int?>? runningPort = null)
        : this(handle, log,
            secret is null
                ? async (p, ct) => await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(p!.Value), ct).ConfigureAwait(false)
                : (p, ct) => secret(p!.Value, ct),
            localApi ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
            clock ?? TimeProvider.System)
    {
        _port = port;
        _otherClient = otherClient;
        _runningPort = runningPort;
    }

    /// <summary>For tests: the secret source, the client's local API and the clock.</summary>
    public LocalAttacher(string handle, TextWriter log, Func<CancellationToken, Task<string?>> secret, HttpClient localApi, TimeProvider clock)
        : this(handle, log, (_, ct) => secret(ct), localApi, clock)
    {
    }

    private LocalAttacher(string? handle, TextWriter log, Func<int?, CancellationToken, Task<string?>> secret, HttpClient localApi, TimeProvider clock)
    {
        if (handle is not null)
        {
            Name(Config.AgentAddress.Parse(handle));
        }

        _log = log;
        _secret = secret;
        _http = localApi;
        _clock = clock;
    }

    /// <summary>CB-4427: whether the agent is known; before, no attach is tried.</summary>
    public bool Named => _handle.Length > 0;

    /// <summary>Sets the agent. CB-342: "PROJECT/handle" attaches to an agent of another project this client serves.</summary>
    public void Name(Config.AgentAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        _name = address.ToString();
        _prefix = address.Prefix;
        _handle = address.Handle;
        _lastReason = null; // "no agent yet" is over
    }

    /// <summary>CB-4427: there is no agent to attach yet, and why.</summary>
    public void NoAgent(string why) => Fail(why, retry: false);

    /// <summary>The exit code reported when the run ends (on dispose).</summary>
    public int ExitCode { get; set; }

    public bool Attached => _current is not null;

    /// <summary>Why the last attach failed (null after a success).</summary>
    public string? LastReason => _lastReason;

    /// <summary>CB-3462: the port the last attempt looked for the client on (null when the address was given, as in tests).</summary>
    public int? LastPort { get; private set; }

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

    /// <summary>
    /// CB-3632: a call could not connect to <paramref name="url"/>, the address of an earlier attach. When the client runs
    /// on another port by now (it was restarted after its port was changed), that attach is dropped and one attempt is made
    /// there, without taking over. While no client runs, or it is on the same port, the attach stays: the client may come
    /// back there, and it knows this process and its token.
    /// </summary>
    public async Task UnreachableAsync(string url, CancellationToken ct)
    {
        if (_runningPort is null)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_current is not { } c || c.Url != url || _runningPort() is not { } port || port == c.Port)
            {
                return;
            }

            await _log.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{_handle}: nothing answers on port {c.Port}; attaching to the coordboard client on port {port}")).ConfigureAwait(false);
            _current = null;
            await AttachLockedAsync(takeover: false, TimeSpan.Zero, ct).ConfigureAwait(false);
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
        if (_final || !Named)
        {
            return (false, false);
        }

        var port = _port?.Invoke();
        LastPort = port;
        var secret = await _secret(port, ct).ConfigureAwait(false);
        if (secret is null)
        {
            // The client stores its CLI secret under the port it listens on: none there means no client started on it.
            return await FailElsewhereAsync("the coordboard client is not running on this device", port, ct).ConfigureAwait(false);
        }

        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Address(port, _prefix + "/api/local/attach"))
            {
                Content = JsonContent.Create(new AttachRequest(_handle, Environment.ProcessId, takeover, Agents.AttachVia.Mcp, $"coordboard-client mcp {_name}",
                    LauncherApp: Launcher?.App, LauncherProcess: Launcher?.Process, LauncherPid: Launcher?.Pid, WorkDir: WorkDir)),
            };
            request.Headers.Add(LocalAdmin.CliHeader, secret);
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // CB-3632: also when the client took the call and did not answer in time: this server stays up and tries again.
            return await FailElsewhereAsync($"the coordboard client is not reachable ({e.Message})", port, ct).ConfigureAwait(false);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                var info = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
                _current = (info.GetProperty("runId").GetGuid(), info.GetProperty("mcpUrl").GetString()!, info.GetProperty("token").GetString()!, port);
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
    /// The detail of a refusal retrying can't fix: CB-697 wrong app (<see cref="AttachRefusals.WrongApp"/>), CB-1304 wrong
    /// folder (<see cref="AttachRefusals.WrongFolder"/>) or CB-3609 an app that is only checked; else null.
    /// </summary>
    private static string? FinalRefusal(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String && title.GetString() is AttachRefusals.WrongApp or AttachRefusals.WrongFolder or AttachRefusals.OnlyChecked
                && root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String
                ? detail.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Uri Address(int? port, string path) => port is { } p
        ? new Uri($"http://127.0.0.1:{p.ToString(CultureInfo.InvariantCulture)}{path}")
        : new Uri(path, UriKind.Relative);

    /// <summary>
    /// CB-3462: nothing answered on <paramref name="port"/>. When a coordboard client answers on another port (the number in
    /// client.json was changed under a client that still runs, or names a port no client took), the reason says which.
    /// Whose client that is can't be told from here (another client.json may run it), so the advice is conditional.
    /// Asked at most twice a minute: the attach is tried again every few seconds.
    /// </summary>
    private async Task<string> ElsewhereAsync(int? port, CancellationToken ct)
    {
        if (port is not { } tried || _otherClient is null)
        {
            return "";
        }

        if (_otherSeen is not { } seen || seen.Tried != tried || _clock.GetUtcNow() - seen.At >= TimeSpan.FromSeconds(30))
        {
            int? other;
            try
            {
                other = await _otherClient(tried, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                other = null;
            }

            _otherSeen = seen = (tried, other, _clock.GetUtcNow());
        }

        return seen.Other is { } o
            ? string.Create(CultureInfo.InvariantCulture, $"; a coordboard client answers on port {o}, not on {tried}: if it runs with this client.json, restart it or put port {o} back into client.json")
            : "";
    }

    /// <summary>
    /// CB-3462: a failure that may be tried again. The plain reason is there for a call at once; looking for a client on
    /// another port can take seconds (each port has its own time limit), and its result is added when it is known.
    /// </summary>
    private async Task<(bool, bool)> FailElsewhereAsync(string plain, int? port, CancellationToken ct)
    {
        var before = _lastReason;
        if (before is null || !before.StartsWith(plain, StringComparison.Ordinal))
        {
            _lastReason = plain; // an earlier, longer form of the same reason stays until the new look is done
        }

        var reason = plain + await ElsewhereAsync(port, ct).ConfigureAwait(false);
        if (reason != before)
        {
            await _log.WriteLineAsync(reason).ConfigureAwait(false);
        }

        _lastReason = reason;
        return (false, true);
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
                var secret = await _secret(c.Port, CancellationToken.None).ConfigureAwait(false);
                if (secret is not null)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, Address(c.Port, $"{_prefix}/api/local/attach/{c.RunId}/end"))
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
