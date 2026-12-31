using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-342: the run slots and provider pauses of this machine, shared by every project the client serves. A provider
/// (an agent app such as <c>claude-code</c>) runs under one subscription per machine, so its limits belong to the
/// machine, not to a project: <c>runSlots</c> in client.json caps the client-started runs of an app at once across all
/// projects, and a usage limit one agent hits pauses that app here until it resets, for every agent that spends the same
/// account (CB-3187, <see cref="AccountOf"/>). Hand-attached sessions are started by a person and never take a slot.
/// </summary>
public sealed class MachineSlots(ConfigStore config, TimeProvider clock, SupervisorMetrics? metrics = null)
{
    /// <summary>How soon a wake that found no free slot tries again.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);

    private readonly SupervisorMetrics _metrics = metrics ?? new SupervisorMetrics(new SupervisorAlertEvents(clock));
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Limit> _paused = new(StringComparer.OrdinalIgnoreCase); // by the name a person reads

    /// <summary>A usage limit of an app; with an account it holds only the agents that spend it, and those whose account isn't known.</summary>
    private sealed record Limit(string App, string? Account, DateTimeOffset Since, DateTimeOffset Until)
    {
        public bool Holds(string app, string? account) => string.Equals(App, app, StringComparison.OrdinalIgnoreCase)
            && (Account is null || account is null || string.Equals(Account, account, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>These have one sign-in per computer, whatever model an agent uses.</summary>
    private static readonly HashSet<string> OneSignIn = new(["claude-code", "codex", "antigravity", "gemini-cli"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// CB-3187: what an agent's usage limit belongs to when that is less than the whole app: in an app that works with several
    /// model providers (Kilo) the provider in the model's name, "deepseek" of "deepseek/chat". Null: the whole app, or not known.
    /// The board decides the same way.
    /// </summary>
    public static string? AccountOf(string app, string? model) =>
        !OneSignIn.Contains(DefaultAdapters.NormalizeApp(app)) && model?.IndexOf('/', StringComparison.Ordinal) is > 0 and var at ? model[..at].Trim() : null;

    private static string NameOf(string app, string? account) => account is null ? app : $"{app} ({account})";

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
    public bool TryAcquire(string app, out DateTimeOffset retryAt, out string why, string? account = null)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (PauseOf(key, account, now) is { } pause)
            {
                retryAt = pause.Until;
                why = pause.Why;
                return false;
            }

            foreach (var over in _paused.Where(p => p.Value.Holds(key, null) && p.Value.Until <= now).Select(p => p.Key).ToList())
            {
                _paused.Remove(over);
                Measure(over, now);
            }

            if (_signedOut.Remove(key)) Measure(key, now);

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

    /// <summary>
    /// A usage limit of <paramref name="app"/> pauses it until it resets, for every agent on this machine that spends
    /// <paramref name="account"/> (null: every agent of the app).
    /// </summary>
    public void Pause(string app, DateTimeOffset until, string? account = null)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        var name = NameOf(key, account);
        lock (_gate)
        {
            if (!_paused.TryGetValue(name, out var have) || have.Until < until)
            {
                _paused[name] = new Limit(key, account, clock.GetUtcNow(), until);
            }
            _metrics.ProviderPaused(name, true);
        }
    }

    /// <summary>Whether a pause of that name still holds, for the metrics (call under the lock).</summary>
    private void Measure(string name, DateTimeOffset now) => _metrics.ProviderPaused(name,
        (_paused.TryGetValue(name, out var limit) && limit.Until > now) || (_signedOut.TryGetValue(name, out var signIn) && signIn.Until > now));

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
            Measure(key, clock.GetUtcNow());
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

    /// <summary>
    /// The pause that holds an agent of the app with that account (null: not known, so any pause of the app) and ends last, with
    /// the reason for a person; null when none does (call under the lock).
    /// </summary>
    private (DateTimeOffset Until, string Why)? PauseOf(string key, string? account, DateTimeOffset now)
    {
        var limit = _paused.Values.Where(l => l.Until > now && l.Holds(key, account)).MaxBy(l => l.Until);
        if (_signedOut.TryGetValue(key, out var signIn) && signIn.Until > now && !(limit?.Until >= signIn.Until))
        {
            var what = SignInFailure.Command(key) is { } command ? $"run `{command}` there" : "sign in to it there";
            var then = AppSignIn.CanAsk(key)
                ? "the client looks every few minutes and goes on by itself"
                : "then restart the client and clear the pause on the board's Team page";
            return (signIn.Until, $"{key} is paused on this computer because its sign-in failed: {what}, {then} (at the latest {signIn.Until:u})");
        }

        return limit is null ? null : (limit.Until, $"{NameOf(limit.App, limit.Account)} is paused on this computer until {limit.Until:u} (a usage limit)");
    }

    /// <summary>
    /// CB-3822: the board ended or shortened a usage limit, so the pause it caused here ends then too (null = now). It never
    /// makes a pause longer.
    /// </summary>
    public void Shorten(string app, DateTimeOffset? until, string? account = null)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        var name = NameOf(key, account);
        lock (_gate)
        {
            if (!_paused.TryGetValue(name, out var have) || until >= have.Until) return;
            var now = clock.GetUtcNow();
            if (until is { } end && end > now)
            {
                _paused[name] = have with { Until = end };
            }
            else
            {
                _paused.Remove(name);
                Measure(name, now);
            }
        }

        Eased?.Invoke(key);
    }

    /// <summary>The app's pause end on this machine, if it is paused now (with an account: for the agents that spend it).</summary>
    public DateTimeOffset? PausedUntil(string app, string? account = null)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        lock (_gate)
        {
            return PauseOf(key, account, clock.GetUtcNow())?.Until;
        }
    }

    /// <summary>CB-2892: why the app rests on this computer and what ends it, for a person; null when it isn't paused.</summary>
    public string? WhyPaused(string app, string? account = null)
    {
        lock (_gate)
        {
            return PauseOf(DefaultAdapters.NormalizeApp(app), account, clock.GetUtcNow())?.Why;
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

    /// <summary>CB-681: the apps paused on this machine now, one line per account, with when the pause began and when it ends.</summary>
    public IReadOnlyList<SupervisorAlerts.PausedProvider> Paused()
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            return
            [
                .. _paused.Keys.Union(_signedOut.Keys, StringComparer.OrdinalIgnoreCase)
                    .Select(name => (Name: name, Limit: _paused.GetValueOrDefault(name), SignIn: _signedOut.GetValueOrDefault(name)))
                    .Select(p => (p.Name, Limit: p.Limit?.Until > now ? p.Limit : null, SignIn: p.SignIn.Until > now ? p.SignIn : ((DateTimeOffset Since, DateTimeOffset Until)?)null))
                    .Where(p => p.Limit is not null || p.SignIn is not null)
                    .Select(p => new SupervisorAlerts.PausedProvider(p.Name,
                        new[] { p.Limit?.Since, p.SignIn?.Since }.Min()!.Value, new[] { p.Limit?.Until, p.SignIn?.Until }.Max()!.Value))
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

