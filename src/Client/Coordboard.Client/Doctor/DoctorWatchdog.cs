using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Doctor;

/// <summary>
/// CB-371: sends the doctor's findings and fixes to the board as <c>agent.health</c> events (plan/client-revamp section 9).
/// A finding goes out when it is new and then at most once a minute while it lasts, however often the doctor runs (D13);
/// one that is gone goes out once as resolved. The board counts the repeats and opens the incident card. A finding whose
/// fix needs a person's yes is kept as a prompt for the local console until it goes away.
/// </summary>
public sealed class DoctorReporter(IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, TimeProvider clock, ActivityLog log, DeviceService? device = null)
{
    /// <summary>Reports only from an approved device (the board refuses others); without a device service (tests) always.</summary>
    private bool Approved => device is null || device.Status == DeviceStatuses.Approved;

    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(1);

    /// <summary>The board takes at most this many events per report.</summary>
    public const int MaxEvents = 50;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _sentAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DoctorFinding> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DoctorFinding> _confirm = new(StringComparer.Ordinal);

    /// <summary>Findings whose fix waits for a person's yes in the local console (the Doctor panel shows them).</summary>
    public IReadOnlyList<DoctorFinding> PendingConfirms
    {
        get
        {
            lock (_gate)
            {
                return [.. _confirm.Values.OrderBy(f => f.Id, StringComparer.Ordinal)];
            }
        }
    }

    /// <summary>Reports what changed since the last report. Returns the events sent (0 while the device is not approved).</summary>
    public async Task<int> ReportAsync(DoctorReport report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!Approved)
        {
            return 0;
        }

        var now = clock.GetUtcNow();
        var events = new List<HealthEvent>();
        lock (_gate)
        {
            var current = report.Findings.DistinctBy(f => f.Id).ToDictionary(f => f.Id, StringComparer.Ordinal);
            foreach (var f in current.Values)
            {
                if (!_sentAt.TryGetValue(f.Id, out var at) || now - at >= MinGap)
                {
                    events.Add(Event("finding", f));
                    _sentAt[f.Id] = now;
                }

                _open[f.Id] = f;
                if (f.FixKind == FixKinds.Confirm && _confirm.TryAdd(f.Id, f))
                {
                    log.Write(LogKinds.Error, f.Agent, $"doctor: {f.Title}. The fix ({f.Fix}) needs your yes: open the Doctor panel");
                }
            }

            foreach (var gone in _open.Keys.Where(id => !current.ContainsKey(id)).ToList())
            {
                events.Add(Event("resolved", _open[gone]));
                _open.Remove(gone);
                _sentAt.Remove(gone);
                _confirm.Remove(gone);
            }
        }

        return await SendAsync(events, ct).ConfigureAwait(false);
    }

    /// <summary>A fix's outcome (CB-369): <paramref name="held"/> when the check passed again after it.</summary>
    public Task<int> ReportFixAsync(DoctorFinding finding, bool held, string? detail = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (!Approved)
        {
            return Task.FromResult(0);
        }

        if (held)
        {
            lock (_gate)
            {
                _confirm.Remove(finding.Id);
            }
        }

        return SendAsync([Event(held ? "fixed" : "fix-failed", finding, detail)], ct);
    }

    /// <summary>
    /// The outcomes of a <c>doctor --fix</c> run (CB-369): a fix that held is sent as fixed, one that did not (or was given
    /// up) as fix-failed. Findings left alone (not auto, waiting, no fix) send nothing.
    /// </summary>
    public Task<int> ReportFixesAsync(DoctorFixReport fixes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fixes);
        if (!Approved)
        {
            return Task.FromResult(0);
        }

        var events = fixes.Results
            .Where(r => r.Outcome is FixOutcomes.Fixed or FixOutcomes.Failed or FixOutcomes.GivenUp)
            .Select(r => new HealthEvent(r.Outcome == FixOutcomes.Fixed ? "fixed" : "fix-failed", r.Id, r.Check, r.Agent, null, null, null, null,
                FixKinds.Auto, r.Outcome == FixOutcomes.GivenUp ? $"given up: {r.Detail}" : r.Detail))
            .ToList();
        return SendAsync(events, ct);
    }

    private static HealthEvent Event(string kind, DoctorFinding f, string? detail = null) =>
        new(kind, f.Id, f.Check, f.Agent, f.Severity, f.Title, f.Evidence, f.Fix, f.FixKind, detail);

    private async Task<int> SendAsync(List<HealthEvent> events, CancellationToken ct)
    {
        var cfg = config.Current;
        if (events.Count == 0 || cfg.Project is null || cfg.DeviceId is not { } deviceId)
        {
            return 0;
        }

        try
        {
            var token = await deviceTokens.GetAsync(ct).ConfigureAwait(false);
            foreach (var chunk in events.Chunk(MaxEvents))
            {
                await api.ReportHealthAsync(token, cfg.Project, deviceId, new HealthReport(chunk), ct).ConfigureAwait(false);
            }

            return events.Count;
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException)
        {
            // Not retried here (no loop): a finding that lasts goes out again on the next minute's run.
            log.Write(LogKinds.Error, null, $"doctor report failed: {e.Message}");
            return 0;
        }
    }
}

