using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coordboard.Client.Hosting;

/// <summary>
/// Keeps the device push stream (SSE, CLIENT-API §8) open and turns events into wakes and controls.
/// Reconnects with back-off 1, 2, 4 … 60 s; the back-off resets once an event arrives.
/// </summary>
public sealed class PushListener(
    IServerApi api,
    IDeviceTokenSource deviceTokens,
    AgentHost host,
    ConfigStore config,
    TimeProvider clock,
    ActivityLog log,
    ClientMetrics? metrics = null)
{
    public static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);

    public string State { get; private set; } = "off";

    public DateTimeOffset? ConnectedAt { get; private set; }

    public int Reconnects { get; private set; }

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
                await foreach (var e in api.PushAsync(token, config.Current.Project!, ct))
                {
                    if (State != "live")
                    {
                        State = "live";
                        ConnectedAt = clock.GetUtcNow();
                        log.Write(LogKinds.Push, null, "push connected");
                        if (Reconnects > 0)
                        {
                            // Events sent while the stream was down (the board restarting, a network blip) were not
                            // pushed: wake every agent once to catch up. A wake with nothing new does nothing.
                            CatchUp(ct);
                        }
                    }

                    attempt = 0;
                    metrics?.Record(MetricSeries.HubEvents); // CB-414
                    await DispatchAsync(e, ct);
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
