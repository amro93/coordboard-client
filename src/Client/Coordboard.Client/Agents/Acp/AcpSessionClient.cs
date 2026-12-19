using System.Text;
using System.Text.Json;
using SalmonEgg.Acp.Client;
using SalmonEgg.Acp.Content;
using SalmonEgg.Acp.Protocol;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1207: <see cref="IAcpSessionClient"/> over SalmonEgg.Acp 1.2.0's <see cref="AcpClient"/>. ACP v1 only: it asks for
/// protocol 1 and refuses any other answer; the [Experimental] v2 APIs stay compile errors (SEACP002, never suppressed) and
/// production code touches no member of the library's JSON context, which carries v2 draft types (guarded in Architecture.Tests, AcpV1OnlyTests). Every step has a timeout, a
/// malformed frame or the agent's exit fails the step at once, and no prompt text or agent output is logged.
/// </summary>
public sealed class AcpSessionClient(IAcpTransportFactory transports, AcpOptions options, ILogger<AcpSessionClient> logger) : IAcpSessionClient
{
    public async Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default, IReadOnlyList<AcpMcpServer>? mcpServers = null,
        Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null, string? resumeSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        IAcpProcessTransport transport;
        try
        {
            transport = transports.Create(agent, folder);
            transport.Start();
        }
        catch (AcpStartException ex)
        {
            logger.LogInformation("ACP agent {Agent} not started: {Failure}", agent.Executable, ex.Failure);
            return new AcpOpenResult(null, AcpDelivery.Failed(ex.Failure, ex.Message));
        }

        var session = new AcpSession(agent, transport, options, logger, permissions);
        var opened = await session.OpenAsync(folder, mcpServers ?? [], mode, resumeSessionId, ct).ConfigureAwait(false);
        if (opened is not null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            logger.LogInformation("ACP agent {Agent} session not opened: {Failure}", agent.Executable, opened.Failure);
            return new AcpOpenResult(null, opened);
        }

