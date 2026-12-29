using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-1310: the test gate running on this machine, read from the machine's gate lock (CB-1290,
/// <c>.github/scripts/gate-lock.sh</c>): <c>$GATE_LOCK_DIR</c>, else <c>~/.coordboard/gate.lock</c>. Its <c>info</c> file names
/// what runs, since when and in which folder (<c>dir=</c>); its holder touches <c>beat</c> every minute while it lives. A gate
/// counts while the beat is under <see cref="BeatFresh"/> old, so a dead holder stops counting within minutes. The client
/// reports a gate running in an agent's work folder, and the board takes it as that agent's activity: a long gate keeps
/// its card's claim lease (CB-513's lapsed twice during the chaos suite and the full gate).
/// CB-3533: a machine with several places (CB-3352) has a lock folder per place; <see cref="Running"/> reads them all.
/// CB-1764: the same lock now has a FIFO ticket queue (<see cref="Queue"/>, folders under <c>&lt;lock&gt;.q</c>) and a
/// history of finished gates (<c>&lt;lock&gt;.history</c>); the client reports an agent queued for a gate as waiting with
/// its position and estimated wait, so the board shows the gate queue and its ETAs.
/// </summary>
public sealed class GateProbe
{
    /// <summary>How old the beat may be for the gate to count as running (the script beats every 60 s).</summary>
    public static readonly TimeSpan BeatFresh = TimeSpan.FromMinutes(3);

    /// <summary>CB-2498: how many minutes a queue ticket without a <c>limit=</c> of its own counts (the script's TICKET_MIN).</summary>
    public const int TicketLimitMinutes = 180;

    /// <summary>CB-2498: the same for a release ticket, <c>kind=release</c> (the script's RELEASE_WAIT_MIN).</summary>
    public const int ReleaseTicketLimitMinutes = 240;

    /// <summary>CB-1764: the ETA assumed when no gate has finished yet (the script's GATE_LOCK_ETA_DEFAULT, in seconds).</summary>
    public const double DefaultGateSeconds = 600;

    /// <summary>CB-3533: how many places a machine's queue can have (the script's MAX_PLACES).</summary>
    public const int MaxPlaces = 4;

    private const int HistoryKeep = 20;

    private readonly string _lock;
    private readonly TimeProvider _clock;

    /// <param name="lockDir">The lock folder; null: <c>GATE_LOCK_DIR</c>, else <c>~/.coordboard/gate.lock</c>.</param>
    /// <param name="clock">The time, to judge the beat.</param>
    public GateProbe(string? lockDir, TimeProvider clock)
    {
        _lock = lockDir ?? DefaultLockDir();
        _clock = clock;
    }

    /// <summary>A running gate: what it is (<c>coord tests</c>), its folder and since when.</summary>
    public sealed record Gate(string What, string Dir, DateTimeOffset? Since)
    {
        /// <summary>The words the client page and the report use: <c>coord tests since 03:12 UTC</c>.</summary>
        public string Text => Since is { } s ? $"{What} since {s.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture)} UTC" : What;
    }

    /// <summary>CB-1764: one waiter in the machine's gate queue: its place (1 goes next after the running gate), what it
    /// waits to run, its folder, how long it has waited and the estimated time until it gets the lock.</summary>
    public sealed record GateTicket(int Position, string What, string Dir, DateTimeOffset? Since, TimeSpan Eta, bool Release = false)
    {
        public string Text => $"{What} (#{Position}, eta ~{(int)Math.Ceiling(Math.Max(0, Eta.TotalSeconds) / 60)} min)";
    }

