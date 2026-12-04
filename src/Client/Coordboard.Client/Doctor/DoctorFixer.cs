using System.Collections.Concurrent;
using Coordboard.Client.Agents;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;

namespace Coordboard.Client.Doctor;

/// <summary>What <c>doctor --fix</c> did with one finding (CB-369).</summary>
public static class FixOutcomes
{
    /// <summary>Fixed, and the check no longer reports it.</summary>
    public const string Fixed = "fixed";

    /// <summary>The fix ran but the check still reports it (counts towards giving up).</summary>
    public const string Failed = "failed";

    /// <summary>The fix failed twice: reported, never tried again while the finding lasts.</summary>
    public const string GivenUp = "given-up";

    /// <summary>A fix for this agent ran less than a minute ago.</summary>
    public const string Waiting = "waiting";

    /// <summary>Not the client's own state (manual or confirm): left alone.</summary>
    public const string NotAuto = "not-auto";

    /// <summary>An auto finding the client fixes by itself in its normal loop (no fix to run here).</summary>
    public const string NoFix = "no-fix";
}

public sealed record DoctorFixResult(string Id, string Check, string? Agent, string Outcome, string Detail);

public sealed record DoctorFixReport(DateTimeOffset At, IReadOnlyList<DoctorFixResult> Results, DoctorReport After);

/// <summary>One auto fix: it changes only state the client owns (its runs, its counters, its own re-sync).</summary>
public interface IDoctorFix
{
    /// <summary>The check whose findings it fixes.</summary>
    string Check { get; }

    /// <summary>Applies the fix; false when there was nothing of the client's own to change.</summary>
    Task<bool> ApplyAsync(DoctorFinding finding, CancellationToken ct);
}

/// <summary>
/// CB-369 (D13, D17 v2): <c>doctor --fix</c>. Applies an auto fix only to first-hand state (the client's own attached
/// runs, loop counters and connection), and verifies each by running the doctor again. Anything inferred from the process
/// list or other apps' files is manual or confirm and never touched. Loop guards: at most one fix per agent per minute, and
/// a fix that failed twice is reported and not retried while its finding lasts.
/// </summary>
public sealed class DoctorFixer(Func<CancellationToken, Task<DoctorReport>> runDoctor, IEnumerable<IDoctorFix> fixes, TimeProvider clock)
{
    public static readonly TimeSpan PerAgent = TimeSpan.FromMinutes(1);
    public const int MaxFailures = 2;

