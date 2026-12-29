using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1974: the memory (resident set, the working set on Windows) and the number of processes of an agent's whole tree.
/// Memory that processes share is counted for each of them, so the sum is rather too high than too low.
/// </summary>
public sealed record TreeUse(long Bytes, int Processes)
{
    /// <summary>What the processes use now; one that has just ended counts nothing. Null when this system does not tell.</summary>
    /// <param name="root">The agent's own process.</param>
    /// <param name="members">The tree as far as <see cref="AgentTree"/> sees it: on macOS that is the root only, so <c>ps</c> is asked there.</param>
    internal static TreeUse? Read(int root, IReadOnlyList<int> members)
    {
        if (OperatingSystem.IsMacOS()) return Ps() is { } table ? Sum(table, root) : null;
        long bytes = 0;
        var read = 0;
        var refused = false;
        foreach (var pid in members)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                bytes += process.WorkingSet64;
                read++;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                // it has just ended
            }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                refused = true;
            }
        }

        return read == 0 && refused ? null : new TreeUse(bytes, read);
    }

    /// <summary>The process table of <c>ps</c>: id, parent and memory in KB a line. Null when it does not answer.</summary>
    internal static string? Ps()
    {
        try
        {
            using var ps = Process.Start(new ProcessStartInfo("ps", ["-A", "-o", "pid=,ppid=,rss="]) { RedirectStandardOutput = true, UseShellExecute = false });
            if (ps is null) return null;
            var output = ps.StandardOutput.ReadToEndAsync();
            if (output.Wait(TimeSpan.FromSeconds(5))) return output.Result;
            ps.Kill();
            return null;
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            return null;
        }
    }

    /// <summary>The use of <paramref name="root"/> and everything below it in a table of <see cref="Ps"/>; null when the table can't be read.</summary>
    internal static TreeUse? Sum(string table, int root)
    {
        var rows = new Dictionary<int, (int Parent, long Kb)>();
        foreach (var line in table.Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 3 && int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent)
                && long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var kb))
            {
                rows[pid] = (parent, kb);
            }
        }

        if (rows.Count == 0) return null;
        var children = rows.ToLookup(r => r.Value.Parent, r => r.Key);
        var tree = new HashSet<int>();
        var left = new Queue<int>([root]);
        while (left.TryDequeue(out var pid))
        {
            if (!rows.ContainsKey(pid) || !tree.Add(pid)) continue;
            foreach (var child in children[pid]) left.Enqueue(child);
        }

        return new TreeUse(tree.Sum(pid => rows[pid].Kb) * 1024, tree.Count);
    }
}
