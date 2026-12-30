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
    public Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default, IReadOnlyList<AcpMcpServer>? mcpServers = null,
        Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null, string? resumeSessionId = null) =>
        OpenAsync(agent, folder, mcpServers, permissions, mode, resumeSessionId, onlyThat: false, ct);

    /// <summary>CB-1945: only the conversation <paramref name="sessionId"/>, or a failure.</summary>
    public Task<AcpOpenResult> ReopenAsync(AcpAgentCommand agent, string folder, string sessionId, CancellationToken ct = default, IReadOnlyList<AcpMcpServer>? mcpServers = null,
        Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return OpenAsync(agent, folder, mcpServers, permissions, mode, sessionId, onlyThat: true, ct);
    }

    private async Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, IReadOnlyList<AcpMcpServer>? mcpServers,
        Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions, string? mode, string? resumeSessionId, bool onlyThat, CancellationToken ct)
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
        var opened = await session.OpenAsync(folder, mcpServers ?? [], mode, resumeSessionId, onlyThat, ct).ConfigureAwait(false);
        if (opened is not null)
        {
            var gone = await session.EndAsync(TimeSpan.Zero).ConfigureAwait(false); // CB-1970: gone before the next try starts one
            logger.LogInformation("ACP agent {Agent} session not opened: {Failure}", agent.Executable, opened.Failure);
            return new AcpOpenResult(null, opened) { Left = gone ? null : session };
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
            _guard = new FrameGuard(transport, options.NoiseLinesTolerated, logger, command.Executable) { SessionMeta = command.SessionMeta };
            _ended = WatchEndAsync();
            _client = new AcpClient(_guard, null, null, null);
            _client.PermissionRequestReceived += OnPermissionRequest;
            _client.SessionUpdateReceived += OnSessionUpdate;
            _client.SessionUpdateReceived += OnTurnUpdate;
            _client.ErrorOccurred += OnClientError;
            _guard.MessageReceived += OnRawFrame;
        }

        public event Action<AcpSessionEvent>? TurnEvent;

        /// <summary>
        /// CB-2293, CB-2645: this app reports its context in usage_update, so the total in a prompt response is never taken for
        /// it. Kept for the whole session: a turn that was cancelled, failed or only compacted changes nothing about the app.
        /// </summary>
        private bool _reportsContext;

        /// <summary>CB-2645: the last usage_update named a context, so a 0 after it means the app compacted the conversation.</summary>
        private bool _hasContext;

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
        private void OnTurnUpdate(object? sender, SessionUpdateEventArgs e)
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

                    // CB-2645: after a compaction Claude Code's adapter reports 0 until the next model call. A 0 before any
                    // context (Goose, when a session opens) says nothing yet.
                    var compacted = u.Used == 0 && _hasContext;
                    _reportsContext = true;
                    _hasContext = u.Used > 0;
                    Emit(new AcpUsageEvent(
                        ContextTokens: u.Used > 0 || compacted ? (long)u.Used : null,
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
                // CB-2293: the prompt response's total is the sum of the turn, not the context. Where the app reports the
                // context in usage_update, that stays the context; otherwise (Goose without usage_update) it is the total.
                var context = _reportsContext ? null : total;
                if (input is not null || output is not null || context is not null)
                {
                    Emit(new AcpUsageEvent(InputTokens: input, OutputTokens: output, ContextTokens: context));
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

        public event Action<AcpSessionUpdateEvent>? UpdateReceived;

        /// <inheritdoc />
        public IReadOnlyList<AcpCommand>? Commands { get; private set; }

        private readonly TaskCompletionSource _disposedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task<string> _ended;

        public Task<string> Ended => _ended;

        public bool IsAlive => !_ended.IsCompleted;

        private async Task<string> WatchEndAsync()
        {
            var first = await Task.WhenAny(_transport.Exited, _guard.Malformed, _disposedSignal.Task).ConfigureAwait(false);
            // Disposing kills the agent too, so its exit is ours: a session we closed reads as closed, not as a lost agent.
            if (first == _guard.Malformed) return "the agent sent a frame that is not JSON-RPC";
            return first == _disposedSignal.Task || Volatile.Read(ref _disposed) == 1 ? "the session was closed" : "the agent exited";
        }

        private void OnPermissionRequest(object? sender, PermissionRequestEventArgs e) => _ = AnswerPermissionAsync(e);

        /// <summary>CB-1713: normalizes SalmonEgg's v1 updates into the console's small event shape (never logs prompt or output).</summary>
        private void OnSessionUpdate(object? sender, SessionUpdateEventArgs e)
        {
            // CB-1717: a model config option that changes (the agent's own switch, or ours) refreshes the model choice.
            if (e.Update is ConfigOptionUpdate changed && ModelsFromConfig(e.View is { HasConfigOptions: true } ? e.View.ConfigOptions : changed.ConfigOptions) is { } fromConfig)
            {
                Models = fromConfig;
            }

            // CB-1941: the reasoning-effort option follows the same update.
            if (e.Update is ConfigOptionUpdate effortChange)
            {
                Effort = EffortFromConfig(e.View is { HasConfigOptions: true } ? e.View.ConfigOptions : effortChange.ConfigOptions) ?? Effort;
            }

            // CB-1937: the agent reports its current mode changed (its own action or our session/set_mode): follow it.
            if (e.Update is CurrentModeUpdate modeChange)
            {
                Modes = Modes is { } modes ? modes with { Current = modeChange.ModeId } : new AcpModes(modeChange.ModeId, []);
            }

            // CB-1938: kept as well, because many agents send their commands right after session/new, before anybody listens.
            var newCommands = false;
            if (e.Update is AvailableCommandsUpdate offered)
            {
                var commands = AcpCommands.Shown((offered.AvailableCommands ?? []).Select(c => new AcpCommand(c.Name, c.Description, c.Input?.Hint)));
                newCommands = Commands is not { } before || !before.SequenceEqual(commands); // agents repeat the same list
                Commands = commands;
            }

            if (UpdateReceived is not { } sink) return;
            AcpSessionUpdateEvent? mapped = e.Update switch
            {
                AgentMessageUpdate m when TextOf(m.Content) is { } text => new("assistant_message_chunk", new { messageId = m.MessageId, text }),
                AgentThoughtUpdate t when TextOf(t.Content) is { } text => new("thought_chunk", new { messageId = t.MessageId, text }),
                ToolCallUpdate u => new("tool_call", ToolData(e.View?.ToolCall, u.ToolCallId, u.Name, u.Title, u.Kind?.Value, u.Status?.Value, u.Content, u.Locations, u.RawInput, u.RawOutput)),
                ToolCallStatusUpdate t => new("tool_call", ToolData(t, t.ToolCallId, t.Name, t.Title, t.Kind?.Value, t.Status?.Value, t.Content, t.Locations, t.RawInput, t.RawOutput)),
                PlanUpdate p => new("plan", new
                {
                    entries = (e.View is { HasPlanEntries: true } ? e.View.PlanEntries.ToList() : p.Entries ?? [])
                        .Select(x => new { content = x.Content, status = x.Status.Value, priority = x.Priority.Value }).ToList(),
                }),
                ConfigOptionUpdate c => new("config_options", new
                {
                    options = MapOptions(e.View is { HasConfigOptions: true } ? e.View.ConfigOptions : c.ConfigOptions ?? []),
                }),
                CurrentModeUpdate => new("modes", new
                {
                    current = Modes?.Current,
                    available = Modes?.Available.Select(m => new { id = m.Id, name = m.Name, description = m.Description }).ToList() ?? [],
                }),
                UsageUpdate u => UsageEvent(u),
                AvailableCommandsUpdate when newCommands => new("commands", AcpCommands.Data(Commands)),
                SessionInfoUpdate { Title: { } title } when !string.IsNullOrWhiteSpace(title) => new("session_info", new { title = title.Trim() }),
                _ => null,
            };
            if (mapped is not null) sink(mapped);
        }

        private (ulong Used, ulong Size, double Amount, string? Currency)? _lastUsage;

        /// <summary>
        /// CB-2223: <c>usage</c> with used, size (the context window) and cost. SalmonEgg reads a field the agent left out as 0
        /// or "", so those are omitted, never sent as a zero. Null when nothing is reported, or nothing changed since the last
        /// one: agents repeat it often, and the board keeps a limited number of events per session.
        /// </summary>
        private AcpSessionUpdateEvent? UsageEvent(UsageUpdate u)
        {
            var hasCost = u.Cost is { Amount: > 0 } && !string.IsNullOrWhiteSpace(u.Cost.Currency);
            var usage = (u.Used, u.Size, Amount: hasCost ? u.Cost!.Amount : 0, Currency: hasCost ? u.Cost!.Currency.Trim() : null);
            if (_lastUsage == usage) return null;
            _lastUsage = usage;

            var data = new Dictionary<string, object>();
            if (usage.Used > 0) data["used"] = usage.Used;
            if (usage.Size > 0) data["size"] = usage.Size;
            if (usage.Currency is not null) data["cost"] = new { amount = usage.Amount, currency = usage.Currency };
            return data.Count > 0 ? new("usage", data) : null;
        }

        private static string? TextOf(ContentBlock? block) => block is TextContentBlock t ? t.Text : null;

        private static List<object> MapOptions(IEnumerable<ConfigOption> options) =>
            [.. options.Select(o => (object)new
            {
                id = o.Id, name = o.Name, description = o.Description, category = o.Category, type = o.Type,
                currentValue = o.CurrentValue,
                options = o.Options?.Select(v => new { value = v.Value, name = v.Name, description = v.Description }).ToList() ?? [],
            })];

        private static object ToolData(ToolCallStatusUpdate? complete, string? id, string? name, string? title, string? kind, string? status,
            List<SalmonEgg.Acp.Tool.ToolCallContent>? content, List<SalmonEgg.Acp.Tool.ToolCallLocation>? locations,
            JsonElement? rawInput, JsonElement? rawOutput) =>
            new
            {
                toolCallId = complete?.ToolCallId ?? id,
                name = complete?.Name ?? name,
                title = complete?.Title ?? title,
                kind = complete?.Kind?.Value ?? kind,
                status = complete?.Status?.Value ?? status,
                content = (complete?.Content ?? content)?.Select(MapContent).ToList() ?? [],
                locations = (complete?.Locations ?? locations)?.Select(l => new { path = l.Path, line = l.Line }).ToList() ?? [],
                rawInput = complete?.RawInput ?? rawInput,
                rawOutput = complete?.RawOutput ?? rawOutput,
            };

        private static object MapContent(SalmonEgg.Acp.Tool.ToolCallContent content) => content switch
        {
            SalmonEgg.Acp.Tool.ContentToolCallContent c when c.Content is TextContentBlock t => new { type = "content", text = t.Text },
            SalmonEgg.Acp.Tool.ContentToolCallContent c => new { type = "content", contentType = c.Content?.Type },
            SalmonEgg.Acp.Tool.DiffToolCallContent d => new { type = "diff", path = d.Path, oldText = d.OldText, newText = d.NewText },
            SalmonEgg.Acp.Tool.TerminalToolCallContent t => new { type = "terminal", terminalId = t.TerminalId },
            _ => new { type = content.GetType().Name },
        };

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
        public IReadOnlyList<string> AuthMethods { get; private set; } = [];

        public bool Resumed { get; private set; }

        public bool CanReopen { get; private set; }

        /// <summary>
        /// initialize (v1), session/load of <paramref name="resumeSessionId"/> when the agent can load sessions (else, or when
        /// the load fails, session/new), then the requested session mode; null when all passed, else the failure.
        /// CB-1945: with <paramref name="onlyThat"/> a conversation that can't be loaded is a failure, and no new one is opened.
        /// </summary>
        public async Task<AcpDelivery?> OpenAsync(string folder, IReadOnlyList<AcpMcpServer> mcpServers, string? mode, string? resumeSessionId, bool onlyThat, CancellationToken ct)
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
            AuthMethods = init.AuthMethods is { } methods ? [.. methods.Select(m => m.Id).Where(id => !string.IsNullOrWhiteSpace(id))] : [];
            if (init.ProtocolVersion != 1)
            {
                return AcpDelivery.Failed(AcpFailure.ProtocolVersion, $"the agent speaks ACP protocol {init.ProtocolVersion}, not 1", Agent);
            }

            TakesImages = init.AgentCapabilities?.SupportsImage == true;
            TakesFiles = init.AgentCapabilities?.SupportsEmbeddedContext == true;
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
            CanReopen = init.AgentCapabilities?.SupportsSessionLoading == true;
            if (onlyThat && !CanReopen) return AcpDelivery.Failed(AcpFailure.NotResumed, "this agent can't open an earlier conversation again", Agent);
            if (!string.IsNullOrWhiteSpace(resumeSessionId) && CanReopen)
            {
                var (loaded, loadFailed) = await StepAsync(
                    t => _client.LoadSessionAsync(new SessionLoadParams { SessionId = resumeSessionId, Cwd = folder, McpServers = servers }, t),
                    _options.LoadTimeout, AcpFailure.Handshake, "session/load", ct).ConfigureAwait(false);
                if (loadFailed is null)
                {
                    SessionId = resumeSessionId;
                    Resumed = true;
                    Modes = ModesFromState(loaded?.Modes);
                }
                else if (onlyThat)
                {
                    // A slow or dying agent may do it at the next try; its own "no" stands.
                    return loadFailed.Failure is AcpFailure.Handshake ? loadFailed with { Failure = AcpFailure.NotResumed } : loadFailed;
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
                Models = ModelsFromConfig(session.ConfigOptions) ?? ModelsFromBlock(_guard.SessionModels);
                Effort = EffortFromConfig(session.ConfigOptions);
                Modes = ModesFromState(session.Modes);
            }
            else
            {
                Models = ModelsFromBlock(_guard.SessionModels);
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

        public AcpModels? Models { get; private set; }

        /// <summary>CB-1941: the reasoning-effort (thought level) option the agent offers; null when it offers none.</summary>
        public AcpEffort? Effort { get; private set; }

        /// <summary>CB-1941: a config option of category "thought_level" as the session's effort choice; null when absent.</summary>
        internal static AcpEffort? EffortFromConfig(IEnumerable<ConfigOption>? options)
        {
            var effort = options?.FirstOrDefault(o => string.Equals(o.Category?.ToString(), "thought_level", StringComparison.OrdinalIgnoreCase));
            if (effort is null || string.IsNullOrWhiteSpace(effort.Id)) return null;
            var available = effort.Options?
                .Where(v => !string.IsNullOrWhiteSpace(v.Value?.ToString()))
                .Select(v => new AcpModelChoice(v.Value!.ToString()!, string.IsNullOrWhiteSpace(v.Name) ? v.Value!.ToString()! : v.Name!, string.IsNullOrWhiteSpace(v.Description) ? null : v.Description))
                .ToList() ?? [];
            return new AcpEffort(effort.Id, effort.CurrentValue?.ToString(), available);
        }

        /// <summary>CB-1937: the session's mode state (session/new's modes, then every current_mode_update); null when none.</summary>
        public AcpModes? Modes { get; private set; }

        /// <summary>CB-1937: the session/new or session/load "modes" state as the session's mode choice; null when absent.</summary>
        internal static AcpModes? ModesFromState(SessionModesState? state)
        {
            if (state is null) return null;
            var available = state.AvailableModes?
                .Where(m => !string.IsNullOrWhiteSpace(m.Id))
                .Select(m => new AcpModeChoice(m.Id!, string.IsNullOrWhiteSpace(m.Name) ? m.Id! : m.Name!, m.Description))
                .ToList() ?? [];
            if (available.Count == 0 && string.IsNullOrWhiteSpace(state.CurrentModeId)) return null;
            return new AcpModes(string.IsNullOrWhiteSpace(state.CurrentModeId) ? null : state.CurrentModeId, available);
        }

        /// <summary>
        /// CB-1717: a config option of category "model" (ACP's session config options) as the session's model choice; null
        /// when the agent sends none.
        /// </summary>
        internal static AcpModels? ModelsFromConfig(IEnumerable<ConfigOption>? options)
        {
            var model = options?.FirstOrDefault(o => string.Equals(o.Category?.ToString(), "model", StringComparison.OrdinalIgnoreCase));
            if (model is null || string.IsNullOrWhiteSpace(model.Id)) return null;
            var available = model.Options?
                .Where(v => !string.IsNullOrWhiteSpace(v.Value?.ToString()))
                .Select(v => new AcpModelChoice(v.Value!.ToString()!, string.IsNullOrWhiteSpace(v.Name) ? v.Value!.ToString()! : v.Name!, string.IsNullOrWhiteSpace(v.Description) ? null : v.Description))
                .ToList() ?? [];
            return new AcpModels(model.CurrentValue?.ToString(), available, "config", model.Id);
        }

        /// <summary>
        /// CB-1717: the session/new answer's <c>models</c> block (<c>currentModelId</c>, <c>availableModels[{modelId, name}]</c>),
        /// switched with session/set_model; null when the agent sent none.
        /// </summary>
        internal static AcpModels? ModelsFromBlock(JsonElement? block)
        {
            if (block is not { ValueKind: JsonValueKind.Object } m) return null;
            var current = m.TryGetProperty("currentModelId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            var available = new List<AcpModelChoice>();
            if (m.TryGetProperty("availableModels", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in list.EnumerateArray())
                {
                    if (x.ValueKind != JsonValueKind.Object || !x.TryGetProperty("modelId", out var id) || id.ValueKind != JsonValueKind.String) continue;
                    var modelId = id.GetString();
                    if (string.IsNullOrWhiteSpace(modelId)) continue;
                    var name = x.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()) ? n.GetString()! : modelId;
                    var description = x.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(d.GetString()) ? d.GetString() : null;
                    available.Add(new AcpModelChoice(modelId, name, description));
                }
            }

            return available.Count == 0 && current is null ? null : new AcpModels(current, available, "set_model");
        }

        public async Task<AcpModelSwitch> SetModelAsync(string modelId, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed == 1, this);
            if (Models is not { } models) return AcpModelSwitch.Refused("this agent offers no model choice over ACP");
            if (string.IsNullOrWhiteSpace(modelId) || !models.Available.Any(m => string.Equals(m.Id, modelId, StringComparison.Ordinal)))
                return AcpModelSwitch.Refused("the agent does not offer that model");

            if (models.Via == "config")
            {
                var (res, failed) = await StepAsync(
                    t => _client.SetSessionConfigOptionAsync(new SessionSetConfigOptionParams { SessionId = SessionId, ConfigId = models.ConfigId!, Value = modelId }, t),
                    _options.SessionTimeout, AcpFailure.Refused, "session/set_config_option", ct).ConfigureAwait(false);
                if (failed is not null) return AcpModelSwitch.Refused(failed.Detail ?? "the agent refused the model switch");
                // The model shown is the one the agent reports back, never the one asked for.
                Models = ModelsFromConfig(res!.ConfigOptions) ?? models;
                return AcpModelSwitch.Switched(Models.Current);
            }

            var (_, refused) = await StepAsync(
                t => _guard.RequestAsync("session/set_model", new { sessionId = SessionId, modelId }, t),
                _options.SessionTimeout, AcpFailure.Refused, "session/set_model", ct).ConfigureAwait(false);
            if (refused is not null) return AcpModelSwitch.Refused(refused.Detail ?? "the agent refused the model switch");
            // set_model answers with an empty result: success means the agent now runs that model.
            Models = models with { Current = modelId };
            return AcpModelSwitch.Switched(modelId);
        }

        /// <summary>CB-1941: switches the reasoning-effort option with session/set_config_option; the reply's options are what the page shows.</summary>
        public async Task<AcpModelSwitch> SetEffortAsync(string value, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed == 1, this);
            if (Effort is not { } effort) return AcpModelSwitch.Refused("this agent offers no reasoning-effort option over ACP");
            if (string.IsNullOrWhiteSpace(value) || !effort.Available.Any(v => string.Equals(v.Id, value, StringComparison.Ordinal)))
                return AcpModelSwitch.Refused("the agent does not offer that reasoning effort");

            var (res, failed) = await StepAsync(
                t => _client.SetSessionConfigOptionAsync(new SessionSetConfigOptionParams { SessionId = SessionId, ConfigId = effort.ConfigId, Value = value }, t),
                _options.SessionTimeout, AcpFailure.Refused, "session/set_config_option", ct).ConfigureAwait(false);
            if (failed is not null) return AcpModelSwitch.Refused(failed.Detail ?? "the agent refused the reasoning-effort switch");
            // What the agent reports back is the effort it runs, never the value asked for.
            Models = ModelsFromConfig(res!.ConfigOptions) ?? Models;
            var reported = EffortFromConfig(res!.ConfigOptions) ?? effort with { Current = value };
            Effort = reported;
            return AcpModelSwitch.Switched(reported.Current);
        }

        public async Task<AcpModeSwitch> SetModeAsync(string modeId, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed == 1, this);
            if (Modes is not { } modes) return AcpModeSwitch.Refused("this agent offers no session modes over ACP");
            if (string.IsNullOrWhiteSpace(modeId)
                || (modes.Available.Count > 0 && !modes.Available.Any(m => string.Equals(m.Id, modeId, StringComparison.Ordinal))))
            {
                return AcpModeSwitch.Refused("the agent does not offer that mode");
            }

            var (_, refused) = await StepAsync(
                t => _client.SetSessionModeAsync(new SessionSetModeParams(SessionId, modeId), t),
                _options.SessionTimeout, AcpFailure.Refused, "session/set_mode", ct).ConfigureAwait(false);
            if (refused is not null) return AcpModeSwitch.Refused(refused.Detail ?? "the agent refused the mode switch");
            Modes = modes with { Current = modeId };
            return AcpModeSwitch.Switched(modeId);
        }

        public bool TakesImages { get; private set; }

        public bool TakesFiles { get; private set; }

        /// <summary>CB-1758: pictures as image blocks, texts and other files as embedded resources, each with its place on this computer.</summary>
        private static async Task<ContentBlock> BlockAsync(AgentConsole.LocalPromptFile file, CancellationToken ct)
        {
            var uri = new Uri(file.Path).AbsoluteUri;
            var data = await File.ReadAllBytesAsync(file.Path, ct).ConfigureAwait(false);
            if (file.IsImage) return new ImageContentBlock(Convert.ToBase64String(data), file.Type, uri);
            if (!data.Contains((byte)0))
            {
                try
                {
                    var text = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(data);
                    return new ResourceContentBlock(EmbeddedResource.CreateText(uri, text, "text/plain"));
                }
                catch (System.Text.DecoderFallbackException)
                {
                    // Not UTF-8: as it is.
                }
            }

            return new ResourceContentBlock(EmbeddedResource.CreateBinary(uri, Convert.ToBase64String(data), file.Type));
        }

        public Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null) => PromptAsync(text, [], ct, timeout);

        public async Task<AcpDelivery> PromptAsync(string text, IReadOnlyList<AgentConsole.LocalPromptFile> files, CancellationToken ct = default, TimeSpan? timeout = null)
        {
            ArgumentNullException.ThrowIfNull(files);
            ObjectDisposedException.ThrowIf(_disposed == 1, this);
            if (_ended.IsCompleted)
            {
                // The agent is gone (or broke the protocol): say so, instead of a send failure naming no cause.
                var why = await _ended.ConfigureAwait(false);
                return AcpDelivery.Failed(_guard.Malformed.IsCompleted ? AcpFailure.Malformed : AcpFailure.Eof, $"session/prompt: {why}", Agent);
            }

            List<ContentBlock> blocks = [new TextContentBlock { Text = text }];
            if (files.Any(f => f.IsImage ? !TakesImages : !TakesFiles))
                return AcpDelivery.Failed(AcpFailure.Refused, "the agent's app doesn't take these files in a prompt", Agent);
            foreach (var file in files) blocks.Add(await BlockAsync(file, ct).ConfigureAwait(false));
            var (res, failed) = await StepAsync(
                t => _client.SendPromptAsync(new SessionPromptParams
                {
                    SessionId = SessionId,
                    Prompt = blocks,
                }, t),
                timeout ?? _options.PromptTimeout, AcpFailure.Refused, "session/prompt", ct).ConfigureAwait(false);
            if (failed is not null)
            {
                // The failure kind only: never the prompt text or what the agent said.
                _logger.LogInformation("ACP agent {Agent} prompt failed: {Failure}", _command.Executable, failed.Failure);
                if (failed.Failure is AcpFailure.Timeout or AcpFailure.Cancelled && IsAlive)
                {
                    // The agent may still be working on a turn nobody waits for: stop it, so the next prompt on this
                    // session does not run into it (session/cancel is a notification; it never blocks the caller long).
                    await CancelAsync(CancellationToken.None).ConfigureAwait(false);
                }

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

        public async ValueTask DisposeAsync() => await CloseAsync(null).ConfigureAwait(false);

        public Task<bool> EndAsync(TimeSpan grace) => CloseAsync(grace);

        public TreeUse? Memory() => _transport.Memory();

        /// <param name="grace">Null: the agent is killed at once and nobody asks whether all of it is gone.</param>
        private async Task<bool> CloseAsync(TimeSpan? grace)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return grace is not { } again || await _transport.EndAsync(again).ConfigureAwait(false);
            _disposedSignal.TrySetResult();
            _client.PermissionRequestReceived -= OnPermissionRequest;
            _client.SessionUpdateReceived -= OnSessionUpdate;
            _client.SessionUpdateReceived -= OnTurnUpdate;
            _client.ErrorOccurred -= OnClientError;
            _guard.MessageReceived -= OnRawFrame;
            await _lifetime.CancelAsync().ConfigureAwait(false);
            _lifetime.Dispose();
            var gone = grace is not { } wait || await _transport.EndAsync(wait).ConfigureAwait(false);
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
            return gone;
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
        private readonly int _noiseTolerated;
        private readonly ILogger _logger;
        private readonly string _agent;
        private int _noise;

        public FrameGuard(IAcpTransport inner, int noiseTolerated, ILogger logger, string agent)
        {
            _inner = inner;
            _noiseTolerated = noiseTolerated;
            _logger = logger;
            _agent = agent;
            _inner.MessageReceived += (_, e) =>
            {
                switch (Inspect(e.Message))
                {
                    case Frame.Pass: MessageReceived?.Invoke(this, e); break;
                    case Frame.Own: break;
                    case Frame.Noise:
                        var n = Interlocked.Increment(ref _noise);
                        if (n == 1) _logger.LogInformation("ACP agent {Agent} wrote a line that is not JSON-RPC to stdout; skipped", _agent);
                        if (n > _noiseTolerated) _malformed.TrySetResult();
                        break;
                    default: _malformed.TrySetResult(); break;
                }
            };
            _inner.ErrorOccurred += (_, e) => ErrorOccurred?.Invoke(this, e);
        }

        public event EventHandler<AcpTransportMessageReceivedEventArgs>? MessageReceived;

        public event EventHandler<AcpTransportErrorEventArgs>? ErrorOccurred;

        public Task Malformed => _malformed.Task;

        /// <summary>The protocol version the agent's initialize answer offered, once seen.</summary>
        public int? OfferedProtocol { get; private set; }

        /// <summary>CB-1717: the <c>models</c> block of the session/new answer (the library does not read it), once seen.</summary>
        public JsonElement? SessionModels { get; private set; }

        private enum Frame
        {
            Pass,
            Own,
            Noise,
            Malformed,
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _own = new(StringComparer.Ordinal);

        /// <summary>
        /// CB-1717: sends a JSON-RPC request the library has no method for (session/set_model) under an id of its own; the
        /// answer completes the task and never reaches the library. An error answer fails it with the agent's message.
        /// </summary>
        public async Task<object> RequestAsync(string method, object parameters, CancellationToken ct)
        {
            var id = "cb-" + Guid.NewGuid().ToString("N");
            var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _own[id] = answer;
            try
            {
                var frame = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
                if (!await _inner.SendMessageAsync(frame, ct).ConfigureAwait(false)) throw new IOException($"{method} was not sent");
                return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _own.TryRemove(id, out _);
            }
        }

        public bool IsConnected => _inner.IsConnected;

        public Task<bool> ConnectAsync(CancellationToken ct = default) => _inner.ConnectAsync(ct);

        public Task<bool> DisconnectAsync() => _inner.DisconnectAsync();

        // The session disposes the real transport; the ACP client disposing this wrapper must not do it twice.
        public void Dispose()
        {
        }

        public Task<bool> SendMessageAsync(string message, CancellationToken ct = default) => _inner.SendMessageAsync(WithMeta(message), ct);

        public Task<bool> SendMessageAsync(string message, AcpTransportSendOptions options, CancellationToken ct = default) =>
            _inner.SendMessageAsync(WithMeta(message), options, ct);

        /// <summary>CB-3616: added to session/new and session/load on their way out; the library has no field for it.</summary>
        public System.Text.Json.Nodes.JsonObject? SessionMeta { get; init; }

        private string WithMeta(string message)
        {
            if (SessionMeta is null || !message.Contains("\"session/", StringComparison.Ordinal)) return message;
            if (System.Text.Json.Nodes.JsonNode.Parse(message) is not System.Text.Json.Nodes.JsonObject frame
                || frame["method"]?.GetValue<string>() is not ("session/new" or "session/load")
                || frame["params"] is not System.Text.Json.Nodes.JsonObject parameters)
            {
                return message;
            }

            var meta = parameters["_meta"] as System.Text.Json.Nodes.JsonObject ?? [];
            foreach (var (name, value) in SessionMeta) meta[name] = value?.DeepClone();
            parameters["_meta"] = meta.DeepClone();
            return frame.ToJsonString();
        }

        private Frame Inspect(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return Frame.Malformed;
            // A frame is a JSON object: a line that does not even start like one is the agent's (or its runtime's) stray
            // output, such as a warning or banner, not a broken frame. It is skipped (and counted), not fatal.
            if (raw.TrimStart()[0] != '{') return Frame.Noise;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return Frame.Malformed;
                if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { } key
                    && key.StartsWith("cb-", StringComparison.Ordinal) && !root.TryGetProperty("method", out _))
                {
                    if (_own.TryGetValue(key, out var answer))
                    {
                        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                        {
                            var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                            answer.TrySetException(new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "the agent refused the request" : message));
                        }
                        else
                        {
                            answer.TrySetResult(root.TryGetProperty("result", out var ok) ? ok.Clone() : default);
                        }
                    }

                    return Frame.Own;
                }

                if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
                {
                    if (OfferedProtocol is null && result.TryGetProperty("protocolVersion", out var v) && v.TryGetInt32(out var version))
                    {
                        OfferedProtocol = version;
                    }

                    if (SessionModels is null && result.TryGetProperty("sessionId", out _) && result.TryGetProperty("models", out var models)
                        && models.ValueKind == JsonValueKind.Object)
                    {
                        SessionModels = models.Clone();
                    }
                }

                return Frame.Pass;
            }
            catch (JsonException)
            {
                return Frame.Malformed;
            }
        }
    }
}
