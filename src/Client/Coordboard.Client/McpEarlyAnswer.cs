using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Coordboard.Client;

/// <summary>
/// CB-3462: <c>coordboard-client mcp</c> answers the app's first call at once and connects to the client in the background.
/// Before, it tried for up to 20 seconds to reach the client and only then read the app's first message; with the start of
/// the program on top, the app's own limit (Claude Code: 30 seconds) could pass, and the person saw "connection timed out"
/// instead of the reason.
/// <list type="bullet">
/// <item><b>The client answers in time</b> (within <c>firstWait</c> of the app's first message): everything is forwarded,
/// as before; the app gets the board's own answer to <c>initialize</c>.</item>
/// <item><b>It does not</b>: this server answers <c>initialize</c> itself, lists no tools yet and answers each call with the
/// reason. It goes on trying; once attached it initializes upstream, forwards everything and tells the app that the tools
/// changed.</item>
/// </list>
/// </summary>
public sealed class McpEarlyAnswer
{
    /// <summary>How long the first message waits for the client before this server answers by itself.</summary>
    public static readonly TimeSpan DefaultFirstWait = TimeSpan.FromMilliseconds(1500);

    private static readonly TimeSpan RetryFrom = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryUpTo = TimeSpan.FromSeconds(30);

    private readonly string _handle;
    private readonly TextWriter _output;
    private readonly TextWriter _log;
    private readonly Func<bool, CancellationToken, Task<bool>> _attach;
    private readonly Func<string> _why;
    private readonly Func<bool> _final;
    private readonly TimeSpan _firstWait;
    private readonly TimeProvider _clock;
    private readonly Channel<string> _forward = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _initializeLine;
    private bool _answeredEmptyTools;
    private volatile string? _error;

    /// <param name="handle">The agent.</param>
    /// <param name="output">What the app reads (a <see cref="FilteringWriter"/>: the upstream initialize answer is dropped).</param>
    /// <param name="log">The decision log.</param>
    /// <param name="attach">Attaches: true the first time (it may take a session over and wait for a starting client), false
    /// for each later try. Returns whether it attached.</param>
    /// <param name="why">The whole sentence a call is answered with while not attached.</param>
    /// <param name="final">The client refused this server for good: no further try.</param>
    /// <param name="firstWait">See <see cref="DefaultFirstWait"/>.</param>
    /// <param name="clock">For tests.</param>
    public McpEarlyAnswer(string handle, TextWriter output, TextWriter log, Func<bool, CancellationToken, Task<bool>> attach,
        Func<string> why, Func<bool> final, TimeSpan? firstWait = null, TimeProvider? clock = null)
    {
        _handle = handle;
        _output = output;
        _log = log;
        _attach = attach;
        _why = why;
        _final = final;
        _firstWait = firstWait ?? DefaultFirstWait;
        _clock = clock ?? TimeProvider.System;
    }

    public enum Mode { Waiting, Local, Forwarding }

    public Mode State { get; private set; } = Mode.Waiting;

    /// <summary>What the pump reads: the app's messages once the agent is attached (after the upstream initialize, if this
    /// server had answered the app's own).</summary>
    public TextReader Forwarded => new ChannelTextReader(_forward.Reader);

    /// <summary>Connects in the background and reads the app's stdin until it closes. Completes <see cref="Forwarded"/> at the end.</summary>
    public async Task RunAsync(TextReader input, CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connect = Task.Run(() => ConnectAsync(stop.Token), CancellationToken.None);
        try
        {
            while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (State == Mode.Waiting)
                {
                    // The first message gives the client a moment: when it is up, nothing differs from a plain forward.
                    try
                    {
                        await _attached.Task.WaitAsync(_firstWait, _clock, ct).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                    }
                }

                await HandleAsync(line, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await connect.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException or JsonException)
            {
                await _log.WriteLineAsync($"{_handle}: connecting in the background ended: {e.Message}").ConfigureAwait(false);
            }

            _forward.Writer.TryComplete();
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var ok = await TryAsync(true, ct).ConfigureAwait(false);
        var delay = RetryFrom;
        while (!ok && !_final())
        {
            await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
            ok = await TryAsync(false, ct).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, RetryUpTo.Ticks));
        }

