using Coordboard.Client.Doctor;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-4196: tells whether a Claude Code window that has not joined the board yet was closed. On Windows the started process is the
/// window. Elsewhere some terminals hand the window to another process and end, so only Claude Code itself is proof: it was seen
/// running with this window's board setting, and is gone. Where that can't be seen (macOS has no process list here, or the
/// window has no setting of its own) the answer stays no.
/// </summary>
internal sealed class WindowWatch
{
    /// <summary>In how many looks in a row the window has to be gone: one look may fall into a moment in which it is replaced.</summary>
    private const int Looks = 2;

    private readonly IAppProcesses _processes;
    private readonly string _app;
    private readonly string? _setting;
    private readonly HashSet<int> _earlier = [];
    private readonly HashSet<int> _seen = [];
    private int _gone;

    private WindowWatch(IAppProcesses processes, string exe, string? setting)
    {
        _processes = processes;
        _app = PortablePath.FileNameWithoutExtension(exe);
        _setting = setting;
    }

    /// <summary>Called before the window starts: an earlier window of the same agent, still open, is not this one.</summary>
    public static async Task<WindowWatch> BeginAsync(IAppProcesses processes, string exe, string? setting, CancellationToken ct)
    {
        var watch = new WindowWatch(processes, exe, setting);
        if (!processes.ProcessIsWindow && await watch.ReadAsync(ct).ConfigureAwait(false) is { } now)
        {
            watch._earlier.UnionWith(watch.Claude(now));
        }

        return watch;
    }

    /// <summary>Whether the window started as <paramref name="pid"/> is closed for certain. Asked at every look for its attach.</summary>
    public async Task<bool> ClosedAsync(int pid, CancellationToken ct)
    {
        if (_processes.ProcessIsWindow)
        {
            _gone = _processes.IsRunning(pid) ? 0 : _gone + 1;
            return _gone >= Looks;
        }

        if (await ReadAsync(ct).ConfigureAwait(false) is not { } now) return false;
        _seen.UnionWith(Claude(now).Where(p => !_earlier.Contains(p)));
        // By process, not by command line again: an app may write its title over its command line.
        _gone = _seen.Count == 0 || now.IsAlive(pid) || _seen.Any(now.IsAlive) ? 0 : _gone + 1;
        return _gone >= Looks;
    }

    private IEnumerable<int> Claude(SystemSnapshot now) => now.Processes
        .Where(p => p.CommandLine?.Contains(_setting!, StringComparison.Ordinal) == true && AppRestarter.RunsApp(p, _app))
        .Select(p => p.Pid);

    /// <summary>The processes of this device; null when they can't be read or would say nothing about this window.</summary>
    private async Task<SystemSnapshot?> ReadAsync(CancellationToken ct)
    {
        if (_setting is null) return null;
        try
        {
            return await _processes.SnapshotAsync(ct).ConfigureAwait(false) is { Error: null } now ? now : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}
