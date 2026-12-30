using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1970: an agent's process and everything it started, so that its end can be proven. Each process is known by its id and its
/// start, so an id the system gave to another process is never waited for or killed. A child is found through its parent, and on
/// Linux also through the process group the agent leads (CB-1971), so one whose parent has ended counts too. On Windows such a one
/// is not seen here; the client's job ends it with the client. macOS, which has no /proc, shows only the agent itself.
/// </summary>
internal sealed class AgentTree
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    private readonly Lock _gate = new();
    private readonly Dictionary<int, long> _members = [];
    private readonly int _root;
    private readonly IReadOnlyCollection<int> _clients;
    private readonly HashSet<int> _above = [];

    /// <param name="root">The agent.</param>
    /// <param name="clients">
    /// CB-4053: the clients that run now, the caller first. An agent's shell may have started one. They, what they started and what
    /// the caller was started by are never in the tree.
    /// </param>
    public AgentTree(int root, IReadOnlyCollection<int>? clients = null)
        : this(root, Started(root) ?? 0, clients ?? [])
    {
    }

    /// <summary>CB-4053: the tree of an agent that has ended itself: its process group, and what that started. <paramref name="started"/> is the agent's own start.</summary>
    public AgentTree(int root, long started, IReadOnlyCollection<int> clients)
    {
        _root = root;
        _clients = clients;
        _members[root] = started;
        if (clients.Count > 0)
        {
            foreach (var pid in Line(clients.First(), Parents(out _))) _above.Add(pid);
        }

        Look();
    }

    /// <summary>CB-4053: whether the process is a client, was started by one, or is one the caller was started by: it is not ended.</summary>
    public bool Spares(int pid) => _clients.Count > 0 && Spares(pid, Parents(out _));

    private bool Spares(int pid, Dictionary<int, int> parents) =>
        _clients.Count > 0 && (_above.Contains(pid) || Line(pid, parents).Any(_clients.Contains));

    /// <summary>The process, its parent, and theirs. A parent that started later only has the number of the real one.</summary>
    private static List<int> Line(int pid, Dictionary<int, int> parents)
    {
        var line = new List<int> { pid };
        while (parents.TryGetValue(pid, out var parent) && parent > 0 && !line.Contains(parent)
            && Started(parent) is { } above && Started(pid) is { } below && above <= below)
        {
            line.Add(parent);
            pid = parent;
        }

        return line;
    }

    /// <summary>
    /// CB-4053: who runs in the process group with this number and started at <paramref name="since"/> or later. Linux only: elsewhere
    /// the groups are not seen, and this is empty.
    /// </summary>
    internal static IReadOnlyList<int> GroupOf(int group, long since)
    {
        Parents(out var groups);
        return [.. groups.Where(g => g.Value == group && Started(g.Key) >= since).Select(g => g.Key).Order()];
    }

    /// <summary>CB-3303, Linux: every process this user can see.</summary>
    internal static IReadOnlyList<int> All() => Directory.Exists("/proc") ? [.. Parents(out _).Keys] : [];

    /// <summary>CB-3303, Linux: these processes and who shares a process group with them, as the parts of one command line do.</summary>
    internal static HashSet<int> WithGroupsOf(IEnumerable<int> pids)
    {
        Parents(out var groups);
        var shared = pids.Where(groups.ContainsKey).Select(p => groups[p]).ToHashSet();
        return [.. groups.Where(g => shared.Contains(g.Value)).Select(g => g.Key)];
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

    /// <summary>CB-3609: whether the process is one of the tree, or was until it ended (its number not given to another one since).</summary>
    public bool Knows(int pid)
    {
        lock (_gate)
        {
            Look();
            return _members.TryGetValue(pid, out var since) && (Started(pid) is not { } now || now == since);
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

    /// <summary>Ends what runs now, without waiting.</summary>
    public void KillRunning()
    {
        foreach (var pid in Running()) Kill(pid);
    }

    /// <summary>Adds the children that came since the last look, and theirs.</summary>
    private void Look()
    {
        lock (_gate)
        {
            var parents = Parents(out var groups);
            // The system gives no new process the number of a group that still has members. So while the agent runs, or nothing has
            // its number, the group is the agent's; a process that has the number and is not the agent leads a group of its own.
            if (!parents.ContainsKey(_root) || Started(_root) == _members[_root])
            {
                foreach (var (pid, group) in groups)
                {
                    if (group == _root && !_members.ContainsKey(pid) && Started(pid) is { } started && started >= _members[_root]
                        && !Spares(pid, parents)) _members[pid] = started;
                }
            }

            for (var found = true; found;)
            {
                found = false;
                foreach (var (pid, parent) in parents)
                {
                    if (_members.ContainsKey(pid) || !_members.TryGetValue(parent, out var since)) continue;
                    if (parents.ContainsKey(parent) && Started(parent) is { } now && now != since) continue; // the parent's id is another process now
                    if (Started(pid) is not { } started || started < since || Spares(pid, parents)) continue;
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
    internal static long? Started(int pid)
    {
        if (Directory.Exists("/proc")) return Stat(pid) is { } stat ? stat.Started : null;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Every process with its parent, and on Linux with its process group.</summary>
    private static Dictionary<int, int> Parents(out Dictionary<int, int> groups)
    {
        groups = [];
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
                    groups[pid] = stat.Group;
                }
            }
        }

        return parents;
    }

    /// <summary>Linux: parent, process group and start (in clock ticks since boot). A zombie has ended: it only waits to be collected.</summary>
    private static (int Parent, int Group, long Started)? Stat(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return fields[0] is "Z" or "X" ? null
                : (int.Parse(fields[1], CultureInfo.InvariantCulture), int.Parse(fields[2], CultureInfo.InvariantCulture), long.Parse(fields[19], CultureInfo.InvariantCulture));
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
