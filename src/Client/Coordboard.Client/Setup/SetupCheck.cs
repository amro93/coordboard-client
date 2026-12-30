using Coordboard.Client.Doctor;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-2703: the doctor at the end of setup. It ran seconds after the client had started and the agent was made, before the
/// connection for board events was up and before the client had read the new agent from the board, and reported both as
/// problems. While one of these two is there it looks again for a short time; what is still there then is real.
/// </summary>
internal static class SetupCheck
{
    /// <summary>The client is connected and has the agent a few seconds after the setup made it.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan Every = TimeSpan.FromSeconds(1);

    /// <summary>The doctor's report; <paramref name="agent"/> is the agent this setup made, or null.</summary>
    public static async Task<DoctorReport> RunAsync(Func<CancellationToken, Task<DoctorReport>> doctor, string? agent, TimeProvider clock, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(doctor);
        ArgumentNullException.ThrowIfNull(clock);
        var until = clock.GetUtcNow() + Limit;
        while (true)
        {
            var report = await doctor(ct).ConfigureAwait(false);
            if (clock.GetUtcNow() >= until || !report.Findings.Any(f => MayBeTheStart(f, agent))) return report;
            await Task.Delay(Every, clock, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Another agent that is not homed here is no matter of this start.</summary>
    private static bool MayBeTheStart(DoctorFinding finding, string? agent) =>
        finding.Id == DoctorChecks.PushFinding
        || (finding.Check == "not-homed" && agent is not null && string.Equals(finding.Agent, agent, StringComparison.OrdinalIgnoreCase));
}
