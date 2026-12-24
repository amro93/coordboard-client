namespace Coordboard.Client.Connection;

/// <summary>CB-1969: a late request for a run that has ended: nothing is started or kept for it any more.</summary>
public sealed class SessionEndedException(Guid runId) : InvalidOperationException($"run {runId} has ended");

/// <summary>
/// CB-1969: the one list of what runs in a project: the client's own runs, supervised cards, hand-attached and MCP
/// sessions, and the supervisor. A run ends in one way (<see cref="EndAsync"/>): it leaves the list first, so nothing new
/// can be kept for it, then its end actions drop what belongs to it. The last ids that ended are remembered, so that a late
/// request does not bring a run back.
/// </summary>
public sealed class SessionRegistry(TimeProvider clock) : ISessionRegistry, IDisposable, IAsyncDisposable
{
    /// <summary>How many ended run ids are remembered. A late request comes within seconds, not a thousand runs later.</summary>
    public const int EndedKept = 1000;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, List<(SessionEntry Entry, Func<CancellationToken, ValueTask>? OnEnd)>> _runs = [];
    private readonly RecentIds _ended = new(EndedKept);

    public SessionEntry Register(SessionEntry entry, Func<CancellationToken, ValueTask>? onEnd = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            if (_ended.Contains(entry.RunId))
            {
                throw new SessionEndedException(entry.RunId);
            }

            if (!_runs.TryGetValue(entry.RunId, out var entries))
            {
                _runs[entry.RunId] = entries = [];
            }

            entries.RemoveAll(e => e.Entry.Kind == entry.Kind); // the same thing again, with a new end time or action
            entries.Add((entry, onEnd));
        }

        return entry;
    }

    public bool TryGet(Guid runId, out SessionEntry? entry)
    {
        lock (_gate)
        {
            entry = _runs.TryGetValue(runId, out var entries) ? entries[0].Entry : null;
            return entry is not null;
        }
    }

    public bool HasEnded(Guid runId)
    {
        lock (_gate)
        {
            return _ended.Contains(runId);
        }
    }

    public IReadOnlyList<SessionEntry> Active(string? project = null)
    {
        lock (_gate)
        {
            return [.. _runs.Values.SelectMany(e => e).Select(e => e.Entry)
                .Where(e => project is null || string.Equals(e.Project, project, StringComparison.OrdinalIgnoreCase))];
        }
    }

    public async ValueTask EndAsync(Guid runId, string reason, CancellationToken ct = default)
    {
        List<(SessionEntry Entry, Func<CancellationToken, ValueTask>? OnEnd)>? entries;
        lock (_gate)
        {
            // The supervisor's id is the client's own for as long as it lives: it registers again after losing the device.
            if (!_runs.Remove(runId, out entries) || entries.Exists(e => e.Entry.Kind >= SessionKind.Run))
            {
                _ended.TryAdd(runId);
            }
        }

        List<Exception>? failed = null;
        foreach (var (_, onEnd) in entries ?? [])
        {
            try
            {
                if (onEnd is not null)
                {
                    await onEnd(ct).ConfigureAwait(false);
                }
            }
#pragma warning disable CA1031 // one action that fails must not keep the others from dropping what they hold
            catch (Exception e)
#pragma warning restore CA1031
            {
                (failed ??= []).Add(e); break;
            }
        }

        if (failed is not null)
        {
            throw new AggregateException($"run {runId} ended ({reason}), but not everything of it could be dropped", failed);
        }
    }

    public async ValueTask<int> PruneAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var expired = Active().Where(e => e.ExpiresAt is { } until && until < now).Select(e => e.RunId).Distinct().ToList();
        foreach (var runId in expired)
        {
            await EndAsync(runId, "expired", ct).ConfigureAwait(false);
        }

        return expired.Count;
    }

    /// <summary>The client stops: every entry ends. What is saved for the next start (a hand-attached run) stays saved.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var runId in Active().Select(e => e.RunId).Distinct().Skip(1).ToList())
        {
            try
            {
                await EndAsync(runId, "client stopping").ConfigureAwait(false);
            }
            catch (AggregateException)
            {
                // The process ends: what an action could not drop goes with it.
            }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>CB-1969: the last ids that were added, at most so many: the oldest is forgotten first. Not thread-safe.</summary>
internal sealed class RecentIds(int keep)
{
    private readonly HashSet<Guid> _ids = [];
    private readonly Queue<Guid> _order = new();

    public int Count => _ids.Count;

    public bool Contains(Guid id) => _ids.Contains(id);

    /// <summary>False when the id is among the last ones already.</summary>
    public bool TryAdd(Guid id)
    {
        if (!_ids.Add(id))
        {
            return false;
        }

        _order.Enqueue(id);
        if (_order.Count > keep * 1000)
        {
            _ids.Remove(_order.Dequeue());
        }

        return true;
    }
}