        if (!ok)
        {
            return; // refused for good: every call keeps saying why
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State == Mode.Local)
            {
                await _log.WriteLineAsync($"{_handle}: attached after the app's first call was answered; initializing upstream").ConfigureAwait(false);
                if (_initializeLine is not null && JsonNode.Parse(_initializeLine) is JsonObject init)
                {
                    init["id"] = WorkspaceGate.UpstreamInitId; // the app has its initialize answer: this one is swallowed
                    await _forward.Writer.WriteAsync(init.ToJsonString(), ct).ConfigureAwait(false);
                    await _forward.Writer.WriteAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", ct).ConfigureAwait(false);
                }

                if (_answeredEmptyTools)
                {
                    await WriteAsync("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""").ConfigureAwait(false);
                }
            }

            State = Mode.Forwarding;
            _attached.TrySetResult();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// One try. Whatever goes wrong in it (a client that accepts the connection and never answers, an unreadable answer,
    /// the credential store) is a failed try: it is logged, the calls say it, and the next try comes. Only the end of this
    /// server stops the tries.
    /// </summary>
    private async Task<bool> TryAsync(bool first, CancellationToken ct)
    {
        try
        {
            var ok = await _attach(first, ct).ConfigureAwait(false);
            _error = null;
            return ok;
        }
#pragma warning disable CA1031 // any error of one try must leave the next try possible
        catch (Exception e) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            _error = e is OperationCanceledException ? "the coordboard client did not answer in time" : $"{e.GetType().Name}: {e.Message}";
            try
            {
                await _log.WriteLineAsync($"{_handle}: the attach failed ({_error}); trying again").ConfigureAwait(false);
            }
            catch (Exception l) when (l is IOException or InvalidOperationException or ObjectDisposedException)
            {
            }

            return false;
        }
    }

    /// <summary>What a call is answered with while not attached: the last try's own error, else the attacher's reason.</summary>
    private string Why() => _error is { } e
        ? $"This agent is not attached to the coordboard client yet ({e}). Try again shortly."
        : _why();

    private async Task HandleAsync(string line, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State == Mode.Forwarding)
            {
                await _forward.Writer.WriteAsync(line, ct).ConfigureAwait(false);
                return;
            }

            if (State == Mode.Waiting)
            {
                State = Mode.Local;
                await _log.WriteLineAsync($"{_handle}: the client did not answer within {_firstWait.TotalSeconds:0.#} s; answering the app and connecting in the background").ConfigureAwait(false);
            }

            await AnswerAsync(line).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task AnswerAsync(string line)
    {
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
        if (id is null || method is null)
        {
            return; // a notification, or an answer to something this server never asked
        }

        switch (method)
        {
            case "initialize":
                _initializeLine = line;
                var version = msg["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18";
                await WriteAsync(Result(id, new JsonObject
                {
                    ["protocolVersion"] = version,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
                    ["serverInfo"] = new JsonObject { ["name"] = $"coordboard ({_handle})", ["version"] = "1" },
                    ["instructions"] = $"Board tools for agent {_handle}. They are not there yet: {Why()} The tools appear by themselves once the coordboard client is reached.",
                })).ConfigureAwait(false);
                return;
            case "ping":
                await WriteAsync(Result(id, new JsonObject())).ConfigureAwait(false);
                return;
            case "tools/list":
                _answeredEmptyTools = true;
                await WriteAsync(Result(id, new JsonObject { ["tools"] = new JsonArray() })).ConfigureAwait(false);
                return;
            case "resources/list" or "prompts/list" or "resources/templates/list":
                var key = method == "resources/templates/list" ? "resourceTemplates" : method.Split('/')[0];
                await WriteAsync(Result(id, new JsonObject { [key] = new JsonArray() })).ConfigureAwait(false);
                return;
        }

        if (_initializeLine is null)
        {
            // Before initialize (a host that opens with its own discovery call): what the board's server would answer.
            await WriteAsync(Error(id, -32601, $"Method not found: {method}")).ConfigureAwait(false);
            return;
        }

        await WriteAsync(Error(id, -32000, Why())).ConfigureAwait(false);
    }

    private static string Result(JsonNode id, JsonObject result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString();

    private static string Error(JsonNode id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString();

    private async Task WriteAsync(string line)
    {
        await _output.WriteLineAsync(line).ConfigureAwait(false);
        await _output.FlushAsync().ConfigureAwait(false);
    }
}
