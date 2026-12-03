using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;

namespace Coordboard.Client.Agents;

/// <summary>Where a live Kilo session for an agent listens (<c>coordboard-client kilo-session</c>, CB-545).</summary>
/// <param name="Handle">The agent.</param>
/// <param name="Port">The port kilo serve listens on (127.0.0.1).</param>
/// <param name="WorkDir">The agent's folder: the session the person works in is the latest one there.</param>
/// <param name="PasswordKey">The credential-store key of the session's server password (never in client.json or logs).</param>
public sealed record KiloSessionTarget(string Handle, int Port, string? WorkDir, string PasswordKey);

/// <summary>
/// CB-545: pushes the board's new work into a live interactive Kilo session (<c>kilo serve</c> with the TUI attached) as a
/// prompt, so the session starts a turn at once instead of looping <c>board_wait</c>. One loop per agent: a push while the
/// session is busy waits for its turn to end and is posted once (pushes in between are combined). Before posting it asks
/// the board whether anything is still open for the agent, so a message the session already handled starts no turn.
/// </summary>
public sealed class KiloSessionPusher(ICredentialStore credentials, ActivityLog log, TimeProvider clock, HttpMessageHandler? handler = null)
{
    /// <summary>The prompt the session gets (CB-613: the shared wake prompt, naming the open work).</summary>
    public static string Prompt(WakePeek? peek) => WakePrompt.Build(peek);

    /// <summary>How often a busy session is asked whether its turn ended.</summary>
    public TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>A turn longer than this: the push gives up (the next push tries again).</summary>
    public TimeSpan MaxBusyWait { get; init; } = TimeSpan.FromMinutes(60);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, Loop> _loops = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _watches = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _watchStop = new();

    /// <summary>CB-644: the pauses before resuming a turn that ended on an error; tests shorten it.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];

    private sealed class Loop
    {
        public readonly object Gate = new();
        public bool Pending;
        public bool Running;
        public string? LastPostedFingerprint;
        public string? LastError;
        public DateTimeOffset? LastPushedAt;
        public Task Task = Task.CompletedTask;
    }

    /// <summary>The last push error for an agent (null after a push that worked), shown on the Connected client page.</summary>
    public string? LastError(string handle) => _loops.TryGetValue(handle, out var l) ? l.LastError : null;

    public DateTimeOffset? LastPushedAt(string handle) => _loops.TryGetValue(handle, out var l) ? l.LastPushedAt : null;

    /// <summary>
    /// CB-644: watch the session's events for a turn that ended on a provider/network error while the agent has a card
    /// in progress, and resume it after 1/2/5 min (at most three tries); if none starts, report the agent as errored.
    /// One watcher per handle for the life of the client.
    /// </summary>
    public void StopWatches() => _watchStop.Cancel();

    public void Watch(KiloSessionTarget target, Func<CancellationToken, Task<string?>> cardInProgress,
        Func<string, string, CancellationToken, Task> reportError)
    {
        ArgumentNullException.ThrowIfNull(target);
        _watches.GetOrAdd(target.Handle, _ => Task.Run(() => WatchLoopAsync(target, cardInProgress, reportError, _watchStop.Token), CancellationToken.None));
    }

