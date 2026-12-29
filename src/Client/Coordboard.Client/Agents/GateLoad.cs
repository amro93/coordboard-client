using System.Globalization;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-3356: how full this machine's test queue is, for the board's Team page and its limit for new build cards.
/// <paramref name="WaitMinutes"/> is the longer of two middle values: the wait of the tests that got their turn in the last
/// hour, and the wait so far of those in the queue now; null when there is neither. <paramref name="BusyPercent"/> is how much
/// of the last hour the places were taken. Releases count as busy, not as waiting: they have an order of their own.
/// </summary>
public sealed record TestQueueReport(int Waiting, int Running, int Places, int? WaitMinutes, int BusyPercent);

/// <summary>CB-3356: reads <see cref="TestQueueReport"/> from the queue's log (<c>&lt;lock&gt;.log</c>), its tickets and its places.</summary>
public static class GateLoad
{
    /// <summary>More than a day of runs; the log only grows.</summary>
    private const int TailBytes = 256 * 1024;

    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    /// <summary>Null when this machine has no queue: nothing ever ran through <c>gate-lock.sh</c> here.</summary>
    public static TestQueueReport? Read(string lockDir, GateProbe probe, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(lockDir);
        ArgumentNullException.ThrowIfNull(probe);
        if (Tail(lockDir + ".log") is not { } lines) return null;

        var from = now - Window;
        var waits = new List<double>();
        var busy = TimeSpan.Zero;
        foreach (var line in lines)
        {
            // queued, taken, released, kind, exit, pid, who, folder, label, limit, place; "-" where there is none
            var f = line.Split('\t');
            if (f.Length < 9 || Time(f[1]) is not { } taken) continue;
            if (taken >= from && taken <= now && f[3] != "release" && Time(f[0]) is { } queued && queued <= taken) waits.Add((taken - queued).TotalMinutes);
            if (Time(f[2]) is { } released) busy += Within(taken, released, from, now);
        }

        var running = probe.Running();
        foreach (var gate in running)
        {
            if (gate.Since is { } since) busy += Within(since, now, from, now);
        }

        var tickets = probe.Queue();
        var waiting = tickets.Where(t => !t.Release && t.Since is not null).Select(t => Math.Max(0, (now - t.Since!.Value).TotalMinutes)).ToList();
        var places = Math.Max(Places(lockDir), running.Count);
        var share = busy.TotalMinutes / (Window.TotalMinutes * places);
        return new TestQueueReport(tickets.Count, running.Count, places, Longer(Middle(waits), Middle(waiting)), (int)Math.Round(Math.Clamp(share, 0, 1) * 100));
    }

    private static int? Longer(double? a, double? b) => a is null && b is null ? null : (int)Math.Round(Math.Max(a ?? 0, b ?? 0));

    private static double? Middle(List<double> values)
    {
        if (values.Count == 0) return null;
        values.Sort();
        var half = values.Count / 2;
        return values.Count % 2 == 1 ? values[half] : (values[half - 1] + values[half]) / 2;
    }

    private static TimeSpan Within(DateTimeOffset start, DateTimeOffset end, DateTimeOffset from, DateTimeOffset to)
    {
        var a = start > from ? start : from;
        var b = end < to ? end : to;
        return b > a ? b - a : TimeSpan.Zero;
    }

    private static DateTimeOffset? Time(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s is > 0 and < 100_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds(s) : null;

    /// <summary>CB-3352: <c>lanes=2</c> in <c>lanes.conf</c> beside the lock; one place without it.</summary>
    private static int Places(string lockDir)
    {
        var file = Environment.GetEnvironmentVariable("GATE_LANES") is { Length: > 0 } named ? named : Path.Combine(Path.GetDirectoryName(lockDir) ?? "", "lanes.conf");
        var lanes = (Tail(file) ?? []).Select(l => l.Split('#')[0].Replace(" ", "", StringComparison.Ordinal).Trim())
            .LastOrDefault(l => l.StartsWith("lanes=", StringComparison.Ordinal));
        return lanes is not null && int.TryParse(lanes["lanes=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= GateProbe.MaxPlaces ? n : 1;
    }

    private static List<string>? Tail(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var cut = stream.Length > TailBytes;
            if (cut) stream.Seek(-TailBytes, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            if (cut) reader.ReadLine(); // the rest of a line
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            return lines;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