        return new AcpOpenResult(session, null);
    }

    public async Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default)
    {
        var opened = await OpenAsync(agent, folder, ct).ConfigureAwait(false);
        if (opened.Session is not { } session) return opened.Failure!;
        await using (session.ConfigureAwait(false))
        {
            return await session.PromptAsync(text, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The ACP wire name of a stop reason ("end_turn", "cancelled", ...).</summary>
    internal static string? WireName(object? stopReason)
    {
        if (stopReason is null) return null;
        var s = stopReason.ToString() ?? "";
        if (s.Contains('_', StringComparison.Ordinal) || s.All(c => !char.IsUpper(c))) return s;
        var b = new StringBuilder(s.Length + 4);
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsUpper(s[i]) && i > 0) b.Append('_');
            b.Append(char.ToLowerInvariant(s[i]));
        }

        return b.ToString();
    }

    private sealed class AcpSession : IAcpSession
    {
        private readonly AcpAgentCommand _command;
        private readonly IAcpProcessTransport _transport;
        private readonly FrameGuard _guard;
        private readonly AcpClient _client;
        private readonly AcpOptions _options;
        private readonly ILogger _logger;
        private readonly Func<AcpPermissionRequest, CancellationToken, Task<bool>>? _permissions;
        private readonly CancellationTokenSource _lifetime = new();
        private int _disposed;

        public AcpSession(AcpAgentCommand command, IAcpProcessTransport transport, AcpOptions options, ILogger logger,
            Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null)
        {
            _command = command;
            _transport = transport;
            _options = options;
            _logger = logger;
            _permissions = permissions;
            _guard = new FrameGuard(transport);
            _client = new AcpClient(_guard, null, null, null);
            _client.PermissionRequestReceived += OnPermissionRequest;
            _client.SessionUpdateReceived += OnSessionUpdate;
            _client.ErrorOccurred += OnClientError;
            _guard.MessageReceived += OnRawFrame;
        }

        public event Action<AcpSessionEvent>? TurnEvent;

        private void Emit(AcpSessionEvent ev)
        {
            try
            {
                TurnEvent?.Invoke(ev);
            }
#pragma warning disable CA1031 // a subscriber's failure must never take down the transport's read thread
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogDebug("ACP agent {Agent}: turn event handler failed ({Error})", _command.Executable, ex.GetType().Name);
            }
        }

        private void OnClientError(object? sender, string message)
        {
            if (!string.IsNullOrWhiteSpace(message)) Emit(new AcpErrorEvent(message));
        }

        /// <summary>
        /// Translates the session's <c>session/update</c> notifications into normalized turn events: agent text, usage
        /// (standard <c>usage_update</c>) and tool-call states. Other updates (plans, mode, commands) are ignored.
        /// </summary>
        private void OnSessionUpdate(object? sender, SessionUpdateEventArgs e)
        {
            switch (e.Update)
            {
                case AgentMessageUpdate msg:
                    if (msg.Content is TextContentBlock { Text: { Length: > 0 } chunk })
                    {
                        Emit(new AcpTextEvent(chunk));
                    }

                    break;
                case UsageUpdate u:
                {
                    decimal? cost = null;
                    if (u.Cost is { } c && (string.IsNullOrEmpty(c.Currency) || string.Equals(c.Currency, "USD", StringComparison.OrdinalIgnoreCase)))
                    {
                        cost = (decimal)c.Amount;
                    }

                    Emit(new AcpUsageEvent(
                        ContextTokens: u.Used > 0 ? (long)u.Used : null,
                        ContextLimit: u.Size > 0 ? (long)u.Size : null,
                        CostUsd: cost));
                    break;
                }
                case ToolCallUpdate tool:
                    Emit(ToolEvent(tool));
                    break;
            }
        }

        /// <summary>
        /// The prompt response's usage extension (Goose 1.64: <c>"usage":{"totalTokens":8607,"inputTokens":8603,
        /// "outputTokens":4}</c>), read from the raw frame because SalmonEgg 1.2.0's <c>SessionPromptResponse</c> keeps only
        /// the stop reason. Everything else in a frame is left to the ACP client.
        /// </summary>
        private void OnRawFrame(object? sender, AcpTransportMessageReceivedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Message)) return;
            try
            {
                using var doc = JsonDocument.Parse(e.Message);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
                    || !result.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                var input = LongOrNull(u, "inputTokens", "input_tokens");
                var output = LongOrNull(u, "outputTokens", "output_tokens");
                var total = LongOrNull(u, "totalTokens", "total_tokens")
                    ?? (input is not null ? input + (output ?? 0) : null);
                if (input is not null || output is not null || total is not null)
                {
                    Emit(new AcpUsageEvent(InputTokens: input, OutputTokens: output, ContextTokens: total));
                }
            }
            catch (JsonException)
            {
                // A malformed frame is the FrameGuard's business (it fails the running step).
            }
        }

        private static AcpToolCallEvent ToolEvent(ToolCallUpdate t)
        {
            var status = t.Status?.Value;
            var kind = t.Kind?.Value;
            var files = new List<string>();
            if (t.Locations is { Count: > 0 })
            {
                foreach (var loc in t.Locations)
                {
                    if (!string.IsNullOrWhiteSpace(loc.Path) && !files.Contains(loc.Path)) files.Add(loc.Path);
                }
            }

            string? command = null;
            if (t.RawInput is { } rawInput && rawInput.ValueKind == JsonValueKind.Object)
            {
                command = Str(rawInput, "command") ?? Str(rawInput, "cmd");
                var path = Str(rawInput, "path") ?? Str(rawInput, "file_path") ?? Str(rawInput, "filePath");
                if (path is { Length: > 0 } && !files.Contains(path)) files.Insert(0, path);
            }

            string? output = null;
            if (t.RawOutput is { } rawOutput)
            {
                output = rawOutput.ValueKind switch
                {
                    JsonValueKind.String => rawOutput.GetString(),
                    JsonValueKind.Object => Str(rawOutput, "stdout") ?? Str(rawOutput, "output") ?? Str(rawOutput, "content") ?? rawOutput.GetRawText(),
                    _ => rawOutput.GetRawText(),
                };
                if (output is { Length: > 8192 }) output = output[..8192];
            }

            var isError = status is "failed" or "error";
            string? error = null;
            if (isError)
            {
                error = t.RawOutput is { } errObj && errObj.ValueKind == JsonValueKind.Object
                    ? Str(errObj, "error") ?? Str(errObj, "stderr") ?? Str(errObj, "message") ?? output
                    : output ?? t.Title;
            }

            return new AcpToolCallEvent(t.ToolCallId, t.Name ?? kind, t.Title, kind, status, command, files, isError, error, output);
        }

        private static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static long? LongOrNull(JsonElement e, params string[] names)
        {
            foreach (var name in names)
            {
                if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
                {
                    return n;
                }
            }

            return null;
        }

        private void OnPermissionRequest(object? sender, PermissionRequestEventArgs e) => _ = AnswerPermissionAsync(e);

        /// <summary>
        /// CB-1204: answers <c>session/request_permission</c> through the handler (allow once, else reject once); without a
        /// handler, or when it fails, the request is rejected. Logs the tool name and the answer only, never the input.
        /// </summary>
        private async Task AnswerPermissionAsync(PermissionRequestEventArgs e)
        {
            var allowed = false;
            try
            {
                if (_permissions is not null)
                {
                    allowed = await _permissions(new AcpPermissionRequest(e.ToolCallName, e.Title, ToolCallJson(e.ToolCall)), _lifetime.Token).ConfigureAwait(false);
                }
            }
#pragma warning disable CA1031 // a failed answer is a rejection, never an unanswered request
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogInformation("ACP agent {Agent}: permission handler failed ({Error}); rejected", _command.Executable, ex.GetType().Name);
            }

            var options = e.Options ?? [];
            var option = allowed
                ? options.FirstOrDefault(o => o.Kind == "allow_once") ?? options.FirstOrDefault(o => o.Kind?.StartsWith("allow", StringComparison.Ordinal) == true)
                : options.FirstOrDefault(o => o.Kind == "reject_once") ?? options.FirstOrDefault(o => o.Kind?.StartsWith("reject", StringComparison.Ordinal) == true);
            _logger.LogInformation("ACP agent {Agent}: permission for {Tool} {Answer}", _command.Executable, e.ToolCallName ?? "a tool",
                option?.Kind ?? "cancelled");
            try
            {
                if (_disposed == 0) await e.TryRespondAsync(option is null ? "cancelled" : "selected", option?.OptionId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                _logger.LogInformation("ACP agent {Agent}: permission answer not sent ({Error})", _command.Executable, ex.GetType().Name);
            }
        }

        private static string? ToolCallJson(object? toolCall)
        {
            switch (toolCall)
            {
                case null: return null;
                case JsonElement j: return j.GetRawText();
                case System.Text.Json.Nodes.JsonNode n: return n.ToJsonString();
                case string s: return s;
            }

            try
            {
                return JsonSerializer.Serialize(toolCall, toolCall.GetType());
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
            {
                return null;
            }
        }

        public string SessionId { get; private set; } = "";

        public string? Agent { get; private set; }

        public bool McpPassed { get; private set; }

        public bool Resumed { get; private set; }

        /// <summary>
        /// initialize (v1), session/load of <paramref name="resumeSessionId"/> when the agent can load sessions (else, or when
        /// the load fails, session/new), then the requested session mode; null when all passed, else the failure.
        /// </summary>
        public async Task<AcpDelivery?> OpenAsync(string folder, IReadOnlyList<AcpMcpServer> mcpServers, string? mode, string? resumeSessionId, CancellationToken ct)
        {
            var (init, failed) = await StepAsync(
                t => _client.InitializeAsync(new InitializeParams
                {
                    ProtocolVersion = 1,
                    ClientInfo = new ClientInfo { Name = "coordboard-client", Version = typeof(AcpSessionClient).Assembly.GetName().Version?.ToString(3) ?? "0" },
                    // Nothing offered (no file system, terminal or elicitation): a nudge needs none of them.
                    ClientCapabilities = new ClientCapabilities(),
                }, t),
                _options.HandshakeTimeout, AcpFailure.Handshake, "initialize", ct).ConfigureAwait(false);
            // SalmonEgg itself refuses some other-version answers (it reads protocol 2 as the v2 shape): the guard saw the
            // version the agent offered, so that refusal still reads as a protocol mismatch.
            if (failed is not null && _guard.OfferedProtocol is { } offered && offered != 1)
            {
                return AcpDelivery.Failed(AcpFailure.ProtocolVersion, $"the agent speaks ACP protocol {offered}, not 1", Agent);
            }

            if (failed is not null) return failed;
            Agent = init!.AgentInfo is { } info ? $"{info.Name}/{info.Version}" : null;
            if (init.ProtocolVersion != 1)
            {
                return AcpDelivery.Failed(AcpFailure.ProtocolVersion, $"the agent speaks ACP protocol {init.ProtocolVersion}, not 1", Agent);
            }

            // CB-1204: the board's MCP only to an agent that takes HTTP MCP servers (Kilo, Claude Code); one that doesn't
            // (agy) keeps its own configuration, and an unsupported server type in session/new could fail the session.
            McpPassed = mcpServers.Count > 0 && init.AgentCapabilities?.SupportsHttp == true;
            var servers = McpPassed
                ? mcpServers.Select(s => (SalmonEgg.Acp.Mcp.McpServer)new SalmonEgg.Acp.Mcp.HttpMcpServer
                {
                    Name = s.Name,
                    Url = s.Url,
                    Headers = [.. s.Headers.Select(h => new SalmonEgg.Acp.Mcp.McpHttpHeader { Name = h.Key, Value = h.Value })],
                }).ToList()
                : [];
            if (!string.IsNullOrWhiteSpace(resumeSessionId) && init.AgentCapabilities?.SupportsSessionLoading == true)
            {
                var (_, loadFailed) = await StepAsync(
                    t => _client.LoadSessionAsync(new SessionLoadParams { SessionId = resumeSessionId, Cwd = folder, McpServers = servers }, t),
                    _options.SessionTimeout, AcpFailure.Handshake, "session/load", ct).ConfigureAwait(false);
                if (loadFailed is null)
                {
                    SessionId = resumeSessionId;
                    Resumed = true;
                }
                else
                {
                    // A session the agent no longer has (pruned, another machine) is not a failed wake: start a new one.
                    _logger.LogInformation("ACP agent {Agent} could not load session {Session}: {Failure}; opening a new one", _command.Executable, resumeSessionId, loadFailed.Failure);
                }
            }

            if (!Resumed)
            {
                var (session, sessionFailed) = await StepAsync(
                    t => _client.CreateSessionAsync(new SessionNewParams { Cwd = folder, McpServers = servers }, t),
                    _options.SessionTimeout, AcpFailure.Handshake, "session/new", ct).ConfigureAwait(false);
                if (sessionFailed is not null) return sessionFailed;
                SessionId = session!.SessionId;
            }
            if (!string.IsNullOrWhiteSpace(mode))
            {
                var (_, modeFailed) = await StepAsync(
                    t => _client.SetSessionModeAsync(new SessionSetModeParams(SessionId, mode), t),
                    _options.SessionTimeout, AcpFailure.Handshake, $"session/set_mode({mode})", ct).ConfigureAwait(false);
                if (modeFailed is not null) return modeFailed;
            }

            return null;
        }

        public async Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null)
        {
            ObjectDisposedException.ThrowIf(_disposed == 1, this);
            var (res, failed) = await StepAsync(
                t => _client.SendPromptAsync(new SessionPromptParams
                {
                    SessionId = SessionId,
                    Prompt = [new TextContentBlock { Text = text }],
                }, t),
                timeout ?? _options.PromptTimeout, AcpFailure.Refused, "session/prompt", ct).ConfigureAwait(false);
            if (failed is not null)
            {
                // The failure kind only: never the prompt text or what the agent said.
                _logger.LogInformation("ACP agent {Agent} prompt failed: {Failure}", _command.Executable, failed.Failure);
                return failed;
            }

            return AcpDelivery.Delivered(WireName(res!.StopReason), Agent);
        }

        public async Task CancelAsync(CancellationToken ct = default)
        {
            if (_disposed == 1 || SessionId.Length == 0) return;
            try
            {
                await _client.CancelSessionAsync(new SessionCancelParams { SessionId = SessionId }, ct).WaitAsync(_options.SessionTimeout, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
                _logger.LogInformation(ex, "ACP agent {Agent}: session/cancel was not sent", _command.Executable);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            _client.PermissionRequestReceived -= OnPermissionRequest;
            _client.SessionUpdateReceived -= OnSessionUpdate;
            _client.ErrorOccurred -= OnClientError;
            _guard.MessageReceived -= OnRawFrame;
            await _lifetime.CancelAsync().ConfigureAwait(false);
            _lifetime.Dispose();
            try
            {
                await _client.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or ObjectDisposedException)
            {
                _logger.LogDebug(ex, "ACP agent {Agent}: disconnect did not finish", _command.Executable);
            }

            _client.Dispose();
            _transport.Dispose();
        }

        /// <summary>
        /// Runs one ACP request against its timeout, the agent's exit and a malformed frame, whichever comes first. An agent
        /// may drop a frame without answering (CB-1206), so no step ever waits without a limit.
        /// </summary>
        private async Task<(T? Value, AcpDelivery? Failure)> StepAsync<T>(
            Func<CancellationToken, Task<T>> step, TimeSpan timeout, AcpFailure onError, string name, CancellationToken ct)
            where T : class
        {
            using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<T> task;
            try
            {
                task = step(stepCts.Token);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException)
            {
                return (null, AcpDelivery.Failed(onError, $"{name} failed: {ex.Message}", Agent));
            }

            var limit = Task.Delay(timeout, stepCts.Token);
            var first = await Task.WhenAny(task, limit, _guard.Malformed, _transport.Exited).ConfigureAwait(false);
            try
            {
                if (first == task)
                {
                    try
                    {
                        return (await task.ConfigureAwait(false), null);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return (null, AcpDelivery.Failed(AcpFailure.Cancelled, $"{name} cancelled", Agent));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return (null, AcpDelivery.Failed(onError, $"{name} failed: {ex.Message}", Agent));
                    }
                }

                if (first == _guard.Malformed) return (null, AcpDelivery.Failed(AcpFailure.Malformed, $"{name}: the agent sent a frame that is not JSON", Agent));
                if (first == _transport.Exited) return (null, AcpDelivery.Failed(AcpFailure.Eof, $"{name}: the agent exited", Agent));
                return ct.IsCancellationRequested
                    ? (null, AcpDelivery.Failed(AcpFailure.Cancelled, $"{name} cancelled", Agent))
                    : (null, AcpDelivery.Failed(AcpFailure.Timeout, $"{name}: no answer within {timeout.TotalSeconds:0} s", Agent));
            }
            finally
            {
                await stepCts.CancelAsync().ConfigureAwait(false);
                _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// Passes the agent's frames to the ACP client only when they are JSON; the first one that is not completes
    /// <see cref="Malformed"/>, so the running step fails at once instead of waiting for its timeout.
    /// </summary>
    private sealed class FrameGuard : IAcpTransport
    {
        private readonly IAcpTransport _inner;
        private readonly TaskCompletionSource _malformed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FrameGuard(IAcpTransport inner)
        {
            _inner = inner;
            _inner.MessageReceived += (_, e) =>
            {
                if (Inspect(e.Message)) MessageReceived?.Invoke(this, e);
                else _malformed.TrySetResult();
            };
            _inner.ErrorOccurred += (_, e) => ErrorOccurred?.Invoke(this, e);
        }

        public event EventHandler<AcpTransportMessageReceivedEventArgs>? MessageReceived;

        public event EventHandler<AcpTransportErrorEventArgs>? ErrorOccurred;

        public Task Malformed => _malformed.Task;

        /// <summary>The protocol version the agent's initialize answer offered, once seen.</summary>
        public int? OfferedProtocol { get; private set; }

        public bool IsConnected => _inner.IsConnected;

        public Task<bool> ConnectAsync(CancellationToken ct = default) => _inner.ConnectAsync(ct);

        public Task<bool> DisconnectAsync() => _inner.DisconnectAsync();

        // The session disposes the real transport; the ACP client disposing this wrapper must not do it twice.
        public void Dispose()
        {
        }

        public Task<bool> SendMessageAsync(string message, CancellationToken ct = default) => _inner.SendMessageAsync(message, ct);

        public Task<bool> SendMessageAsync(string message, AcpTransportSendOptions options, CancellationToken ct = default) =>
            _inner.SendMessageAsync(message, options, ct);

        private bool Inspect(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                if (OfferedProtocol is null
                    && doc.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                    && result.TryGetProperty("protocolVersion", out var v) && v.TryGetInt32(out var version))
                {
                    OfferedProtocol = version;
                }

                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
