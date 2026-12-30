using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Coordboard.Client;

namespace Coord.Client.Tests.Conformance;

/// <summary>
/// CB-408: one MCP host the suite drives. <see cref="Transport"/> is how the app reaches the client (SOP 05, link): Claude
/// Code, Kilo Code and Antigravity through the stdio shim (<c>coordboard-client mcp &lt;handle&gt;</c>; Claude Code since
/// CB-905), and a Claude Code linked before CB-905 over the daemon's local Streamable HTTP endpoint (claude-code-http).
/// <see cref="ToolTimeoutSeconds"/> is the host's own tool-call timeout,
/// which the board's bounded board_wait stays under (CB-403).
/// </summary>
public sealed record McpHost(string Name, string Transport, string ClientName, int ToolTimeoutSeconds, string Settings)
{
    public override string ToString() => Name;

    /// <summary>The hosts of the support matrix (docs/user/mcp-hosts.md); ClientName is what each sends as clientInfo.name.</summary>
    public static readonly McpHost[] All =
    [
        // CB-905: link writes Claude Code the stdio shim too (an HTTP server is connected once, never retried after a
        // client restart). The HTTP endpoint stays for a .mcp.json from an older link until it is linked again.
        new("claude-code", "stdio", "claude-code", 600, ".mcp.json (command coordboard-client mcp <handle>)"),
        new("claude-code-http", "http", "claude-code", 600, ".mcp.json from a link before CB-905 (url http://127.0.0.1:<port>/agents/<handle>/mcp)"),
        new("kilo-code", "stdio", "kilo-code", 60, "kilo.json (command coordboard-client mcp <handle>)"),
        new("antigravity", "stdio", "antigravity-client", 30, "~/.gemini/antigravity/mcp_config.json (mcp <handle> --workspace <folder>)"),
    ];
}

/// <summary>
/// Between the host and the daemon: the daemon can be killed (connection refused until it is back, then it is a new
/// daemon process: <see cref="Target"/> is replaced), and single requests can fail to connect (<see cref="FailNext"/>).
/// </summary>
public sealed class DaemonLink : HttpMessageHandler
{
    private int _failNext;

    public HttpMessageHandler? Target { get; set; }

    /// <summary>The next <paramref name="requests"/> requests fail to connect (a dropped local connection).</summary>
    public void FailNext(int requests) => Interlocked.Exchange(ref _failNext, requests);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Target is not { } target)
        {
            throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused (the coordboard client is not running)");
        }

        if (Interlocked.Decrement(ref _failNext) >= 0)
        {
            throw new HttpRequestException(HttpRequestError.ConnectionError, "connection reset (dropped)");
        }

        Interlocked.CompareExchange(ref _failNext, 0, -1);
        using var invoker = new HttpMessageInvoker(target, disposeHandler: false);
        return invoker.SendAsync(request, cancellationToken);
    }
}

/// <summary>A connected host session: requests by method, and the notifications the host was sent.</summary>
public interface IHostSession : IAsyncDisposable
{
    /// <summary>The answer to a request (a result or an error), or an error message the host would show.</summary>
    Task<JsonElement> RequestAsync(string method, object? parameters = null, TimeSpan? timeout = null);

    /// <summary>The next server notification the host got (e.g. notifications/tools/list_changed), or null.</summary>
    Task<string?> NotificationAsync(TimeSpan wait);
}

/// <summary>Claude Code: POSTs to /agents/{handle}/mcp with the agent secret, keeps Mcp-Session-Id, holds the GET stream.</summary>
public sealed class HttpHostSession : IHostSession
{
    private readonly HttpClient _http;
    private readonly string _url;
    private readonly string _secret;
    private readonly McpHost _host;
    private readonly Channel<string> _notifications = Channel.CreateUnbounded<string>();
    private CancellationTokenSource _stop = new();
    private int _nextId;
    private Task? _stream;

    public HttpHostSession(HttpClient http, string url, string secret, McpHost host)
    {
        _http = http;
        _url = url;
        _secret = secret;
        _host = host;
    }

    public string? SessionId { get; private set; }

