using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Coordboard.Client.Agents;

/// <summary>CB-498: how a run's process ended when the client stopped it.</summary>
public enum StopHow
{
    /// <summary>It had already exited.</summary>
    AlreadyExited,

    /// <summary>It exited on the polite stop (Ctrl-Break on Windows, SIGINT to its process group elsewhere).</summary>
    Polite,

    /// <summary>It exited on SIGTERM to its process group (not Windows).</summary>
    Terminated,

    /// <summary>Its process tree was killed.</summary>
    Killed,
}

/// <summary>CB-498: how long each step of a graceful stop waits for the process to exit.</summary>
public sealed record StopTimings(TimeSpan Polite, TimeSpan Terminate)
{
    /// <summary>5 s after the polite stop (as the Phase 0 check, CB-485), 10 s after SIGTERM (sop-v2/04 §7).</summary>
    public static readonly StopTimings Default = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
}

/// <summary>
/// CB-498 (sop-v2 D12): the one way the client stops an agent run: a polite stop, a wait, then SIGTERM (not Windows) and
/// a 10 s wait, then the process tree is killed. Vendor-neutral: standard OS stop signals on the agent's process group.
/// Windows: the agent is started in its own process group (<c>CREATE_NEW_PROCESS_GROUP</c>), and the polite stop is
/// Ctrl-Break to that group, sent by a short helper (<c>coordboard-client ctrl-break &lt;pid&gt;</c>) that attaches to
/// the agent's console, so the client never gives up its own console. Ctrl-C can't be used: Windows turns it off for a
/// new process group, and the CLIs treat Ctrl-Break as Ctrl-C (CB-485). Elsewhere: the agent is started under
/// <c>setsid</c> when it is installed, so it leads its own process group, and the signals go to the group.
/// </summary>
public static class GracefulStop
{
    /// <summary>The hidden command the Windows helper runs.</summary>
    public const string HelperCommand = "ctrl-break";

    private const uint CtrlBreakEvent = 1;
    private const int SigInt = 2;
    private const int SigTerm = 15;

    /// <summary>Stops <paramref name="process"/> as above; <paramref name="ownGroup"/>: it leads its own process group.</summary>
    public static async Task<StopHow> StopAsync(Process process, bool ownGroup, StopTimings timings, Func<int, bool>? polite = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(timings);
        if (HasExited(process)) return StopHow.AlreadyExited;
        var pid = process.Id;

        if ((polite ?? (p => SendPolite(p, ownGroup)))(pid) && await ExitsWithinAsync(process, timings.Polite).ConfigureAwait(false))
        {
            return StopHow.Polite;
        }

        if (!OperatingSystem.IsWindows() && Signal(pid, ownGroup, SigTerm) && await ExitsWithinAsync(process, timings.Terminate).ConfigureAwait(false))
        {
            return StopHow.Terminated;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            return StopHow.AlreadyExited;
        }

        await ExitsWithinAsync(process, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        return StopHow.Killed;
    }

    /// <summary>The polite stop: Ctrl-Break to the process group on Windows (through the helper), SIGINT elsewhere.</summary>
    public static bool SendPolite(int pid, bool ownGroup)
    {
        if (!OperatingSystem.IsWindows()) return Signal(pid, ownGroup, SigInt);
        if (!ownGroup) return false; // Ctrl-Break would reach the client's own group: go straight to the kill
        try
        {
            var (file, args) = Helper(pid);
            var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, InheritedHandles = [] };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var helper = Process.Start(psi)!;
            if (!helper.TryWaitForExitStatus(TimeSpan.FromSeconds(10), out var helperStatus)) return false;
            return helperStatus.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// The helper's work (<c>coordboard-client ctrl-break &lt;pid&gt;</c>, Windows): leave this process's console, attach to
    /// the agent's, send Ctrl-Break to the agent's process group. 0 when sent.
    /// </summary>
    public static int RunHelper(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        if (args is not [var p, ..] || !uint.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return 2;
        FreeConsole();
        if (!AttachConsole(pid)) return 3;
        return GenerateConsoleCtrlEvent(CtrlBreakEvent, pid) ? 0 : 4;
    }

    /// <summary>How the helper is started: the client's own executable, else <c>dotnet</c> with this assembly (tests).</summary>
    internal static (string File, string[] Args) Helper(int pid)
    {
        var id = pid.ToString(CultureInfo.InvariantCulture);
        var self = Environment.ProcessPath;
        if (self is not null && Path.GetFileNameWithoutExtension(self).StartsWith("coordboard-client", StringComparison.OrdinalIgnoreCase))
        {
            return (self, [HelperCommand, id]);
        }

        return ("dotnet", [typeof(GracefulStop).Assembly.Location, HelperCommand, id]);
    }

    /// <summary>
    /// Not Windows: how a process is started in its own process group: under <c>setsid</c> (util-linux) when it is
    /// installed; null otherwise (the signals then go to the process alone).
    /// </summary>
    public static string? SetSid() =>
        OperatingSystem.IsWindows() ? null : new[] { "/usr/bin/setsid", "/bin/setsid" }.FirstOrDefault(File.Exists);

    private static bool Signal(int pid, bool ownGroup, int signal)
    {
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            return kill(ownGroup ? -pid : pid, signal) == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static async Task<bool> ExitsWithinAsync(Process process, TimeSpan wait)
    {
        using var cts = new CancellationTokenSource(wait);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return HasExited(process);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
}
