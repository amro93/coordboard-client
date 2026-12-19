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
public sealed class StdioAcpTransportFactory(AcpOptions options, ILogger<StdioAcpTransport> logger) : IAcpTransportFactory
{
    public IAcpProcessTransport Create(AcpAgentCommand agent, string folder) => new StdioAcpTransport(agent, folder, options, logger);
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
    private int _stderrLines;
    private int _disposed;

    public StdioAcpTransport(AcpAgentCommand agent, string folder, AcpOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _agent = agent;
        _folder = folder;
        _options = options;
        _logger = logger;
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
        var psi = new ProcessStartInfo(shim ? "cmd.exe" : resolved)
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

        foreach (var a in _agent.Arguments) psi.ArgumentList.Add(a);
        // CB-1204: the agent's configured environment (e.g. CLAUDE_CODE_EXECUTABLE), on top of the client's.
        foreach (var (name, value) in _agent.Environment ?? new Dictionary<string, string>()) psi.Environment[name] = value;
        try
        {
            _proc = Process.Start(psi) ?? throw new AcpStartException(AcpFailure.StartFailed, $"'{_agent}' did not start");
        }
        catch (Win32Exception ex)
        {
            throw new AcpStartException(AcpFailure.StartFailed, $"'{_agent}' did not start: {ex.Message}", ex);
        }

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
        catch (IOException)
        {
            // The agent closed its stdin (it exited): the reader reports the end of its output.
            return false;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<bool> SendMessageAsync(string message, AcpTransportSendOptions options, CancellationToken ct = default) =>
        SendMessageAsync(message, ct);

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
        try
        {
            while (!token.IsCancellationRequested && await proc.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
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
            if (_proc is not null)
            {
                _proc.Kill(entireProcessTree: true);
                if (!_proc.TryWaitForExitStatus(TimeSpan.FromSeconds(2), out _))
                {
                    // the agent tree did not confirm exit in 2 s; disposal continues
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            _logger.LogWarning(ex, "ACP agent {Agent}: killing its process tree on {When} failed", _agent.Executable, when);
        }
    }

    /// <summary>The full path of an executable: as given when rooted, else the first match on PATH (with PATHEXT on Windows).</summary>
    internal static string? ResolveExecutable(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
        var exts = OperatingSystem.IsWindows() && !Path.HasExtension(name)
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim('"'), name + ext.ToLowerInvariant());
                if (File.Exists(candidate)) return candidate;
            }
        }

        return null;
    }
}