    /// <summary>The id of the last event the GET stream delivered (for a resume).</summary>
    public string? LastEventId { get; private set; }

    public async Task ConnectAsync()
    {
        var init = await RequestAsync("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = _host.ClientName, version = "suite" } });
        if (init.TryGetProperty("error", out _))
        {
            throw new InvalidOperationException("initialize failed: " + init);
        }

        OpenStream();
    }

    /// <summary>Opens the standalone GET stream (MCP Streamable HTTP), resuming after <paramref name="lastEventId"/>.</summary>
    public void OpenStream(string? lastEventId = null) => _stream = Task.Run(() => ReadStreamAsync(lastEventId, _stop.Token));

    private async Task ReadStreamAsync(string? lastEventId, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
            req.Headers.Add("Mcp-Session-Id", SessionId);
            if (lastEventId is not null)
            {
                req.Headers.Add("Last-Event-ID", lastEventId);
            }

            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            await using var body = await res.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(body);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("id:", StringComparison.Ordinal))
                {
                    LastEventId = line[3..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    await _notifications.Writer.WriteAsync(line[5..].Trim(), ct);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or HttpRequestException or ObjectDisposedException)
        {
            // the stream ends with the session or the daemon (a killed daemon disposes it mid-read)
        }
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters = null, TimeSpan? timeout = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });
        using var req = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        if (SessionId is not null)
        {
            req.Headers.Add("Mcp-Session-Id", SessionId);
        }

        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(20));
        try
        {
            using var res = await _http.SendAsync(req, cts.Token);
            if (res.Headers.TryGetValues("Mcp-Session-Id", out var sid))
            {
                SessionId = sid.First();
            }

            var text = await res.Content.ReadAsStringAsync(cts.Token);
            if (res.StatusCode != HttpStatusCode.OK)
            {
                return Error($"HTTP {(int)res.StatusCode}: {text}");
            }

            // The answer is the message with this request's id (an event stream may carry progress first).
            foreach (var m in McpStdioCommand.Messages(text, res.Content.Headers.ContentType?.MediaType))
            {
                using var doc = JsonDocument.Parse(m);
                if (doc.RootElement.TryGetProperty("id", out var mid) && mid.ValueKind == JsonValueKind.Number && mid.GetInt32() == id)
                {
                    return doc.RootElement.Clone();
                }
            }

            return Error("no answer for request " + id);
        }
        catch (HttpRequestException e)
        {
            return Error(e.Message);
        }
    }

    /// <summary>
    /// Sends a request whose answer is an event stream and drops the connection after the first event (a host restart or
    /// a network drop mid-call): the answer's event id, for a resume.
    /// </summary>
    public async Task<string?> RequestAndDropAsync(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });
        using var req = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        req.Headers.Accept.ParseAdd("text/event-stream");
        req.Headers.Add("Mcp-Session-Id", SessionId);
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        await using var body = await res.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(body);
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("id:", StringComparison.Ordinal))
            {
                return line[3..].Trim(); // drop here: the rest of the answer is left unread
            }
        }

        return null;
    }

    public async Task<string?> NotificationAsync(TimeSpan wait)
    {
        using var cts = new CancellationTokenSource(wait);
        try
        {
            while (true)
            {
                var data = await _notifications.Reader.ReadAsync(cts.Token);
                if (data.Contains("\"method\"", StringComparison.Ordinal) && !data.Contains("\"id\"", StringComparison.Ordinal))
                {
                    return data;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Every data line the GET stream delivered since the last read (results replayed after a resume, too).</summary>
    public async Task<string?> StreamDataAsync(Func<string, bool> match, TimeSpan wait)
    {
        using var cts = new CancellationTokenSource(wait);
        try
        {
            while (true)
            {
                var data = await _notifications.Reader.ReadAsync(cts.Token);
                if (match(data))
                {
                    return data;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Closes the GET stream (as a host does before resuming it).</summary>
    public async Task CloseStreamAsync()
    {
        await _stop.CancelAsync();
        if (_stream is not null)
        {
            await _stream;
        }

        _stop.Dispose();
        _stop = new CancellationTokenSource();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_stream is not null)
        {
            await _stream;
        }

        _stop.Dispose();
    }

    private static JsonElement Error(string message) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new { jsonrpc = "2.0", error = new { code = -32000, message } })).RootElement.Clone();
}

/// <summary>
/// Kilo Code / Antigravity: the app writes JSON-RPC lines to the stdio shim and reads its lines back; the shim
/// (<see cref="McpStdioCommand.PumpAsync(HttpClient, McpStdioCommand.Connection, TextReader, TextWriter, TextWriter, CancellationToken, Func{string?}?, int?, Func{bool}?, Func{int?}?, Func{string, CancellationToken, Task}?)"/>)
/// posts them to the daemon's endpoint.
/// </summary>
public sealed class StdioHostSession : IHostSession
{
    private readonly Channel<string> _in = Channel.CreateUnbounded<string>();
    private readonly Channel<string> _out = Channel.CreateUnbounded<string>();
    private readonly List<string> _pendingNotifications = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly McpHost _host;
    private readonly Task _pump;
    private int _nextId;

    /// <summary>Starts the shim; <paramref name="attached"/> false while the agent is not attached (every call gets the reason).</summary>
    public StdioHostSession(HttpClient http, string url, string secret, McpHost host, Func<bool>? attached = null)
    {
        _host = host;
        McpStdioCommand.Connection connection = (_, _) =>
            Task.FromResult<(string, string)?>(attached is null || attached() ? (url, secret) : null);
        _pump = Task.Run(() => McpStdioCommand.PumpAsync(http, connection, new ChannelReaderText(_in.Reader), new ChannelWriterText(_out.Writer),
            TextWriter.Null, _stop.Token, () => "the coordboard client is not running", 7788));
    }

    public async Task ConnectAsync()
    {
        var init = await RequestAsync("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = _host.ClientName, version = "suite" } });
        if (init.TryGetProperty("error", out _))
        {
            throw new InvalidOperationException("initialize failed: " + init);
        }
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters = null, TimeSpan? timeout = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        await _in.Writer.WriteAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } }));
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(20));
        while (true)
        {
            var line = await _out.Reader.ReadAsync(cts.Token);
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("id", out var mid) && mid.ValueKind == JsonValueKind.Number && mid.GetInt32() == id)
            {
                return doc.RootElement.Clone();
            }

            if (doc.RootElement.TryGetProperty("method", out _))
            {
                lock (_pendingNotifications)
                {
                    _pendingNotifications.Add(line);
                }
            }
        }
    }

    public async Task<string?> NotificationAsync(TimeSpan wait)
    {
        lock (_pendingNotifications)
        {
            if (_pendingNotifications.Count > 0)
            {
                var first = _pendingNotifications[0];
                _pendingNotifications.RemoveAt(0);
                return first;
            }
        }

        using var cts = new CancellationTokenSource(wait);
        try
        {
            while (true)
            {
                var line = await _out.Reader.ReadAsync(cts.Token);
                if (line.Contains("\"method\"", StringComparison.Ordinal))
                {
                    return line;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _in.Writer.TryComplete();
        await _stop.CancelAsync();
        try
        {
            await _pump;
        }
        catch (OperationCanceledException)
        {
            // stopped
        }

        _stop.Dispose();
    }

    private sealed class ChannelReaderText(ChannelReader<string> reader) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await reader.ReadAsync(cancellationToken);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public override Task<string?> ReadLineAsync() => ReadLineAsync(CancellationToken.None).AsTask();
    }

    private sealed class ChannelWriterText(ChannelWriter<string> writer) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\n')
            {
                writer.TryWrite(_line.ToString().TrimEnd('\r'));
                _line.Clear();
            }
            else
            {
                _line.Append(value);
            }
        }

        public override void WriteLine(string? value) => writer.TryWrite(value ?? "");

        public override Task WriteLineAsync(string? value)
        {
            writer.TryWrite(value ?? "");
            return Task.CompletedTask;
        }

        public override Task FlushAsync() => Task.CompletedTask;

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
