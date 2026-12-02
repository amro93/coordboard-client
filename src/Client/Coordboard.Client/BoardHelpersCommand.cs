using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coordboard.Client;

/// <summary>
/// CB-499 (sop-v2/03 §4, 05 §5): CLI helpers <c>board-ack</c> and <c>board-context</c> for supervised
/// CLIs without MCP support. Calls the board MCP endpoint (<c>COORDBOARD_MCP_URL</c>) directly with the
/// per-task agent token (<c>COORDBOARD_AGENT_TOKEN</c>).
/// </summary>
public static class BoardHelpersCommand
{
    public static Task<int> ExecuteAckAsync(
        string[] args, TextWriter stdout, TextWriter stderr,
        HttpClient? http = null, IReadOnlyDictionary<string, string?>? env = null, CancellationToken ct = default)
    {
        var (mcpUrl, token, rest) = ParseCommon(args, env);
        var outcome = Option(rest, "--outcome");
        var summary = Option(rest, "--summary");

        // Also support positional: board-ack done|blocked "summary..."
        var positional = PositionalArgs(rest);
        if (string.IsNullOrWhiteSpace(outcome) && positional.Count > 0) outcome = positional[0];
        if (string.IsNullOrWhiteSpace(summary) && positional.Count > 1) summary = string.Join(' ', positional.Skip(1));

        outcome = (outcome ?? "").Trim().ToLowerInvariant();
        if (outcome is not ("done" or "blocked"))
        {
            stderr.WriteLine("Usage: coordboard-client board-ack --outcome done|blocked --summary \"...\" [--mcp-url URL] [--token JWT]");
            return Task.FromResult(2);
        }

        if (string.IsNullOrWhiteSpace(summary))
        {
            stderr.WriteLine("board-ack requires --summary \"...\"");
            return Task.FromResult(2);
        }

        return CallToolAsync(mcpUrl, token, "board_ack", new { outcome, summary = summary.Trim() }, stdout, stderr, http, ct);
    }

    public static Task<int> ExecuteContextAsync(
        string[] args, TextWriter stdout, TextWriter stderr,
        HttpClient? http = null, IReadOnlyDictionary<string, string?>? env = null, CancellationToken ct = default)
    {
        var (mcpUrl, token, _) = ParseCommon(args, env);
        return CallToolAsync(mcpUrl, token, "board_context", new { }, stdout, stderr, http, ct);
    }

    private static async Task<int> CallToolAsync(
        string? mcpUrl, string? token, string tool, object arguments,
        TextWriter stdout, TextWriter stderr, HttpClient? http, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mcpUrl))
        {
            stderr.WriteLine("COORDBOARD_MCP_URL is not set (pass --mcp-url or run inside a supervised task).");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            stderr.WriteLine("COORDBOARD_AGENT_TOKEN is not set (pass --token or run inside a supervised task).");
            return 2;
        }

        using var ownedClient = http is null ? new HttpClient() : null;
        var client = http ?? ownedClient!;

        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = tool, arguments },
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, mcpUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            stderr.WriteLine($"{tool} failed ({(int)resp.StatusCode}): {ExtractError(body) ?? resp.ReasonPhrase}");
            return 1;
        }

        try
        {
            var root = JsonNode.Parse(body);
            if (root?["error"] is JsonObject err)
            {
                stderr.WriteLine($"{tool} error: {err["message"]?.GetValue<string>() ?? body}");
                return 1;
            }

            var result = root?["result"] as JsonObject;
            var text = result?["content"]?[0]?["text"]?.GetValue<string>() ?? body;
            var isError = result?["isError"]?.GetValue<bool>() ?? false;
            if (isError)
            {
                stderr.WriteLine(text);
                return 1;
            }

            stdout.WriteLine(text);
            return 0;
        }
        catch (JsonException)
        {
            stdout.WriteLine(body);
            return 0;
        }
    }

    private static string? ExtractError(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            return node?["error"]?["message"]?.GetValue<string>()
                ?? node?["error"]?.GetValue<string>()
                ?? (string.IsNullOrWhiteSpace(body) ? null : body);
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(body) ? null : body;
        }
    }

    private static (string? McpUrl, string? Token, string[] Args) ParseCommon(string[] args, IReadOnlyDictionary<string, string?>? env)
    {
        var mcpUrl = Option(args, "--mcp-url") ?? Env(env, "COORDBOARD_MCP_URL");
        var token = Option(args, "--token") ?? Env(env, "COORDBOARD_AGENT_TOKEN");
        return (mcpUrl, token, args);
    }

    private static string? Env(IReadOnlyDictionary<string, string?>? env, string key) =>
        env is not null
            ? (env.TryGetValue(key, out var v) ? v : null)
            : Environment.GetEnvironmentVariable(key);

    private static string? Option(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static List<string> PositionalArgs(string[] args)
    {
        var list = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                i++; // skip option value
                continue;
            }

            list.Add(args[i]);
        }

        return list;
    }
}
