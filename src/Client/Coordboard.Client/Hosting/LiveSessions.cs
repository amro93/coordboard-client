using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;

namespace Coordboard.Client.Hosting;

/// <summary>CB-417: one process of a session's tree (its pid and the processes it started).</summary>
public sealed record SessionProcess(int Pid, int ParentPid, string Name);

/// <summary>
/// CB-417: a live session as the console shows it: how old its heartbeat and its last tool call are, the board server it
/// uses (the client's HTTP endpoint, the stdio shim, the run wrapper, or a run the client started), and its process tree.
/// </summary>
public sealed record LiveSessionRow(LiveSession Session, int? HeartbeatAgeSeconds, int? LastCallAgeSeconds, string Server, IReadOnlyList<SessionProcess> Processes);

/// <summary>CB-417: the Live sessions page: every live session, and the ones that ended in the last 30 minutes with why.</summary>
public sealed record SessionsSnapshot(DateTimeOffset At, IReadOnlyList<LiveSessionRow> Live, IReadOnlyList<EndedSession> Ended);

/// <summary>
/// CB-417 (D22, the console's Live sessions page): the client's session leases (<see cref="AgentHost.LiveSessions"/>) with
/// their process trees from the doctor's process scan (taken at most every 10 s; best effort: no tree when it fails).
/// </summary>
public sealed class LiveSessions(AgentHost host, ConfigStore config, TimeProvider clock, ISystemProbe? probe = null)
{
    public static readonly TimeSpan EndedShown = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ScanEvery = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private SystemSnapshot? _scan;
    private DateTimeOffset _scannedAt = DateTimeOffset.MinValue;

    public async Task<SessionsSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var live = host.LiveSessions();
        var scan = live.Any(s => s.Pid is not null) ? await ScanAsync(now, ct).ConfigureAwait(false) : null;
        var rows = live.Select(s => new LiveSessionRow(s,
                s.LastHeartbeatAt is { } hb ? Math.Max(0, (int)(now - hb).TotalSeconds) : null,
                s.LastCallAt is { } call ? Math.Max(0, (int)(now - call).TotalSeconds) : null,
                ServerOf(s), s.Pid is { } pid && scan is not null ? Tree(scan, pid) : []))
            .ToList();
        var ended = host.EndedSessions().Where(e => now - e.EndedAt <= EndedShown).ToList();
        return new SessionsSnapshot(now, rows, ended);
    }

    private string ServerOf(LiveSession s) => s.Kind switch
    {
        SessionKinds.ClientRun => "started by this client",
        SessionKinds.RunWrapper when s.RestartReason is { Length: > 0 } reason => $"restarted by the client ({reason})",
        SessionKinds.RunWrapper => s.Pid is { } p ? $"run wrapper (pid {p})" : "run wrapper",
        SessionKinds.McpStdio => s.Pid is { } p ? $"stdio shim: coordboard-client mcp {s.Handle} (pid {p})" : $"stdio shim: coordboard-client mcp {s.Handle}",
        _ => $"http://127.0.0.1:{config.Current.Port}/agents/{s.Handle}/mcp",
    };

    /// <summary>The process and everything it started (children that started after it, so a reused pid's children don't count).</summary>
    internal static List<SessionProcess> Tree(SystemSnapshot scan, int root)
    {
        if (scan.Find(root) is not { } top) return [];
        var tree = new List<SessionProcess> { new(top.Pid, top.ParentPid, top.Name) };
        var queue = new Queue<ProcessInfo>([top]);
        while (queue.Count > 0 && tree.Count < 50)
        {
            var parent = queue.Dequeue();
            foreach (var child in scan.Processes.Where(p => p.ParentPid == parent.Pid && p.Pid != parent.Pid
                         && (parent.StartedAt is null || p.StartedAt is null || p.StartedAt >= parent.StartedAt)))
            {
                if (tree.Exists(t => t.Pid == child.Pid)) continue;
                tree.Add(new SessionProcess(child.Pid, child.ParentPid, child.Name));
                queue.Enqueue(child);
            }
        }

        return tree;
    }

    private async Task<SystemSnapshot?> ScanAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (probe is null) return null;
        await _scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_scan is not null && now - _scannedAt < ScanEvery) return _scan;
            _scan = await probe.SnapshotAsync(ct).ConfigureAwait(false);
            _scannedAt = now;
            return _scan;
        }
#pragma warning disable CA1031 // best effort: the page shows the sessions without their trees
        catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
        {
            _scan = null;
            _scannedAt = now; // a failed scan (the probe can take 30 s to time out) is retried after ScanEvery, not every 2 s
            return null;
        }
        finally
        {
            _scanGate.Release();
        }
    }
}
