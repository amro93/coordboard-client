using System.ComponentModel;
using System.Diagnostics;
using SalmonEgg.Acp.Client;

namespace Coordboard.Client.Agents.Acp;

/// <summary>CB-1207: an ACP transport over an agent process the client starts (or a fake in tests).</summary>
public interface IAcpProcessTransport : IAcpTransport, IDisposable
{
    /// <summary>Starts the agent; throws <see cref="AcpStartException"/> when it is not installed or does not start.</summary>
    void Start();

    /// <summary>Completes when the agent's output ends (the process exited or closed stdout).</summary>
    Task Exited { get; }

    /// <summary>
    /// CB-1970: ends the agent and proves it: its input is closed, it gets <paramref name="grace"/> to go by itself, then what
    /// is left of its process tree is ended. True when nothing of it runs any more. May be asked again, also after a dispose.
    /// </summary>
    Task<bool> EndAsync(TimeSpan grace)
    {
        Dispose();
        return Task.FromResult(true);
    }

    /// <summary>CB-1974: what the agent's process tree uses now; null when nobody can tell.</summary>
    TreeUse? Memory() => null;
}

/// <summary>CB-1207: makes the transport for an agent command in a folder (the seam tests replace).</summary>
public interface IAcpTransportFactory
{
    IAcpProcessTransport Create(AcpAgentCommand agent, string folder);
}

/// <summary>CB-1207: the agent could not be started.</summary>
public sealed class AcpStartException(AcpFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public AcpFailure Failure { get; } = failure;
}

/// <summary>CB-1207: starts agents as child processes speaking ACP over stdio.</summary>
public sealed class StdioAcpTransportFactory(AcpOptions options, ILogger<StdioAcpTransport> logger, AcpProcessLedger? ledger = null) : IAcpTransportFactory
{
    public IAcpProcessTransport Create(AcpAgentCommand agent, string folder) => new StdioAcpTransport(agent, folder, options, logger, ledger);
}

/// <summary>
/// CB-1207: ACP v1 over a child process's stdin/stdout. Hardened per the CB-1528 review (CB-1206 spike): stderr is drained from
/// the start (a chatty agent never fills the pipe), a failed kill of the process tree is logged, a second dispose is a no-op,
/// and a Windows npm <c>.cmd</c> shim (claude-agent-acp) starts through <c>cmd /c</c>.
/// </summary>
public sealed class StdioAcpTransport : IAcpProcessTransport
{
    private readonly AcpAgentCommand _agent;
    private readonly string _folder;
    private readonly AcpOptions _options;
    private readonly ILogger _logger;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _readCts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Process? _proc;
    private AgentTree? _tree;
    private int _root;
    private readonly AcpProcessLedger? _ledger;
    private AcpProcessRow? _row;
    private volatile bool _treeEnded;
    private int _stderrLines;
    private int _disposed;

    public StdioAcpTransport(AcpAgentCommand agent, string folder, AcpOptions options, ILogger logger, AcpProcessLedger? ledger = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _agent = agent;
        _folder = folder;
        _options = options;
        _logger = logger;
        _ledger = ledger;
    }

    public event EventHandler<AcpTransportMessageReceivedEventArgs>? MessageReceived;

    public event EventHandler<AcpTransportErrorEventArgs>? ErrorOccurred;

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _proc is { HasExited: false };

    public Task Exited => _exited.Task;

    /// <summary>The agent's stderr lines seen so far (logged up to <see cref="AcpOptions.StderrLinesLogged"/>).</summary>
    public int StderrLines => Volatile.Read(ref _stderrLines);

    public void Start()
    {
        if (_proc is not null) return;
        ObjectDisposedException.ThrowIf(_disposed == 1, this);
        var resolved = ResolveExecutable(_agent.Executable)
            ?? throw new AcpStartException(AcpFailure.NotInstalled, $"'{_agent.Executable}' is not installed on this computer (not found on PATH)");
        var shim = OperatingSystem.IsWindows()
            && (resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || resolved.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        // CB-1971: as the leader of its own process group, so that whatever it starts can be found and ended with it. A file that
        // can't be run is started as it is: the system then says why, where setsid would only fail.
        var setsid = CanRun(resolved) ? GracefulStop.SetSid() : null;
        var psi = new ProcessStartInfo(shim ? "cmd.exe" : setsid ?? resolved)
        {
            WorkingDirectory = _folder,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            InheritedHandles = [],
        };
        if (shim)
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(resolved);
        }
        else if (setsid is not null)
        {
            psi.ArgumentList.Add(resolved);
        }

        foreach (var a in _agent.Arguments) psi.ArgumentList.Add(a);
        // CB-1204: the agent's configured environment (e.g. CLAUDE_CODE_EXECUTABLE), on top of the client's.
        foreach (var (name, value) in _agent.Environment ?? new Dictionary<string, string>()) psi.Environment[name] = value;
        if (_ledger is { Client.Length: > 0 }) psi.Environment[AcpProcessLedger.StartedBy] = _ledger.Client; // CB-4053
        try
        {
            _proc = Process.Start(psi) ?? throw new AcpStartException(AcpFailure.StartFailed, $"'{_agent}' did not start");
        }
        catch (Win32Exception ex)
        {
            throw new AcpStartException(AcpFailure.StartFailed, $"'{_agent}' did not start: {ex.Message}", ex);
        }

        ChildProcessJob.Add(_proc); // CB-1971: Windows ends it, and all it starts, when this client ends in any way
        _root = _proc.Id;
        _tree = new AgentTree(_root);
        if (_agent.OnlyChecked) AcpChecks.Add(_tree, _exited.Task);
        _row = _ledger?.Add(_root, _agent.Owner);
        var token = _readCts.Token;
        var proc = _proc;
        _ = Task.Run(() => ReadOutputAsync(proc, token), CancellationToken.None);
        _ = Task.Run(() => DrainStderrAsync(proc, token), CancellationToken.None);
    }

