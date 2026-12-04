using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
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
    SupervisorAlertEvents? alertEvents = null)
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

    public async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                State = "connecting";
                var token = await deviceTokens.GetAsync(ct);
                var project = config.Current.Project!;
                var saved = state?.LastSeq(project) ?? 0;
                await foreach (var e in api.PushAsync(token, project, saved > 0 ? saved : null, ct))
                {
                    if (State != "live")
                    {
                        State = "live";
                        ConnectedAt = clock.GetUtcNow();
                        UnreachableSince = null;
                        _alertEvents.BoardUp();
                        log.Write(LogKinds.Push, null, "push connected");
                        if (Reconnects > 0)
                        {
                            // Events sent while the stream was down (the board restarting, a network blip) were not
                            // pushed: wake every agent once to catch up. A wake with nothing new does nothing. The
                            // board also replays them (CB-352), so a sequence already applied is skipped below.
                            CatchUp(ct);
                        }
                    }

                    attempt = 0;
                    metrics?.Record(MetricSeries.HubEvents); // CB-414

                    // CB-352: a new client takes the stream's head as its baseline, so the first live event after it can
                    // be checked for a gap even before any event has been applied.
                    if (e.Event == "ready" && e.Seq is null && saved == 0 && state is not null
                        && e.Data.ValueKind == JsonValueKind.Object && e.Data.TryGetProperty("head", out var headElement)
                        && headElement.TryGetInt64(out var headSeq))
                    {
                        state.SaveLastSeq(project, headSeq);
                    }

                    if (e.Event == "resync")
                    {
                        // Past retention: the missed events cannot be replayed, so reload the board's state (CB-352).
                        log.Write(LogKinds.Push, null, $"push resync at {e.Seq?.ToString() ?? "?"}: reloading state");
                        if (e.Seq is { } head) state?.SaveLastSeq(project, head);
                        CatchUp(ct);
                        continue;
                    }

                    var applied = state?.LastSeq(project) ?? 0;
                    if (e.Seq is { } seq)
                    {
                        if (seq <= applied) continue; // already applied (a replay or a duplicate delivery)
                        if (applied > 0 && seq > applied + 1)
                        {
                            // The live channel dropped events (it is bounded): reconnect so the board replays the gap.
                            log.Write(LogKinds.Push, null, $"push gap {applied}->{seq}: reconnecting");
                            break;
                        }
                    }

                    await DispatchAsync(e, ct);
                    if (e.Seq is { } reached) state?.SaveLastSeq(project, reached);
                }

                log.Write(LogKinds.Push, null, "push stream closed by the server");
                Dropped?.Invoke("push stream closed by the server");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                if (e is ServerApiException { IsUnauthorized: true } or ServerApiException { IsForbidden: true })
                {
                    deviceTokens.Invalidate();
                }

                log.Write(LogKinds.Error, null, $"push: {e.Message}");
                Dropped?.Invoke(e is ServerApiException { IsUnauthorized: true } ? "push refused: 401" : "push dropped");
            }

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

    public async Task DispatchAsync(PushEvent e, CancellationToken ct)
    {
        switch (e.Event)
        {
            case "message":
            case "board-event":
                if (e.ParticipantId is { } pid)
                {
                    var agent = host.FindByParticipant(pid);
                    log.Write(LogKinds.Push, agent?.Handle, $"{e.Event}{(e.Kind is { } k ? $" ({k})" : "")}");
                    await host.WakeByParticipantAsync(pid, $"push {e.Event}", ct);
                }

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
    }
}
