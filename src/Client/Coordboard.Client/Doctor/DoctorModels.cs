namespace Coordboard.Client.Doctor;

/// <summary>How a finding is fixed (CB-367, plan/client-revamp section 9).</summary>
public static class FixKinds
{
    /// <summary>Safe: the client fixes it by itself (CB-369).</summary>
    public const string Auto = "auto";

    /// <summary>Disruptive (stops an app a person may be using): asks first unless the agent's policy allows it.</summary>
    public const string Confirm = "confirm";

    /// <summary>Only a person (or a project admin on the board) can fix it: the finding says how.</summary>
    public const string Manual = "manual";
}

public static class Severities
{
    public const string Critical = "critical", High = "high", Medium = "medium", Low = "low";

    public static int Rank(string s) => s switch { Critical => 0, High => 1, Medium => 2, _ => 3 };
}

/// <summary>
/// One problem the doctor found. <see cref="Id"/> is stable for the same problem (check + agent + subject) so a
/// watchdog can dedupe repeats and count them (CB-371).
/// </summary>
public sealed record DoctorFinding(
    string Id,
    string Check,
    string? Agent,
    string Severity,
    string Title,
    string Evidence,
    string Fix,
    string FixKind,
    string? Card = null,
    // CB-2205: the CLI whose install action fixes this finding (the same PO-approved flow as the Devices page).
    string? InstallCli = null);

public sealed record DoctorReport(DateTimeOffset At, int Processes, IReadOnlyList<DoctorFinding> Findings)
{
    public bool Healthy => Findings.Count == 0;
}

/// <summary>A process as the doctor sees it.</summary>
public sealed record ProcessInfo(int Pid, int ParentPid, string Name, string? CommandLine, DateTimeOffset? StartedAt = null);

/// <summary>What runs on this device right now: processes and the TCP ports they listen on.</summary>
public sealed record SystemSnapshot(
    IReadOnlyList<ProcessInfo> Processes,
    IReadOnlyDictionary<int, IReadOnlyList<int>> ListenersByPort,
    // CB-542: why the probe could not read the process list (null when it did). The doctor shows this instead of
    // reporting a silent "healthy" from an empty snapshot.
    string? Error = null)
{
    public static SystemSnapshot Empty { get; } = new([], new Dictionary<int, IReadOnlyList<int>>());

    public ProcessInfo? Find(int pid) => Processes.FirstOrDefault(p => p.Pid == pid);

    public bool IsAlive(int pid) => Processes.Any(p => p.Pid == pid);

    public IEnumerable<ProcessInfo> ChildrenOf(int pid) => Processes.Where(p => p.ParentPid == pid && p.Pid != pid);

    public IEnumerable<ProcessInfo> DescendantsOf(int pid)
    {
        var seen = new HashSet<int> { pid };
        var queue = new Queue<int>([pid]);
        while (queue.TryDequeue(out var current))
        {
            foreach (var child in ChildrenOf(current))
            {
                if (seen.Add(child.Pid))
                {
                    queue.Enqueue(child.Pid);
                    yield return child;
                }
            }
        }
    }
}

/// <summary>Reads the processes and listening ports of this device. Swapped for a fake in tests.</summary>
public interface ISystemProbe
{
    Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default);
}

/// <summary>
/// A run the client holds for an attached agent (from the agent host). <paramref name="OwnerPid"/> is the process that
/// attached it (null for a client-hosted MCP session, CB-334); <paramref name="LastCallAt"/> is its last board call
/// (CB-397), null when none.
/// </summary>
public sealed record AttachedRunInfo(Guid RunId, string Handle, int? OwnerPid, DateTimeOffset StartedAt, bool Looping, DateTimeOffset? LastCallAt = null);

/// <summary>Everything a check reads. Built once per doctor run.</summary>
public sealed record DoctorContext(
    DateTimeOffset Now,
    Config.ClientConfig Config,
    string? ConfigPath,
    IReadOnlyCollection<string> HomedAgents,
    IReadOnlyList<Agents.AgentState> Agents,
    IReadOnlyList<AttachedRunInfo> AttachedRuns,
    string DeviceStatus,
    string PushState,
    SystemSnapshot System,
    Func<string, string?> ResolveCommand,
    Func<string, string?> ReadFile,
    // CB-697: the Antigravity settings folders whose mcp_config.json the stray-entry check reads (null: not checked).
    IReadOnlyList<string>? AntigravityHomes = null,
    // CB-2286: why the last automatic install of the Claude ACP adapter failed and when it is tried again (null: it did not).
    Agents.ClaudeAcpInstallState.Failure? AcpInstallFailure = null,
    // CB-3898: whether an agent starts in bypass mode, as the board last said and as this computer can (null: as the board said).
    Func<string, bool>? StartsInBypass = null);

public interface IDoctorCheck
{
    string Name { get; }

    IEnumerable<DoctorFinding> Run(DoctorContext context);
}