    public Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        Start();
        return Task.FromResult(true);
    }

    public Task<bool> DisconnectAsync()
    {
        Stop("disconnect");
        return Task.FromResult(true);
    }

    public async Task<bool> SendMessageAsync(string message, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) == 1 || _proc is null || _proc.HasExited) return false;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _proc.StandardInput.WriteLineAsync(message.AsMemory(), ct).ConfigureAwait(false);
            await _proc.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The agent closed its stdin (it exited), or it is being ended: the reader reports the end of its output.
            return false;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<bool> SendMessageAsync(string message, AcpTransportSendOptions options, CancellationToken ct = default) =>
        SendMessageAsync(message, ct);

    /// <summary>After the grace: how long the killed processes may take to be gone.</summary>
    internal static readonly TimeSpan KillLimit = TimeSpan.FromSeconds(5);

    public async Task<bool> EndAsync(TimeSpan grace)
    {
        if (_tree is not { } tree) return true; // never started
        tree.Running(); // what it has started by now: once it has gone, its children can't be found any more
        if (grace > TimeSpan.Zero && Volatile.Read(ref _disposed) == 0)
        {
            await CloseInputAsync().ConfigureAwait(false);
            _treeEnded = await tree.GoneAsync(grace, kill: false).ConfigureAwait(false);
        }

        if (!_treeEnded) _treeEnded = await tree.GoneAsync(KillLimit, kill: true).ConfigureAwait(false);
        if (!_treeEnded) _logger.LogWarning("ACP agent {Agent}: {Count} of its processes still run after they were killed", _agent.Executable, tree.Running().Count);
        if (_treeEnded) Forget();
        return _treeEnded;
    }

    public TreeUse? Memory() => _tree is { } tree && !_treeEnded ? TreeUse.Read(_root, tree.Running()) : null;

    /// <summary>CB-1971: nothing of it runs any more, so the next client has nothing to look for.</summary>
    private void Forget()
    {
        if (Interlocked.Exchange(ref _row, null) is { } row) _ledger!.Remove(row);
    }

    /// <summary>Not Windows: whether anybody may run the file.</summary>
    private static bool CanRun(string file)
    {
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            return (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // the start itself says what is wrong with it
        }
    }

    /// <summary>The end of its input tells an agent to go. Its output is still read, so it can finish what it writes.</summary>
    private async Task CloseInputAsync()
    {
        try
        {
            // The stream itself: the writer would first wait for a message that an agent which reads nothing never takes.
            await Task.Run(() => _proc!.StandardInput.BaseStream.Dispose()).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or IOException or InvalidOperationException)
        {
            _logger.LogDebug(e, "ACP agent {Agent}: its input could not be closed", _agent.Executable);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Stop("dispose");
        _proc?.Dispose();
        _readCts.Dispose();
        _writeLock.Dispose();
        _exited.TrySetResult();
    }

    private async Task ReadOutputAsync(Process proc, CancellationToken token)
    {
        var first = true;
        try
        {
            while (!token.IsCancellationRequested && await proc.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (first && !OperatingSystem.IsWindows() && Volatile.Read(ref _row) is { } row)
                {
                    // Only if it is still the one that runs: a row taken off meanwhile stays off.
                    var now = _ledger!.Refresh(row);
                    if (Interlocked.CompareExchange(ref _row, now, row) != row) _ledger.Remove(row);
                }

                first = false;
                if (!string.IsNullOrWhiteSpace(line)) MessageReceived?.Invoke(this, new AcpTransportMessageReceivedEventArgs(line));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            ErrorOccurred?.Invoke(this, new AcpTransportErrorEventArgs(ex.Message, ex));
        }
        finally
        {
            _exited.TrySetResult();
        }
    }

    private async Task DrainStderrAsync(Process proc, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && await proc.StandardError.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                var n = Interlocked.Increment(ref _stderrLines);
                if (n <= _options.StderrLinesLogged)
                {
                    _logger.LogDebug("ACP agent {Agent} stderr: {Line}", _agent.Executable, line.Length <= 300 ? line : line[..300]);
                }
                else if (n == _options.StderrLinesLogged + 1)
                {
                    _logger.LogDebug("ACP agent {Agent} stderr: further lines are counted, not logged", _agent.Executable);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "ACP agent {Agent} stderr reader stopped", _agent.Executable);
        }
    }

    private void Stop(string when)
    {
        if (!_readCts.IsCancellationRequested)
        {
            try
            {
                _readCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        try
        {
            if (_proc is not null && !_treeEnded)
            {
                _tree?.KillRunning(); // CB-1971: also those whose own parent has ended
                _proc.Kill(entireProcessTree: true);
                if (!_proc.TryWaitForExitStatus(TimeSpan.FromSeconds(2), out _))
                {
                    // the agent tree did not confirm exit in 2 s; disposal continues
                }
                else if (_tree?.Running().Count == 0)
                {
                    Forget();
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            _logger.LogWarning(ex, "ACP agent {Agent}: killing its process tree on {When} failed", _agent.Executable, when);
        }
    }

    /// <summary>
    /// The full path of an executable: as given when rooted or a path, else the configured CLI path (CB-655/CB-2205: the
    /// npm global path an install saved) and then PATH (with PATHEXT on Windows).
    /// </summary>
    internal static string? ResolveExecutable(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
        return CommandResolver.TryFind(name);
    }
}
