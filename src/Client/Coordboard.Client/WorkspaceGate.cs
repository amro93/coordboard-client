using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Coordboard.Client;

/// <summary>
/// CB-412: <c>coordboard-client mcp &lt;handle&gt; --workspace &lt;folder&gt;</c>. An app whose MCP config is global (Antigravity)
/// starts every agent's server in every window. The gate answers <c>initialize</c> itself, asks the app for its workspace
/// roots (<c>roots/list</c>) and lets the server attach only in the agent's own window:
/// <list type="bullet">
/// <item><b>Match</b> (a root is the workspace or inside it): attach with takeover, initialize upstream, forward everything,
/// then tell the app the tools changed.</item>
/// <item><b>Mismatch</b>: never attach. <c>tools/list</c> is empty and calls answer "not this window's agent".</item>
/// <item><b>Unknown</b> (no roots support, no answer): the working directory decides; if it doesn't match either, attach
/// without takeover, so this window never steals the agent from the window that has it.</item>
/// </list>
/// </summary>
public sealed class WorkspaceGate
{
    public enum Decision { Pending, Match, Mismatch, Unknown }

    public const string RootsRequestId = "cb-roots";
    public const string UpstreamInitId = "cb-init";

    private readonly string _handle;
    private readonly string _workspace;
    private readonly TextWriter _output;
    private readonly TextWriter _log;
    private readonly Func<bool, CancellationToken, Task<bool>> _attach;
    private readonly Channel<string> _forward = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly List<string> _held = [];
    private readonly TimeSpan _rootsTimeout;
    private string? _initializeLine;
    private bool _clientHasRoots;
    private bool _answeredEmptyTools;
    private CancellationTokenSource? _timeout;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public WorkspaceGate(string handle, string workspace, TextWriter output, TextWriter log,
        Func<bool, CancellationToken, Task<bool>> attach, TimeSpan? rootsTimeout = null)
    {
        _handle = handle;
        _workspace = Normalize(workspace);
        _output = output;
        _log = log;
        _attach = attach;
        _rootsTimeout = rootsTimeout ?? TimeSpan.FromSeconds(5);
    }

    public Decision State { get; private set; } = Decision.Pending;

    /// <summary>What the pump reads: the app's messages, once this window is the agent's (plus the upstream initialize).</summary>
    public TextReader Forwarded => new ChannelTextReader(_forward.Reader);

    /// <summary>Reads the app's stdin until it closes. Completes <see cref="Forwarded"/> at the end.</summary>
    public async Task RunAsync(TextReader input, CancellationToken ct = default)
    {
        try
        {
            while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    await HandleAsync(line, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _forward.Writer.TryComplete();
        }
    }

    public async Task HandleAsync(string line, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await HandleCoreAsync(line, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task HandleCoreAsync(string line, CancellationToken ct)
    {
        if (State == Decision.Pending)
        {
            // Trace the handshake until the decision (method and id only), so a host that never connects can be explained.
            await _log.WriteLineAsync($"<- {Describe(line)}").ConfigureAwait(false);
        }

        if (State is Decision.Match or Decision.Unknown)
        {
            await _forward.Writer.WriteAsync(line, ct).ConfigureAwait(false);
            return;
        }

        JsonObject? msg;
        try
        {
            msg = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        if (msg is null)
        {
            return;
        }

        var method = msg["method"]?.GetValue<string>();
        var id = msg["id"];

        // The app's answer to our roots/list.
        if (method is null && id is JsonValue v && v.TryGetValue<string>(out var sid) && sid == RootsRequestId)
        {
            var roots = (msg["result"]?["roots"] as JsonArray)?.Select(r => r?["uri"]?.GetValue<string>()).OfType<string>().ToList() ?? [];
            await DecideCoreAsync(roots.Count == 0 && msg["error"] is not null ? null : roots, ct).ConfigureAwait(false);
            return;
        }

        switch (method)
        {
            case "initialize":
                _initializeLine = line;
                _clientHasRoots = msg["params"]?["capabilities"]?["roots"] is not null;
                var version = msg["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18";
                await WriteAsync(Result(id, new JsonObject
                {
                    ["protocolVersion"] = version,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
                    ["serverInfo"] = new JsonObject { ["name"] = $"coordboard ({_handle})", ["version"] = "1" },
                    ["instructions"] = $"Board tools for agent {_handle}; available in the window whose workspace is {_workspace}.",
                })).ConfigureAwait(false);
                // Some hosts (Antigravity's agent hub) never send notifications/initialized: decide by the deadline anyway,
                // so held calls are never stuck.
                StartTimeout(ct);
                return;
            case "notifications/initialized":
                if (_clientHasRoots)
                {
                    await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = RootsRequestId, ["method"] = "roots/list" }.ToJsonString()).ConfigureAwait(false);
                    StartTimeout(ct);
                }
                else
                {
                    await DecideCoreAsync(null, ct).ConfigureAwait(false);
                }

                return;
            case "notifications/roots/list_changed" when State == Decision.Mismatch && _clientHasRoots:
                // The window opened another folder: ask again.
                State = Decision.Pending;
                await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = RootsRequestId, ["method"] = "roots/list" }.ToJsonString()).ConfigureAwait(false);
                StartTimeout(ct);
                return;
            case "ping":
                await WriteAsync(Result(id, new JsonObject())).ConfigureAwait(false);
                return;
        }

        if (id is null)
        {
            return; // other notifications: nothing to do before attaching
        }

        if (State == Decision.Pending && _initializeLine is null)
        {
            // Before initialize (Antigravity 2.36's hub opens with server/discover): "method not found" makes the host
            // fall back to initialize, as the board's own server would answer.
            await WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
            }.ToJsonString()).ConfigureAwait(false);
            return;
        }