/// <summary>
/// CB-371: runs the doctor every minute and soon after a trigger (attach refused, mcp exit, push drop, 401), then reports
/// (<see cref="DoctorReporter"/>). A burst of triggers makes one run: the run waits <see cref="Debounce"/> and takes every
/// trigger raised meanwhile. Nothing a run does raises a trigger (D13).
/// CB-726 (self-heal first): when a run finds a problem the client owns (an auto fix), the watchdog applies the fix itself
/// through <see cref="DoctorFixer"/> (its loop guards: one fix per agent a minute, given up after two failures) and reports
/// what it tried, so the board shows "fixed itself" or one item with what was already tried.
/// </summary>
public sealed class DoctorWatchdog(DoctorService doctor, DoctorReporter reporter, PushListener push, TimeProvider clock, ActivityLog log,
    DoctorFixer? fixer = null, AgentFolders? folders = null, AgentHost? host = null)
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan Debounce { get; init; } = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _kick = new(0, 1);
    private readonly Lock _gate = new();
    private readonly List<string> _reasons = [];

    /// <summary>How many doctor runs the watchdog made (tests, the console).</summary>
    public int Runs { get; private set; }

    /// <summary>Runs the doctor soon (debounced). Safe to call from any thread, any number of times.</summary>
    public void Trigger(string reason)
    {
        lock (_gate)
        {
            if (_reasons.Count < 20)
            {
                _reasons.Add(reason);
            }

            if (_kick.CurrentCount == 0)
            {
                _kick.Release();
            }
        }
    }

    /// <summary>One doctor run and report. Returns the events sent.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        Runs++;
        if (host is not null) await host.RestoreFoldersAsync(ct).ConfigureAwait(false); // CB-3633: before the run, so it reports what is still wrong
        var report = await doctor.RunAsync(ct).ConfigureAwait(false);
        var sent = await reporter.ReportAsync(report, ct).ConfigureAwait(false);
        if (fixer is null || !report.Findings.Any(f => f.FixKind == FixKinds.Auto))
        {
            return sent;
        }

        // CB-726: fix what the client owns before anyone is asked; only fixed, failed and given-up outcomes are reported.
        var fixes = await fixer.FixAsync(confirm: false, ct).ConfigureAwait(false);
        foreach (var r in fixes.Results.Where(r => r.Outcome is FixOutcomes.Fixed or FixOutcomes.Failed))
        {
            log.Write(r.Outcome == FixOutcomes.Fixed ? LogKinds.Info : LogKinds.Error, r.Agent, $"doctor self-heal ({r.Check}): {r.Outcome}, {r.Detail}");
        }

        return sent + await reporter.ReportFixesAsync(fixes, ct).ConfigureAwait(false);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        push.Dropped += Trigger;
        folders?.Refused += Trigger; // CB-3386
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    log.Write(LogKinds.Error, null, $"doctor: {e.Message}");
                }

                if (!await WaitAsync(ct).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        finally
        {
            push.Dropped -= Trigger;
            folders?.Refused -= Trigger;
        }
    }

    /// <summary>Waits for the next minute or a trigger (then the debounce). False when stopping.</summary>
    private async Task<bool> WaitAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var kicked = _kick.WaitAsync(cts.Token);
            var done = await Task.WhenAny(kicked, Task.Delay(Interval, clock, cts.Token)).ConfigureAwait(false);
            await cts.CancelAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return false;
            }

            if (done == kicked && kicked.IsCompletedSuccessfully)
            {
                await Task.Delay(Debounce, clock, ct).ConfigureAwait(false);
                string[] reasons;
                lock (_gate)
                {
                    reasons = [.. _reasons.Distinct(StringComparer.Ordinal)];
                    _reasons.Clear();
                    if (_kick.CurrentCount > 0)
                    {
                        _kick.Wait(0); // triggers raised during the debounce are part of this run
                    }
                }

                log.Write(LogKinds.Info, null, $"doctor run: {string.Join("; ", reasons)}");
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
