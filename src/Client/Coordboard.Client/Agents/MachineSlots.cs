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

    // CB-2892: a failed sign-in is a pause of its own: a new sign-in ends it, and never the usage limit beside it.
    private readonly Dictionary<string, (DateTimeOffset Since, DateTimeOffset Until)> _signedOut = new(StringComparer.OrdinalIgnoreCase);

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
            if (PauseOf(key, now) is { } pause)
            {
                retryAt = pause.Until;
                why = pause.Why;
                return false;
            }

            if (_paused.Remove(key) | _signedOut.Remove(key))
            {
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
    /// CB-2892: a run of <paramref name="app"/> ended because the app's sign-in failed: it rests for every agent here until
    /// <see cref="EndSignInPause"/>, at the latest until <paramref name="until"/>. A second failure keeps the first one's
    /// beginning: a sign-in between the two still counts as new.
    /// </summary>
    public void PauseForSignIn(string app, DateTimeOffset until)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            var since = _signedOut.TryGetValue(key, out var have) && have.Until > now ? have.Since : now;
            _signedOut[key] = (since, until);
            _metrics.ProviderPaused(key, true);
        }
    }

    /// <summary>CB-2892: the app is signed in again. False when it was not paused for that. A usage limit goes on.</summary>
    public bool EndSignInPause(string app)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        lock (_gate)
        {
            if (!_signedOut.Remove(key)) return false;
            _metrics.ProviderPaused(key, PauseOf(key, clock.GetUtcNow()) is not null);
        }

        Eased?.Invoke(key);
        return true;
    }

    /// <summary>CB-2892: the apps that rest because their sign-in failed, with when that began.</summary>
    public IReadOnlyList<(string App, DateTimeOffset Since)> SignedOut()
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            return [.. _signedOut.Where(p => p.Value.Until > now).Select(p => (p.Key, p.Value.Since))];
        }
    }

    /// <summary>The app's pause now, the one that ends last, with the reason for a person; null when it isn't paused (call under the lock).</summary>
    private (DateTimeOffset Until, string Why)? PauseOf(string key, DateTimeOffset now)
    {
        var limit = _paused.TryGetValue(key, out var end) && end > now ? end : (DateTimeOffset?)null;
        if (_signedOut.TryGetValue(key, out var signIn) && signIn.Until > now && !(limit >= signIn.Until))
        {
            var what = SignInFailure.Command(key) is { } command ? $"run `{command}` there" : "sign in to it there";
            var then = AppSignIn.CanAsk(key)
                ? "the client looks every few minutes and goes on by itself"
                : "then restart the client and clear the pause on the board's Team page";
            return (signIn.Until, $"{key} is paused on this computer because its sign-in failed: {what}, {then} (at the latest {signIn.Until:u})");
        }

        return limit is { } until ? (until, $"{key} is paused on this computer until {until:u} (a usage limit)") : null;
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
                _metrics.ProviderPaused(key, PauseOf(key, clock.GetUtcNow()) is not null);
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
            return PauseOf(key, clock.GetUtcNow())?.Until;
        }
    }

    /// <summary>CB-2892: why the app rests on this computer and what ends it, for a person; null when it isn't paused.</summary>
    public string? WhyPaused(string app)
    {
        lock (_gate)
        {
            return PauseOf(DefaultAdapters.NormalizeApp(app), clock.GetUtcNow())?.Why;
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
                .. _paused.Keys.Union(_signedOut.Keys, StringComparer.OrdinalIgnoreCase)
                    .Select(key => (Key: key, Pause: PauseOf(key, now)))
                    .Where(p => p.Pause is not null)
                    .Select(p => new SupervisorAlerts.PausedProvider(p.Key, Since(p.Key, now), p.Pause!.Value.Until))
                    .OrderBy(p => p.Provider, StringComparer.OrdinalIgnoreCase),
            ];
        }
    }

    private DateTimeOffset Since(string key, DateTimeOffset now)
    {
        var limit = _paused.TryGetValue(key, out var until) && until > now ? _pausedSince.GetValueOrDefault(key, now) : now;
        return _signedOut.TryGetValue(key, out var signIn) && signIn.Until > now && signIn.Since < limit ? signIn.Since : limit;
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

