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
        _ = RunAsync(prompt, timeout, onFailure);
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
