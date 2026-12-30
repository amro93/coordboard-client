using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>CB-2080: the outcome of attaching the console to the agent's live Kilo session.</summary>
/// <param name="Session">The attached session; null when <paramref name="Refused"/> says why.</param>
/// <param name="Refused">The plain reason the attach was refused.</param>
/// <param name="Conversation">The Kilo conversation (session id) the console is attached to.</param>
/// <param name="Title">That conversation's title, as Kilo names it.</param>
/// <param name="UpdatedAt">When that conversation last had activity, as Kilo reports it.</param>
public sealed record KiloAttachResult(IAcpSession? Session, string? Refused, string? Conversation = null, string? Title = null, DateTimeOffset? UpdatedAt = null)
{
    public static KiloAttachResult Attached(IAcpSession session, string conversation, string? title, DateTimeOffset? updatedAt) =>
        new(session, null, conversation, title, updatedAt);

    public static KiloAttachResult Refuse(string reason) => new(null, reason);
}

/// <summary>
/// CB-2080: attaches the console to the agent's live hand-started Kilo session: the <c>kilo serve</c> registered for the
/// agent (<c>coordboard-client kilo-session &lt;handle&gt;</c>) and its newest top-level conversation in the agent's folder.
/// No second agent process starts and no second writer opens the conversation: prompts go to that serve, and the person's
/// Kilo window keeps showing the same conversation. Where no live Kilo session exists, the refusal carries the plain reason.
/// </summary>
public interface IKiloServeAttach
{
    Task<KiloAttachResult> AttachAsync(string handle, CancellationToken ct = default);
}

/// <summary>CB-2080: the real attach over the registered <c>kilo serve</c> HTTP API. Inspectable in tests with a fake handler.</summary>
public sealed class KiloServeAttach(IConsoleHost host, ICredentialVault credentials, ActivityLog log, HttpMessageHandler? handler = null) : IKiloServeAttach
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record KiloLive(string Id, string? Title, DateTimeOffset? UpdatedAt);

    private sealed class Refusal(string reason) : Exception(reason);

    public async Task<KiloAttachResult> AttachAsync(string handle, CancellationToken ct = default)
    {
        var app = host.AppOf(handle) ?? "agent";
        if (host.KiloSession(handle) is not { } target)
        {
            // CB-3469: a Kilo command helps nobody whose agent runs another app.
            if (host.AppOf(handle) is { } other && Config.DefaultAdapters.NormalizeApp(other) != "kilo-code")
            {
                return KiloAttachResult.Refuse(
                    $"@{handle} is in use in a {other} session on its computer, and the console can't show that conversation. A message on the board reaches it; the console works again when that session ends");
            }

            return KiloAttachResult.Refuse(
                $"no live Kilo session is registered for @{handle}: only an agent running under kilo serve (start one with `coordboard-client kilo-session {handle} --start`) can be attached without starting a second agent process");
        }

        string? password;
        try
        {
            password = await credentials.GetStringAsync(target.PasswordKey, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            password = null; // the credential store failed: the session is not reachable
        }

        if (string.IsNullOrEmpty(password))
        {
            return KiloAttachResult.Refuse(
                $"the Kilo session for @{handle} is not running (its password is not in the credential store): start it with `coordboard-client kilo-session {handle} --start`");
        }

        using var http = Client(target.Port, password, handler, TimeSpan.FromSeconds(10));
        KiloLive? latest;
        try
        {
            latest = await LatestAsync(http, target, ct).ConfigureAwait(false);
        }
        catch (Refusal e)
        {
            return KiloAttachResult.Refuse(e.Message);
        }
        catch (HttpRequestException e)
        {
            return KiloAttachResult.Refuse($"the Kilo session on port {target.Port} can't be reached ({e.Message})");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return KiloAttachResult.Refuse($"the Kilo session on port {target.Port} did not answer in time");
        }
        catch (JsonException)
        {
            return KiloAttachResult.Refuse($"the Kilo session on port {target.Port} answered something this client does not understand");
        }

        if (latest is null)
        {
            var where = target.WorkDir is { Length: > 0 } dir ? dir : "the agent's folder";
            return KiloAttachResult.Refuse($"no Kilo conversation was found for @{handle} in {where}");
        }

        var session = new KiloServeSession(target, password, latest.Id, latest.Title, latest.UpdatedAt, log, handler);
        session.Start();
        log.Write(LogKinds.Info, handle, $"console attached to the live Kilo session {latest.Id} on port {target.Port} ({app})");
        return KiloAttachResult.Attached(session, latest.Id, latest.Title, latest.UpdatedAt);
    }

    /// <summary>
    /// CB-2080: the newest top-level conversation in the agent's folder (<c>GET /session?roots=true&amp;limit=20&amp;directory=…</c>),
    /// chosen by <c>time.updated</c> so two windows in one folder pick the most recently active one.
    /// </summary>
    private static async Task<KiloLive?> LatestAsync(HttpClient http, KiloSessionTarget t, CancellationToken ct)
    {
        var query = t.WorkDir is null ? "?roots=true&limit=20" : $"?roots=true&limit=20&directory={Uri.EscapeDataString(t.WorkDir)}";
        using var res = await http.GetAsync("/session" + query, ct).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new Refusal($"the Kilo session on port {t.Port} refused the password: start it again with `coordboard-client kilo-session {t.Handle} --start`");
        }

        if (!res.IsSuccessStatusCode)
        {
            throw new Refusal($"the Kilo session on port {t.Port} answered {(int)res.StatusCode} when asked for its conversations");
        }

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        KiloLive? best = null;
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || Str(s, "id") is not { } id) continue;
            if (s.TryGetProperty("parentID", out var parent) && parent.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(parent.GetString()))
            {
                continue; // a sub-session, not a conversation of its own
            }

            DateTimeOffset? updated = null;
            if (s.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Object
                && time.TryGetProperty("updated", out var u) && u.ValueKind == JsonValueKind.Number && u.TryGetInt64(out var stamp) && stamp > 0)
            {
                updated = DateTimeOffset.FromUnixTimeMilliseconds(stamp);
            }

            if (best is null || (updated ?? DateTimeOffset.MinValue) > (best.UpdatedAt ?? DateTimeOffset.MinValue))
            {
                best = new KiloLive(id, Str(s, "title"), updated);
            }
        }

        return best;
    }

    internal static HttpClient Client(int port, string password, HttpMessageHandler? handler, TimeSpan timeout) =>
        KiloHttp.Client(port, password, timeout, handler);

    private static string? Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// CB-2080: the console's view of a live Kilo conversation over the <c>kilo serve</c> HTTP API. It never starts a process