    private readonly Dictionary<string, IDoctorFix> _fixes = fixes.ToDictionary(f => f.Check, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastFix = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>How often, and how far apart, the fix is verified (a re-sync lands asynchronously).</summary>
    public int VerifyReads { get; init; } = 3;

    public TimeSpan VerifyDelay { get; init; } = TimeSpan.FromSeconds(2);

    public Task<DoctorFixReport> FixAsync(CancellationToken ct = default) => FixAsync(confirm: false, ct);

    /// <summary>
    /// CB-697: <paramref name="confirm"/> = the person said yes (<c>doctor --fix --yes</c>): confirm findings that have a
    /// fix here run it too. Without it they are only reported.
    /// </summary>
    public async Task<DoctorFixReport> FixAsync(bool confirm, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var report = await runDoctor(ct).ConfigureAwait(false);
            var after = report;
            // A finding that went away is forgiven: if it comes back, its fix may run again.
            foreach (var gone in _failures.Keys.Where(id => report.Findings.All(f => f.Id != id)).ToList())
            {
                _failures.TryRemove(gone, out _);
            }

            var results = new List<DoctorFixResult>();
            foreach (var f in report.Findings)
            {
                results.Add(await FixOneAsync(f, confirm, ct).ConfigureAwait(false));
            }

            if (results.Exists(r => r.Outcome is FixOutcomes.Fixed or FixOutcomes.Failed or FixOutcomes.GivenUp))
            {
                after = await runDoctor(ct).ConfigureAwait(false); // what is left after the fixes
            }

            return new DoctorFixReport(clock.GetUtcNow(), results, after);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DoctorFixResult> FixOneAsync(DoctorFinding f, bool confirm, CancellationToken ct)
    {
        DoctorFixResult R(string outcome, string detail) => new(f.Id, f.Check, f.Agent, outcome, detail);
        var confirmed = f.FixKind == FixKinds.Confirm && confirm && _fixes.ContainsKey(f.Check);
        if (f.FixKind != FixKinds.Auto && !confirmed)
        {
            return R(FixOutcomes.NotAuto, $"{f.FixKind}: {f.Fix}");
        }

        if (!_fixes.TryGetValue(f.Check, out var fix))
        {
            return R(FixOutcomes.NoFix, f.Fix);
        }

        if (_failures.GetValueOrDefault(f.Id) >= MaxFailures)
        {
            return R(FixOutcomes.GivenUp, $"the fix failed {MaxFailures} times: not retried; {f.Fix}");
        }

        var who = f.Agent ?? "(client)";
        var now = clock.GetUtcNow();
        if (_lastFix.TryGetValue(who, out var last) && now - last < PerAgent)
        {
            return R(FixOutcomes.Waiting, $"a fix for {who} ran {(int)(now - last).TotalSeconds} s ago: at most one per minute");
        }

        _lastFix[who] = now;
        bool applied;
        try
        {
            applied = await fix.ApplyAsync(f, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Failure(f, $"the fix threw: {e.Message}");
        }

        if (!applied)
        {
            return Failure(f, "nothing of the client's own to change");
        }

        for (var read = 0; read < Math.Max(1, VerifyReads); read++)
        {
            if (read > 0 && VerifyDelay > TimeSpan.Zero)
            {
                await Task.Delay(VerifyDelay, clock, ct).ConfigureAwait(false);
            }

            var again = await runDoctor(ct).ConfigureAwait(false);
            if (again.Findings.All(x => x.Id != f.Id))
            {
                _failures.TryRemove(f.Id, out _);
                return R(FixOutcomes.Fixed, "fixed and verified: the check no longer reports it");
            }
        }

        return Failure(f, "fixed, but the check still reports it");
    }

    private DoctorFixResult Failure(DoctorFinding f, string why)
    {
        var n = _failures.AddOrUpdate(f.Id, 1, (_, k) => k + 1);
        return new(f.Id, f.Check, f.Agent, n >= MaxFailures ? FixOutcomes.GivenUp : FixOutcomes.Failed,
            n >= MaxFailures ? $"{why}; failed {n} times: not retried" : $"{why} (attempt {n} of {MaxFailures})");
    }

    /// <summary>The run id in a finding id such as <c>lost-run:{guid}</c>.</summary>
    public static Guid? RunIdOf(DoctorFinding f)
    {
        ArgumentNullException.ThrowIfNull(f);
        var colon = f.Id.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && Guid.TryParse(f.Id[(colon + 1)..], out var id) ? id : null;
    }
}

/// <summary>lost-run: release the attached run the client holds whose owner is gone (detach only, no process ended).</summary>
public sealed class LostRunFix(AgentHost host) : IDoctorFix
{
    public string Check => "lost-run";

    public Task<bool> ApplyAsync(DoctorFinding finding, CancellationToken ct) =>
        DoctorFixer.RunIdOf(finding) is { } run ? host.ReleaseLostRunAsync(run) : Task.FromResult(false);
}

/// <summary>loop-stopped: reset the client's own loop counters for the run.</summary>
public sealed class LoopStoppedFix(LoopDetector loops) : IDoctorFix
{
    public string Check => "loop-stopped";

    public Task<bool> ApplyAsync(DoctorFinding finding, CancellationToken ct) =>
        Task.FromResult(DoctorFixer.RunIdOf(finding) is { } run && loops.Reset(run));
}

/// <summary>connection: re-sync now (device status, agents, push stream), as the client's own loop does every 30 s.</summary>
public sealed class ConnectionFix(Func<bool> resync) : IDoctorFix
{
    public string Check => "connection";

    public Task<bool> ApplyAsync(DoctorFinding finding, CancellationToken ct) => Task.FromResult(resync());
}
