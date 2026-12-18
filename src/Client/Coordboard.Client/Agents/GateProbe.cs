using System.Globalization;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-1310: the test gate running on this machine, read from the machine's gate lock (CB-1290,
/// <c>.github/scripts/gate-lock.sh</c>): <c>$GATE_LOCK_DIR</c>, else <c>~/.coordboard/gate.lock</c>. Its <c>info</c> file names
/// what runs, since when and in which folder (<c>dir=</c>); its holder touches <c>beat</c> every minute while it lives. A gate
/// counts while the beat is under <see cref="BeatFresh"/> old, so a dead holder stops counting within minutes. The client
/// reports a gate running in an agent's work folder, and the board takes it as that agent's activity: a long gate keeps
/// its card's claim lease (CB-513's lapsed twice during the chaos suite and the full gate).
/// </summary>
public sealed class GateProbe
{
    /// <summary>How old the beat may be for the gate to count as running (the script beats every 60 s).</summary>
    public static readonly TimeSpan BeatFresh = TimeSpan.FromMinutes(3);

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

    public static string DefaultLockDir() =>
        Environment.GetEnvironmentVariable("GATE_LOCK_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".coordboard", "gate.lock");

    /// <summary>The gate running now, or null (no lock, no dir in it, or a beat that stopped).</summary>
    public Gate? Current()
    {
        try
        {
            var beat = Path.Combine(_lock, "beat");
            var info = Path.Combine(_lock, "info");
            if (!File.Exists(beat) || !File.Exists(info)) return null;
            if (_clock.GetUtcNow() - new DateTimeOffset(File.GetLastWriteTimeUtc(beat), TimeSpan.Zero) > BeatFresh) return null;
            var fields = File.ReadAllLines(info)
                .Select(l => l.Split('=', 2))
                .Where(p => p.Length == 2)
                .GroupBy(p => p[0], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.Ordinal);
            if (!fields.TryGetValue("dir", out var dir) || dir.Length == 0) return null;
            var what = fields.TryGetValue("what", out var w) && w.Length > 0 ? w : "gate";
            DateTimeOffset? since = fields.TryGetValue("started_at", out var at)
                && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
                ? t : null;
            return new Gate(what, dir, since);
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
