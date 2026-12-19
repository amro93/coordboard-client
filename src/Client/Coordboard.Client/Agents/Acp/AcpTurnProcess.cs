using System.Threading.Channels;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1204: a wake run's turn over ACP, shaped as an <see cref="IAgentProcess"/> so <see cref="AgentHost"/>'s run machinery
/// (time box, stop, loop guard, run record and report) treats it like a headless CLI run. The prompt goes to an open
/// <see cref="IAcpSession"/>; the "process" exits 0 when the turn ends with a stop reason and 1 when it fails. Its output
/// is one line naming the stop reason or the failure kind, never the prompt or what the agent said.
/// </summary>
public sealed class AcpTurnProcess : IAgentProcess
{
    private readonly IAcpSession _session;
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cancel = new();
    private int _stopped;

    /// <param name="session">The open session; this process owns it and ends the agent when the turn is over.</param>
    /// <param name="prompt">The run prompt.</param>
    /// <param name="timeout">The turn's time box (the run's <c>maxRunMinutes</c>).</param>
    /// <param name="onFailure">Told when the turn fails on its own (not when this process was stopped).</param>
    public AcpTurnProcess(IAcpSession session, string prompt, TimeSpan timeout, Action<AcpDelivery>? onFailure = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(prompt);
        _session = session;
        // The session id first, so the run records it and the next wake can resume it (session/load).
        if (session.SessionId is { Length: > 0 } sid)
        {
            _output.Writer.TryWrite(new System.Text.Json.Nodes.JsonObject { ["acp"] = new System.Text.Json.Nodes.JsonObject { ["session"] = sid } }.ToJsonString());
        }

        _session.TurnEvent += OnTurnEvent;
        _ = RunAsync(prompt, timeout, onFailure);
    }

    /// <summary>
    /// Writes the normalized ACP event as one neutral line: <c>{"acp":{"text":"..."}}</c>, <c>{"acp":{"usage":{...}}}</c>,
    /// <c>{"acp":{"tool":{...}}}</c> or <c>{"acp":{"error":"..."}}</c>. The run's adapter fills <c>RunUsage</c> from it
    /// before its app parser sees the line, so an ACP run reports usage and tools like a headless run.
    /// </summary>
    private void OnTurnEvent(AcpSessionEvent ev)
    {
        var acp = new System.Text.Json.Nodes.JsonObject();
        switch (ev)
        {
            case AcpTextEvent t:
                acp["text"] = t.Text;
                break;
            case AcpUsageEvent u:
                var usage = new System.Text.Json.Nodes.JsonObject();
                if (u.ContextTokens is { } ct) usage["contextTokens"] = ct;
                if (u.ContextLimit is { } cl) usage["contextLimit"] = cl;
                if (u.InputTokens is { } it) usage["inputTokens"] = it;
                if (u.OutputTokens is { } ot) usage["outputTokens"] = ot;
                if (u.CostUsd is { } cost) usage["costUsd"] = cost;
                if (usage.Count > 0) acp["usage"] = usage;
                break;
            case AcpToolCallEvent tool:
                var obj = new System.Text.Json.Nodes.JsonObject();
                if (tool.Id is { Length: > 0 } id) obj["id"] = id;
                if (tool.Name is { Length: > 0 } name) obj["name"] = name;
                if (tool.Title is { Length: > 0 } title) obj["title"] = title;
                if (tool.Kind is { Length: > 0 } kind) obj["kind"] = kind;
                if (tool.Status is { Length: > 0 } status) obj["status"] = status;
                if (tool.Command is { Length: > 0 } command) obj["command"] = command;
                if (tool.Files.Count > 0) obj["files"] = new System.Text.Json.Nodes.JsonArray([.. tool.Files.Select(f => (System.Text.Json.Nodes.JsonNode)f)]);
                if (tool.Output is { Length: > 0 } output) obj["output"] = output;
                if (tool.IsError) obj["isError"] = true;
                if (tool.Error is { Length: > 0 } error) obj["error"] = error;
                acp["tool"] = obj;
                break;
            case AcpErrorEvent e:
                acp["error"] = e.Message;
                break;
            default:
                return;
        }

        if (acp.Count > 0)
        {
            _output.Writer.TryWrite(new System.Text.Json.Nodes.JsonObject { ["acp"] = acp }.ToJsonString());
        }
    }

    public ChannelReader<string> Output => _output.Reader;

    public Task<int> Exit => _exit.Task;

    /// <summary>The turn's outcome once it has ended (null while it runs).</summary>
    public AcpDelivery? Result { get; private set; }

    private async Task RunAsync(string prompt, TimeSpan timeout, Action<AcpDelivery>? onFailure)
    {
        var code = 1;
        try
        {
            var result = await _session.PromptAsync(prompt, _cancel.Token, timeout).ConfigureAwait(false);
            Result = result;
            if (result.Ok)
            {
                code = 0;
                _output.Writer.TryWrite($"acp: turn ended ({result.StopReason ?? "no stop reason"}){Agent(result)}");
            }
            else
            {
                // The neutral error line lets the adapter's limit detection read the failure detail like a headless error.
                var detail = $"{result.Failure}: {result.Detail}";
                _output.Writer.TryWrite(new System.Text.Json.Nodes.JsonObject { ["acp"] = new System.Text.Json.Nodes.JsonObject { ["error"] = detail } }.ToJsonString());
                _output.Writer.TryWrite($"acp: turn failed ({result.Failure}): {result.Detail}{Agent(result)}");
                if (Volatile.Read(ref _stopped) == 0) onFailure?.Invoke(result);
            }
        }
#pragma warning disable CA1031 // PromptAsync answers agent problems as a failed delivery; anything else still ends the run
        catch (Exception e)
#pragma warning restore CA1031
        {
            _output.Writer.TryWrite($"acp: turn failed: {e.GetType().Name}");
        }
        finally
        {
            _session.TurnEvent -= OnTurnEvent;
            _output.Writer.TryComplete();
            await _session.DisposeAsync().ConfigureAwait(false); // ends the agent's process
            _cancel.Dispose();
            _exit.TrySetResult(code);
        }
    }

    private static string Agent(AcpDelivery d) => d.Agent is { } a ? $" [{a}]" : "";

    /// <summary>Ends the turn now: the prompt is cancelled and the session (with the agent's process) is disposed.</summary>
    public void Kill()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        try
        {
            _cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // already ended
        }
    }

    /// <summary>The polite stop is ACP's session/cancel; a turn still running after <see cref="StopTimings.Polite"/> is killed.</summary>
    public async Task<StopHow> StopAsync(StopTimings timings)
    {
        ArgumentNullException.ThrowIfNull(timings);
        if (_exit.Task.IsCompleted) return StopHow.AlreadyExited;
        Volatile.Write(ref _stopped, 1);
        await _session.CancelAsync().ConfigureAwait(false);
        if (await Task.WhenAny(_exit.Task, Task.Delay(timings.Polite)).ConfigureAwait(false) == _exit.Task) return StopHow.Polite;
        Interlocked.Exchange(ref _stopped, 0);
        Kill();
        return StopHow.Killed;
    }

    public void Dispose() => Kill();
}
