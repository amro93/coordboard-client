using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Microsoft.Extensions.Primitives;

namespace Coordboard.Client.Proxy;

/// <summary>
/// The MCP proxy (<c>POST /mcp</c>). It checks the agent's local token, appends the agent JWT,
/// forwards non-<c>tools/call</c> bodies byte-for-byte to <c>&lt;server&gt;/mcp?project=KEY</c>, and
/// for <c>tools/call</c> injects W3C <c>_meta.traceparent</c> (re-serializing the JSON body) and
/// checks loop rules before streaming the server's response back unchanged.
/// </summary>
public sealed class McpProxy(
    HttpClient http,
    ConfigStore config,
    LocalTokenRegistry localTokens,
    ITokenProvider tokens,
    LoopDetector loops,
    ActivityLog log,
    Agents.MergePreflight? preflight = null,
    Agents.AgentHost? host = null,
    Security.ICredentialVault? credentials = null,
    McpSessionStore? sessions = null,
    TimeProvider? clock = null,
    Hosting.ClientMetrics? metrics = null,
    Agents.HandoverPreflight? handover = null,
    Agents.ReadingCommands? reading = null,
    AgentHttpAddress? address = null,
    Agents.HandoverTestChanges? testChanges = null)
{
    public const string AgentHeader = "X-Coordboard-Agent";

    // CB-1965: the agent's token and the one 401 rule (renew it, send the same bytes once more) are the connection's.
    private readonly HttpMessageInvoker _authed = new(new AuthHandler(tokens) { InnerHandler = new HttpClientSender(http) }, disposeHandler: true);
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>CB-1094: the board marks an answer it may replay to a retry (a write deduped by its key) with this header.</summary>
    public const string ReplayableHeader = "Mcp-Replayable";

    /// <summary>CB-1094: whether a completed answer may be kept for a retry: only when the board said so.</summary>
    internal static bool IsReplayable(CachedMcpResponse response) =>
        response.Headers.Any(h => string.Equals(h.Name, ReplayableHeader, StringComparison.OrdinalIgnoreCase) && h.Values.Contains("1"));
    public const int MaxBodyBytes = 16 * 1024 * 1024;

    /// <summary>CB-404: SSE heartbeat comment interval on <c>GET /agents/{handle}/mcp</c>.</summary>
    public TimeSpan SseHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// CB-85: waits before retrying an upstream call while the API restarts. Their sum is about 30 s. A non-tools call
    /// retries on 502/503/504; a tools/call only when it was never sent, carries a key, or a 503 carries Retry-After.
    /// </summary>
    public TimeSpan[] RetryDelays { get; set; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)];

    private static readonly string[] ForwardedRequestHeaders = ["Accept", "Mcp-Session-Id", "Mcp-Protocol-Version", "Last-Event-ID"];

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
    };

    /// <summary>Fired with (binding, tool name) for every observed tools/call (presence + live log).</summary>
    public event Action<AgentBinding, string>? ToolCalled;

    public async Task HandleAsync(HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        var token = ReadLocalToken(ctx.Request);
        // CB-81: a token issued before a client restart is put back on its first use, even before the agent list has
        // synced; otherwise the still-running wrapper would be refused and have to attach again.
        if (!localTokens.TryResolve(token, out var binding)
            && (host is null || !host.TryRestoreSavedToken(token, out binding)))
        {
            // CB-3489: a console that was cut off gets the reason, as its page does.
            await WriteProblem(ctx, StatusCodes.Status401Unauthorized, host?.Console?.BoardLostReason(token) is { } lost
                ? $"This agent has lost the board: {lost}. Only a new console session can give it back."
                : "Unknown or missing agent token. Start the agent through coordboard-client (COORDBOARD_AGENT_TOKEN).");
            return;
        }

        var project = ctx.Request.Query["project"].ToString();
        if (string.IsNullOrEmpty(project))
        {
            project = binding.Project;
        }
        else if (!string.Equals(project, binding.Project, StringComparison.Ordinal))
        {
            await WriteProblem(ctx, StatusCodes.Status403Forbidden, $"This agent token is for project {binding.Project}, not {project}.");
            return;
        }

        if (ctx.Request.ContentLength > MaxBodyBytes)
        {
            await WriteProblem(ctx, StatusCodes.Status413PayloadTooLarge, "MCP request too large.");
            return;
        }

        byte[] body;
        using (var buffer = new MemoryStream())
        {
            await ctx.Request.Body.CopyToAsync(buffer, ct);
            body = buffer.ToArray();
        }

        if (binding.Console && await RenewConsoleAsync(token!, binding, ct) is { } renewed)
        {
            binding = renewed;
        }

        await ForwardToBoardAsync(ctx, binding, project, body, ct);
    }

    /// <summary>
    /// CB-3489: a console outlives its board session (a fresh wake, or a console reopened later). When the board says that
    /// the session has ended, the console's token gets a new one; a revoked, paused or retired agent stays refused, and the
    /// console page says so. Null: nothing was renewed (a refusal is answered by the call that follows).
    /// </summary>
    private async Task<AgentBinding?> RenewConsoleAsync(string token, AgentBinding binding, CancellationToken ct)
    {
        try
        {
            await tokens.GetAsync(TokenKind.Agent, TokenScope.ForAgent(binding.Handle, binding.SessionId), ct);
            host?.Console?.ReportBoardBack(binding);
            return null;
        }
        catch (Server.ServerApiException e) when (Auth.AgentTokenSource.MayRenew(e))
        {
            var next = Guid.CreateVersion7();
            if (localTokens.TryMove(token, binding.SessionId, next))
            {
                log.Write(LogKinds.Info, binding.Handle, $"the console's board session {binding.SessionId} had ended: it goes on with {next}");
                host?.Console?.ReportBoardBack(binding); // an earlier pause is over: the board names the session now
            }

            // Not moved: a call at the same time renewed it already, or the token was revoked meanwhile.
            return localTokens.TryResolve(token, out var now) ? now : null;
        }
        catch (Server.ServerApiException e) when (e.Status is >= 400 and < 500 and not 408 and not 429)
        {
            host?.Console?.ReportBoardLost(binding, e.Words);
            return null;
        }
        catch (Exception e) when (e is Server.ServerApiException or HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>
    /// CB-334: daemon-hosted HTTP MCP endpoint (<c>POST /agents/{handle}/mcp</c>). Authenticates with the per-agent
    /// local secret from the OS credential store, binds attach lifetime to the MCP session + heartbeat, and forwards
    /// to the board.
    /// </summary>
    public async Task HandleAgentAsync(string handle, HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        if (!await AuthorizeAgentSecretAsync(handle, ctx, ct))
        {
            return;
        }

        if (host is null)
        {
            await WriteProblem(ctx, StatusCodes.Status503ServiceUnavailable, "Agent host is not available.");
            return;
        }

        if (ctx.Request.ContentLength > MaxBodyBytes)
        {
            await WriteProblem(ctx, StatusCodes.Status413PayloadTooLarge, "MCP request too large.");
            return;
        }

        byte[] body;
        using (var buffer = new MemoryStream())
        {
            await ctx.Request.Body.CopyToAsync(buffer, ct);
            body = buffer.ToArray();
        }

        var mcpSessionId = ctx.Request.Headers["Mcp-Session-Id"].ToString();
        if (string.IsNullOrWhiteSpace(mcpSessionId))
        {
            mcpSessionId = null;
        }

        var isInitialize = IsInitialize(body);
        if (mcpSessionId is not null && !isInitialize && sessions is not null
            && sessions.FindBySessionId(handle, mcpSessionId) is null
            && host.Find(handle) is { Running: true })
        {
            await WriteProblem(ctx, StatusCodes.Status404NotFound, "MCP session not found or ended.");
            return;
        }

        AgentBinding binding;
        try
        {
            binding = await host.EnsureMcpSessionAsync(handle, mcpSessionId, isInitialize, ct);
        }
        catch (KeyNotFoundException e)
        {
            await WriteProblem(ctx, StatusCodes.Status404NotFound, e.Message);
            return;
        }
        catch (SessionEndedException)
        {
            // CB-1969: also while the agent is idle; the app starts a new session with initialize.
            await WriteProblem(ctx, StatusCodes.Status404NotFound, "MCP session not found or ended.");
            return;
        }
        catch (InvalidOperationException e)
        {
            await WriteProblem(ctx, StatusCodes.Status409Conflict, e.Message);
            return;
        }

        // CB-404 review r1: an initialize with no known session id is a new client: it gets a new session and an empty cache.
        var knownSession = mcpSessionId is not null ? sessions?.FindBySessionId(handle, mcpSessionId) : null;
        McpSession? session;
        try
        {
            session = sessions is null ? null
                : isInitialize && knownSession is null ? sessions.StartNew(binding.RunId, handle)
                : sessions.GetOrCreate(binding.RunId, handle, mcpSessionId);
        }
        catch (SessionEndedException)
        {
            await WriteProblem(ctx, StatusCodes.Status404NotFound, "MCP session not found or ended."); // CB-1969: it ended just now
            return;
        }

        var requestIdKey = session is not null ? McpSession.ExtractToolCallId(body) : null;
        if (session is not null && requestIdKey is not null)
        {
            var (call, isOwner) = session.GetOrAddCall(requestIdKey);
            if (!isOwner)
            {
                try
                {
                    var cached = await call.Completion.Task.WaitAsync(ct);
                    await WriteCachedResponseAsync(ctx, cached, session.SessionId, ct);
                    host.UpdateMcpSession(binding.RunId, session.SessionId);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // client disconnected while waiting
                }
                catch (Exception e) when (e is HttpRequestException or Server.ServerApiException)
                {
                    await WriteProblem(ctx, StatusCodes.Status502BadGateway, e.Message);
                }

                return;
            }

            try
            {
                var idempotencyKey = $"{binding.RunId:N}:{session.SessionId}:{requestIdKey}";
                var cached = await ExecuteSessionForwardAsync(ctx, binding, session, body, idempotencyKey, ct);
                if (cached is null)
                {
                    session.RemoveCall(requestIdKey, call);
                    call.Completion.TrySetCanceled(CancellationToken.None);
                    return;
                }

                call.Completion.TrySetResult(cached);
                // CB-1094: a retry that came while the call ran got this answer above; a completed answer stays for a
                // later retry only when the board marked it replayable (a write it deduped). A read is never replayed:
                // a client that reuses a request id in a long-lived session must see current data, not a 10-minute-old answer.
                if (!IsReplayable(cached))
                {
                    session.RemoveCall(requestIdKey, call);
                }

                return;
            }
            catch (Exception e)
            {
                session.RemoveCall(requestIdKey, call);
                call.Completion.TrySetException(e);
                throw;
            }
        }

        if (session is not null)
        {
            await ExecuteSessionForwardAsync(ctx, binding, session, body, idempotencyKey: null, ct);
            return;
        }

        var responseSessionId = await ForwardToBoardAsync(ctx, binding, binding.Project, body, ct);
        host.UpdateMcpSession(binding.RunId, responseSessionId ?? mcpSessionId);
    }

    /// <summary>CB-334: ends the daemon-hosted HTTP MCP session (<c>DELETE /agents/{handle}/mcp</c>).</summary>
    public async Task HandleAgentDeleteAsync(string handle, HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        if (!await AuthorizeAgentSecretAsync(handle, ctx, ct))
        {
            return;
        }

        if (host is null)
        {
            await WriteProblem(ctx, StatusCodes.Status503ServiceUnavailable, "Agent host is not available.");
            return;
        }

        var mcpSessionId = ctx.Request.Headers["Mcp-Session-Id"].ToString();
        if (string.IsNullOrWhiteSpace(mcpSessionId))
        {
            mcpSessionId = null;
        }

        var ended = await host.EndMcpSessionAsync(handle, mcpSessionId);
        ctx.Response.StatusCode = ended ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
    }

    /// <summary>
    /// CB-404: SSE stream (<c>GET /agents/{handle}/mcp</c>) with <c>Last-Event-ID</c> replay and 15 s heartbeat comments.
    /// </summary>
    public async Task HandleAgentStreamAsync(string handle, HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        if (!await AuthorizeAgentSecretAsync(handle, ctx, ct))
        {
            return;
        }

        if (host is null || sessions is null)
        {
            await WriteProblem(ctx, StatusCodes.Status503ServiceUnavailable, "MCP session store is not available.");
            return;
        }

        var mcpSessionId = ctx.Request.Headers["Mcp-Session-Id"].ToString();
        McpSession? session = null;
        if (!string.IsNullOrWhiteSpace(mcpSessionId))
        {
            session = sessions.FindBySessionId(handle, mcpSessionId);
        }
        else if (host.Find(handle)?.RunId is { } activeRunId)
        {
            try
            {
                session = sessions.GetOrCreate(activeRunId, handle, null);
            }
            catch (SessionEndedException)
            {
                // CB-1969: the run ended since: answered below like any session that is gone.
            }
        }

        if (session is null || session.Lifetime.IsCancellationRequested)
        {
            await WriteProblem(ctx, StatusCodes.Status404NotFound, "MCP session not found or ended.");
            return;
        }

        long? lastEventId = long.TryParse(ctx.Request.Headers["Last-Event-ID"].ToString(), out var parsedId) ? parsedId : null;

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["Mcp-Session-Id"] = session.SessionId;

        var (replay, live, sub) = session.Subscribe(lastEventId);
        using (sub)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Lifetime.Token))
        {
            var streamCt = linked.Token;
            try
            {
                foreach (var evt in replay)
                {
                    await ctx.Response.WriteAsync(McpSession.FormatSseEvent(evt), streamCt);
                }

                await ctx.Response.Body.FlushAsync(streamCt);

                var timeProvider = clock ?? TimeProvider.System;
                while (!streamCt.IsCancellationRequested)
                {
                    var waitRead = live.WaitToReadAsync(streamCt).AsTask();
                    var heartbeat = Task.Delay(SseHeartbeatInterval, timeProvider, streamCt);
                    var completed = await Task.WhenAny(waitRead, heartbeat);
                    if (completed == waitRead)
                    {
                        if (!await waitRead)
                        {
                            break;
                        }

                        while (live.TryRead(out var evt))
                        {
                            await ctx.Response.WriteAsync(McpSession.FormatSseEvent(evt), streamCt);
                        }

                        await ctx.Response.Body.FlushAsync(streamCt);
                    }
                    else
                    {
                        await ctx.Response.WriteAsync(": heartbeat\n\n", streamCt);
                        await ctx.Response.Body.FlushAsync(streamCt);
                        host.UpdateMcpSession(session.RunId, session.SessionId);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // client disconnected or session ended
            }
        }
    }

    // CB-414: every board tool call through the proxy is a metric (latency, errors), per agent and per tool.
    private async Task<CachedMcpResponse?> ExecuteSessionForwardAsync(
        HttpContext ctx, AgentBinding binding, McpSession session, byte[] body, string? idempotencyKey, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var failed = true;
        try
        {
            var r = await ExecuteSessionForwardCoreAsync(ctx, binding, session, body, idempotencyKey, ct);
            failed = false;
            return r;
        }
        finally
        {
            RecordToolCalls(binding, body, started, failed || Failed(ctx));
        }
    }

    private async Task<string?> ForwardToBoardAsync(HttpContext ctx, AgentBinding binding, string project, byte[] body, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var failed = true;
        try
        {
            var r = await ForwardToBoardCoreAsync(ctx, binding, project, body, ct);
            failed = false;
            return r;
        }
        finally
        {
            RecordToolCalls(binding, body, started, failed || Failed(ctx));
        }
    }

    /// <summary>CB-3995: marks a request answered here with <see cref="NoAnswer"/>: a failed call in the metrics, though its status is 200.</summary>
    private static readonly object NoAnswerKey = new();

    private static bool Failed(HttpContext ctx) => ctx.Response.StatusCode >= 400 || ctx.Items.ContainsKey(NoAnswerKey);

    /// <summary>
    /// CB-3995: the answers that mean "the board did not get to it": its web server speaks for it while an update restarts it.
    /// Any other status is the board's own answer.
    /// </summary>
    private static bool IsAway(int status) => status is StatusCodes.Status502BadGateway
        or StatusCodes.Status503ServiceUnavailable or StatusCodes.Status504GatewayTimeout;

    internal const string AwayText =
        "The board can't be reached for a moment, most likely because it is being updated, so this call got no answer. It may or may not have been done. "
        + "Wait about 30 seconds, then look whether the change is there (task_get, board_inbox), and only send the call again if it is not. "
        + "This does not count as repeating yourself.";

    /// <summary>
    /// CB-3995: a tools/call the board gave no answer to. The agent reads what to do instead of a web server's error page, as a
    /// JSON-RPC error with status 200: with a 502 the stdio bridge would send the same call three times more, and the board may
    /// have done it already. False: no request in the body can be answered (no tools/call, or no id).
    /// </summary>
    private static async Task<bool> WriteNoAnswerAsync(HttpContext ctx, byte[] body, string? sessionId)
    {
        if (ctx.Response.HasStarted || NoAnswer(body) is not { } answer)
        {
            return false;
        }

        ctx.Items[NoAnswerKey] = true;
        foreach (var name in (string[])["Content-Length", "Content-Encoding"])
        {
            ctx.Response.Headers.Remove(name); // left by an answer that broke off before its first byte
        }

        await WriteCachedResponseAsync(ctx, new CachedMcpResponse(StatusCodes.Status200OK, "application/json", [], answer), sessionId, ctx.RequestAborted);
        return true;
    }

    internal static byte[]? NoAnswer(byte[] body)
    {
        if (ToolNames(body).Count == 0)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(body);
        var batch = doc.RootElement.ValueKind == JsonValueKind.Array;
        var errors = (batch ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement])
            .Where(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("id", out var id) && id.ValueKind is not JsonValueKind.Null)
            .Select(c => new { jsonrpc = "2.0", id = c.GetProperty("id"), error = new { code = -32000, message = AwayText } })
            .ToList();
        return errors.Count == 0 ? null : batch ? JsonSerializer.SerializeToUtf8Bytes(errors) : JsonSerializer.SerializeToUtf8Bytes(errors[0]);
    }

    private void TakeBack(AgentBinding binding, List<LoopDetector.CountedCall> counted)
    {
        foreach (var call in counted)
        {
            loops.TakeBack(binding.RunId, call);
        }
    }

    private void RecordToolCalls(AgentBinding binding, byte[] body, long started, bool failed)
    {
        if (metrics is null) return;
        RecordToolCalls(metrics, binding.Handle, ToolNames(body), System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, failed);
    }

    /// <summary>
    /// CB-414: a tool call's metrics. A long-poll (board_wait, up to 50 s by design) is waiting, not a call's latency: it goes
    /// only to its own <c>tool:board_wait</c> series, never into the agent's tool_calls or tool_errors (review r1; the board's
    /// SLO excludes it the same way).
    /// </summary>
    internal static void RecordToolCalls(Hosting.ClientMetrics metrics, string agent, IEnumerable<string> tools, double ms, bool failed)
    {
        foreach (var tool in tools)
        {
            metrics.Record(Hosting.MetricSeries.Tool(tool), Hosting.MetricSeries.Client, ms);
            if (Hosting.MetricSeries.IsLongPoll(tool)) continue;
            metrics.Record(Hosting.MetricSeries.ToolCalls, agent, ms);
            // CB-418: the Traffic page's per-tool p50/p95 and error rate (the minute rows keep no percentiles).
            metrics.Record(Hosting.MetricSeries.ToolBucket(tool, Hosting.MetricSeries.BucketOf(ms)), Hosting.MetricSeries.Client);
            if (failed)
            {
                metrics.Record(Hosting.MetricSeries.ToolErrors, agent);
                metrics.Record(Hosting.MetricSeries.ToolError(tool), Hosting.MetricSeries.Client);
            }
        }
    }

    /// <summary>The tool names of the tools/call requests in a JSON-RPC body (one call or a batch); empty for anything else.</summary>
    internal static List<string> ToolNames(byte[] body)
    {
        var names = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var calls = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
            foreach (var call in calls)
            {
                if (call.ValueKind == JsonValueKind.Object
                    && call.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() == "tools/call"
                    && call.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                    && p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                {
                    names.Add(n.GetString()!);
                }
            }
        }
        catch (JsonException)
        {
            // not JSON: no tool call to count
        }

        return names;
    }

    /// <summary>
    /// CB-85: sends to the board with the agent's token (AuthHandler renews it once on a 401) and retries with back-off. A non-tools call
    /// (initialize, tools/list) is safe to repeat after 502/503/504 or any connection error. A tools/call is not: it is
    /// repeated only when no connection was made (<see cref="NeverSent"/>), when it carries an idempotency key, by which the
    /// board does a write once, or on a 503 with Retry-After (the API saying it has not started yet). A 502, 504, a lost
    /// connection (CB-3995) or a timeout after the board may have run it is returned, never repeated (CB-514).
    /// </summary>
    private async Task<HttpResponseMessage> SendUpstreamAsync(
        HttpRequest request, Uri target, byte[] body, string? traceparent, string? idempotencyKey,
        string handle, Guid sessionId, bool toolCall, CancellationToken ct)
    {
        var auth = BoardAuth.Agent(handle, sessionId);
        var retry = 0;
        while (true)
        {
            // Fetched before the send: a token that can't be fetched ends the call here, it is not retried as a lost send.
            await tokens.GetAsync(auth.Kind, auth.Scope, ct);
            using var forward = BuildForward(request, target, body, traceparent);
            forward.Options.Set(AuthHandler.AuthKey, auth);
            forward.Options.Set(HttpClientSender.CompletionKey, HttpCompletionOption.ResponseHeadersRead);
            if (idempotencyKey is not null)
            {
                forward.Headers.TryAddWithoutValidation(IdempotencyHeader, idempotencyKey);
            }

            try
            {
                var response = await _authed.SendAsync(forward, ct);
                if (Retryable(response, toolCall) && retry < RetryDelays.Length)
                {
                    response.Dispose();
                    await Task.Delay(RetryDelays[retry++], ct);
                    continue;
                }

                return response;
            }
            catch (Exception e) when (e is HttpRequestException || IsTimeout(e, ct))
            {
                // Refused or unreachable: the request never reached the board, so even a tools/call may be sent again.
                // CB-3995: a connection that ended without an answer is not that: the board may have done the write.
                // CB-2196: a connect past BoardHttp.ConnectTimeout is a TaskCanceledException around a TimeoutException,
                // not an HttpRequestException. The board HttpClient has no overall timeout, so there it can only be the
                // connect. With an overall timeout the board may have run a tools/call already, so that is not repeated.
                var replaySafe = !toolCall || (e is HttpRequestException lost
                    ? idempotencyKey is not null || NeverSent(lost)
                    : http.Timeout == Timeout.InfiniteTimeSpan);
                if (!replaySafe || retry >= RetryDelays.Length)
                {
                    if (e is HttpRequestException)
                    {
                        throw;
                    }

                    throw new HttpRequestException("Timed out reaching the coordboard server.", e);
                }

                await Task.Delay(RetryDelays[retry++], ct);
            }
        }
    }

    /// <summary>CB-3995: no connection was made, so nothing of the request left this computer. Any other failure may have come after it was done.</summary>
    internal static bool NeverSent(HttpRequestException e) => e.HttpRequestError is HttpRequestError.ConnectionError
        or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

    /// <summary>CB-2196: an HTTP timeout, told apart from the caller (the agent's request) going away.</summary>
    private static bool IsTimeout(Exception e, CancellationToken ct) =>
        e is OperationCanceledException { InnerException: TimeoutException } && !ct.IsCancellationRequested;

    private static bool Retryable(HttpResponseMessage response, bool toolCall) => toolCall
        ? response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable
          && response.Headers.TryGetValues("Retry-After", out var values) && values.Any(v => !string.IsNullOrWhiteSpace(v))
        : response.StatusCode is System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.GatewayTimeout;

    private async Task<CachedMcpResponse?> ExecuteSessionForwardCoreAsync(
        HttpContext ctx,
        AgentBinding binding,
        McpSession session,
        byte[] body,
        string? idempotencyKey,
        CancellationToken ct)
    {
        var loopCall = Observe(binding, body, out var counted);
        if (loopCall is not null)
        {
            var loopBytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = loopCall.Value.Id,
                error = new { code = -32000, message = LoopDetector.Refusal(loopCall.Value.Tool) },
            }));
            var loopCached = new CachedMcpResponse(StatusCodes.Status200OK, "application/json", [], loopBytes);
            await WriteCachedResponseAsync(ctx, loopCached, session.SessionId, ct);
            return loopCached;
        }

        if (preflight is not null && MergeClaimOf(body) is { } claim
            && await preflight.CheckAsync(binding.Handle, claim.Card, ct) is { } refusal)
        {
            log.Write(LogKinds.Proxy, binding.Handle, "merge_claim refused locally (merge preflight)");
            var refusalBytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = claim.Id,
                result = new { content = new[] { new { type = "text", text = refusal } }, isError = true },
            }));
            var refusalCached = new CachedMcpResponse(StatusCodes.Status200OK, "application/json", [], refusalBytes);
            await WriteCachedResponseAsync(ctx, refusalCached, session.SessionId, ct);
            return refusalCached;
        }

        if (UnpushedHandover(binding, body) is { } unpushed)
        {
            var unpushedCached = new CachedMcpResponse(StatusCodes.Status200OK, "application/json", [], unpushed);
            await WriteCachedResponseAsync(ctx, unpushedCached, session.SessionId, ct);
            return unpushedCached;
        }

        // CB-3029: the hand-over says which tests it removes or skips; nothing is refused for it.
        body = await WithTestChangesAsync(binding, body, ct);

        if (reading?.Answer(binding.Handle, body) is { } allowed)
        {
            var allowedCached = new CachedMcpResponse(StatusCodes.Status200OK, "application/json", [], allowed);
            await WriteCachedResponseAsync(ctx, allowedCached, session.SessionId, ct);
            return allowedCached;
        }

        var server = config.Current.ServerUri;
        if (server is null)
        {
            await WriteProblem(ctx, StatusCodes.Status503ServiceUnavailable, "No server is configured.");
            return null;
        }

        var target = new Uri(server, $"/mcp?project={Uri.EscapeDataString(binding.Project)}");
        using var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
        upstreamCts.CancelAfter(Agents.BoardCallLimits.Proxy);
        var upstreamCt = upstreamCts.Token;

        HttpResponseMessage? response = null;
        var answered = false; // CB-3995: a call without an answer from the board is taken back from the loop count
        try
        {
            var toolCall = ToolNames(body).Count > 0;
            response = await SendUpstreamAsync(ctx.Request, target, body, traceparent: null, idempotencyKey,
                binding.Handle, binding.SessionId, toolCall, upstreamCt);
            if (IsAway((int)response.StatusCode))
            {
                log.Write(LogKinds.Error, binding.Handle, $"proxy: the board is away ({(int)response.StatusCode})");
                if (await WriteNoAnswerAsync(ctx, body, session.SessionId))
                {
                    host?.UpdateMcpSession(binding.RunId, session.SessionId);
                    return null;
                }
            }
            else
            {
                answered = true;
            }

            string? serverSessionId = null;
            if (response!.Headers.TryGetValues("Mcp-Session-Id", out var ids))
            {
                serverSessionId = ids.FirstOrDefault();
                sessions?.UpdateSessionId(session, serverSessionId);
            }

            var effectiveSessionId = serverSessionId ?? session.SessionId;
            host?.UpdateMcpSession(binding.RunId, effectiveSessionId);
            var headers = response.Headers.Concat(response.Content.Headers)
                .Where(h => !HopByHop.Contains(h.Key) && !string.Equals(h.Key, "Mcp-Session-Id", StringComparison.OrdinalIgnoreCase) && !string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                .Select(h => (h.Key, h.Value.ToArray()))
                .ToList();
            var mediaType = response.Content.Headers.ContentType?.MediaType;

            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                if (!ct.IsCancellationRequested)
                {
                    ctx.Response.StatusCode = (int)response.StatusCode;
                    foreach (var (name, values) in headers)
                    {
                        ctx.Response.Headers[name] = values;
                    }

                    ctx.Response.Headers["Mcp-Session-Id"] = effectiveSessionId;
                }

                var bufferedSse = new MemoryStream();
                var toolsChanged = false;
                // CB-404: this answer is its own stream; a resume with one of its event ids replays only this stream.
                var streamId = McpSession.NewStreamId();
                await using var stream = await response.Content.ReadAsStreamAsync(upstreamCt);
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
                string? currentEvent = null;
                var currentData = new System.Text.StringBuilder();

                async Task FlushEventAsync()
                {
                    if (currentData.Length == 0)
                    {
                        currentEvent = null;
                        return;
                    }

                    var data = ToolListRelay.AdvertiseListChanged(currentData.ToString().TrimEnd('\n'));
                    currentData.Clear();
                    toolsChanged |= ToolListRelay.Changed(data);
                    var evt = session.RecordEvent(streamId, currentEvent, data);
                    currentEvent = null;
                    var formatted = McpSession.FormatSseEvent(evt);
                    var bytes = System.Text.Encoding.UTF8.GetBytes(formatted);
                    bufferedSse.Write(bytes);

                    if (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            await ctx.Response.Body.WriteAsync(bytes, ct);
                            await ctx.Response.Body.FlushAsync(ct);
                        }
                        catch (Exception ex) when (ex is OperationCanceledException or IOException)
                        {
                            // client dropped mid-stream; keep reading upstream so remaining events are buffered for replay
                        }
                    }
                }

                while (await reader.ReadLineAsync(upstreamCt) is { } line)
                {
                    if (line.Length == 0)
                    {
                        await FlushEventAsync();
                    }
                    else if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        currentEvent = line[6..].Trim();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        currentData.Append(line[5..].TrimStart()).Append('\n');
                    }
                }

                await FlushEventAsync();
                if (toolsChanged)
                {
                    RelayToolListChanged(session);
                }

                return new CachedMcpResponse((int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), headers, bufferedSse.ToArray());
            }

            // A JSON (non-SSE) answer belongs to no resumable stream: it is not recorded as an event (CB-404 review r1).
            var rawBytes = await response.Content.ReadAsByteArrayAsync(upstreamCt);
            if (response.IsSuccessStatusCode && rawBytes.Length > 0)
            {
                // CB-408: the daemon sends list_changed itself (initialize says so), when the board marks a result.
                var text = System.Text.Encoding.UTF8.GetString(rawBytes);
                var advertised = ToolListRelay.AdvertiseListChanged(text);
                if (!ReferenceEquals(advertised, text))
                {
                    rawBytes = System.Text.Encoding.UTF8.GetBytes(advertised);
                }

                if (ToolListRelay.Changed(text))
                {
                    RelayToolListChanged(session);
                }
            }

            var cached = new CachedMcpResponse((int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), headers, rawBytes);
            await WriteCachedResponseAsync(ctx, cached, effectiveSessionId, ct);
            return response.IsSuccessStatusCode ? cached : null;
        }
        catch (Server.ServerApiException e)
        {
            answered = !IsAway(e.Status);
            log.Write(LogKinds.Error, binding.Handle, $"proxy: agent token refused: {e.Message}");
            if (!ct.IsCancellationRequested && (answered || !await WriteNoAnswerAsync(ctx, body, session.SessionId)))
            {
                await WriteProblem(ctx, e.Status is 401 or 403 ? StatusCodes.Status403Forbidden : StatusCodes.Status502BadGateway, e.Message);
            }

            return null;
        }
        catch (Exception e) when (e is HttpRequestException
            || (!ct.IsCancellationRequested && (e is IOException
                || (e is OperationCanceledException && upstreamCts.IsCancellationRequested && !session.Lifetime.IsCancellationRequested))))
        {
            // CB-3995: also a connection that broke within the answer, and a call past BoardCallLimits.Proxy.
            answered = false;
            log.Write(LogKinds.Error, binding.Handle, $"proxy: server unreachable: {e.Message}");
            if (ct.IsCancellationRequested)
            {
                return null;
            }

            if (ctx.Response.HasStarted)
            {
                throw;
            }

            if (!await WriteNoAnswerAsync(ctx, body, session.SessionId))
            {
                await WriteProblem(ctx, StatusCodes.Status502BadGateway, "The coordboard server is unreachable.");
            }

            return null;
        }
        finally
        {
            response?.Dispose();
            if (!answered)
            {
                TakeBack(binding, counted);
            }
        }
    }

    /// <summary>
    /// CB-408: the board marked this result as changing the agent's tool list (a role change): the agent's app gets
    /// <c>notifications/tools/list_changed</c> on the session's standalone stream (the GET it keeps open); a GET that
    /// resumes after a drop gets it from the buffer.
    /// </summary>
    private void RelayToolListChanged(McpSession session)
    {
        session.RecordEvent(McpSession.StandaloneStream, null, ToolListRelay.Notification);
        log.Write(LogKinds.Proxy, session.Handle, "tool list changed: notifications/tools/list_changed sent");
    }

    private static async Task WriteCachedResponseAsync(HttpContext ctx, CachedMcpResponse cached, string? sessionId, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return;
        }

        ctx.Response.StatusCode = cached.StatusCode;
        foreach (var (name, values) in cached.Headers)
        {
            ctx.Response.Headers[name] = values;
        }

        if (!string.IsNullOrEmpty(cached.ContentType))
        {
            ctx.Response.ContentType = cached.ContentType;
        }

        if (sessionId is not null)
        {
            ctx.Response.Headers["Mcp-Session-Id"] = sessionId;
        }

        await ctx.Response.Body.WriteAsync(cached.Body, ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    private async Task<bool> AuthorizeAgentSecretAsync(string handle, HttpContext ctx, CancellationToken ct)
    {
        if (credentials is null)
        {
            await WriteProblem(ctx, StatusCodes.Status503ServiceUnavailable, "Credential store is not available.");
            return false;
        }

        var provided = ReadLocalToken(ctx.Request);
        var expected = await credentials.GetStringAsync(Security.CredentialKeys.AgentMcpSecret(handle, config.Current.EnrolmentKey), ct);
        // CB-3350: the address is being retired: count who still calls it, and refuse where it is switched off. 403, not 401:
        // an app must not answer it with a sign-in.
        if (address is not null)
        {
            if (host?.Find(handle) is { } known) address.Count(known.Handle);
            if (address.Refusal(handle, !string.IsNullOrEmpty(expected)) is { } off)
            {
                await WriteProblem(ctx, StatusCodes.Status403Forbidden, off);
                return false;
            }
        }

        if (string.IsNullOrEmpty(expected) || !Local.LocalAdmin.Equal(provided, expected))
        {
            await WriteProblem(ctx, StatusCodes.Status401Unauthorized, $"Unknown or invalid local secret for agent '{handle}': {AgentHttpAddress.Supported(handle)}.");
            return false;
        }

        return true;
    }

    private static bool IsInitialize(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var calls = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray() : (IEnumerable<JsonElement>)[doc.RootElement];
            foreach (var call in calls)
            {
                if (call.ValueKind == JsonValueKind.Object
                    && call.TryGetProperty("method", out var m)
                    && m.ValueKind == JsonValueKind.String
                    && m.GetString() == "initialize")
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // not JSON
        }

        return false;
    }

    private async Task<string?> ForwardToBoardCoreAsync(HttpContext ctx, AgentBinding binding, string project, byte[] body, CancellationToken ct)
    {
        // Observe only; the bytes we forward are `body`, untouched.
        var loopCall = Observe(binding, body, out var counted);
        if (loopCall is not null)
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = loopCall.Value.Id,
                error = new { code = -32000, message = LoopDetector.Refusal(loopCall.Value.Tool) },
            }), ct);
            return null;
        }

        // CB-97 (SOP 17): a merge_claim only goes through when the agent's folder holds the card's commits.
        if (preflight is not null && MergeClaimOf(body) is { } claim
            && await preflight.CheckAsync(binding.Handle, claim.Card, ct) is { } refusal)
        {
            log.Write(LogKinds.Proxy, binding.Handle, "merge_claim refused locally (merge preflight)");
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = claim.Id,
                result = new { content = new[] { new { type = "text", text = refusal } }, isError = true },
            }), ct);
            return null;
        }

        if (UnpushedHandover(binding, body) is { } unpushed)
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.Body.WriteAsync(unpushed, ct);
            return null;
        }

        // CB-3029: the hand-over says which tests it removes or skips; nothing is refused for it.
        body = await WithTestChangesAsync(binding, body, ct);

        if (reading?.Answer(binding.Handle, body) is { } allowed)
        {
            // CB-3501: a command that only reads: the board is not asked.
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.Body.WriteAsync(allowed, ct);
            return null;
        }

        var (tracedBody, traceparent) = EnsureTraceParent(ctx.Request, body);
        var server = config.Current.ServerUri;
        if (server is null)
        {
            await WriteProblem(ctx, StatusCodes.Status503ServiceUnavailable, "No server is configured.");
            return null;
        }

        var target = new Uri(server, $"/mcp?project={Uri.EscapeDataString(project)}");
        HttpResponseMessage? response = null;
        var answered = false; // CB-3995: a call without an answer from the board is taken back from the loop count
        try
        {
            var clientKey = ctx.Request.Headers[IdempotencyHeader].ToString();
            if (string.IsNullOrWhiteSpace(clientKey)) clientKey = null;
            var toolCall = ToolNames(body).Count > 0;
            response = await SendUpstreamAsync(ctx.Request, target, tracedBody, traceparent, clientKey,
                binding.Handle, binding.SessionId, toolCall, ct);
            if (IsAway((int)response.StatusCode))
            {
                log.Write(LogKinds.Error, binding.Handle, $"proxy: the board is away ({(int)response.StatusCode})");
                if (await WriteNoAnswerAsync(ctx, body, sessionId: null))
                {
                    return null;
                }
            }
            else
            {
                answered = true;
            }

            string? responseSessionId = null;
            if (response!.Headers.TryGetValues("Mcp-Session-Id", out var ids))
            {
                responseSessionId = ids.FirstOrDefault();
            }

            await CopyResponseAsync(response, ctx, ct);
            return responseSessionId;
        }
        catch (Server.ServerApiException e)
        {
            answered = !IsAway(e.Status);
            log.Write(LogKinds.Error, binding.Handle, $"proxy: agent token refused: {e.Message}");
            if (answered || !await WriteNoAnswerAsync(ctx, body, sessionId: null))
            {
                await WriteProblem(ctx, e.Status is 401 or 403 ? StatusCodes.Status403Forbidden : StatusCodes.Status502BadGateway, e.Message);
            }

            return null;
        }
        catch (Exception e) when (e is HttpRequestException || (e is IOException && !ct.IsCancellationRequested))
        {
            answered = false; // CB-3995: also a connection that broke within the answer
            log.Write(LogKinds.Error, binding.Handle, $"proxy: server unreachable: {e.Message}");
            if (ctx.Response.HasStarted)
            {
                throw;
            }

            if (!await WriteNoAnswerAsync(ctx, body, sessionId: null))
            {
                await WriteProblem(ctx, StatusCodes.Status502BadGateway, "The coordboard server is unreachable.");
            }

            return null;
        }
        finally
        {
            response?.Dispose();
            if (!answered)
            {
                TakeBack(binding, counted);
            }
        }
    }

    private static string? ReadLocalToken(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return auth["Bearer ".Length..].Trim();
        }

        var header = request.Headers[AgentHeader].ToString();
        return string.IsNullOrWhiteSpace(header) ? null : header.Trim();
    }

    /// <summary>One call that hands cards over: its id and place in the body, the tool, the cards as written and the note.</summary>
    internal sealed record HandoverCall(int At, JsonElement? Id, string Tool, string? Card, string? Note);

    /// <summary>
    /// CB-1262, CB-2933: the answer to a hand-over whose commits are not on GitHub, or null to send the body on. The board
    /// never sees the call. Nothing of a batch is sent when one of its calls is refused: the others are told so.
    /// </summary>
    private byte[]? UnpushedHandover(AgentBinding binding, byte[] body)
    {
        if (handover is null) return null;
        var refused = new Dictionary<int, (HandoverCall Call, string Text)>();
        foreach (var call in Handovers(binding, body))
        {
            if (handover.Check(binding.Handle, call.Card, call.Note, call.Tool) is { } text) refused[call.At] = (call, text);
        }

        if (refused.Count == 0) return null;
        foreach (var (call, _) in refused.Values)
        {
            log.Write(LogKinds.Proxy, binding.Handle, $"{call.Tool}: hand-over refused locally: {call.Card} not pushed");
        }

        static object Refusal(HandoverCall call, string text) => new
        {
            jsonrpc = "2.0",
            id = call.Id,
            result = new { content = new[] { new { type = "text", text } }, isError = true },
        };

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            var (call, text) = refused[0];
            return JsonSerializer.SerializeToUtf8Bytes(Refusal(call, text));
        }

        var cards = string.Join(", ", refused.Values.Select(r => r.Call.Card ?? "the card"));
        var answers = new List<object>();
        var at = -1;
        foreach (var call in doc.RootElement.EnumerateArray())
        {
            at++;
            if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty("id", out var id) || id.ValueKind == JsonValueKind.Null) continue;
            answers.Add(refused.TryGetValue(at, out var r)
                ? Refusal(r.Call, r.Text)
                : new { jsonrpc = "2.0", id, error = new { code = -32000, message = $"Not sent: the hand-over of {cards} in the same batch was refused. Send this call again." } });
        }

        return JsonSerializer.SerializeToUtf8Bytes(answers);
    }

    /// <summary>
    /// CB-3029: the body with the line about removed and skipped tests in the note of each hand-over. Every hand-over of a batch
    /// gets the line of its own commit; task_bulk has one note for all its cards, so they share one line.
    /// </summary>
    private async Task<byte[]> WithTestChangesAsync(AgentBinding binding, byte[] body, CancellationToken ct)
    {
        if (testChanges is null) return body;
        foreach (var call in Handovers(binding, body))
        {
            body = await testChanges.AddAsync(binding.Handle, call.Card, call.Note, body, ct, call.At);
        }

        return body;
    }

    /// <summary>The hand-overs of a body by the status names the board gave for the agent's project.</summary>
    private List<HandoverCall> Handovers(AgentBinding binding, byte[] body)
    {
        var told = host?.Find(binding.Handle)?.HandoverStatuses;
        return HandoversOf(body, s => Agents.HandoverPreflight.IsHandover(s, told));
    }

    /// <summary>
    /// CB-1262, CB-2933: the calls of a body (one call or a batch) that hand cards over: task_update or task_bulk with a status
    /// that <paramref name="isHandover"/> knows.
    /// </summary>
    internal static List<HandoverCall> HandoversOf(byte[] body, Func<string, bool> isHandover)
    {
        var found = new List<HandoverCall>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var calls = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
            for (var i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                if (call.ValueKind != JsonValueKind.Object
                    || !call.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String || m.GetString() != "tools/call"
                    || !call.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object
                    || Text(p, "name") is not ("task_update" or "task_bulk") || Text(p, "name") is not { } tool
                    || !p.TryGetProperty("arguments", out var a) || a.ValueKind != JsonValueKind.Object
                    || Text(a, "status") is not { } status || !isHandover(status))
                {
                    continue;
                }

                var card = tool == "task_bulk" ? Cards(a) : Text(a, "key") ?? Text(a, "card");
                found.Add(new HandoverCall(i, call.TryGetProperty("id", out var id) ? id.Clone() : null, tool, card, Text(a, "note")));
            }
        }
        catch (JsonException)
        {
            // not JSON: forward as-is, the server answers
        }

        return found;

        static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static string? Cards(JsonElement a) => !a.TryGetProperty("keys", out var keys) ? null
            : keys.ValueKind == JsonValueKind.Array ? string.Join(", ", keys.EnumerateArray().Select(k => k.ToString()))
            : keys.ToString();
    }

    /// <summary>A single tools/call of merge_claim: its id and the card argument (card or key), else null.</summary>
    private static (JsonElement? Id, string? Card)? MergeClaimOf(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var call = doc.RootElement;
            if (call.ValueKind != JsonValueKind.Object
                || !call.TryGetProperty("method", out var m) || m.GetString() != "tools/call"
                || !call.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object
                || !p.TryGetProperty("name", out var n) || n.GetString() != "merge_claim")
            {
                return null;
            }

            string? card = null;
            if (p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                card = (a.TryGetProperty("card", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null)
                       ?? (a.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null);
            }

            return (call.TryGetProperty("id", out var id) ? id.Clone() : null, card);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private (JsonElement? Id, string Tool)? Observe(AgentBinding binding, byte[] body, out List<LoopDetector.CountedCall> counted)
    {
        counted = [];
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null; // not JSON: forward as-is, the server answers
        }

        using (doc)
        {
            var calls = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
            foreach (var call in calls)
            {
                if (call.ValueKind != JsonValueKind.Object
                    || !call.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String || m.GetString() != "tools/call"
                    || !call.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object
                    || !p.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var tool = n.GetString()!;
                JsonElement? args = p.TryGetProperty("arguments", out var a) ? a : null;
                log.Write(LogKinds.Proxy, binding.Handle, $"tools/call {tool}");
                ToolCalled?.Invoke(binding, tool);
                var looping = loops.Observe(binding.RunId, tool, args, out var one);
                if (one is not null)
                {
                    counted.Add(one);
                }

                if (looping)
                {
                    log.Write(LogKinds.Loop, binding.Handle, LoopDetector.Reason(tool));
                    JsonElement? id = call.TryGetProperty("id", out var idEl) ? idEl.Clone() : null;
                    return (id, tool);
                }
            }
        }

        return null;
    }

    private static HttpRequestMessage BuildForward(HttpRequest request, Uri target, byte[] body, string? traceparent = null)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(body) };
        if (!string.IsNullOrEmpty(request.ContentType))
        {
            msg.Content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
        }

        foreach (var name in ForwardedRequestHeaders)
        {
            if (request.Headers.TryGetValue(name, out StringValues values))
            {
                msg.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values!);
            }
        }

        if (!string.IsNullOrEmpty(traceparent))
        {
            msg.Headers.TryAddWithoutValidation("traceparent", traceparent);
        }

        return msg;
    }

    /// <summary>
    /// CB-407: ensures each <c>tools/call</c> carries a W3C <c>traceparent</c> in <c>params._meta.traceparent</c>
    /// (reusing the host's when valid, or minting a new one). Non-tool-call bodies are returned untouched.
    /// </summary>
    internal static (byte[] Body, string? TraceParent) EnsureTraceParent(HttpRequest request, byte[] body)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return (body, null);
        }

        var headerTrace = request.Headers["traceparent"].ToString();
        var validHeaderTrace = ActivityContext.TryParse(headerTrace, null, out _) ? headerTrace.Trim() : null;
        string? effectiveTrace = null;
        var modified = false;

        IEnumerable<JsonNode?> nodes = root is JsonArray arr ? arr : [root];
        foreach (var node in nodes)
        {
            if (node is not JsonObject call
                || call["method"] is not JsonValue methodVal || !methodVal.TryGetValue<string>(out var method) || method != "tools/call")
            {
                continue;
            }

            var p = call["params"] as JsonObject;
            if (p is null)
            {
                continue;
            }

            var meta = p["_meta"] as JsonObject;
            var existing = meta?["traceparent"] is JsonValue tpVal && tpVal.TryGetValue<string>(out var tpStr) ? tpStr : null;
            if (!string.IsNullOrEmpty(existing) && ActivityContext.TryParse(existing, null, out _))
            {
                effectiveTrace ??= existing;
                continue;
            }

            effectiveTrace ??= validHeaderTrace ?? NewTraceParent();
            meta ??= new JsonObject();
            meta["traceparent"] = effectiveTrace;
            p["_meta"] = meta;
            modified = true;
        }

        if (!modified)
        {
            return (body, effectiveTrace);
        }

        return (Encoding.UTF8.GetBytes(root!.ToJsonString()), effectiveTrace);
    }

    private static string NewTraceParent() =>
        $"00-{ActivityTraceId.CreateRandom().ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01";

    private static async Task CopyResponseAsync(HttpResponseMessage response, HttpContext ctx, CancellationToken ct)
    {
        // CB-3995: a whole answer is read before its first byte goes on, so one that breaks off is still answered properly.
        var whole = string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
            ? null
            : await response.Content.ReadAsByteArrayAsync(ct);
        ctx.Response.StatusCode = (int)response.StatusCode;
        foreach (var h in response.Headers.Concat(response.Content.Headers))
        {
            if (!HopByHop.Contains(h.Key))
            {
                ctx.Response.Headers[h.Key] = h.Value.ToArray();
            }
        }

        if (whole is not null)
        {
            if (whole.Length > 0)
            {
                await ctx.Response.Body.WriteAsync(whole, ct);
            }

            return;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
            await ctx.Response.Body.FlushAsync(ct); // streamed (SSE responses arrive as they are produced)
        }
    }

    private static async Task WriteProblem(HttpContext ctx, int status, string detail)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { status, title = "coordboard-client", detail }), ctx.RequestAborted);
    }
}
