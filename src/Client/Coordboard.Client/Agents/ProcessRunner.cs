using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Coordboard.Client.Agents.Acp;

namespace Coordboard.Client.Agents;

public interface IProcessRunner
{
    IAgentProcess Start(ProcessSpec spec);
}

/// <summary>A started agent process: merged stdout/stderr lines, exit code, kill.</summary>
public interface IAgentProcess : IDisposable
{
    ChannelReader<string> Output { get; }

    Task<int> Exit { get; }

    void Kill();

    /// <summary>CB-2351: gives the running agent one more message; false when its input is closed or takes none.</summary>
    bool TrySend(string message) => false;

    /// <summary>CB-2351: no more messages: the agent ends when its work is done.</summary>
    void CloseInput()
    {
    }

    /// <summary>CB-1714: a run outcome reported instead of the exit code (for example a wake turn cancelled by take-over).</summary>
    string? ResultOverride => null;

    string? ErrorOverride => null;

    /// <summary>
    /// CB-498: the graceful stop (polite stop, wait, terminate, wait, kill the tree; see <see cref="GracefulStop"/>).
    /// A process that can't be signalled (a test fake) is killed.
    /// </summary>
    Task<StopHow> StopAsync(StopTimings timings)
    {
        Kill();
        return Task.FromResult(StopHow.Killed);
    }
}

/// <param name="ledger">CB-3303: where the agents' processes are written down (those with a <see cref="ProcessSpec.Owner"/>); null writes none.</param>
public sealed class SystemProcessRunner(AcpProcessLedger? ledger = null) : IProcessRunner
{
    public IAgentProcess Start(ProcessSpec spec)
    {
        var file = CommandResolver.Resolve(spec.FileName);
        // CB-498: the agent leads its own process group, so a graceful stop signals it and its children, not the client.
        var setsid = GracefulStop.SetSid();
        var psi = SafeStart.For(file, spec.Args, setsid);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        psi.WorkingDirectory = string.IsNullOrWhiteSpace(spec.WorkDir) ? Environment.CurrentDirectory : spec.WorkDir;
        if (OperatingSystem.IsWindows())
        {
            psi.CreateNewProcessGroup = true;
            // CB-3066: what npm installs reads UTF-8, whatever the console's code page is.
            if (SafeStart.IsBatchFile(file)) psi.StandardInputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }

        foreach (var (k, v) in spec.Env)
        {
            psi.Environment[k] = v;
        }

        var written = spec.Owner is null ? null : ledger;
        written?.Mark(psi); // CB-4053
        return new SystemAgentProcess(psi, spec.StdIn, spec.TakesMessages, ownGroup: OperatingSystem.IsWindows() || setsid is not null, written, spec.Owner);
    }

    private sealed class SystemAgentProcess : IAgentProcess
    {
        private readonly Process _process;
        private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _ownGroup;
        private readonly Lock _input = new();
        private readonly AcpProcessLedger? _ledger;
        private AcpProcessRow? _row;
        private int _spoke;
        private bool _inputOpen;

        public SystemAgentProcess(ProcessStartInfo psi, string? stdin, bool takesMessages, bool ownGroup, AcpProcessLedger? ledger, AcpProcessOwner? owner)
        {
            _ownGroup = ownGroup;
            _ledger = ledger;
            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, e) => Line(e.Data);
            _process.ErrorDataReceived += (_, e) => Line(e.Data);
            _process.Exited += (_, _) =>
            {
                _process.WaitForExit(); // drains the async output readers
                _output.Writer.TryComplete();
                _exit.TrySetResult(_process.ExitCode);
                Forget();
            };
            _process.Start();
            ChildProcessJob.Add(_process);
            if (_ledger?.Add(_process.Id, owner) is { } row)
            {
                Volatile.Write(ref _row, row);
                if (_process.HasExited) Forget(); // its end may have come before the row
                else _ = LookAgainAsync();
            }

            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            if (stdin is not null)
            {
                _process.StandardInput.Write(stdin);
            }

