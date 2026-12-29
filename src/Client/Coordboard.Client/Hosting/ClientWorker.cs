using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>
/// The client's main loop: checks the device status, syncs the agents homed here, keeps the push
/// stream open while the device is approved, and wakes agents once at start (work queued while
/// the client was off).
/// </summary>
public sealed class ClientWorker(
    DeviceService device,
    PushListener push,
    AgentHost host,
    Server.IServerApi api,
    IDeviceTokenSource deviceTokens,
    ConfigStore config,
    ActivityLog log,
    WorkspaceReporter workspaces,
    TrunkVerifier trunk,
    ClientReporter reports,
    Doctor.ISystemProbe? systemProbe = null,
    AgentCliRegistry? clis = null,
    KiloSessionPusher? kiloPusher = null,
    Doctor.DoctorWatchdog? watchdog = null,
    SupervisorState? supervisor = null,
    KiloSessionManager? kiloManager = null,
    HandAttachedRestarter? handAttached = null,
    Agents.Acp.IAcpSessionClient? acp = null,
    Agents.Acp.AcpDiscovery? acpDiscovery = null,
    ClaudeAcpAutoInstall? claudeAcp = null,
    Setup.SignInAgentApp? signInApp = null,
    ISessionRegistry? sessions = null,
    WorkRulesService? rules = null,
    Proxy.AgentHttpAddress? address = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// CB-2361: how often the client tells the board that it is alive. The board shows a device offline after 30 s without
    /// a word from its client, so one lost beat does not show.
    /// </summary>
    public static readonly TimeSpan BeatEvery = TimeSpan.FromSeconds(10);

    /// <summary>CB-2361: a shorter beat for tests.</summary>
    internal TimeSpan BeatInterval { get; init; } = BeatEvery;

    /// <summary>CB-3862: how often a window that ended is looked at again, also while the main loop waits for the board.</summary>
    private static readonly TimeSpan WindowsEvery = TimeSpan.FromSeconds(1);

    /// <summary>
    /// CB-3862: how long a stop waits for the main loop. Its calls are cancelled by then; the few that can't be (the report of a
    /// lost run) must not use up the time the client has left to give its device back.
    /// </summary>
    private static readonly TimeSpan LoopWait = TimeSpan.FromSeconds(3);

    private readonly CancellationTokenSource _loopStop = new(); // CB-3862: ends the client's own calls when a stop is asked
    private readonly SemaphoreSlim _kick = new(0, 1);
    private readonly Agents.OpenWorkCheck _openWork = new(api, log, TimeProvider.System); // CB-894
    private CancellationTokenSource? _pushCts;
    private CancellationTokenSource? _pushWorkCts; // CB-3862: what the stream's events started here
    private Task? _pushTask;
    // CB-1294: read by StopAsync on the stopping thread.
    private volatile bool _registered;
    // CB-1294: a register was sent and not refused; it may have reached the board even if its answer never came back.
    private volatile bool _registerStarted;
    private bool _conflictShown;

    private async Task DiscoverAcpAsync(Agents.Acp.AcpDiscovery discovery, List<(string Handle, string? App)> agents, CancellationToken ct)
    {
        try
        {
            await discovery.ReportAsync(agents, force: false, ct).ConfigureAwait(false);
            if (claudeAcp is not null) await claudeAcp.EnsureAsync(ct).ConfigureAwait(false); // CB-2286
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client is stopping.
        }
        catch (Exception e)
        {
            log.Write(LogKinds.Error, null, $"ACP discovery failed: {e.Message}");
        }
    }

    /// <summary>Re-check now (after sign-in, enrolment, settings change).</summary>
    public void Kick()
    {
        if (_kick.CurrentCount == 0)
        {
            try
            {
                _kick.Release();
            }
            catch (SemaphoreFullException)
            {
                // already kicked
            }
        }
    }

    /// <summary>
    /// Ctrl-C, closing or a service stop: running agent runs are stopped and recorded as interrupted (resumed in the same
    /// session after the start, SOP 25), the state is saved, then the loop ends.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        log.Write(LogKinds.Info, null, "client stopping: saving the agents' state");
        // CB-3862: from here on the board hears only what the stop itself reports: no wake, sign of life, health or ACP report
        // and no new push stream. A board that does not answer must not keep the client here.
        host.BeginStop();
        await _loopStop.CancelAsync();
        if (handAttached is not null)
        {
            await handAttached.StopChildrenAsync(cancellationToken);
        }
        // CB-498: room for the graceful stop (5 s polite, 10 s SIGTERM) inside the host's 20 s shutdown.
        await host.ShutdownAsync(TimeSpan.FromSeconds(17), cancellationToken);
        // CB-1294: the loop is stopped first, so no register or heartbeat can land after the unregister and the flags are
        // final. Before, a stop during the first register (sent, answer not yet back) skipped the unregister and the device
        // stayed held for the board's live window (~75 s), refusing a restarted client.
        using (var loop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            loop.CancelAfter(LoopWait);
            await base.StopAsync(loop.Token);
        }

        // A register that was sent may have reached the board even when its answer never came back (cancelled by this
        // stop), so a started one is deregistered too: the board's unregister is idempotent for this instance.
        if ((_registered || _registerStarted) && supervisor is not null && config.Current is { Project: { } proj, DeviceId: { } did })
        {
            try
            {
                // Its own short budget (the loop's stopping token is cancelled by now), inside the host's shutdown time.
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                var token = await deviceTokens.GetAsync(cts.Token);
                await api.UnregisterSupervisorAsync(token, proj, did, supervisor.InstanceId, cts.Token);
                if (sessions is not null) await sessions.EndAsync(supervisor.InstanceId, "client stopping", cts.Token);
            }
            catch
            {
                // Best effort on shutdown; board live window also expires silent instances.
            }
        }
    }

    public override void Dispose()
    {
        _kick.Dispose();
        _pushCts?.Dispose();
        _pushWorkCts?.Dispose();
        _loopStop.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        push.DeviceRevoked += () =>
        {
            log.Write(LogKinds.Error, null, "device revoked by the board");
            Kick();
        };
        config.Changed += _ => Kick();
        using var loop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _loopStop.Token);
        var ct = loop.Token; // CB-3862: ends when a stop is asked; stoppingToken a little later, after the runs have ended
        // CB-557: the CLI self-check runs once per machine in the background: the first sync never waits for it (a CLI
        // that hangs on --version would otherwise hold claims and wakes back).
        if (clis is not null)
        {
            _ = clis.EnsureCheckedAsync(ct);
            _ = clis.EnsureRecipesCheckedAsync(ct); // CB-2205: adapterless recipes (Claude ACP adapter)
        }

        // CB-371: the doctor every minute and on triggers; its findings and fixes go to the board (agent.health).
        if (handAttached is not null && watchdog is not null)
        {
            handAttached.HealthAlert += msg => watchdog.Trigger(msg);
        }

        var beatTask = BeatAsync(ct);
        var windowsTask = ReopenWindowsAsync(ct);
        var doctorTask = watchdog is null ? Task.CompletedTask : Task.Run(() => watchdog.RunAsync(ct), ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct, stoppingToken);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                log.Write(LogKinds.Error, null, $"client: {e.Message}");
            }

            if (ct.IsCancellationRequested) break; // CB-3862: after a stop that ran out of time nothing here may be used any more

            try
            {
                await _kick.WaitAsync(Interval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await beatTask; // CB-1294: no heartbeat may land after StopAsync's unregister
        await windowsTask;
        await StopPushAsync();
        try
        {
            await doctorTask;
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    /// <summary>
    /// CB-2361: the client's own sign of life, apart from the main loop (which can take longer than the board's 30 s window).
    /// The push stream says beat=1, so the board no longer takes its open connection for a living client. It only runs while
    /// this instance holds the device; registering, the drain flag and a lost device stay with <see cref="TickAsync"/>.
    /// </summary>
    private async Task BeatAsync(CancellationToken ct)
    {
        if (supervisor is null) return;
        using var timer = new PeriodicTimer(BeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!_registered || config.Current is not { Project: { } project, DeviceId: { } deviceId }) continue;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(BeatEvery); // a call the board never answers must not hold up the next beat
                try
                {
                    var token = await deviceTokens.GetAsync(limit.Token);
                    var answer = await api.HeartbeatSupervisorAsync(token, project, deviceId, supervisor.InstanceId, limit.Token);
                    address?.Take(answer); // CB-3350
                }
                catch (Server.ServerApiException ex) when (ex.IsConflict)
                {
                    Kick(); // another instance took the device: the main loop stops the agents now, not at its next turn
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // One lost beat: the next one follows in 10 s, and the push stream reports a lost board.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // stopping
        }
    }

    /// <summary>
    /// CB-3862: a window that ended is opened again after its own wait, apart from the main loop, which waits for the board's
    /// answers before it comes to the windows.
    /// </summary>
    private async Task ReopenWindowsAsync(CancellationToken ct)
    {
        if (handAttached is null) return;
        using var timer = new PeriodicTimer(WindowsEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await handAttached.RestartDueAsync(ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.Write(LogKinds.Error, null, $"opening a window again failed: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // stopping
        }
    }

    /// <param name="ct">Ends the client's own calls as soon as a stop is asked.</param>
    /// <param name="work">CB-3862: for the wakes started here: a stop lets one that has claimed its messages keep them.</param>
    private async Task TickAsync(CancellationToken ct, CancellationToken work)
    {
        var status = await device.RefreshStatusAsync(ct);
        if (status == DeviceStatuses.Revoked)
        {
            await StopPushAsync();
            host.StopAll("device revoked");
            host.SyncAgents([]);
            return;
        }

        if (status != DeviceStatuses.Approved)
        {
            // CB-336: a status check the board refused, or could not reach, is retried on the next tick. It is not proof
            // that this device was unapproved, so a push stream already running is kept (and each enrolment has its own).
            if (status is not (DeviceStatuses.Error or DeviceStatuses.Unreachable))
            {
                await StopPushAsync();
            }

            return;
        }

        var cfg = config.Current;
        var token = await deviceTokens.GetAsync(ct);
        host.Supervisor ??= supervisor;
        // CB-693: wire the Kilo pusher before the agents are woken. On a client restart every restored agent is "added"
        // and woken below; with no pusher yet that wake became "waiting for a session" and the running Kilo sessions
        // heard nothing until a fresh board push happened to arrive.
        host.SessionPusher ??= kiloPusher;
        host.AcpClient ??= acp; // CB-1204: wake runs of agents with an ACP command go over ACP
        if (supervisor is not null)
        {
            try
            {
                if (!_registered) _registerStarted = true;
                var supState = _registered
                    ? await api.HeartbeatSupervisorAsync(token, cfg.Project!, cfg.DeviceId!.Value, supervisor.InstanceId, ct)
                    : await api.RegisterSupervisorAsync(token, cfg.Project!, cfg.DeviceId!.Value, supervisor.InstanceId, ct);
                if (!_registered)
                {
                    // CB-1969: this client holds the device: one more entry in the list of what runs here.
                    sessions?.Register(new SessionEntry(supervisor.InstanceId, SessionKind.Supervisor, cfg.Project!, "", TimeProvider.System.GetUtcNow(), null));
                }

                _registered = true;
                if (_conflictShown)
                {
                    Console.Error.WriteLine("coordboard-client: supervisor conflict cleared; this instance now holds the device");
                    _conflictShown = false;
                }
                supervisor.SetProjectDraining(cfg.Project!, supState.Draining);
                address?.Take(supState); // CB-3350
            }
            catch (Server.ServerApiException ex) when (ex.IsConflict)
            {
                // CB-631: a previous instance can hold the device for ~75 s, a new one takes it over after that. If this
                // instance was the holder, another one has taken the device over: stop the agents it is still running
                // (two supervisors must not drive the same cards) and go back to registering. Otherwise keep the local
                // API up and retry the registration; a clean stop already deregisters above.
                // A conflict is the board's clear answer: this instance does not hold the device (any more).
                _registerStarted = false;
                if (_registered)
                {
                    _registered = false;
                    if (sessions is not null) await sessions.EndAsync(supervisor.InstanceId, "supervisor taken over", ct);
                    host.StopAll("supervisor taken over by another instance");
                    host.SyncAgents([]);
                    log.Write(LogKinds.Error, null, $"supervisor taken over: {ex.Message}; agents stopped");
                    if (!_conflictShown)
                    {
                        _conflictShown = true;
                        Console.Error.WriteLine(
                            "coordboard-client: another instance has taken over this device; its agents were stopped and this instance will register again when the device is free");
                    }
                    return;
                }

                log.Write(LogKinds.Error, null, $"supervisor conflict: {ex.Message}; retrying");
                if (!_conflictShown)
                {
                    _conflictShown = true;
                    Console.Error.WriteLine(
                        $"coordboard-client: supervisor conflict: {ex.Message}; retrying every {Interval.TotalSeconds:0}s until the device is free");
                }
                return;
            }
        }

        host.SettingsChanged ??= Kick; // CB-727: a run-settings change on the board is applied at once
        var askedAt = host.Now; // CB-3925: the list knows nothing of a limit reported from here on
        var agents = await api.GetAgentsAsync(token, cfg.Project!, cfg.DeviceId!.Value, ct);
        var added = host.SyncAgents(agents, askedAt);
        if (signInApp is not null) await signInApp.EnsureAsync(agents, ct); // CB-2364: an agent app installed after the sign-in
        host.SubscribeKiloSessions(); // CB-693: re-subscribe after a client restart, before any new push
        foreach (var handle in added)
        {
            log.Write(LogKinds.Info, handle, "agent homed on this device");
            _ = HomedAsync(handle, work);
        }

        // CB-2493: a new agent's first check, here because every project has its own worker (the status pulse is the first project's).
        _ = rules?.StartFirstChecks();

        // The agents' workspaces, so the board offers merges only to agents that can merge (SOP 17, CB-97).
        var handles = host.Agents.Select(a => a.Handle).ToList();
        await workspaces.ReportAsync(handles, ct);
        // CB-1202: which agents speak ACP v1 (homed now, at start, daily, or after a change), in the background: a slow
        // handshake never holds up this loop, and a failure only records the agent as MCP-only.
        if (acpDiscovery is not null)
        {
            var acpAgents = host.Agents.Select(a => (a.Handle, a.App)).ToList();
            _ = DiscoverAcpAsync(acpDiscovery, acpAgents, ct);
        }
        // Cards already on the trunk: the board records their merge without an integrator (SOP 17, CB-99).
        await trunk.VerifyAsync(handles, ct);

        // Hand-started runs whose wrapper was killed (never ended): release them so the agent can attach and wake again.
        host.SystemProbe ??= systemProbe; // CB-366: the sweep also ends a dead wrapper's children
        await host.ReleaseLostRunsAsync();
        if (handAttached is not null)
        {
            await handAttached.ReconcileAsync(ct);
        }

        // CB-693: read each live Kilo conversation before reporting, so the page shows a running turn as working and a
        // session between turns as listening, instead of guessing from a card in hand.
        if (host.SessionPusher is { } pusher)
        {
            await pusher.RefreshAsync(host.KiloSessionTargets(), ct);
        }

        // CB-357: how this client and each agent run (the board's Connected client page).
        await reports.ReportAsync(ct);

        // CB-720: auto-start Kilo sessions when work is waiting and no session has been running for N minutes (when enabled).
        if (kiloManager is not null && config.Current.KiloAutoStartMinutes > 0)
        {
            // CB-894: a failed read is logged (once per agent every few minutes) and starts nothing; other errors reach the loop.
            await kiloManager.AutoStartDueAsync((handle, innerCt) => _openWork.HasOpenWorkAsync(token, cfg.Project!, handle, innerCt), ct);
        }

        if (_pushTask is null || _pushTask.IsCompleted)
        {
            _pushCts?.Dispose();
            _pushWorkCts?.Dispose();
            _pushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _pushWorkCts = CancellationTokenSource.CreateLinkedTokenSource(work);
            var (stream, started) = (_pushCts.Token, _pushWorkCts.Token);
            _pushTask = Task.Run(() => push.RunAsync(stream, started), ct);
        }
    }

    /// <summary>
    /// An agent homed here: CB-1254 gives it a work folder when client.json names none (paused and hand-attached agents
    /// too, so Open window has one), then wakes it.
    /// </summary>
    private async Task HomedAsync(string handle, CancellationToken ct)
    {
        try
        {
            await host.EnsureWorkFolderAsync(handle, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Write(LogKinds.Error, handle, $"work folder set-up failed: {e.Message}");
        }

        await host.WakeAsync(handle, "client start", ct).ConfigureAwait(false);
    }

    private async Task StopPushAsync()
    {
        if (_pushCts is null || _pushWorkCts is null || _pushTask is null)
        {
            return;
        }

        try
        {
            await _pushCts.CancelAsync();
            await _pushWorkCts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // CB-3862: the stop ran out of time and the client is being taken apart; both were cancelled with their parents.
        }

        try
        {
            await _pushTask;
        }
        catch (OperationCanceledException)
        {
            // stopping
        }

        _pushTask = null;
    }
}
