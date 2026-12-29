using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1970: an agent's process and everything it started, so that its end can be proven. Each process is known by its id and its
/// start, so an id the system gave to another process is never waited for or killed. A child is found through its parent: one
/// whose parent ended before anybody looked is not seen (CB-1971 keeps those together), and macOS, which has no /proc, shows
/// only the agent itself.
/// </summary>
internal sealed class AgentTree
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    private readonly Lock _gate = new();
    private readonly Dictionary<int, long> _members = [];

    public AgentTree(int root)
    {
        _members[root] = Started(root) ?? 0;
        Look();
    }

    /// <summary>The processes of the tree that still run.</summary>
    public IReadOnlyList<int> Running()
    {
        lock (_gate)
        {
            Look();
            return [.. _members.Where(m => Started(m.Key) == m.Value).Select(m => m.Key)];
        }
    }

    /// <summary>Waits until nothing of the tree runs, at most <paramref name="limit"/>; with <paramref name="kill"/> it ends what is left at every look.</summary>
    public async Task<bool> GoneAsync(TimeSpan limit, bool kill)
    {
        var watch = Stopwatch.StartNew();
        while (Running() is { Count: > 0 } left)
        {
            if (kill)
            {
                foreach (var pid in left) Kill(pid);
            }

            if (watch.Elapsed >= limit) return Running().Count == 0;
            await Task.Delay(Pause).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Adds the children that came since the last look, and theirs.</summary>
    private void Look()
    {
        lock (_gate)
        {
            var parents = Parents();
            for (var found = true; found;)
            {
                found = false;
                foreach (var (pid, parent) in parents)
                {
                    if (_members.ContainsKey(pid) || !_members.TryGetValue(parent, out var since)) continue;
                    if (parents.ContainsKey(parent) && Started(parent) is { } now && now != since) continue; // the parent's id is another process now
                    if (Started(pid) is not { } started || started < since) continue;
                    _members[pid] = started;
                    found = true;
                }
            }
        }
    }

    private void Kill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            lock (_gate)
            {
                if (Started(pid) == _members[pid]) process.Kill();
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // it has just ended, or can't be ended: the next look tells
        }
    }

    /// <summary>When the process started, in the system's own count; null when it doesn't run (or isn't ours to see).</summary>
    private static long? Started(int pid)
    {
        if (Directory.Exists("/proc")) return Stat(pid) is { } stat ? stat.Started : null;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.Ticks;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Every process with its parent.</summary>
    private static Dictionary<int, int> Parents()
    {
        var parents = new Dictionary<int, int>();
        if (OperatingSystem.IsWindows())
        {
            var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
            if (snapshot == -1) return parents;
            try
            {
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
                for (var more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                {
                    parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }
        else if (Directory.Exists("/proc"))
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && Stat(pid) is { } stat)
                {
                    parents[pid] = stat.Parent;
                }
            }
        }

        return parents;
    }

    /// <summary>Linux: parent and start (in clock ticks since boot). A zombie has ended: it only waits to be collected.</summary>
    private static (int Parent, long Started)? Stat(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return fields[0] is "Z" or "X" ? null
                : (int.Parse(fields[1], CultureInfo.InvariantCulture), long.Parse(fields[19], CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return null; // it ended while we read
        }
    }

    private const uint SnapProcess = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
