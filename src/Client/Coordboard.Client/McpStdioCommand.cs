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

        var port = config.Current.Port;
        var cliSecret = await CredentialStoreFactory.CreateForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        if (cliSecret is null)
        {
            await log.WriteLineAsync($"coordboard-client is not running on port {port}. Start it first.").ConfigureAwait(false);
            return 3;
        }

        using var local = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        local.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, cliSecret);
        using var attach = await local.PostAsJsonAsync("/api/local/attach", new AttachRequest(handle, Environment.ProcessId), ct).ConfigureAwait(false);
        if (!attach.IsSuccessStatusCode)
        {
            await log.WriteLineAsync($"attach refused: {await attach.Content.ReadAsStringAsync(ct).ConfigureAwait(false)}").ConfigureAwait(false);
            return 4;
        }

        var info = await attach.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
        var runId = info.GetProperty("runId").GetGuid();
        var token = info.GetProperty("token").GetString()!;
        var mcpUrl = info.GetProperty("mcpUrl").GetString()!;
        await log.WriteLineAsync($"{handle} attached; board tools through {mcpUrl}").ConfigureAwait(false);

        var exit = 0;
        try
        {
            using var proxy = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            await PumpAsync(proxy, mcpUrl, token, input, output, log, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            exit = 1;
        }
        finally
        {
            using var _ = await local.PostAsJsonAsync($"/api/local/attach/{runId}/end", new DetachRequest(exit), CancellationToken.None).ConfigureAwait(false);
        }

        return exit;
    }

    /// <summary>
    /// Forwards newline-delimited JSON-RPC messages (MCP stdio transport) to the streamable HTTP endpoint and writes each
    /// answer as one line. Keeps the MCP session id the server hands out. Public for tests.
    /// </summary>
    public static async Task PumpAsync(HttpClient http, string mcpUrl, string token, TextReader input, TextWriter output, TextWriter log, CancellationToken ct = default)
    {
        string? session = null;
        while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, mcpUrl) { Content = new StringContent(line, Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (session is not null)
            {
                request.Headers.Add("Mcp-Session-Id", session);
            }

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                await log.WriteLineAsync($"board unreachable: {e.Message}").ConfigureAwait(false);
                await WriteErrorAsync(output, line, "The coordboard client is not reachable right now. Try again shortly.").ConfigureAwait(false);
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
