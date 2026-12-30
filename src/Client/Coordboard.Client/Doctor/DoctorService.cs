using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Doctor;

/// <summary>
/// CB-368: runs every doctor check against one snapshot of this device and keeps the last report. Read-only: it changes
/// nothing (the fixes come with CB-369, the watchdog with CB-371).
/// </summary>
public sealed class DoctorService(
    ConfigStore config,
    AgentHost host,
    DeviceService device,
    PushListener push,
    ISystemProbe probe,
    TimeProvider clock,
    Hosting.ClientMetrics? metrics = null,
    AntigravityHomesSource? antigravity = null,
    Hosting.HandAttachedRestarter? handAttached = null,
    AgentFolders? folders = null,
    ClaudeAcpInstallState? acpInstall = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DoctorReport? Last { get; private set; }

    public IReadOnlyList<IDoctorCheck> Checks { get; init; } = DoctorChecks.All;

    public async Task<DoctorReport> RunAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snapshot = await probe.SnapshotAsync(ct).ConfigureAwait(false);
            var context = new DoctorContext(
                clock.GetUtcNow(),
                config.Current,
                config.Path,
                [.. host.Agents.Where(a => !a.Retired).Select(a => a.Handle)],
                [.. host.Agents],
                host.AttachedRuns(),
                device.Status,
                push.State,
                snapshot,
                CommandResolver.TryFind,
                ReadFile,
                (antigravity ?? AntigravityHomesSource.Real).Homes(),
                acpInstall?.LastFailure,
                host.StartsInBypass);
            var findings = Checks
                .SelectMany(check => Safe(check, context))
                // CB-542: an unreadable process list is a finding, not a silently healthy report.
                .Concat(snapshot.Error is { } error
                    ? [new DoctorFinding("process-list-unavailable", "process list", null, Severities.High,
                        "The process list could not be read", error,
                        "Restart the client; if it persists, report it on the board.", FixKinds.Manual)]
                    : Array.Empty<DoctorFinding>())
                .Concat(handAttached?.HealthFindings() ?? [])
                // CB-1254: an agent homed here that has no work folder (and none could be set up); one finding per agent.
                .Concat((folders?.HealthFindings() ?? []).Where(f => context.HomedAgents.Contains(f.Agent!, StringComparer.OrdinalIgnoreCase)))
                .OrderBy(f => Severities.Rank(f.Severity))
                .ThenBy(f => f.Agent, StringComparer.Ordinal)
                .ThenBy(f => f.Id, StringComparer.Ordinal)
                .ToList();
            Last = new DoctorReport(context.Now, snapshot.Processes.Count, findings);
            metrics?.Record(Hosting.MetricSeries.DoctorFindings, null, findings.Count); // CB-414
            return Last;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A check that throws becomes a finding of its own instead of hiding the others.</summary>
    private static IEnumerable<DoctorFinding> Safe(IDoctorCheck check, DoctorContext context)
    {
        try
        {
            return [.. check.Run(context)];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return [new DoctorFinding($"check-failed:{check.Name}", check.Name, null, Severities.Low,
                $"The {check.Name} check failed", e.Message, "Report it on the board.", FixKinds.Manual)];
        }
    }

    private static string? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>CB-697: the Antigravity settings folders the doctor reads and its stray-entry fix edits; tests point it at a temp folder.</summary>
public sealed record AntigravityHomesSource(Func<IReadOnlyList<string>> Homes)
{
    public static AntigravityHomesSource Real { get; } = new(() => Setup.AgentLink.AntigravityHomes());
}
