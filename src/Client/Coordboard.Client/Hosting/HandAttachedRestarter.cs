using System.Collections.Concurrent;
using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;

namespace Coordboard.Client.Hosting;

/// <summary>CB-722: a child process started by <see cref="HandAttachedRestarter"/>.</summary>
public interface IHandAttachedProcess : IDisposable
{
    int Pid { get; }
    Task<int> WaitForExitAsync(CancellationToken ct = default);
    void Kill();
}

/// <summary>CB-722: starts a remembered <c>coordboard-client run</c> command with the attached environment.</summary>
public interface IHandAttachedLauncher
{
    IHandAttachedProcess Start(RememberedRunRow run, string token, string mcpUrl, Guid sessionId);
}

/// <summary>Production launcher: spawns the child process with <c>COORDBOARD_*</c> env vars and a job object.</summary>
public sealed class SystemHandAttachedLauncher : IHandAttachedLauncher
{
    public IHandAttachedProcess Start(RememberedRunRow run, string token, string mcpUrl, Guid sessionId)
    {
        ArgumentNullException.ThrowIfNull(run);
        var psi = new ProcessStartInfo(CommandResolver.Resolve(run.FileName))
        {
            UseShellExecute = false,
            WorkingDirectory = string.IsNullOrWhiteSpace(run.WorkDir) ? Environment.CurrentDirectory : run.WorkDir,
            InheritedHandles = [],
        };
        foreach (var a in run.Args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["COORDBOARD_AGENT_TOKEN"] = token;
        psi.Environment["COORDBOARD_MCP_URL"] = mcpUrl;
        psi.Environment["COORDBOARD_PROJECT"] = run.Project;
        psi.Environment["COORDBOARD_AGENT"] = run.Handle;
        psi.Environment["COORDBOARD_SESSION_ID"] = sessionId.ToString();

        var process = Process.Start(psi)!;
        ChildProcessJob.Add(process);
        return new SystemProcess(process);
    }

    private sealed class SystemProcess(Process process) : IHandAttachedProcess
    {
        public int Pid => process.Id;

        public async Task<int> WaitForExitAsync(CancellationToken ct = default)
        {
            var status = await process.WaitForExitStatusAsync(ct).ConfigureAwait(false);
            return status.ExitCode;
        }

        public void Kill()
        {
            try
            {
                process.Kill(entireProcessTree: true);
                if (!process.TryWaitForExitStatus(TimeSpan.FromSeconds(5), out _))
                {
                    // the process could not be confirmed gone; the OS will reap it
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already exited
            }
        }

        public void Dispose() => process.Dispose();
    }
}

/// <summary>
/// CB-722: remembers hand-attached <c>coordboard-client run &lt;handle&gt; -- &lt;cmd&gt;</c> sessions and restarts
/// them after a client restart or unexpected child exit, with exponential backoff and an <c>agent.health</c> finding
/// when a run keeps failing.
/// </summary>
public sealed class HandAttachedRestarter(
    AgentHost host,
    AgentStateStore store,
    ConfigStore config,
    TimeProvider clock,
    ActivityLog log,
    IHandAttachedLauncher? launcher = null) : IAsyncDisposable
{
    public static readonly IReadOnlyList<TimeSpan> BackoffSchedule =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
    ];

    public const int DefaultMaxFailures = 5;

    private readonly IHandAttachedLauncher _launcher = launcher ?? new SystemHandAttachedLauncher();
    private readonly ConcurrentDictionary<string, RetryState> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveChild> _children = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private volatile bool _stopping; // CB-3862: the client stops: nothing is opened any more

    public int MaxFailures { get; init; } = DefaultMaxFailures;

    /// <summary>Raised when a run hits <see cref="MaxFailures"/> so the watchdog can report an <c>agent.health</c> finding without a DI cycle.</summary>
    public event Action<string>? HealthAlert;

    private sealed class RetryState
    {
        public int Failures { get; set; }
        public DateTimeOffset NextAttemptAt { get; set; } = DateTimeOffset.MinValue;
        public int? LastExitCode { get; set; }
        public string? LastError { get; set; }
        public bool GaveUp { get; set; }
        public bool Starting { get; set; }
    }

    private sealed class ActiveChild(Guid runId, IHandAttachedProcess process, CancellationTokenSource cts)
    {
        public Guid RunId { get; } = runId;
        public IHandAttachedProcess Process { get; } = process;
        public CancellationTokenSource Cts { get; } = cts;
        public Task? Monitor { get; set; }
    }

    public bool IsEnabled(string handle) =>
        !config.Current.Agents.TryGetValue(handle, out var ac) || ac.RestartHandAttached;

    /// <summary>
    /// Remembers a hand-attached run when enabled for <paramref name="handle"/> and free of secrets.
    /// Returns false if opted out or if <see cref="ReportRedactor"/> detects a secret in the command/args.
    /// </summary>
    public bool Remember(string handle, string fileName, IReadOnlyList<string> args, string workDir)
    {
        if (string.IsNullOrWhiteSpace(handle) || string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var project = config.Current.Project;
        if (string.IsNullOrEmpty(project))
        {
            return false;
        }

        if (!IsEnabled(handle))
        {
            store.DeleteRememberedRun(project, handle);
            _states.TryRemove(handle, out _);
            return false;
        }

        if (ReportRedactor.ContainsSecret(fileName, args))
        {
            store.DeleteRememberedRun(project, handle);
            _states.TryRemove(handle, out _);
            log.Write(LogKinds.Wake, handle, "hand-attached run not remembered for restart: command arguments contain a secret");
            return false;
        }

        store.SaveRememberedRun(new RememberedRunRow(project, handle, fileName, args, workDir, clock.GetUtcNow()));
        _states[handle] = new RetryState();
        return true;
    }

    /// <summary>Forgets a remembered run (user clean stop, retired/paused agent, or explicit opt-out).</summary>
    public void Forget(string handle)
    {
        var project = config.Current.Project;
        if (!string.IsNullOrEmpty(project))
        {
            store.DeleteRememberedRun(project, handle);
        }

        _states.TryRemove(handle, out _);
    }

    /// <summary>Called when a hand-attached run ends: clean exit or user stop forgets it; unexpected exit schedules a restart.</summary>
    public void OnRunEnded(string handle, int? exitCode, bool stoppedByUser = false)
    {
        if (stoppedByUser || exitCode == 0)
        {
            Forget(handle);
            return;
        }

        if (exitCode == AgentHost.TakenOverExitCode)
        {
            return;
        }

        if (!IsEnabled(handle))
        {
            Forget(handle);
            return;
        }

        var project = config.Current.Project;
        if (string.IsNullOrEmpty(project) || !store.LoadRememberedRuns(project).Any(r => string.Equals(r.Handle, handle, StringComparison.Ordinal)))
        {
            return;
        }

        RecordFailure(handle, exitCode is { } code ? $"exited with code {code}" : "ended unexpectedly", exitCode);
    }

    /// <summary>Called when a non-<c>run</c> session takes over the agent so we don't fight it.</summary>
    public void OnAttachedElsewhere(string handle, string? via)
    {
        if (!string.Equals(via, AttachVia.Run, StringComparison.Ordinal))
        {
            Forget(handle);
        }
    }

    /// <summary>
    /// CB-3862: opens the windows again that ended by themselves and whose wait is over. It needs no answer of the board, so a
    /// board that is silent does not hold a window back. It forgets nothing: that is for <see cref="ReconcileAsync"/>, which
    /// runs once the board has said which agents are here.
    /// </summary>
    public Task RestartDueAsync(CancellationToken ct = default) =>
        _states.Values.Any(IsDueAgain) ? PassAsync(dueAgainOnly: true, ct) : Task.CompletedTask;

    private bool IsDueAgain(RetryState state) =>
        state is { Failures: > 0, GaveUp: false, Starting: false } && clock.GetUtcNow() >= state.NextAttemptAt;

    /// <summary>Reconciles remembered runs against current agents and launches any that are offline and due.</summary>
    public Task ReconcileAsync(CancellationToken ct = default) => PassAsync(dueAgainOnly: false, ct);

    private async Task PassAsync(bool dueAgainOnly, CancellationToken ct)
    {
        var project = config.Current.Project;
        if (string.IsNullOrEmpty(project))
        {
            return;
        }

        await _reconcileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var remembered = store.LoadRememberedRuns(project);
            foreach (var row in remembered)
            {
                if (_stopping)
                {
                    return;
                }

                if (dueAgainOnly && !(_states.TryGetValue(row.Handle, out var known) && IsDueAgain(known)))
                {
                    continue;
                }

                var agent = host.Find(row.Handle);
                if (agent is null || agent.Retired || agent.ServerPaused || !IsEnabled(row.Handle))
                {
                    if (!dueAgainOnly) Forget(row.Handle);
                    continue;
                }

                if (agent.Running || _children.ContainsKey(row.Handle))
                {
                    continue;
                }

                var state = _states.GetOrAdd(row.Handle, _ => new RetryState());
                if (state.GaveUp || state.Starting)
                {
                    continue;
                }

                if (clock.GetUtcNow() < state.NextAttemptAt)
                {
                    continue;
                }

                // CB-2837: a person may have closed this run, or started another command, while an earlier agent was attached.
                if (store.LoadRememberedRuns(project).Find(r => string.Equals(r.Handle, row.Handle, StringComparison.Ordinal)) is not { } current)
                {
                    continue;
                }

                await LaunchOneAsync(current, state).ConfigureAwait(false);
            }
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    /// <summary>CB-722: health findings for runs that exhausted <see cref="MaxFailures"/> restarts.</summary>
    public IReadOnlyList<DoctorFinding> HealthFindings()
    {
        var list = new List<DoctorFinding>();
        foreach (var (handle, state) in _states)
        {
            if (!state.GaveUp)
            {
                continue;
            }

            list.Add(new DoctorFinding(
                $"hand-attached-restart-failed:{handle}",
                "hand-attached run",
                handle,
                Severities.High,
                $"Hand-attached run for {handle} kept failing and was stopped",
                $"Restarted {state.Failures} time(s) without staying up (last: {state.LastError ?? "unknown error"}).",
                $"Check the command and logs for {handle}, then start it again with coordboard-client run {handle} -- <cmd>.",
                FixKinds.Manual));
        }

        return list;
    }

    public static TimeSpan BackoffFor(int failureCount)
    {
        if (failureCount <= 0)
        {
            return TimeSpan.Zero;
        }

        var idx = Math.Min(failureCount - 1, BackoffSchedule.Count - 1);
        return BackoffSchedule[idx];
    }

    /// <summary>
    /// Stops any child processes started by this restarter on client shutdown (without forgetting them), all at the same time.
    /// CB-3862: it comes back when their ends are saved, not when the board has taken the reports.
    /// </summary>
    public async Task StopChildrenAsync(CancellationToken ct = default)
    {
        _stopping = true;
        List<Task> ends = [];
        foreach (var handle in _children.Keys.ToArray())
        {
            if (_children.TryRemove(handle, out var child))
            {
                ends.Add(Task.Run(() => StopChildAsync(child), CancellationToken.None));
            }
        }

        try
        {
            await Task.WhenAll(ends).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The stop has run out of time; the windows are being killed already.
        }
    }

    private static async Task StopChildAsync(ActiveChild child)
    {
        await child.Cts.CancelAsync().ConfigureAwait(false);
        child.Process.Kill();
        try
        {
            if (child.Monitor is { } m)
            {
                await m.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }

        child.Process.Dispose();
        child.Cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopChildrenAsync().ConfigureAwait(false);
        _reconcileGate.Dispose();
    }

    private async Task LaunchOneAsync(RememberedRunRow row, RetryState state)
    {
        state.Starting = true;
        Guid? runId = null;
        try
        {
            var reason = state.LastExitCode is { } code
                ? $"exit {code}, attempt {state.Failures + 1}"
                : "client restart";
            var command = ReportRedactor.CommandLine(row.FileName, row.Args);
            var (token, sessionId, id) = await host.AttachAsync(
                row.Handle,
                ownerPid: null,
                takeover: true,
                via: AttachVia.Run,
                command: command,
                restartReason: reason).ConfigureAwait(false);
            runId = id;

            var child = _launcher.Start(row, token, host.McpUrl, sessionId);
            // CB-3862: only StopChildrenAsync ends the watch, never the client's loop: it kills the window too.
            var cts = new CancellationTokenSource();
            var entry = new ActiveChild(id, child, cts);
            // Store before starting the monitor so a fast-exiting child can never leave a dead entry behind.
            _children[row.Handle] = entry;
            entry.Monitor = MonitorChildAsync(row.Handle, id, child, cts.Token);
            log.Write(LogKinds.Wake, row.Handle, $"restarted hand-attached run ({reason}, pid {child.Pid})");
            if (_stopping && _children.TryRemove(row.Handle, out var late))
            {
                await StopChildAsync(late).ConfigureAwait(false); // the stop came while the window was opening
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (runId is { } id)
            {
                await host.DetachAsync(id, 1, waitForReport: false).ConfigureAwait(false);
            }

            RecordFailure(row.Handle, e.Message, 1);
        }
        finally
        {
            state.Starting = false;
        }
    }

    private async Task MonitorChildAsync(string handle, Guid runId, IHandAttachedProcess child, CancellationToken ct)
    {
        int exitCode;
        try
        {
            exitCode = await child.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await host.DetachAsync(runId, AgentHost.TakenOverExitCode, waitForReport: false).ConfigureAwait(false);
            return;
        }
        finally
        {
            if (_children.TryGetValue(handle, out var cur) && cur.RunId == runId && _children.TryRemove(handle, out var removed))
            {
                removed.Process.Dispose();
                removed.Cts.Dispose();
            }
        }

        // CB-1927: the failure and its backoff are recorded before the agent counts as free, or a reconcile during the
        // report to the board starts the run again at once.
        if (!await host.DetachAsync(runId, exitCode, beforeFree: () => OnRunEnded(handle, exitCode)).ConfigureAwait(false))
        {
            OnRunEnded(handle, exitCode);
        }
    }

    private void RecordFailure(string handle, string error, int? exitCode)
    {
        var state = _states.GetOrAdd(handle, _ => new RetryState());
        state.Failures++;
        state.LastExitCode = exitCode;
        state.LastError = error;

        if (state.Failures >= MaxFailures)
        {
            state.GaveUp = true;
            state.NextAttemptAt = DateTimeOffset.MaxValue;
            log.Write(LogKinds.Error, handle, $"hand-attached run failed {state.Failures} times in a row ({error}); giving up");
            HealthAlert?.Invoke($"hand-attached run failed: {handle}");
            return;
        }

        var delay = BackoffFor(state.Failures);
        state.NextAttemptAt = clock.GetUtcNow() + delay;
        log.Write(LogKinds.Wake, handle, $"hand-attached run {error}; restarting in {(int)delay.TotalSeconds}s (attempt {state.Failures + 1}/{MaxFailures})");
    }
}