        if (State == Decision.Pending)
        {
            _held.Add(line); // answered once the gate decides
            return;
        }

        await AnswerAsMismatchAsync(method, id).ConfigureAwait(false);
    }

    private void StartTimeout(CancellationToken ct)
    {
        _timeout?.Cancel();
        _timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _timeout.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_rootsTimeout, token).ConfigureAwait(false);
                if (State == Decision.Pending)
                {
                    // ct, not token: deciding cancels this timer, which must not abort the forwarding it starts.
                    await DecideAsync(null, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    /// <summary>roots = null: the app gave none (no support or no answer); the working directory decides.</summary>
    public async Task DecideAsync(IReadOnlyList<string>? roots, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DecideCoreAsync(roots, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task DecideCoreAsync(IReadOnlyList<string>? roots, CancellationToken ct)
    {
        if (State != Decision.Pending)
        {
            return;
        }

        _timeout?.Cancel();
        if (roots is not null)
        {
            State = roots.Any(r => Inside(UriToPath(r), _workspace)) ? Decision.Match : Decision.Mismatch;
            await _log.WriteLineAsync($"{_handle}: window roots [{string.Join(", ", roots)}] {(State == Decision.Match ? "match" : "don't match")} {_workspace}").ConfigureAwait(false);
        }
        else
        {
            State = Inside(Normalize(Environment.CurrentDirectory), _workspace) ? Decision.Match : Decision.Unknown;
            await _log.WriteLineAsync($"{_handle}: no workspace roots from the app; working directory {(State == Decision.Match ? "matches" : "doesn't match")}: attach {(State == Decision.Match ? "with" : "without")} takeover").ConfigureAwait(false);
        }

        if (State == Decision.Mismatch)
        {
            foreach (var held in _held)
            {
                var m = JsonNode.Parse(held) as JsonObject;
                await AnswerAsMismatchAsync(m?["method"]?.GetValue<string>(), m?["id"]).ConfigureAwait(false);
            }

            _held.Clear();
            return;
        }

        await _attach(State == Decision.Match, ct).ConfigureAwait(false);
        if (_initializeLine is not null && JsonNode.Parse(_initializeLine) is JsonObject init)
        {
            init["id"] = UpstreamInitId; // the app already has its initialize answer: this one is swallowed (FilteringWriter)
            await _forward.Writer.WriteAsync(init.ToJsonString(), ct).ConfigureAwait(false);
            await _forward.Writer.WriteAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", ct).ConfigureAwait(false);
        }

        foreach (var held in _held)
        {
            await _forward.Writer.WriteAsync(held, ct).ConfigureAwait(false);
        }

        _held.Clear();
        if (_answeredEmptyTools)
        {
            await WriteAsync("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""").ConfigureAwait(false);
        }
    }

    private async Task AnswerAsMismatchAsync(string? method, JsonNode? id)
    {
        if (method == "tools/list")
        {
            _answeredEmptyTools = true;
            await WriteAsync(Result(id, new JsonObject { ["tools"] = new JsonArray() })).ConfigureAwait(false);
        }
        else if (method is "resources/list" or "prompts/list" or "resources/templates/list")
        {
            var key = method == "resources/templates/list" ? "resourceTemplates" : method.Split('/')[0];
            await WriteAsync(Result(id, new JsonObject { [key] = new JsonArray() })).ConfigureAwait(false);
        }
        else
        {
            await WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32000, ["message"] = $"coordboard: this window is not {_handle}'s workspace ({_workspace}); its board tools work only there." },
            }.ToJsonString()).ConfigureAwait(false);
        }
    }

    private static string Result(JsonNode? id, JsonObject result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result }.ToJsonString();

    private static string Describe(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is JsonObject o)
            {
                return $"{o["method"]?.GetValue<string>() ?? "(response)"} id={o["id"]?.ToJsonString() ?? "-"}";
            }
        }
        catch (JsonException)
        {
        }

        return $"non-JSON line ({line.Length} chars): {(line.Length > 40 ? line[..40] : line)}";
    }

    private async Task WriteAsync(string line)
    {
        if (State == Decision.Pending)
        {
            await _log.WriteLineAsync($"-> {Describe(line)}").ConfigureAwait(false);
        }

        await _output.WriteLineAsync(line).ConfigureAwait(false);
        await _output.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>A root URI (file:///d%3A/Repos/x) or path as a normalized full path.</summary>
    public static string UriToPath(string root)
    {
        // VS Code-style hosts send file:///d%3A/Repos/x (encoded drive colon), which System.Uri doesn't map to D:\Repos\x.
        var s = root.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? root[5..] : root;
        s = Uri.UnescapeDataString(s);
        if (s.StartsWith("//", StringComparison.Ordinal))
        {
            s = s[2..]; // authority (empty for local files)
            var slash = s.IndexOf('/');
            s = slash > 0 && !s[..slash].Contains(':', StringComparison.Ordinal) ? s[slash..] : s; // drop a host, keep the path
        }

        if (s.Length >= 3 && s[0] == '/' && char.IsAsciiLetter(s[1]) && s[2] == ':')
        {
            s = s[1..]; // /d:/x -> d:/x
        }

        if (OperatingSystem.IsWindows())
        {
            s = s.Replace('/', '\\');
            if (s.Length >= 2 && s[1] == ':')
            {
                s = char.ToUpperInvariant(s[0]) + s[1..];
            }
        }

        return Normalize(s);
    }

    public static string Normalize(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }

        return path.TrimEnd('\\', '/');
    }

    /// <summary>True when <paramref name="path"/> is the workspace or a folder inside it.</summary>
    public static bool Inside(string path, string workspace)
    {
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(path, workspace, cmp)
            || path.StartsWith(workspace + Path.DirectorySeparatorChar, cmp)
            || path.StartsWith(workspace + '/', cmp);
    }

}

/// <summary>The lines a gate lets through to the pump, read like a stream.</summary>
internal sealed class ChannelTextReader(ChannelReader<string> reader) : TextReader
{
    public override async ValueTask<string?> ReadLineAsync(CancellationToken ct) =>
        await reader.WaitToReadAsync(ct).ConfigureAwait(false) && reader.TryRead(out var line) ? line : null;

    public override Task<string?> ReadLineAsync() => ReadLineAsync(CancellationToken.None).AsTask();
}

/// <summary>
/// The writer the app reads: one line at a time (the gate and the pump both write) and without the answer to the gate's
/// own upstream <c>initialize</c> (the app already has its initialize answer).
/// </summary>
public sealed class FilteringWriter(TextWriter inner) : TextWriter
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public override System.Text.Encoding Encoding => inner.Encoding;

    public override async Task WriteLineAsync(string? value)
    {
        if (value is not null && value.Contains(WorkspaceGate.UpstreamInitId, StringComparison.Ordinal) && IsUpstreamInitAnswer(value))
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await inner.WriteLineAsync(value).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public override void WriteLine(string? value) => WriteLineAsync(value).GetAwaiter().GetResult();

    public override Task FlushAsync() => inner.FlushAsync();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    private static bool IsUpstreamInitAnswer(string line)
    {
        try
        {
            return JsonNode.Parse(line) is JsonObject o && o["method"] is null && o["id"] is JsonValue v && v.TryGetValue<string>(out var s) && s == WorkspaceGate.UpstreamInitId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gate.Dispose();
        }

        base.Dispose(disposing);
    }
}
