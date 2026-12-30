using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Server;

namespace Coordboard.Client.Hosting;

/// <summary>
/// Keeps the device push stream (SSE, CLIENT-API §8) open and turns events into wakes and controls.
/// Reconnects with back-off 1, 2, 4 … 60 s; the back-off resets once an event arrives.
/// <para>
/// CB-352: the client keeps the last project sequence it applied in its state database, sends it on reconnect (the board
/// replays what it missed), ignores an event it already applied, and reloads its state when the board answers
/// <c>resync</c> (too far behind retention).
/// </para>
/// </summary>
public sealed class PushListener(
    IServerApi api,
    IDeviceTokenSource deviceTokens,
    AgentHost host,
    ConfigStore config,
    TimeProvider clock,
    ActivityLog log,
    ClientMetrics? metrics = null,
    AgentStateStore? state = null,
    SupervisorAlertEvents? alertEvents = null,
    BoardCommandRunner? commands = null)
{
    private readonly SupervisorAlertEvents _alertEvents = alertEvents ?? new SupervisorAlertEvents(clock);

    public static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);

    public string State { get; private set; } = "off";

    public DateTimeOffset? ConnectedAt { get; private set; }

    public int Reconnects { get; private set; }

    /// <summary>CB-681: when the board link first dropped, until it is live again (the board-unreachable alert).</summary>
    public DateTimeOffset? UnreachableSince { get; private set; }

    /// <summary>Raised when the server says the device is revoked (the worker then stops everything).</summary>
    public event Action? DeviceRevoked;

    /// <summary>
    /// CB-2179: a message event for a homed agent arrived (its own self-posted console prompt included): the local
    /// inboxes stream refreshes its snapshot now instead of waiting for its 5 s cadence. No wake for a self push.
    /// </summary>
    public event Action? InboxChanged;

    /// <summary>CB-371: the stream dropped (closed, failed, or refused with 401/403): the doctor runs soon.</summary>
    public event Action<string>? Dropped;

    private void CatchUp(CancellationToken ct)
    {
        foreach (var a in host.Agents)
        {
            _ = host.WakeAsync(a.Handle, "push reconnected: catching up", ct);
        }
    }

    public static TimeSpan ReconnectDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Max(0, attempt)), MaxReconnectDelay.TotalSeconds));

    /// <summary>CB-30: a stream that ends sooner than this after it started counts as cut.</summary>
    public static readonly TimeSpan ShortStream = TimeSpan.FromSeconds(30);

    /// <summary>CB-30: this many cut streams within <see cref="DropWindow"/> switch the client to long-poll.</summary>
    public const int DropsBeforePoll = 3;

    public static readonly TimeSpan DropWindow = TimeSpan.FromMinutes(5);

    /// <summary>CB-30: how long the client long-polls before it tries the stream again.</summary>
    public static readonly TimeSpan PollFor = TimeSpan.FromMinutes(10);

    /// <summary>CB-30: how long one long-poll waits on the board for the next event.</summary>
    public const int PollWaitSeconds = 30;

    private readonly Queue<DateTimeOffset> _drops = new();
    private DateTimeOffset? _pollUntil;
    private long _digestUntil;

    // CB-2871: a wake runs in the background, so the listener keeps taking board events while an agent's start is held
    // (a pause or a STOP must reach the start). Each run of RunAsync keeps its own positions per project, and a wake keeps
    // the position it started in. The saved cursor never passes a wake still running: when the client ends during one (or
    // the listener starts again), the board replays that event.
    public const int MaxWakeAttempts = 5;

    /// <summary>The wait before the second try; it doubles with each further one (CB-2973), 15 s in all.</summary>
    public static readonly TimeSpan WakeRetryDelay = TimeSpan.FromSeconds(1);

    private readonly object _cursorGate = new();
    private readonly List<Task> _wakes = [];
    private Dictionary<string, ProjectCursor> _cursors = new(StringComparer.Ordinal);
    private ProjectCursor? _current; // the project of the event being dispatched

    /// <summary>CB-2871: the highest sequence applied in memory for one project, and the wakes of its events still running.</summary>
    private sealed class ProjectCursor(string? project)
    {
        public string? Project { get; } = project;

        public long Frontier;

        public readonly SortedSet<long> InFlight = new();
    }

    /// <summary>CB-2871: completes when every wake started so far has ended (for tests).</summary>
    public Task WakesIdleAsync()
    {
        Task[] running;
        lock (_cursorGate) running = [.. _wakes];
        return Task.WhenAll(running);
    }

    /// <summary>CB-30: "stream" (SSE) or "long-poll" (after the stream kept being cut).</summary>
    public string Mode => _pollUntil is { } until && clock.GetUtcNow() < until ? "long-poll" : "stream";

    /// <summary>
    /// Reads the board's events until <paramref name="ct"/> ends it. CB-3862: <paramref name="work"/> (default: the same) is for
    /// what an event starts here. A stop ends the stream first; a wake that has claimed its messages goes on until its run or
    /// the note for the next start has them.
    /// </summary>
    public async Task RunAsync(CancellationToken ct, CancellationToken work = default)
    {
        if (!work.CanBeCanceled) work = ct;
        lock (_cursorGate)
        {
            // CB-2871: a run starts from the saved positions; a wake of an earlier run keeps the positions it started with.
            _cursors = new Dictionary<string, ProjectCursor>(StringComparer.Ordinal);
            _current = null;
        }

        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            DateTimeOffset? streamStarted = null;
            var gap = false;
            try
            {
                var project = config.Current.Project!;
                if (Mode == "long-poll")
                {
                    await PollOnceAsync(project, ct, work);
                    attempt = 0;
                    continue;
                }

                State = "connecting";
                var saved = state?.LastSeq(project) ?? 0;
                await foreach (var e in api.PushAsync(BoardBearer.Device, project, saved > 0 ? saved : null, ct))
                {
                    if (State != "live")
                    {
                        Live(work);
                        streamStarted = clock.GetUtcNow(); // CB-30: only a stream that went live can count as cut
                        if (Reconnects > 0 && saved == 0)
                        {
                            // No position to resume from, so the board cannot replay what was missed while the stream was
                            // down: wake every agent once to catch up. With a position the board replays (CB-352), and
                            // only the agents those events concern are woken (CB-30).
                            CatchUp(work);
                        }
                    }

                    attempt = 0;
                    metrics?.Record(MetricSeries.HubEvents); // CB-414
                    if (!await ApplyAsync(e, project, saved, work))
                    {
                        gap = true;
                        break;
                    }
                }

                if (!gap)
                {
                    log.Write(LogKinds.Push, null, "push stream closed by the server");
                    Dropped?.Invoke("push stream closed by the server");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                if (e is ServerApiException { IsForbidden: true })
                {
                    // CB-1958: a 401 is renewed by the connection (AuthHandler) before it reaches here; a 403 is not.
                    deviceTokens.Invalidate();
                }

                log.Write(LogKinds.Error, null, $"push: {e.Message}");
                Dropped?.Invoke(e is ServerApiException { IsUnauthorized: true } ? "push refused: 401" : "push dropped");
            }

            if (gap && !ct.IsCancellationRequested)
            {
                // CB-30 review: the client's own reconnect for a sequence gap is not a cut stream or a lost board. With
                // several API servers an event from another server can arrive after a later one of this server's; the
                // board replays the missing one. Reconnect at once; only gaps that keep coming wait a little.
                ConnectedAt = null;
                Reconnects++;
                metrics?.Record(MetricSeries.Reconnects);
                if (FrequentGaps())
                {
                    State = "reconnecting after a gap";
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                continue;
            }

            if (streamStarted is { } started) NoteStreamEnd(started);
            UnreachableSince ??= clock.GetUtcNow();
            _alertEvents.BoardLost();
            var delay = ReconnectDelay(attempt++);
            var wait = Task.Delay(delay, clock, ct);
            State = $"reconnecting in {delay.TotalSeconds:0}s";
            ConnectedAt = null;
            Reconnects++;
            metrics?.Record(MetricSeries.Reconnects); // CB-414
            try
            {
                await wait;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        State = "off";
    }

    private void Live(CancellationToken work)
    {
        State = "live";
        ConnectedAt = clock.GetUtcNow();
        UnreachableSince = null;
        _alertEvents.BoardUp();
        log.Write(LogKinds.Push, null, Mode == "long-poll" ? "push connected (long-poll)" : "push connected");
        host.WakeMissed(work); // CB-2973: the board replays no event whose wake was given up
    }

    private readonly Queue<DateTimeOffset> _gaps = new();

    /// <summary>CB-30: more than 5 gap reconnects within a minute (something keeps reordering): the next one waits.</summary>
    private bool FrequentGaps()
    {
        var now = clock.GetUtcNow();
        _gaps.Enqueue(now);
        while (_gaps.Count > 0 && now - _gaps.Peek() > TimeSpan.FromMinutes(1)) _gaps.Dequeue();
        return _gaps.Count > 5;
    }

    /// <summary>
    /// CB-30: a stream cut soon after it started (a proxy that buffers or kills streams) counts; enough of them in a short
    /// while switch the client to long-poll for a while, then it tries the stream again.
    /// </summary>
    private void NoteStreamEnd(DateTimeOffset started)
    {
        var now = clock.GetUtcNow();
        if (now - started >= ShortStream) return;
        _drops.Enqueue(now);
        while (_drops.Count > 0 && now - _drops.Peek() > DropWindow) _drops.Dequeue();
        if (_drops.Count < DropsBeforePoll) return;
        _drops.Clear();
        _pollUntil = now + PollFor;
        log.Write(LogKinds.Push, null, $"push stream cut {DropsBeforePoll} times in {DropWindow.TotalMinutes:0} min: long-polling for {PollFor.TotalMinutes:0} min");
    }

    /// <summary>CB-30: one long-poll on the same cursor as the stream; the events go through the same checks.</summary>
    private async Task PollOnceAsync(string project, CancellationToken ct, CancellationToken work)
    {
        var saved = Position(project); // CB-2871: from the position in memory: a poll during a wake does not ask for applied events
        var asked = clock.GetUtcNow();
        var r = await api.PollEventsAsync(BoardBearer.Device, project, saved, saved > 0 ? PollWaitSeconds : 0, ct);
        if (State != "live") Live(work);
        if (r.Events.Count == 0 && !r.Resync && saved > 0 && clock.GetUtcNow() - asked < TimeSpan.FromSeconds(1))
        {
            // The board answered an empty poll at once (it should wait): don't hammer it.
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
        }
        metrics?.Record(MetricSeries.HubEvents);
        if (saved == 0 && !r.Resync)
        {
            // A client with no position starts at the head (as the stream's ready event): the board is its state.
            state?.SaveLastSeq(project, r.Head);
            return;
        }

        if (r.Resync)
        {
            await ApplyAsync(new PushEvent("resync", default, r.Head), project, saved, work);
            return;
        }

        if (r.Digest is { } digest) await ApplyAsync(new PushEvent("digest", digest), project, saved, work);
        foreach (var e in r.Events)
        {
            if (!await ApplyAsync(e, project, saved, work)) break; // a gap: the next poll replays from the last applied
        }
    }

    /// <summary>
    /// Applies one event of the stream or a poll; false when the stream must reconnect (a gap the board will replay).
    /// </summary>
    private async Task<bool> ApplyAsync(PushEvent e, string project, long saved, CancellationToken ct)
    {
        // CB-352: a new client takes the stream's head as its baseline, so the first live event after it can be checked for
        // a gap even before any event has been applied.
        if (e.Event == "ready" && e.Seq is null && saved == 0 && state is not null
            && e.Data.ValueKind == JsonValueKind.Object && e.Data.TryGetProperty("head", out var headElement)
            && headElement.ValueKind == JsonValueKind.Number && headElement.TryGetInt64(out var headSeq))
        {
            state.SaveLastSeq(project, headSeq);
        }

        if (e.Event == "resync")
        {
            // Past retention: the missed events cannot be replayed, so reload the board's state (CB-352).
            log.Write(LogKinds.Push, null, $"push resync at {e.Seq?.ToString(CultureInfo.InvariantCulture) ?? "?"}: reloading state");
            if (e.Seq is { } head) state?.SaveLastSeq(project, head);
            CatchUp(ct);
            return true;
        }

        if (e.Event == "digest")
        {
            // CB-30: a long gap coalesced to the latest state; the events that follow skip sequence numbers up to "to".
            if (e.Data.ValueKind == JsonValueKind.Object && e.Data.TryGetProperty("to", out var to)
                && to.ValueKind == JsonValueKind.Number && to.TryGetInt64(out var until))
            {
                _digestUntil = until;
            }

            var missed = e.Data.ValueKind == JsonValueKind.Object && e.Data.TryGetProperty("missed", out var m) ? m.ToString() : "?";
            var kept = e.Data.ValueKind == JsonValueKind.Object && e.Data.TryGetProperty("kept", out var k) ? k.ToString() : "?";
            log.Write(LogKinds.Push, null, $"push digest: {missed} missed events, {kept} to apply");
            return true;
        }

        var cursor = CursorFor(project);
        var applied = Position(project);
        if (e.Seq is { } seq)
        {
            if (seq <= applied) return true; // already applied (a replay or a duplicate delivery)
            if (applied > 0 && seq > applied + 1 && seq > _digestUntil)
            {
                // The live channel dropped events: reconnect so the board replays the gap.
                log.Write(LogKinds.Push, null, $"push gap {applied}->{seq}: reconnecting");
                return false;
            }
        }

        try
        {
            _current = cursor;
            await DispatchAsync(e, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // CB-1880: an event this client cannot handle is skipped, never retried. Left unapplied, the cursor stays put, the
            // board replays it on every reconnect and long-poll, and no later event (board commands included) gets through.
            var kind = e.Kind is { } k ? $", {k}" : "";
            log.Write(LogKinds.Error, null,
                $"push event {e.Seq?.ToString(CultureInfo.InvariantCulture) ?? "?"} ({e.Event}{kind}) could not be handled and is skipped: {ex.Message}");
        }

        _current = null;
        if (e.Seq is { } reached)
        {
            lock (_cursorGate) cursor.Frontier = Math.Max(cursor.Frontier, reached);
            SaveCursor(cursor);
        }

        return true;
    }

    /// <summary>
    /// CB-2871: saves the cursor up to the highest applied event, but not past a wake still running (its event stays
    /// unsaved until the wake ends, so a client that ends during it gets the event replayed).
    /// </summary>
    private void SaveCursor(ProjectCursor c)
    {
        if (c.Project is not { } project) return;
        lock (_cursorGate)
        {
            var safe = c.InFlight.Count == 0 ? c.Frontier : c.InFlight.Min - 1;
            if (safe > 0) state?.SaveLastSeq(project, safe);
        }
    }

    /// <summary>CB-2871: the position of one project in this run.</summary>
    private ProjectCursor CursorFor(string project)
    {
        lock (_cursorGate)
        {
            if (!_cursors.TryGetValue(project, out var c)) _cursors[project] = c = new ProjectCursor(project);
            return c;
        }
    }

    /// <summary>CB-2871: where the events of a project are applied from: the newer of the position in memory and the saved one.</summary>
    private long Position(string project)
    {
        var c = CursorFor(project);
        lock (_cursorGate) return Math.Max(c.Frontier, state?.LastSeq(project) ?? 0);
    }

    /// <summary>CB-2871: the wake of a message event, run in the background; its event is released when the wake ends.</summary>
    private async Task WakeInBackgroundAsync(Guid participantId, string reason, long? seq, ProjectCursor cursor, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            string why;
            try
            {
                var result = await host.WakeByParticipantAsync(participantId, reason, ct);
                if (!result.TryAgain) break;
                why = "see the line above"; // the host has logged the error (CB-2973)
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return; // the client is ending: the event stays in flight and unsaved, so the next start replays it
            }
            catch (Exception ex)
            {
                why = ex.Message; // CB-2871: a claim that ran into the HTTP time limit
            }

            if (ct.IsCancellationRequested) return;
            if (attempt >= MaxWakeAttempts)
            {
                // A few times only (CB-1880). The agent is woken once more when the board is back (Live), or, when the stream
                // never dropped, a little later.
                log.Write(LogKinds.Error, null, $"push wake ({reason}) failed {attempt} times and is given up: {why}");
                if (State == "live") host.WakeMissedLater(participantId);
                break;
            }

            log.Write(LogKinds.Error, null, $"push wake ({reason}) failed, tries again: {why}");
            try
            {
                await Task.Delay(WakeRetryDelay * Math.Pow(2, attempt - 1), clock, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (seq is { } s)
        {
            lock (_cursorGate) cursor.InFlight.Remove(s);
            SaveCursor(cursor);
        }
    }

    public Task DispatchAsync(PushEvent e, CancellationToken ct)
    {
        switch (e.Event)
        {
            case "message":
            case "board-event":
            case "agent.nudge":
                if (e.ParticipantId is { } pid)
                {
                    var agent = host.FindByParticipant(pid);
                    if (agent is not null)
                    {
                        InboxChanged?.Invoke();
                    }

                    if (e.IsSelf)
                    {
                        log.Write(LogKinds.Push, agent?.Handle, $"{e.Event} (self; not waking)");
                        break;
                    }

                    log.Write(LogKinds.Push, agent?.Handle, $"{e.Event}{(e.Kind is { } k ? $" ({k})" : "")}");
                    var cursor = _current ?? new ProjectCursor(null); // a direct call (a test) keeps no saved position
                    if (e.Seq is { } wakeSeq)
                    {
                        lock (_cursorGate) cursor.InFlight.Add(wakeSeq);
                    }

                    var wake = WakeInBackgroundAsync(pid, $"push {e.Event}", e.Seq, cursor, ct);
                    lock (_cursorGate)
                    {
                        _wakes.RemoveAll(t => t.IsCompleted);
                        _wakes.Add(wake);
                    }
                }

                break;
            case "control" when e.Kind == "command":
                // CB-725: a board command; the runner takes only this device's own and runs it in the background.
                commands?.Handle(e);
                break;
            case "control":
                host.HandleControl(e);
                if (e.Kind == "revoke-device")
                {
                    DeviceRevoked?.Invoke();
                }

                break;
            case "card":
                log.Write(LogKinds.Push, null, $"card {e.Data}");
                break;
            default:
                break;
        }

        return Task.CompletedTask;
    }
}
