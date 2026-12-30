using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-342: the run slots and provider pauses of this machine, shared by every project the client serves. A provider
/// (an agent app such as <c>claude-code</c>) runs under one subscription per machine, so its limits belong to the
/// machine, not to a project: <c>runSlots</c> in client.json caps the client-started runs of an app at once across all
/// projects, and a usage limit one agent hits pauses that app for every agent here until it resets. Hand-attached
/// sessions are started by a person and never take a slot.
/// </summary>
public sealed class MachineSlots(ConfigStore config, TimeProvider clock, SupervisorMetrics? metrics = null)
{
    /// <summary>How soon a wake that found no free slot tries again.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);

    private readonly SupervisorMetrics _metrics = metrics ?? new SupervisorMetrics(new SupervisorAlertEvents(clock));
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _paused = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _pausedSince = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// CB-4101: the pause of an app ended early or got shorter. Every project's host tries its agents again that the pause
    /// turned away: they wait for the old end. Raised outside the lock.
    /// </summary>
    public event Action<string>? Eased;

    /// <summary>The app's slot count (null = no cap).</summary>
    public int? LimitOf(string app)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        return config.Current.RunSlots.TryGetValue(key, out var n) && n > 0 ? n : null;
    }

    /// <summary>
    /// Takes a slot for one client-started run of <paramref name="app"/>. False when the app is paused here (a usage
    /// limit) or all its slots are taken: <paramref name="retryAt"/> says when to try again and <paramref name="why"/> why.
    /// </summary>
    public bool TryAcquire(string app, out DateTimeOffset retryAt, out string why)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (_paused.TryGetValue(key, out var until))
            {
                if (until > now)
                {
                    retryAt = until;
                    why = $"{key} paused on this machine until {until:u} (a usage limit or a failed sign-in)";
                    return false;
                }

                _paused.Remove(key);
                _pausedSince.Remove(key);
                _metrics.ProviderPaused(key, false);
            }

            // CB-494: MaxConcurrentTasks caps the client's runs of every app together on this machine.
            if (config.Current.MaxConcurrentTasks is > 0 and var max && _running.Values.Sum() >= max)
            {
                retryAt = now + Retry;
                why = $"the machine runs {max} task(s) at once (maxConcurrentTasks) and all are taken";
                return false;
            }

            var running = _running.GetValueOrDefault(key);
            if (LimitOf(key) is { } limit && running >= limit)
            {
                retryAt = now + Retry;
                why = $"all {limit} {key} run slots of this machine are taken";
                return false;
            }

            _running[key] = running + 1;
            _metrics.SlotsInUse(key, running + 1);
            retryAt = now;
            why = "";
            return true;
        }
    }

    /// <summary>Gives a slot back (the run ended, or the wake started none).</summary>
    public void Release(string app)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        lock (_gate)
        {
            if (_running.TryGetValue(key, out var n))
            {
                if (n <= 1) _running.Remove(key);
                else _running[key] = n - 1;
                _metrics.SlotsInUse(key, Math.Max(0, n - 1));
            }
        }
    }

    /// <summary>A usage limit of <paramref name="app"/> pauses it for every agent on this machine until it resets.</summary>
    public void Pause(string app, DateTimeOffset until)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        lock (_gate)
        {
            if (!_paused.TryGetValue(key, out var have) || have < until)
            {
                _paused[key] = until;
                _pausedSince[key] = clock.GetUtcNow();
            }
            _metrics.ProviderPaused(key, true);
        }
    }

    /// <summary>
    /// CB-3822: the board ended or shortened a usage limit, so the pause it caused here ends then too (null = now). It never
    /// makes a pause longer.
    /// </summary>
    public void Shorten(string app, DateTimeOffset? until)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        lock (_gate)
        {
            if (!_paused.TryGetValue(key, out var have) || until >= have) return;
            if (until is { } end && end > clock.GetUtcNow())
            {
                _paused[key] = end;
            }
            else
            {
                _paused.Remove(key);
                _pausedSince.Remove(key);
                _metrics.ProviderPaused(key, false);
            }
        }

        Eased?.Invoke(key);
    }

    /// <summary>The app's pause end on this machine, if it is paused now.</summary>
    public DateTimeOffset? PausedUntil(string app)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        lock (_gate)
        {
            return _paused.TryGetValue(key, out var until) && until > clock.GetUtcNow() ? until : null;
        }
    }

    /// <summary>CB-494: whether the machine is under <c>maxConcurrentTasks</c> (always, with no cap): the supervisor claims only then.</summary>
    public bool HasRoom()
    {
        lock (_gate)
        {
            return config.Current.MaxConcurrentTasks <= 0 || _running.Values.Sum() < config.Current.MaxConcurrentTasks;
        }
    }

    /// <summary>CB-681: the apps paused on this machine now, with when the pause began and when it ends.</summary>
    public IReadOnlyList<SupervisorAlerts.PausedProvider> Paused()
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            return
            [
                .. _paused
                    .Where(p => p.Value > now)
                    .Select(p => new SupervisorAlerts.PausedProvider(p.Key, _pausedSince.GetValueOrDefault(p.Key, now), p.Value))
                    .OrderBy(p => p.Provider, StringComparer.OrdinalIgnoreCase),
            ];
        }
    }

    /// <summary>The runs of each app going now (for the local page and the doctor).</summary>
    public IReadOnlyDictionary<string, int> Running()
    {
        lock (_gate)
        {
            return new Dictionary<string, int>(_running, StringComparer.OrdinalIgnoreCase);
        }
    }
}