    public static string DefaultLockDir() =>
        Environment.GetEnvironmentVariable("GATE_LOCK_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".coordboard", "gate.lock");

    /// <summary>CB-3356: how full the queue is; null on a machine without one.</summary>
    public TestQueueReport? Load() => GateLoad.Read(_lock, this, _clock.GetUtcNow());

    /// <summary>The gate running in place 1 now, or null (no lock, no dir in it, or a beat that stopped).</summary>
    public Gate? Current() => At(_lock);

    /// <summary>
    /// CB-3533: every gate running on this machine. Since CB-3352 a machine can have up to <see cref="MaxPlaces"/> places behind
    /// its one queue: place 1 is the lock folder, places 2 to 4 are <c>&lt;lock&gt;.2</c> to <c>&lt;lock&gt;.4</c>, each with its
    /// own <c>info</c> and <c>beat</c>. A place that does not exist, or whose beat stopped, has no gate.
    /// </summary>
    public IReadOnlyList<Gate> Running()
    {
        var gates = new List<Gate>();
        for (var place = 1; place <= MaxPlaces; place++)
        {
            if (At(place == 1 ? _lock : _lock + "." + place.ToString(CultureInfo.InvariantCulture)) is { } gate) gates.Add(gate);
        }

        return gates;
    }

    private Gate? At(string place)
    {
        try
        {
            var beat = Path.Combine(place, "beat");
            var info = Path.Combine(place, "info");
            if (!File.Exists(beat) || !File.Exists(info)) return null;
            if (_clock.GetUtcNow() - new DateTimeOffset(File.GetLastWriteTimeUtc(beat), TimeSpan.Zero) > BeatFresh) return null;
            var fields = ReadFields(info);
            if (fields is null || !fields.TryGetValue("dir", out var dir) || dir.Length == 0) return null;
            var what = fields.TryGetValue("what", out var w) && w.Length > 0 ? w : "gate";
            return new Gate(what, dir, ParseSince(fields));
        }
        catch (IOException)
        {
            return null; // the lock was released while we read it
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// CB-1764: the live queue tickets in arrival order (ticket 1 first), with the estimated wait each one has before it
    /// gets the lock, computed from the average of the last gates in <c>&lt;lock&gt;.history</c> (else ten minutes).
    /// Stale tickets (dead process, on Windows the one in <c>winpid=</c>, or older than their limit, <see cref="LimitMinutes"/>) are ignored. A missing queue is an
    /// empty list.
    /// </summary>
    public IReadOnlyList<GateTicket> Queue()
    {
        try
        {
            var queueDir = _lock + ".q";
            if (!Directory.Exists(queueDir)) return [];
            var now = _clock.GetUtcNow();
            var avg = AverageGateSeconds();
            var remaining = 0.0;
            if (Current()?.Since is { } since)
                remaining = Math.Max(0, avg - (now - since).TotalSeconds);
            var tickets = new List<GateTicket>();
            var dirs = Directory.GetDirectories(queueDir)
                .Where(d => Path.GetFileName(d).All(char.IsAsciiDigit) && Path.GetFileName(d).Length > 0)
                .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal);
            foreach (var dir in dirs)
            {
                var fields = ReadFields(Path.Combine(dir, "info"));
                if (fields is null || !IsLiveTicket(fields, now)) continue;
                if (!fields.TryGetValue("dir", out var gateDir) || gateDir.Length == 0) continue;
                var what = fields.TryGetValue("what", out var w) && w.Length > 0 ? w : "gate";
                var position = tickets.Count + 1;
                var eta = TimeSpan.FromSeconds(remaining + (position - 1) * avg);
                tickets.Add(new GateTicket(position, what, gateDir, ParseSince(fields), eta, fields.GetValueOrDefault("kind") == "release"));
            }
            return tickets;
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private Dictionary<string, string>? ReadFields(string info)
    {
        if (!File.Exists(info)) return null;
        return File.ReadAllLines(info)
            .Select(l => l.Split('=', 2))
            .Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.Ordinal);
    }

    private static DateTimeOffset? ParseSince(Dictionary<string, string> fields) =>
        fields.TryGetValue("started_at", out var at)
        && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? t : null;

    /// <summary>CB-2498: a ticket is judged by the limit it carries, as the script does since CB-2317; one that carries none
    /// (an older copy of the script) by the script's default for its kind.</summary>
    private static int LimitMinutes(Dictionary<string, string> fields)
    {
        if (fields.TryGetValue("limit", out var text)
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
            return minutes;
        return fields.TryGetValue("kind", out var kind) && kind == "release" ? ReleaseTicketLimitMinutes : TicketLimitMinutes;
    }

    private bool IsLiveTicket(Dictionary<string, string> fields, DateTimeOffset now)
    {
        if (!fields.TryGetValue("pid", out var pidText) || !int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            return false;
        if (fields.TryGetValue("started", out var startedText)
            && long.TryParse(startedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var started)
            && now.ToUnixTimeSeconds() - started > LimitMinutes(fields) * 60L)
            return false;
        // CB-2823: in Git Bash pid= is Git Bash's own number, which means nothing to Windows; winpid= is the Windows one
        // (CB-1985). A ticket without it (an older copy of the script) is judged by pid= as before.
        string? program = null;
        if (OperatingSystem.IsWindows()
            && fields.TryGetValue("winpid", out var winpidText)
            && int.TryParse(winpidText, NumberStyles.None, CultureInfo.InvariantCulture, out var winpid) && winpid > 0)
        {
            pid = winpid;
            program = fields.GetValueOrDefault("winexe");
        }
        return IsRunning(pid, program);
    }

    /// <summary>Whether the process lives. Windows gives the number of an ended process to another program soon, so a
    /// recorded <paramref name="program"/> (<c>bash.exe</c>) has to be the same too, as in the script.</summary>
    private static bool IsRunning(int pid, string? program)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!string.IsNullOrEmpty(program)
                && !string.Equals(process.ProcessName, Path.GetFileNameWithoutExtension(program), StringComparison.OrdinalIgnoreCase))
                return false;
            return !process.HasExited;
        }
        catch (Win32Exception)
        {
            return true; // it lives, but another user's or a protected process doesn't let us look closer
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private double AverageGateSeconds()
    {
        try
        {
            var history = _lock + ".history";
            if (!File.Exists(history)) return DefaultGateSeconds;
            var durations = File.ReadAllLines(history)
                .Select(l => double.TryParse(l.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : (double?)null)
                .Where(v => v is not null)
                .Select(v => v!.Value)
                .TakeLast(HistoryKeep)
                .ToList();
            return durations.Count > 0 ? durations.Average() : DefaultGateSeconds;
        }
        catch (IOException)
        {
            return DefaultGateSeconds;
        }
        catch (UnauthorizedAccessException)
        {
            return DefaultGateSeconds;
        }
    }

    /// <summary>
    /// Whether the gate's folder is the work folder or below it. <c>/</c> and <c>\</c> are alike, Git Bash's <c>/d/x</c> is
    /// <c>D:/x</c>, and on Windows the case is ignored.
    /// </summary>
    public static bool InFolder(string gateDir, string workDir)
    {
        ArgumentNullException.ThrowIfNull(gateDir);
        ArgumentNullException.ThrowIfNull(workDir);
        var g = Normalize(gateDir);
        var w = Normalize(workDir);
        if (w.Length == 0 || g.Length == 0) return false;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(g, w, cmp) || g.StartsWith(w + "/", cmp);
    }

    private static string Normalize(string path)
    {
        var p = path.Trim().Replace('\\', '/').TrimEnd('/');
        // Git Bash's /d/Repos/x is D:/Repos/x.
        if (OperatingSystem.IsWindows() && p.Length >= 2 && p[0] == '/' && char.IsLetter(p[1]) && (p.Length == 2 || p[2] == '/'))
            p = char.ToUpperInvariant(p[1]) + ":" + p[2..];
        return p;
    }
}