            if (takesMessages)
            {
                _process.StandardInput.Flush();
                _inputOpen = true;
            }
            else
            {
                _process.StandardInput.Close();
            }
        }

        public bool TrySend(string message)
        {
            lock (_input)
            {
                if (!_inputOpen) return false;
                try
                {
                    _process.StandardInput.Write(message);
                    _process.StandardInput.Flush();
                    return true;
                }
                catch (Exception e) when (e is IOException or InvalidOperationException)
                {
                    _inputOpen = false; // it has just ended
                    return false;
                }
            }
        }

        public void CloseInput()
        {
            lock (_input)
            {
                if (!_inputOpen) return;
                _inputOpen = false;
                try
                {
                    _process.StandardInput.Close();
                }
                catch (Exception e) when (e is IOException or InvalidOperationException)
                {
                    // it has just ended
                }
            }
        }

        public ChannelReader<string> Output => _output.Reader;

        public Task<int> Exit => _exit.Task;

        public void Kill()
        {
            try
            {
                _process.Kill(entireProcessTree: true);
                if (!_process.TryWaitForExitStatus(TimeSpan.FromSeconds(5), out _))
                {
                    // the agent tree could not be confirmed gone in 5 s; the OS will reap it
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already gone
            }
        }

        public Task<StopHow> StopAsync(StopTimings timings) => GracefulStop.StopAsync(_process, _ownGroup, timings);

        public void Dispose() => _process.Dispose();

        /// <summary>
        /// CB-3303: the agent has ended. Its row goes, unless something it started still runs in its process group: then the row
        /// stays, and the next client ends that.
        /// </summary>
        private void Forget()
        {
            if (Volatile.Read(ref _row) is { } row && !AcpProcessLedger.LeftSomething(row) && Interlocked.Exchange(ref _row, null) is { } last) _ledger!.Remove(last);
        }

        /// <summary>
        /// Not Windows: the process became another program after its start (setsid, a script's <c>env</c>): what it is now is written.
        /// Windows: what could not be named right after the start is.
        /// </summary>
        private void WriteProgram()
        {
            if (Volatile.Read(ref _row) is not { } row) return;
            var now = _ledger!.Refresh(row);
            // Only if it is still the one that runs: a row taken off meanwhile stays off.
            if (Interlocked.CompareExchange(ref _row, now, row) != row && Volatile.Read(ref _row) is null) _ledger.Remove(row);
        }

        /// <summary>An agent that says nothing is looked at once more.</summary>
        private async Task LookAgainAsync()
        {
            if (Volatile.Read(ref _row) is { Program.Length: 0 })
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                WriteProgram();
            }

            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (Volatile.Read(ref _spoke) == 0) WriteProgram();
        }

        private void Line(string? data)
        {
            if (data is not null)
            {
                if (Interlocked.Exchange(ref _spoke, 1) == 0) WriteProgram();
                _output.Writer.TryWrite(data);
            }
        }
    }
}

