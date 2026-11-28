using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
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
    IAgentTokenSource agentTokens,
    LoopDetector loops,
    ActivityLog log,
    Agents.MergePreflight? preflight = null,
    Agents.AgentHost? host = null,
    Security.ICredentialStore? credentials = null)
{
    public const string AgentHeader = "X-Coordboard-Agent";
    public const int MaxBodyBytes = 16 * 1024 * 1024;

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
        if (!localTokens.TryResolve(token, out var binding))
        {
            await WriteProblem(ctx, StatusCodes.Status401Unauthorized, "Unknown or missing agent token. Start the agent through coordboard-client (COORDBOARD_AGENT_TOKEN).");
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

        await ForwardToBoardAsync(ctx, binding, project, body, ct);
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

        AgentBinding binding;
        try
        {
            binding = await host.EnsureMcpSessionAsync(handle, mcpSessionId, IsInitialize(body), ct);
        }
        catch (KeyNotFoundException e)
        {
            await WriteProblem(ctx, StatusCodes.Status404NotFound, e.Message);
            return;
        }
        catch (InvalidOperationException e)
        {
            await WriteProblem(ctx, StatusCodes.Status409Conflict, e.Message);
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

    private async Task<bool> AuthorizeAgentSecretAsync(string handle, HttpContext ctx, CancellationToken ct)
    {
        if (credentials is null)
        {
            await WriteProblem(ctx, StatusCodes.Status503ServiceUnavailable, "Credential store is not available.");
            return false;
        }

        var provided = ReadLocalToken(ctx.Request);
        var expected = await credentials.GetStringAsync(Security.CredentialKeys.AgentMcpSecret(handle), ct);
        if (string.IsNullOrEmpty(expected) || !Local.LocalAdmin.Equal(provided, expected))
        {
            await WriteProblem(ctx, StatusCodes.Status401Unauthorized, $"Unknown or invalid local secret for agent '{handle}'.");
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

    private async Task<string?> ForwardToBoardAsync(HttpContext ctx, AgentBinding binding, string project, byte[] body, CancellationToken ct)
    {
        // Observe only; the bytes we forward are `body`, untouched.
        var loopCall = Observe(binding, body);
        if (loopCall is not null)
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = loopCall.Value.Id,
                error = new { code = -32000, message = $"Loop detected: {loopCall.Value.Tool} was called {LoopDetector.ThresholdFor(loopCall.Value.Tool)} times with the same arguments within {LoopDetector.Window.TotalMinutes:0} minutes. Stop repeating it: change what you do, or end your turn (the board wakes you when something new arrives)." },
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

        var (tracedBody, traceparent) = EnsureTraceParent(ctx.Request, body);
        var server = config.Current.ServerUri;
        if (server is null)
        {
            await WriteProblem(ctx, StatusCodes.Status503ServiceUnavailable, "No server is configured.");
            return null;
        }

        var target = new Uri(server, $"/mcp?project={Uri.EscapeDataString(project)}");
        HttpResponseMessage? response = null;
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var agentJwt = await agentTokens.GetAsync(binding.Handle, binding.SessionId, ct);
                using var forward = BuildForward(ctx.Request, target, tracedBody, agentJwt, traceparent);
                response = await http.SendAsync(forward, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode != System.Net.HttpStatusCode.Unauthorized || attempt == 1)
                {
                    break;
                }

                // The agent JWT may have been revoked/rotated server-side: fetch a new one once.
                response.Dispose();
                response = null;
                agentTokens.Invalidate(binding.Handle, binding.SessionId);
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
            log.Write(LogKinds.Error, binding.Handle, $"proxy: agent token refused: {e.Message}");
            await WriteProblem(ctx, e.Status is 401 or 403 ? StatusCodes.Status403Forbidden : StatusCodes.Status502BadGateway, e.Message);
            return null;
        }
        catch (HttpRequestException e)
        {
            log.Write(LogKinds.Error, binding.Handle, $"proxy: server unreachable: {e.Message}");
            await WriteProblem(ctx, StatusCodes.Status502BadGateway, "The coordboard server is unreachable.");
            return null;
        }
        finally
        {
            response?.Dispose();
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

    private (JsonElement? Id, string Tool)? Observe(AgentBinding binding, byte[] body)
    {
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
                if (loops.Observe(binding.RunId, tool, args))
                {
                    log.Write(LogKinds.Loop, binding.Handle, $"loop: {tool} called {LoopDetector.ThresholdFor(tool)}× with the same arguments within {LoopDetector.Window.TotalMinutes:0} min");
                    JsonElement? id = call.TryGetProperty("id", out var idEl) ? idEl.Clone() : null;
                    return (id, tool);
                }
            }
        }

        return null;
    }

    private static HttpRequestMessage BuildForward(HttpRequest request, Uri target, byte[] body, string agentJwt, string? traceparent = null)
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

        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", agentJwt);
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
        ctx.Response.StatusCode = (int)response.StatusCode;
        foreach (var h in response.Headers.Concat(response.Content.Headers))
        {
            if (!HopByHop.Contains(h.Key))
            {
                ctx.Response.Headers[h.Key] = h.Value.ToArray();
            }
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
