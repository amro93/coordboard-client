using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// <c>coordboard-client mcp &lt;handle&gt;</c> (SOP 05 step 5): a stdio MCP server for agent apps the PO runs interactively
/// (Claude Code, Kilo Code, Antigravity). It attaches the agent through the running client, exactly like <c>run</c> with
/// its own process as the owner, then forwards each JSON-RPC message from stdin to the client's MCP proxy with the local
/// token and writes the answers to stdout. The token never leaves this process: no settings file, no environment
/// variable the app can show. Logs go to stderr only (stdout is the protocol).
/// </summary>
public static class McpStdioCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextReader input, TextWriter output, TextWriter log, CancellationToken ct = default)
    {
        var handle = args.FirstOrDefault(a => !a.StartsWith('-') && a != Option(args, "--config"));
        if (handle is null)
        {
            await log.WriteLineAsync("usage: coordboard-client mcp <handle> [--config <client.json>]").ConfigureAwait(false);
            return 2;
        }

        // CB-331: the stdio server stays up whatever happens to the attach. It takes over an earlier session of the
        // agent on this device once, at start; later it re-attaches (never taking over) when the client restarted or
        // was not running yet, and answers each call with the reason while it can't.
        await using var attacher = new LocalAttacher(config.Current.Port, handle, log);
        await attacher.TryAttachAsync(takeover: true, wait: TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

        var exit = 0;
        try
        {
            using var proxy = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            await PumpAsync(proxy, attacher.ConnectionAsync, input, output, log, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            exit = 1;
        }
        finally
        {
            attacher.ExitCode = exit;
        }

        return exit;
    }

    /// <summary>The local token and MCP URL of the current attach, or null with the reason (CB-331).</summary>
    public delegate Task<(string Url, string Token)?> Connection(bool renew, CancellationToken ct);

    /// <summary>Forwards with a fixed token (no re-attach). Public for tests.</summary>
    public static Task PumpAsync(HttpClient http, string mcpUrl, string token, TextReader input, TextWriter output, TextWriter log, CancellationToken ct = default) =>
        PumpAsync(http, (renew, _) => Task.FromResult<(string, string)?>(renew ? null : (mcpUrl, token)), input, output, log, ct);

    /// <summary>
    /// Forwards newline-delimited JSON-RPC messages (MCP stdio transport) to the streamable HTTP endpoint and writes each
    /// answer as one line. Keeps the MCP session id the server hands out. Public for tests.
    /// </summary>
    public static async Task PumpAsync(HttpClient http, Connection connection, TextReader input, TextWriter output, TextWriter log, CancellationToken ct = default)
    {
        string? session = null;
        while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            HttpResponseMessage? response = null;
            string? failure = null;
            string? refused = null;
            for (var attempt = 0; attempt < 2 && response is null; attempt++)
            {
                // attempt 1: our local token was refused (the client restarted, or another session took the agent over).
                var conn = await connection(attempt > 0, ct).ConfigureAwait(false);
                if (conn is not { } c)
                {
                    failure = attempt == 0
                        ? "This agent is not attached to the coordboard client yet (is it running? is the agent homed on this device?). Try again shortly."
                        : $"The board refused the call (401): {Trim(refused ?? "")}. This session's board connection ended: another session of this agent took it over, or the coordboard client restarted and this agent is attached elsewhere. Restart this app to take it back.";
                    break;
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, c.Url) { Content = new StringContent(line, Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.Token);
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.Accept.ParseAdd("text/event-stream");
                if (session is not null)
                {
                    request.Headers.Add("Mcp-Session-Id", session);
                }

                HttpResponseMessage sent;
                try
                {
                    sent = await http.SendAsync(request, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException e)
                {
                    await log.WriteLineAsync($"board unreachable: {e.Message}").ConfigureAwait(false);
                    failure = "The coordboard client is not reachable right now. Try again shortly.";
                    break;
                }

                if (sent.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
                {
                    await log.WriteLineAsync("local token refused: re-attaching").ConfigureAwait(false);
                    refused = await sent.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    sent.Dispose();
                    continue;
                }

                response = sent;
            }

            if (response is null)
            {
                await WriteErrorAsync(output, line, failure ?? "The board call failed.").ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
                {
                    session = ids.FirstOrDefault() ?? session;
                }

                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    await log.WriteLineAsync($"board answered {(int)response.StatusCode}").ConfigureAwait(false);
                    await WriteErrorAsync(output, line, $"The board refused the call ({(int)response.StatusCode}): {Trim(body)}").ConfigureAwait(false);
                    continue;
                }

                foreach (var message in Messages(body, response.Content.Headers.ContentType?.MediaType))
                {
                    await output.WriteLineAsync(message).ConfigureAwait(false);
                }

                await output.FlushAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The JSON-RPC messages in an answer: a JSON body, or the <c>data:</c> lines of an event stream. Empty for 202.</summary>
    public static IEnumerable<string> Messages(string body, string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            yield break;
        }

        if (mediaType == "text/event-stream" || body.TrimStart().StartsWith("event:", StringComparison.Ordinal) || body.TrimStart().StartsWith("data:", StringComparison.Ordinal))
        {
            var data = new StringBuilder();
            foreach (var raw in body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (raw.StartsWith("data:", StringComparison.Ordinal))
                {
                    data.Append(raw[5..].TrimStart());
                }
                else if (raw.Length == 0 && data.Length > 0)
                {
                    yield return data.ToString();
                    data.Clear();
                }
            }

            if (data.Length > 0)
            {
                yield return data.ToString();
            }

            yield break;
        }

        // One line per message on stdio: compact the JSON.
        using var doc = JsonDocument.Parse(body);
        yield return JsonSerializer.Serialize(doc.RootElement);
    }

    /// <summary>A JSON-RPC error answer for a request (notifications get none).</summary>
    private static async Task WriteErrorAsync(TextWriter output, string requestLine, string message)
    {
        JsonElement id;
        try
        {
            using var doc = JsonDocument.Parse(requestLine);
            if (!doc.RootElement.TryGetProperty("id", out var found))
            {
                return;
            }

            id = found.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        var error = new { jsonrpc = "2.0", id, error = new { code = -32000, message } };
        await output.WriteLineAsync(JsonSerializer.Serialize(error)).ConfigureAwait(false);
        await output.FlushAsync().ConfigureAwait(false);
    }

    private static string Trim(string body) => body.Length <= 300 ? body : body[..300];

    private static string? Option(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }
}