/// <summary>
/// Windows: every agent process the client starts is put in one job object that kills its processes when the client
/// ends, even when the client is killed or its window is closed, so no agent keeps running unseen next to a new client
/// (SOP 25). Other systems: the processes are stopped on a clean stop, and what a killed client left is ended by the next one at
/// its start (CB-3303, <see cref="AcpProcessLedger"/>).
/// </summary>
internal static class ChildProcessJob
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private static readonly Lazy<IntPtr> Job = new(CreateKillOnClose);

    public static void Add(Process process)
    {
        if (!OperatingSystem.IsWindows() || Job.Value == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (!Assign(Job.Value, process))
            {
                Console.Error.WriteLine($"coordboard-client: agent process {process.Id} could not join the client's job (error {Marshal.GetLastWin32Error()}); it is still stopped on a clean stop.");
            }
        }
        catch (InvalidOperationException)
        {
            // already exited
        }
    }

    /// <summary>Puts <paramref name="process"/> in <paramref name="job"/>; false when Windows refused it.</summary>
    internal static bool Assign(IntPtr job, Process process) => AssignProcessToJobObject(job, process.Handle);

    /// <summary>CB-1971: whether the client's job holds the process, so that it ends with the client.</summary>
    internal static bool Holds(Process process) =>
        OperatingSystem.IsWindows() && Job.Value != IntPtr.Zero && IsProcessInJob(process.Handle, Job.Value, out var held) && held;

    /// <summary>Closes a job handle (tests: the same as the holding process ending).</summary>
    internal static void Close(IntPtr job)
    {
        if (job != IntPtr.Zero) CloseHandle(job);
    }

    /// <summary>
    /// A job that kills its processes when its last handle closes: the holder ending (even killed) ends them too. Windows
    /// only; IntPtr.Zero elsewhere or when it can't be made.
    /// </summary>
    internal static IntPtr CreateKillOnClose()
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var info = new JobObjectExtendedLimit { Basic = new JobObjectBasicLimit { LimitFlags = JobObjectLimitKillOnJobClose } };
        var size = Marshal.SizeOf<JobObjectExtendedLimit>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
            {
                Console.Error.WriteLine($"coordboard-client: the agent job could not be set to end with the client (error {Marshal.GetLastWin32Error()}).");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        return job; // held open for the client's lifetime; the OS closes it (and kills the agents) when the client ends
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimit
    {
        public JobObjectBasicLimit Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

/// <summary>
/// Finds an agent app's command: an absolute path, else PATH (on Windows also trying PATHEXT, so npm's
/// <c>claude.cmd</c> is found), else where the app really lives (the Claude desktop app's bundled Claude Code, newest
/// version). Looked up again at every run, so app and desktop updates need no client restart.
/// </summary>
public static class CommandResolver
{
    // CB-655: the per-CLI path setting (by command name), so a run uses the same path the status shows. Seeded by
    // AgentCliRegistry and updated by CliPathService; every start/lookup goes through this one resolver.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Shared = new(StringComparer.OrdinalIgnoreCase);

    // CB-1318: an isolated set of configured paths for one async flow (tests): xUnit runs test classes in parallel, and
    // every AgentCliRegistry seeds or clears these entries, so a test asserting the resolver saw another class's clear.
    private static readonly AsyncLocal<System.Collections.Concurrent.ConcurrentDictionary<string, string>?> Scoped = new();

    private static System.Collections.Concurrent.ConcurrentDictionary<string, string> Configured => Scoped.Value ?? Shared;

    /// <summary>
    /// CB-1318: until the returned scope is disposed, this async flow (and the tasks it starts) reads and writes its own
    /// configured paths, starting empty; other flows keep the process-wide ones. Production code never calls it.
    /// </summary>
    public static IDisposable Isolate()
    {
        var outer = Scoped.Value;
        Scoped.Value = new(StringComparer.OrdinalIgnoreCase);
        return new Restore(() => Scoped.Value = outer);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    public static void SetConfigured(string command, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) Configured.TryRemove(command, out _);
        else Configured[command] = path.Trim();
    }

    private const string InstalledClaudeKey = "claude-agent-acp:uses-installed-claude";

    /// <summary>
    /// CB-2286: the Claude ACP adapter has no Claude binary of its own, so it is started with the installed Claude Code CLI
    /// (<c>agentClis.claude-agent-acp.useInstalledClaude</c>). Kept here so it is isolated with the paths.
    /// </summary>
    public static bool UsesInstalledClaude
    {
        get => Configured.ContainsKey(InstalledClaudeKey);
        set
        {
            if (value) Configured[InstalledClaudeKey] = "";
            else Configured.TryRemove(InstalledClaudeKey, out _);
        }
    }

    public static string Resolve(string command) => TryFind(command) ?? command;

    /// <summary>The full path of the command, or null when it is not installed.</summary>
    public static string? TryFind(string command) => TryFindIn(command, null, null);

    /// <summary>
    /// CB-3177: the same without the configured path. The self-check looks this way: its own last choice is a configured path too,
    /// and would come back as "PATH", before a newer install and before a setting that was taken away.
    /// </summary>
    public static string? TryFindUnconfigured(string command) => TryFindIn(command, null, null, configured: false);

    /// <summary>CB-1588: testable seam; null profile or search path means the process environment.</summary>
    internal static string? TryFindIn(string command, string? userProfile, string? searchPath, bool configured = true)
    {
        if (Path.IsPathRooted(command) || command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar))
        {
            if (IsBundledClaude(command))
            {
                // A pinned bundled path goes stale when the desktop app updates: prefer the newest bundled copy.
                return BundledClaude() ?? (File.Exists(command) ? command : null);
            }

            return File.Exists(command) ? command : null;
        }

        if (configured && Configured.TryGetValue(command, out var path) && File.Exists(path)) return path;
        return OnPath(command, searchPath) ?? (IsClaude(command) ? BundledClaude() : IsKilo(command) ? KiloInstall(userProfile) : null);
    }

    /// <summary>
    /// CB-1588: Kilo Code's installer puts the CLI in the user's home (<c>~/.kilo/bin/kilo</c>, on Windows
    /// <c>%USERPROFILE%\.kilo\bin\kilo.exe</c>) and only adds it to the shell startup file; a client started as a
    /// service without the interactive shell must still find it.
    /// </summary>
    public static string? KiloInstall(string? root = null)
    {
        var home = root ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return null;
        var exe = OperatingSystem.IsWindows() ? "kilo.exe" : "kilo";
        var candidate = Path.Combine(home, ".kilo", "bin", exe);
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// The Claude desktop app's own Claude Code CLI (newest version): on Windows
    /// <c>%LOCALAPPDATA%\Claude-Data\*\claude-code\&lt;version&gt;\*\claude.exe</c>.
    /// </summary>
    public static string? BundledClaude(string? root = null)
    {
        var roots = root is not null
            ? [root]
            : new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "Claude-Data"),
            };
        var exe = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        var found = new List<(Version Version, string Path)>();
        foreach (var r in roots.Where(Directory.Exists))
        {
            try
            {
                foreach (var account in Directory.EnumerateDirectories(r))
                {
                    var cc = Path.Combine(account, "claude-code");
                    if (!Directory.Exists(cc))
                    {
                        continue;
                    }

                    foreach (var versionDir in Directory.EnumerateDirectories(cc))
                    {
                        if (!Version.TryParse(Path.GetFileName(versionDir), out var v))
                        {
                            continue;
                        }

                        foreach (var build in Directory.EnumerateDirectories(versionDir))
                        {
                            var candidate = Path.Combine(build, exe);
                            if (File.Exists(candidate))
                            {
                                found.Add((v, candidate));
                            }
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // unreadable folder: skip
            }
        }

        return found.OrderBy(f => f.Version).Select(f => f.Path).LastOrDefault();
    }

    private static bool IsClaude(string command) =>
        Doctor.PortablePath.FileNameWithoutExtension(command).Equals("claude", StringComparison.OrdinalIgnoreCase);

    private static bool IsKilo(string command) =>
        Path.GetFileNameWithoutExtension(command).Equals("kilo", StringComparison.OrdinalIgnoreCase);

    /// <summary>The path is the Claude desktop app's bundled Claude Code (CB-357 names where the CLI was found).</summary>
    public static bool IsBundledClaude(string path) =>
        IsClaude(path) && path.Replace('\\', '/').Contains("/claude-code/", StringComparison.OrdinalIgnoreCase);

    private static string? OnPath(string command, string? searchPath = null)
    {
        var exts = OperatingSystem.IsWindows() && !Path.HasExtension(command)
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim('"'), command + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}