    private async Task WatchLoopAsync(KiloSessionTarget t, Func<CancellationToken, Task<string?>> cardInProgress,
        Func<string, string, CancellationToken, Task> reportError, CancellationToken stop)
    {
        string? lastFailure = null;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var password = await credentials.GetStringAsync(t.PasswordKey, stop).ConfigureAwait(false);
                if (string.IsNullOrEmpty(password))
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), clock, stop).ConfigureAwait(false);
                    continue;
                }
                using var http = Client(t, password);
                using var res = await http.GetAsync("/event", HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                res.EnsureSuccessStatusCode();
                using var stream = await res.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(stop).ConfigureAwait(false) is { } line)
                {
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    // MUST 1: only the session-level end of a turn, never a tool/message part that carries an error.
                    if (!TrySessionError(line[5..].Trim(), out var sessionId, out var error, out var key)) continue;
                    // MUST 3: one resume cycle per failure.
                    if (key == lastFailure) continue;
                    lastFailure = key;
                    var session = await LatestSessionAsync(http, t, stop).ConfigureAwait(false);
                    if (session is null || (sessionId is not null && sessionId != session)) continue;
                    var card = await cardInProgress(stop).ConfigureAwait(false);
                    if (card is null) continue;
                    var resumed = false;
                    foreach (var delay in RetryDelays)
                    {
                        await Task.Delay(delay, clock, stop).ConfigureAwait(false);
                        var latest = await LatestSessionAsync(http, t, stop).ConfigureAwait(false);
                        if (latest is null || (sessionId is not null && sessionId != latest)) { resumed = true; break; }
                        // MUST 2: the person/Kilo may have continued it; only an idle session gets a prompt.
                        if (await BusyAsync(http, latest, stop).ConfigureAwait(false)) { resumed = true; break; }
                        if (await TryPromptAsync(http, t, $"continue {card}: your last turn failed with {Short(error)}", stop).ConfigureAwait(false))
                        {
                            resumed = true;
                            break;
                        }
                    }
                    if (!resumed)
                    {
                        log.Write(LogKinds.Error, t.Handle, $"kilo session: the turn on {card} failed with {Short(error)} and three resumes did not start; reporting errored");
                        await reportError(card, error, stop).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                log.Write(LogKinds.Wake, t.Handle, $"kilo session watch: {e.Message}");
            }
            await Task.Delay(TimeSpan.FromSeconds(5), clock, stop).ConfigureAwait(false);
        }
    }
    private HttpClient Client(KiloSessionTarget t, string password)
    {
        var http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler is null) { BaseAddress = new Uri($"http://127.0.0.1:{t.Port}"), Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"kilo:{password}")));
        return http;
    }

    private async Task<bool> TryPromptAsync(HttpClient http, KiloSessionTarget t, string text, CancellationToken ct)
    {
        try
        {
            var session = await LatestSessionAsync(http, t, ct).ConfigureAwait(false);
            if (session is null) return false;
            object body = PinnedModel(t.WorkDir) is { } m
                ? new { parts = new[] { new { type = "text", text } }, model = new { providerID = m.Provider, modelID = m.Model } }
                : new { parts = new[] { new { type = "text", text } } };
            using var res = await http.PostAsJsonAsync($"/session/{Uri.EscapeDataString(session)}/prompt_async", body, Json, ct).ConfigureAwait(false);
            Ensure(res, t);
            log.Write(LogKinds.Wake, t.Handle, $"kilo session: resumed {session} after an error");
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Write(LogKinds.Wake, t.Handle, $"kilo session: resume failed: {e.Message}");
            return false;
        }
    }

    /// <summary>CB-644: a session.error event (not a tool/message part error), with its session and a stable key.</summary>
    internal static bool TrySessionError(string data, out string? sessionId, out string error, out string key)
    {
        sessionId = null; error = ""; key = "";
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String
                || !string.Equals(t.GetString(), "session.error", StringComparison.OrdinalIgnoreCase)) return false;
            var props = root.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            if (props.ValueKind == JsonValueKind.Object)
            {
                sessionId = props.TryGetProperty("sessionID", out var sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
                error = props.TryGetProperty("error", out var pe) ? Message(pe) ?? "session error" : "session error";
            }
            else
            {
                error = "session error";
            }
            var id = root.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.String ? rid.GetString() : null;
            var time = root.TryGetProperty("time", out var rt) && rt.ValueKind == JsonValueKind.Number ? rt.GetRawText() : null;
            key = $"{sessionId}|{id ?? time ?? data}";
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
    private static string? Message(JsonElement error) => error.ValueKind switch
    {
        JsonValueKind.String => error.GetString(),
        JsonValueKind.Object when error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String => m.GetString(),
        JsonValueKind.Object when error.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
            && d.TryGetProperty("message", out var dm) && dm.ValueKind == JsonValueKind.String => dm.GetString(),
        _ => null,
    };

    private static string Short(string s) => s.Length <= 200 ? s : s[..200];

    /// <summary>
    /// A push for the agent: posts one prompt once the session is idle. <paramref name="openWork"/> peeks the board and returns
    /// the agent's open-messages fingerprint, or null when nothing is open.
    /// </summary>
    public Task NotifyAsync(KiloSessionTarget target, Func<CancellationToken, Task<WakePeek?>> openWork, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var loop = _loops.GetOrAdd(target.Handle, _ => new Loop());
        lock (loop.Gate)
        {
            loop.Pending = true;
            if (loop.Running)
            {
                return loop.Task; // the running loop posts it after the current turn (combined)
            }

            loop.Running = true;
            loop.Task = Task.Run(() => RunAsync(loop, target, openWork, ct), CancellationToken.None);
            return loop.Task;
        }
    }

    private async Task RunAsync(Loop loop, KiloSessionTarget target, Func<CancellationToken, Task<WakePeek?>> openWork, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                lock (loop.Gate)
                {
                    if (!loop.Pending)
                    {
                        loop.Running = false;
                        return;
                    }

                    loop.Pending = false;
                }

                try
                {
                    await DeliverAsync(loop, target, openWork, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    loop.LastError = e is HttpRequestException ? $"the Kilo session on port {target.Port} can't be reached: {e.Message}" : e.Message;
                    log.Write(LogKinds.Error, target.Handle, $"kilo session push: {loop.LastError}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (loop.Gate)
            {
                loop.Running = false;
            }
        }
    }

    private async Task DeliverAsync(Loop loop, KiloSessionTarget t, Func<CancellationToken, Task<WakePeek?>> openWork, CancellationToken ct)
    {
        var password = await credentials.GetStringAsync(t.PasswordKey, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(password))
        {
            loop.LastError = $"no password for the Kilo session: start it with `coordboard-client kilo-session {t.Handle}`";
            log.Write(LogKinds.Error, t.Handle, $"kilo session push: {loop.LastError}");
            return;
        }

        using var http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler is null)
        {
            BaseAddress = new Uri($"http://127.0.0.1:{t.Port}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"kilo:{password}")));

        var session = await LatestSessionAsync(http, t, ct).ConfigureAwait(false);
        if (session is null)
        {
            loop.LastError = "the Kilo session has no conversation open yet: type in it once, then pushes start its turns";
            log.Write(LogKinds.Wake, t.Handle, $"kilo session push: {loop.LastError}");
            return;
        }

        // Wait for the turn going on to end: a prompt is posted only to an idle session.
        var waitedFrom = clock.GetUtcNow();
        while (await BusyAsync(http, session, ct).ConfigureAwait(false))
        {
            if (clock.GetUtcNow() - waitedFrom > MaxBusyWait)
            {
                loop.LastError = $"the Kilo session stayed busy for {MaxBusyWait.TotalMinutes:0} min: no prompt posted";
                log.Write(LogKinds.Wake, t.Handle, $"kilo session push: {loop.LastError}");
                return;
            }

            await Task.Delay(PollEvery, clock, ct).ConfigureAwait(false);
        }

        // CB-613: the post names the open work, from the peek the pusher already made.
        var peek = await openWork(ct).ConfigureAwait(false);
        if (peek is null || peek.Fingerprint == loop.LastPostedFingerprint)
        {
            loop.LastError = null;
            log.Write(LogKinds.Wake, t.Handle, "kilo session push: nothing new open for the agent, no prompt");
            return;
        }

        var text = WakePrompt.Build(peek);
        var fingerprint = peek.Fingerprint;

        // CB-589: name the model pinned in the agent's kilo.json, so a pushed turn never runs on the model the conversation
        // happened to start on (kilo-dev's 00:42 conversation kept running deepseek-v4.1-flash after kilo.json pinned -1017).
        object body = PinnedModel(t.WorkDir) is { } m
            ? new { parts = new[] { new { type = "text", text } }, model = new { providerID = m.Provider, modelID = m.Model } }
            : new { parts = new[] { new { type = "text", text } } };
        using var res = await http.PostAsJsonAsync($"/session/{Uri.EscapeDataString(session)}/prompt_async", body, Json, ct).ConfigureAwait(false);
        Ensure(res, t);
        loop.LastPostedFingerprint = fingerprint;
        loop.LastError = null;
        loop.LastPushedAt = clock.GetUtcNow();
        log.Write(LogKinds.Wake, t.Handle, $"kilo session push: prompt posted to {session}");
    }

    /// <summary>CB-589: the <c>model</c> ("provider/model") in the agent folder's kilo.json, or null when none is pinned.</summary>
    internal static (string Provider, string Model)? PinnedModel(string? workDir)
    {
        if (workDir is null)
        {
            return null;
        }

        try
        {
            var path = Path.Combine(workDir, "kilo.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            // A kilo.json that is not an object, or a model that is not a string, pins nothing (GetString would throw).
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("model", out var m)
                || m.ValueKind != JsonValueKind.String || m.GetString() is not { } value)
            {
                return null;
            }

            var slash = value.IndexOf('/', StringComparison.Ordinal);
            return slash > 0 && slash < value.Length - 1 ? (value[..slash], value[(slash + 1)..]) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The conversation the person works in: the most recently updated top-level session in the agent's folder.</summary>
    private static async Task<string?> LatestSessionAsync(HttpClient http, KiloSessionTarget t, CancellationToken ct)
    {
        var query = t.WorkDir is null ? "?roots=true&limit=1" : $"?roots=true&limit=1&directory={Uri.EscapeDataString(t.WorkDir)}";
        using var res = await http.GetAsync("/session" + query, ct).ConfigureAwait(false);
        Ensure(res, t);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray().Select(s => s.TryGetProperty("id", out var id) ? id.GetString() : null).FirstOrDefault(id => id is not null)
            : null;
    }

    private static async Task<bool> BusyAsync(HttpClient http, string session, CancellationToken ct)
    {
        using var res = await http.GetAsync("/session/status", ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        // A session missing from the map is idle; "busy" and "retry" mean a turn is going on.
        return doc.RootElement.TryGetProperty(session, out var s) && s.TryGetProperty("type", out var type)
            && type.GetString() is "busy" or "retry";
    }

    private static void Ensure(HttpResponseMessage res, KiloSessionTarget t)
    {
        if (res.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException(
                $"the Kilo session on port {t.Port} refused the password: start it again with `coordboard-client kilo-session {t.Handle}`");
        }

        res.EnsureSuccessStatusCode();
    }
}

