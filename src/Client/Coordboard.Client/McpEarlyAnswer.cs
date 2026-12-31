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
/// <item><b>A client answers on the port, and the attach is still on its way</b> (it waits for the look at the process
/// table, which takes seconds on Windows): the first message waits on, up to <c>patientWait</c>, until the agent is attached
/// or the attach has a reason why it can't. An app reads the <c>instructions</c> of the initialize answer once, and only the board's
/// own tell an agent how to work with the board. A client that can't be reached never gets this longer wait.</item>
/// </list>
/// </summary>
public sealed class McpEarlyAnswer
{
    /// <summary>How long the first message waits for the client before this server answers by itself.</summary>
    public static readonly TimeSpan DefaultFirstWait = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// How much longer the first message waits when a coordboard client answers on the port and the first try has not
    /// ended. The look at the process table gives up after 15 seconds, and the app's own limit is 30.
    /// </summary>
    public static readonly TimeSpan DefaultPatientWait = TimeSpan.FromSeconds(17);

    private static readonly TimeSpan RetryFrom = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryUpTo = TimeSpan.FromSeconds(30);

    private readonly string _handle;
    private readonly bool _named;
    private readonly TextWriter _output;
    private readonly TextWriter _log;
    private readonly Func<bool, CancellationToken, Task<bool>> _attach;
    private readonly Func<string> _why;
    private readonly Func<bool> _final;
    private readonly TimeSpan _firstWait;
    private readonly Func<CancellationToken, Task<bool>>? _clientAnswers;
    private readonly TimeSpan _patientWait;
    private readonly Func<bool>? _reasonKnown;
    private readonly TimeProvider _clock;
    private readonly Channel<string> _forward = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstTryFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _initializeLine;
    private bool _answeredEmptyTools;
    private volatile string? _error;

    /// <param name="handle">The agent; null (CB-4427): the one agent of this computer, not known yet.</param>
    /// <param name="output">What the app reads (a <see cref="FilteringWriter"/>: the upstream initialize answer is dropped).</param>
    /// <param name="log">The decision log.</param>
    /// <param name="attach">Attaches: true the first time (it may take a session over and wait for a starting client), false
    /// for each later try. Returns whether it attached.</param>
    /// <param name="why">The whole sentence a call is answered with while not attached.</param>
    /// <param name="final">The client refused this server for good: no further try.</param>
    /// <param name="firstWait">See <see cref="DefaultFirstWait"/>.</param>
    /// <param name="clock">For tests.</param>
    /// <param name="clientAnswers">Whether a coordboard client answers on the port right now, asked once at the start and
    /// independent of the attach. Without it the first message never waits longer than <paramref name="firstWait"/>.</param>
    /// <param name="patientWait">See <see cref="DefaultPatientWait"/>.</param>
    /// <param name="reasonKnown">The attach has a reason why it can't (also while a try still goes on): no longer wait.</param>
    public McpEarlyAnswer(string? handle, TextWriter output, TextWriter log, Func<bool, CancellationToken, Task<bool>> attach,
        Func<string> why, Func<bool> final, TimeSpan? firstWait = null, TimeProvider? clock = null,
        Func<CancellationToken, Task<bool>>? clientAnswers = null, TimeSpan? patientWait = null, Func<bool>? reasonKnown = null)
    {
        _handle = handle ?? "mcp";
        _named = handle is not null;
        _output = output;
        _log = log;
        _attach = attach;
        _why = why;
        _final = final;
        _firstWait = firstWait ?? DefaultFirstWait;
        _clock = clock ?? TimeProvider.System;
        _clientAnswers = clientAnswers;
        _patientWait = patientWait ?? DefaultPatientWait;
        _reasonKnown = reasonKnown;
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
        var answers = _clientAnswers is null ? Task.FromResult(false) : Task.Run(() => ClientAnswersAsync(stop.Token), CancellationToken.None);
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
                    await WaitForTheClientAsync(answers, ct).ConfigureAwait(false);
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

    /// <summary>
    /// The first message gives the client a moment: when it is up, nothing differs from a plain forward. It waits longer
    /// only while a client answers on the port and the first try has not ended; then the attach is on its way, and the
    /// app gets the board's own initialize answer.
    /// </summary>
    private async Task WaitForTheClientAsync(Task<bool> answers, CancellationToken ct)
    {
        try
        {
            await _attached.Task.WaitAsync(_firstWait, _clock, ct).ConfigureAwait(false);
            return;
        }
        catch (TimeoutException)
        {
        }

        if (!answers.IsCompletedSuccessfully || !await answers.ConfigureAwait(false) || ReasonKnown())
        {
            return; // nothing answers there (or not in time), or the reason is known: the app is answered now
        }

        await _log.WriteLineAsync($"{_handle}: a coordboard client answers and the attach is on its way; the app's first call waits for it").ConfigureAwait(false);
        var until = _clock.GetUtcNow() + _patientWait;
        while (!_attached.Task.IsCompleted && !ReasonKnown() && _clock.GetUtcNow() < until)
        {
            // In steps: a try that goes on (a refused secret is read again for seconds) has its reason before it ends.
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(_attached.Task, _firstTryFailed.Task, Task.Delay(TimeSpan.FromMilliseconds(100), _clock, step.Token)).ConfigureAwait(false);
            await step.CancelAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    private bool ReasonKnown() => _firstTryFailed.Task.IsCompleted || _error is not null || _reasonKnown?.Invoke() == true;

    private async Task<bool> ClientAnswersAsync(CancellationToken ct)
    {
        try
        {
            return await _clientAnswers!(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var ok = await TryAsync(true, ct).ConfigureAwait(false);
        if (!ok)
        {
            _firstTryFailed.TrySetResult();
        }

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
                await _log.WriteLineAsync($"{_handle}: not attached when the app's first call had waited; answering the app and connecting in the background").ConfigureAwait(false);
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
                    ["serverInfo"] = new JsonObject { ["name"] = _named ? $"coordboard ({_handle})" : "coordboard", ["version"] = "1" },
                    ["instructions"] = $"Board tools for {(_named ? $"agent {_handle}" : "this computer's agent")}. They are not there yet: {Why()} The tools appear by themselves once the coordboard client is reached.",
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
