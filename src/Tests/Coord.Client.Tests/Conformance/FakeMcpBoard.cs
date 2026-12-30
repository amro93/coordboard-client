using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Proxy;

namespace Coord.Client.Tests.Conformance;

/// <summary>
/// CB-408: a scripted board MCP endpoint for the conformance and chaos suite. It speaks enough of the board's MCP to drive
/// every step: initialize (a session id, tools.listChanged false like the real board), tools/list scoped to the agent's
/// role, tools/call with the board's piggyback mark (<c>coordboard/new_work</c>), a bounded <c>board_wait</c> long-poll
/// that returns as soon as work is posted, an event-stream answer (progress, then the result) for <c>long_report</c>, and
/// the tools-changed mark after a role change. Chaos switches make it answer 503 (an API restart) or fail the connection
/// (a network drop) for the next N calls.
/// </summary>
public sealed class FakeMcpBoard : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _work = new(0);
    private int _pendingMessages;
    private bool _toolsChangedPending;
    private int _restarting;
    private int _dropping;

    /// <summary>The agent's role: builder, or integrator after <see cref="ChangeRole"/> (adds merge_claim).</summary>
    public string Role { get; private set; } = "builder";

    /// <summary>The clientInfo.name each initialize carried (the host profile the real board records, CB-405).</summary>
    public ConcurrentQueue<string> ClientNames { get; } = new();

    /// <summary>tools/call names in the order the board saw them.</summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>How many times the board saw each Idempotency-Key (a repeat must never reach it twice).</summary>
    public ConcurrentDictionary<string, int> IdempotencyKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>Longest a board_wait holds the call (the real board caps it below the host's tool timeout).</summary>
    public TimeSpan WaitCap { get; set; } = TimeSpan.FromSeconds(3);

    public IReadOnlyList<string> Tools()
    {
        lock (_gate)
        {
            return Role == "integrator"
                ? ["board_inbox", "board_wait", "task_claim", "long_report", "merge_claim"]
                : ["board_inbox", "board_wait", "task_claim", "long_report"];
        }
    }

    /// <summary>A message for the agent: the next tool result carries the piggyback mark, and a waiting board_wait returns.</summary>
    public void Post()
    {
        Interlocked.Increment(ref _pendingMessages);
        _work.Release();
    }

    /// <summary>The agent becomes an integrator: its next tool result carries the tools-changed mark.</summary>
    public void ChangeRole()
    {
        lock (_gate)
        {
            Role = "integrator";
            _toolsChangedPending = true;
        }
    }

    /// <summary>The next <paramref name="calls"/> requests get 503, as while the API restarts.</summary>
    public void Restart(int calls) => Interlocked.Exchange(ref _restarting, calls);

    /// <summary>The next <paramref name="calls"/> requests fail to connect, as when the network drops.</summary>
    public void DropNetwork(int calls) => Interlocked.Exchange(ref _dropping, calls);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (TakeOne(ref _dropping))
        {
            throw new HttpRequestException(HttpRequestError.ConnectionError, "network drop (chaos)");
        }

        if (TakeOne(ref _restarting))
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("restarting") };
        }

        if (request.Headers.TryGetValues(McpProxy.IdempotencyHeader, out var keys))
        {
            IdempotencyKeys.AddOrUpdate(keys.First(), 1, (_, n) => n + 1);
        }

        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var rpc = JsonNode.Parse(body)!.AsObject();
        var id = rpc["id"]?.DeepClone();
        var method = rpc["method"]?.GetValue<string>() ?? "";
        switch (method)
        {
            case "initialize":
                ClientNames.Enqueue(rpc["params"]?["clientInfo"]?["name"]?.GetValue<string>() ?? "(none)");
                var init = Json(Result(id, new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake-board", ["version"] = "1" },
                }));
                init.Headers.Add("Mcp-Session-Id", "board-" + Guid.NewGuid().ToString("N")[..8]);
                return init;
            case "notifications/initialized":
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            case "tools/list":
                return Json(Result(id, new JsonObject { ["tools"] = new JsonArray([.. Tools().Select(t => (JsonNode)new JsonObject { ["name"] = t })]) }));
            case "tools/call":
                var tool = rpc["params"]?["name"]?.GetValue<string>() ?? "";
                Calls.Enqueue(tool);
                return tool switch
                {
                    "board_wait" => await WaitAsync(id, cancellationToken),
                    "long_report" => Sse(id),
                    _ => Json(Result(id, Content($"{tool}: ok"))),
                };
            default:
                return Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "unknown method " + method } });
        }
    }

    /// <summary>Takes one from a chaos counter: true while it was above zero.</summary>
    private static bool TakeOne(ref int counter)
    {
        while (true)
        {
            var n = Volatile.Read(ref counter);
            if (n <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref counter, n - 1, n) == n)
            {
                return true;
            }
        }
    }

    private async Task<HttpResponseMessage> WaitAsync(JsonNode? id, CancellationToken ct)
    {
        // Held until work is posted or the cap passes; a signal left from work already taken (piggybacked) is skipped.
        var until = DateTimeOffset.UtcNow + WaitCap;
        while (Volatile.Read(ref _pendingMessages) == 0)
        {
            var left = until - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                break;
            }

            await _work.WaitAsync(left, ct);
        }

        var pending = Volatile.Read(ref _pendingMessages);
        return Json(Result(id, Content(pending > 0 ? $"{pending} new message(s): run board_inbox" : "No new work.")));
    }

    private HttpResponseMessage Sse(JsonNode? id)
    {
        var progress = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/progress",
            ["params"] = new JsonObject { ["progressToken"] = "p1", ["progress"] = 1, ["total"] = 2 },
        };
        var result = Result(id, Content("long_report: done"));
        var text = $"event: message\ndata: {progress.ToJsonString()}\n\nevent: message\ndata: {result.ToJsonString()}\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
    }

    private static JsonObject Content(string text) =>
        new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = false };

    /// <summary>A result with the board's marks: piggybacked new work (taken once), and the tools-changed mark after a role change.</summary>
    private JsonObject Result(JsonNode? id, JsonObject result)
    {
        var meta = new JsonObject();
        var pending = Interlocked.Exchange(ref _pendingMessages, 0);
        if (pending > 0)
        {
            meta["coordboard/new_work"] = new JsonObject { ["messages"] = pending, ["urgent"] = 0 };
        }

        lock (_gate)
        {
            if (_toolsChangedPending && result["tools"] is null && result["protocolVersion"] is null)
            {
                _toolsChangedPending = false;
                meta[ToolListRelay.MetaKey] = new JsonObject { ["added"] = new JsonArray("merge_claim"), ["removed"] = new JsonArray() };
            }
        }

        if (meta.Count > 0)
        {
            result["_meta"] = meta;
        }

        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    }

    private static HttpResponseMessage Json(JsonObject message) =>
        new(HttpStatusCode.OK) { Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json") };
}

/// <summary>Reads the JSON-RPC messages of an answer (JSON or event stream).</summary>
public static class Rpc
{
    public static string Text(JsonElement message) =>
        message.TryGetProperty("result", out var r) && r.TryGetProperty("content", out var c) && c.GetArrayLength() > 0
            ? c[0].GetProperty("text").GetString() ?? ""
            : message.TryGetProperty("error", out var e) ? "error: " + e.GetProperty("message").GetString() : "";

    public static JsonElement? Meta(JsonElement message, string key) =>
        message.TryGetProperty("result", out var r) && r.TryGetProperty("_meta", out var m) && m.TryGetProperty(key, out var v) ? v : null;
}