/// and never opens a second writer: a prompt is posted to the conversation the person's Kilo window shows
/// (<c>POST /session/{id}/prompt_async</c>) and the turn ends when the server's event stream closes it
/// (<c>session.turn.close</c>); Stop posts <c>POST /session/{id}/abort</c>; the streamed <c>session.next.*</c> and live <c>message.part.*</c> events map to
/// the console's own update kinds. Disposing detaches only: the Kilo server and the person's window keep running.
/// </summary>
public sealed class KiloServeSession : IAcpSession
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan StatusPollEvery = TimeSpan.FromMilliseconds(500);

    private readonly KiloSessionTarget _target;
    private readonly ActivityLog _log;
    private readonly HttpClient _http;
    private readonly HttpClient _events;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly string _sessionId;
    private TaskCompletionSource<AcpDelivery>? _turn;
    private bool _turnPosted;
    private string? _turnError;
    private readonly Dictionary<string, string> _messageRoles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _partTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deltaParts = new(StringComparer.Ordinal);
    private Task? _watch;
    private int _disposed;

    public KiloServeSession(KiloSessionTarget target, string password, string sessionId, string? title, DateTimeOffset? updatedAt,
        ActivityLog log, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("the Kilo conversation id is required", nameof(sessionId));
        _target = target;
        _sessionId = sessionId;
        Title = title;
        UpdatedAt = updatedAt;
        _log = log;
        _http = KiloServeAttach.Client(target.Port, password, handler, TimeSpan.FromSeconds(30));
        _events = KiloServeAttach.Client(target.Port, password, handler, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Starts reading the server's event stream; call once, after the console subscribed to <see cref="UpdateReceived"/>.</summary>
    public void Start()
    {
        _watch ??= Task.Run(() => WatchAsync(_stop.Token));
    }

    public string SessionId => _sessionId;

    public string? Title { get; }

    public DateTimeOffset? UpdatedAt { get; }

    public string? Agent => "kilo serve";

    public bool McpPassed => true;

    public bool Resumed => true;

    public Task<string> Ended => _ended.Task;

    public bool IsAlive => !_ended.Task.IsCompleted;

    public event Action<AcpSessionUpdateEvent>? UpdateReceived;

    public async Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        if (!IsAlive) return AcpDelivery.Failed(AcpFailure.Refused, "the attached Kilo session has ended");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout ?? TimeSpan.FromMinutes(2));
        var posted = false;
        try
        {
            await WaitIdleAsync(linked.Token).ConfigureAwait(false);
            var completion = new TaskCompletionSource<AcpDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _turn = completion;
                _turnPosted = false;
                _turnError = null;
            }

            try
            {
                using var res = await _http.PostAsJsonAsync($"/session/{Uri.EscapeDataString(_sessionId)}/prompt_async",
                    new { parts = new[] { new { type = "text", text } } }, Json, linked.Token).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode)
                {
                    return res.StatusCode == HttpStatusCode.Unauthorized
                        ? AcpDelivery.Failed(AcpFailure.Refused, $"the Kilo session on port {_target.Port} refused the password")
                        : res.StatusCode == HttpStatusCode.NotFound
                            ? AcpDelivery.Failed(AcpFailure.Refused, $"the Kilo conversation {_sessionId} no longer exists")
                            : AcpDelivery.Failed(AcpFailure.Refused, $"the Kilo session answered {(int)res.StatusCode}");
                }

                posted = true;
                bool stoppedWhilePosting;
                lock (_gate)
                {
                    stoppedWhilePosting = !ReferenceEquals(_turn, completion);
                    if (!stoppedWhilePosting) _turnPosted = true;
                }

                if (stoppedWhilePosting)
                {
                    await AbortAsync(CancellationToken.None).ConfigureAwait(false); // Stop arrived while the prompt was being posted: the console started this turn
                    return await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                }

                return await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_turn, completion))
                    {
                        _turn = null;
                        _turnPosted = false;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (posted) await AbortAsync(CancellationToken.None).ConfigureAwait(false); // Stop on a turn the console itself started
            return AcpDelivery.Failed(AcpFailure.Cancelled, "cancelled");
        }
        catch (OperationCanceledException)
        {
            if (posted)
            {
                await AbortAsync(CancellationToken.None).ConfigureAwait(false); // a turn the console started, left running on time-out
                return AcpDelivery.Failed(AcpFailure.Timeout, "the Kilo turn did not end in time");
            }

            return AcpDelivery.Failed(AcpFailure.Timeout, "the Kilo window is still busy; your prompt was not sent");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return AcpDelivery.Failed(AcpFailure.Refused, $"the Kilo session on port {_target.Port} could not be reached: {e.Message}");
        }
    }

    public async Task CancelAsync(CancellationToken ct = default)
    {
        TaskCompletionSource<AcpDelivery>? pending;
        bool abort;
        lock (_gate)
        {
            pending = _turn;
            _turn = null;
            abort = _turnPosted;
            _turnPosted = false;
        }

        pending?.TrySetResult(AcpDelivery.Failed(AcpFailure.Cancelled, "cancelled"));
        if (abort) await AbortAsync(ct).ConfigureAwait(false); // only a turn the console itself started
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        TaskCompletionSource<AcpDelivery>? pending;
        lock (_gate)
        {
            pending = _turn;
            _turn = null;
            _turnPosted = false;
        }

        pending?.TrySetResult(AcpDelivery.Failed(AcpFailure.Cancelled, "the console session was closed"));
        _ended.TrySetResult("the console session was closed");
        if (_watch is { } watch)
        {
            try
            {
                await watch.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException or AggregateException)
            {
                // the stream ends with the token; nothing else to wait for
            }
        }

        _http.Dispose();
        _events.Dispose();
        _stop.Dispose();
    }

    private async Task AbortAsync(CancellationToken ct)
    {
        try
        {
            using var res = await _http.PostAsync($"/session/{Uri.EscapeDataString(_sessionId)}/abort", null, ct).ConfigureAwait(false);
        }
        catch (Exception e) when ((e is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            _log.Write(LogKinds.Info, _target.Handle, $"kilo console abort failed: {e.Message}");
        }
    }

    private string Scoped(string path) =>
        _target.WorkDir is null ? path : $"{path}?directory={Uri.EscapeDataString(_target.WorkDir)}";

    /// <summary>Waits until the live conversation is idle, so the prompt's turn is the next one to close and not one running in the window.</summary>
    private async Task WaitIdleAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                using var res = await _http.GetAsync(Scoped("/session/status"), ct).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) return;
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var busy = doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(_sessionId, out var s) && s.ValueKind == JsonValueKind.Object
                    && s.TryGetProperty("type", out var type) && type.GetString() is "busy" or "retry";
                if (!busy) return;
            }
            catch (JsonException)
            {
                return; // let the prompt request itself say what is wrong
            }

            await Task.Delay(StatusPollEvery, ct).ConfigureAwait(false);
        }
    }

    private async Task WatchAsync(CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var res = await _events.GetAsync(Scoped("/event"), HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode)
                {
                    if (res.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        End("the Kilo session refused the password");
                        return;
                    }

                    throw new HttpRequestException($"the Kilo server answered {(int)res.StatusCode}");
                }

                failures = 0;
                using var stream = await res.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(stop).ConfigureAwait(false) is { } line)
                {
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    if (HandleEvent(line[5..].Trim())) return;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException)
            {
                _log.Write(LogKinds.Info, _target.Handle, $"kilo console event stream: {e.Message}");
            }

            failures++;
            if (failures >= 3)
            {
                End($"the Kilo session on port {_target.Port} can't be reached");
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Feeds one server-sent event in; true when the conversation is gone and the stream should end.</summary>
    private bool HandleEvent(string data)
    {
        if (string.IsNullOrEmpty(data)) return false;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Str(root, "type") is not { } type) return false;
            // Kilo 7.8.40 sends { type, properties }; global event wrappers use { type, data }. Accept both.
            JsonElement props;
            if (root.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object) props = p;
            else if (root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object) props = d;
            else return false;
            var sid = Str(props, "sessionID");
            if (sid is not null && !string.Equals(sid, _sessionId, StringComparison.Ordinal)) return false;
            switch (type)
            {
                case "session.deleted":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal)) End("the Kilo conversation was deleted");
                    return true;
                case "session.turn.close":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal)) CompleteTurn(Str(props, "reason") ?? "completed");
                    break;
                case "message.updated":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal)) MessageUpdated(props);
                    break;
                case "message.part.updated":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal)) PartUpdated(props);
                    break;
                case "message.part.delta":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal)) PartDelta(props);
                    break;
                case "session.next.text.delta":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal) && Str(props, "delta") is { Length: > 0 } delta)
                    {
                        Emit("assistant_message_chunk", new { messageId = Str(props, "assistantMessageID"), text = delta });
                    }

                    break;
                case "session.next.reasoning.delta":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal) && Str(props, "delta") is { Length: > 0 } thought)
                    {
                        Emit("thought_chunk", new { messageId = Str(props, "assistantMessageID"), text = thought });
                    }

                    break;
                case "session.next.tool.called":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal)) ToolCalled(props);
                    break;
                case "session.next.tool.success":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal)) ToolFinished(props, failed: false);
                    break;
                case "session.next.tool.failed":
                    if (string.Equals(sid, _sessionId, StringComparison.Ordinal)) ToolFinished(props, failed: true);
                    break;
                case "session.error":
                    if (sid is null || string.Equals(sid, _sessionId, StringComparison.Ordinal))
                        RecordError(ErrorText(props));
                    break;
            }
        }

        return false;
    }

    /// <summary>CB-2080: message.updated carries the message role; assistant errors are kept for the closing turn.</summary>
    private void MessageUpdated(JsonElement props)
    {
        if (!props.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object) return;
        var id = Str(info, "id");
        var role = Str(info, "role");
        if (id is not null && role is not null) _messageRoles[id] = role;
        if (role == "assistant" && info.TryGetProperty("error", out var error)
            && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            RecordError(ErrorTextOf(error));
        }
    }

    /// <summary>
    /// CB-2080: Kilo 7.8.40 streams text and reasoning as message.part.delta (field=text) after a message.part.updated
    /// with the part's type. Tool parts arrive as message.part.updated with type=tool and state pending/running/completed/error.
    /// </summary>
    private void PartUpdated(JsonElement props)
    {
        if (!props.TryGetProperty("part", out var part) || part.ValueKind != JsonValueKind.Object) return;
        var partId = Str(part, "id");
        var partType = Str(part, "type");
        if (partId is not null && partType is not null) _partTypes[partId] = partType;
        if (partType == "tool")
        {
            LiveToolPart(part);
            return;
        }

        // Some servers/apps send the completed text once (no delta). Emit it only when the part is known to be the
        // assistant's and has not already streamed through deltas; empty start parts and user echoes are ignored.
        if (partType is "text" or "reasoning" && partId is not null && !_deltaParts.Contains(partId)
            && Str(part, "messageID") is { } messageId && _messageRoles.GetValueOrDefault(messageId) == "assistant"
            && Str(part, "text") is { Length: > 0 } text
            && part.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Object
            && time.TryGetProperty("end", out _))
        {
            _deltaParts.Add(partId);
            Emit(partType == "reasoning" ? "thought_chunk" : "assistant_message_chunk", new { messageId, text });
        }
    }

    private void PartDelta(JsonElement props)
    {
        if (Str(props, "field") is not "text") return;
        if (Str(props, "delta") is not { Length: > 0 } delta) return;
        var messageId = Str(props, "messageID");
        if (messageId is not null && _messageRoles.GetValueOrDefault(messageId) == "user") return;
        var partId = Str(props, "partID");
        var partType = partId is null ? null : _partTypes.GetValueOrDefault(partId);
        if (partType is not (null or "text" or "reasoning")) return;
        if (partId is not null) _deltaParts.Add(partId);
        Emit(partType == "reasoning" ? "thought_chunk" : "assistant_message_chunk", new { messageId, text = delta });
    }

    private void LiveToolPart(JsonElement part)
    {
        if (Str(part, "callID") is not { } callId) return;
        var tool = Str(part, "tool") ?? "tool";
        JsonElement state = part.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.Object ? st : default;
        var stateStatus = state.ValueKind == JsonValueKind.Object ? Str(state, "status") : null;
        var status = stateStatus switch
        {
            "pending" or "running" => "in_progress",
            "completed" => "completed",
            "error" => "failed",
            _ => "in_progress",
        };
        JsonElement? input = state.ValueKind == JsonValueKind.Object && state.TryGetProperty("input", out var i) ? i.Clone() : null;
        var title = state.ValueKind == JsonValueKind.Object && Str(state, "title") is { Length: > 0 } t ? t : tool;
        string? text = null;
        object? rawOutput = null;
        if (status == "completed" && state.ValueKind == JsonValueKind.Object)
        {
            text = Str(state, "output") ?? ContentText(state);
            if (text is null && state.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String) text = result.GetString();
            rawOutput = state.TryGetProperty("output", out var output) ? output.Clone() : text;
        }
        else if (status == "failed" && state.ValueKind == JsonValueKind.Object)
        {
            text = Str(state, "error");
            if (text is null && state.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                text = ErrorTextOf(error);
            rawOutput = new { error = text };
        }

        var content = string.IsNullOrEmpty(text) ? Array.Empty<object>() : [new { type = "content", text }];
        Emit("tool_call", new
        {
            toolCallId = callId,
            name = tool,
            title,
            kind = KindOf(tool),
            status,
            content,
            locations = Array.Empty<object>(),
            rawInput = input,
            rawOutput,
        });
    }

    private void RecordError(string message)
    {
        bool turnRunning;
        lock (_gate)
        {
            _turnError = message;
            turnRunning = _turn is not null;
        }

        if (!turnRunning) Emit("error", new { message });
    }

    private void ToolCalled(JsonElement props)
    {
        if (Str(props, "callID") is not { } callId) return;
        var tool = Str(props, "tool") ?? "tool";
        JsonElement? input = props.TryGetProperty("input", out var i) ? i.Clone() : null;
        Emit("tool_call", new
        {
            toolCallId = callId,
            name = tool,
            title = tool,
            kind = KindOf(tool),
            status = "in_progress",
            content = Array.Empty<object>(),
            locations = Array.Empty<object>(),
            rawInput = input,
            rawOutput = (object?)null,
        });
    }

    private void ToolFinished(JsonElement props, bool failed)
    {
        if (Str(props, "callID") is not { } callId) return;
        JsonElement? result = props.TryGetProperty("result", out var r) ? r.Clone() : null;
        var text = failed ? ErrorText(props) : ContentText(props);
        if (string.IsNullOrEmpty(text) && result is { ValueKind: JsonValueKind.String } plain) text = plain.GetString();
        var content = string.IsNullOrEmpty(text) ? Array.Empty<object>() : [new { type = "content", text }];
        Emit("tool_call", new
        {
            toolCallId = callId,
            status = failed ? "failed" : "completed",
            content,
            locations = Array.Empty<object>(),
            rawOutput = result ?? (failed ? (object?)new { error = text } : null),
        });
    }

    private static string? ContentText(JsonElement props)
    {
        if (!props.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return null;
        var parts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (Str(item, "type") == "text" && Str(item, "text") is { Length: > 0 } t) parts.Add(t);
            else if (Str(item, "type") == "file" && (Str(item, "name") ?? Str(item, "uri")) is { Length: > 0 } f) parts.Add(f);
        }

        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    /// <summary>CB-2080: the error text of a <c>tool.failed</c> or <c>session.error</c> event.</summary>
    private static string ErrorText(JsonElement props)
    {
        if (!props.TryGetProperty("error", out var error)) return "the Kilo turn failed";
        return ErrorTextOf(error);
    }

    private static string ErrorTextOf(JsonElement error)
    {
        if (error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "the Kilo turn failed";
        if (Message(error) is { Length: > 0 } message) return message;
        var raw = error.GetRawText();
        return raw.Length <= 300 ? raw : raw[..300];
    }

    private static string? Message(JsonElement error) => error.ValueKind switch
    {
        JsonValueKind.String => error.GetString(),
        JsonValueKind.Object when Str(error, "message") is { Length: > 0 } m => m,
        JsonValueKind.Object when error.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object && Str(d, "message") is { Length: > 0 } dm => dm,
        _ => null,
    };

    /// <summary>The console's tool kind for a Kilo tool name, so the card gets the right icon and one-line summary.</summary>
    internal static string KindOf(string tool)
    {
        var name = tool.ToLowerInvariant();
        if (name is "bash" or "shell" or "terminal" or "exec" or "run_command") return "execute";
        if (name is "read" or "read_file" or "view" or "cat") return "read";
        if (name is "edit" or "write" or "patch" or "multiedit" or "apply_patch" or "notebookedit" or "notebook_edit") return "edit";
        if (name is "delete" or "remove" or "rm") return "delete";
        if (name is "move" or "rename") return "move";
        if (name is "glob" or "grep" or "list" or "search" or "find" or "ls" or "websearch" or "web_search") return "search";
        if (name is "webfetch" or "web_fetch" or "fetch") return "fetch";
        if (name is "think" or "reason" or "reasoning") return "think";
        if (name is "question" or "task" or "todowrite" or "todoread" or "skill") return "other";
        return name.Contains("bash", StringComparison.Ordinal) || name.Contains("shell", StringComparison.Ordinal) || name.Contains("command", StringComparison.Ordinal)
            ? "execute"
            : "other";
    }

    private void CompleteTurn(string reason)
    {
        TaskCompletionSource<AcpDelivery>? pending;
        string? error;
        lock (_gate)
        {
            pending = _turn;
            error = _turnError;
            _turn = null;
            _turnPosted = false;
            _turnError = null;
        }

        pending?.TrySetResult(reason switch
        {
            "completed" => AcpDelivery.Delivered("end_turn", Agent),
            "interrupted" => AcpDelivery.Failed(AcpFailure.Cancelled, "interrupted"),
            "superseded" => AcpDelivery.Failed(AcpFailure.Refused, "the turn was superseded by a newer prompt"),
            _ => AcpDelivery.Failed(AcpFailure.Refused, error ?? "the Kilo turn ended with an error"),
        });
    }

    private void End(string reason)
    {
        TaskCompletionSource<AcpDelivery>? pending;
        lock (_gate)
        {
            pending = _turn;
            _turn = null;
            _turnPosted = false;
        }

        pending?.TrySetResult(AcpDelivery.Failed(AcpFailure.Refused, reason));
        _ended.TrySetResult(reason);
    }

    private void Emit(string kind, object data)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        UpdateReceived?.Invoke(new AcpSessionUpdateEvent(kind, data));
    }

    private static string? Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}

/// <summary>CB-2080: the console manager with no live-attach service wired (tests and old containers): every attach is refused plainly.</summary>
public sealed class NoKiloServeAttach : IKiloServeAttach
{
    public Task<KiloAttachResult> AttachAsync(string handle, CancellationToken ct = default) =>
        Task.FromResult(KiloAttachResult.Refuse("this client cannot attach to a live Kilo session: it has no Kilo session service"));
}
