using System.Text.Json;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-357: sends the client report (<see cref="AgentReportBuilder"/>) on every sync: only when it changed, or every
/// <see cref="Refresh"/> so the board can tell the report is current. The board replaces the stored report each time.
/// </summary>
public sealed class ClientReporter(IServerApi api, ConfigStore config, AgentReportBuilder builder, TimeProvider clock, ActivityLog log,
    Proxy.AgentHttpAddress? address = null)
{
    public static readonly TimeSpan Refresh = TimeSpan.FromMinutes(10);

    /// <summary>
    /// CB-1310: while a test gate runs in an agent's folder the report is re-sent this often: each one is that agent's
    /// activity, a heartbeat per lease/3 for claim leases down to 15 min (30 is the default).
    /// </summary>
    public static readonly TimeSpan GateRefresh = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>CB-3762: one report at a time, so they arrive in the order they were built: the sync and the status pulse both report, and an older one arriving last would take back what the newer one said.</summary>
    private readonly SemaphoreSlim _one = new(1, 1);
    private (string Body, DateTimeOffset At)? _sent;

    /// <summary>CB-3350: the first call to the HTTP address is news; each later one only raises the count, which goes with the next report.</summary>
    private static ClientReport Compared(ClientReport report) => report with
    {
        // CB-3356: a minute more of waiting is no news; five are, and the rest goes with the next report.
        TestQueue = report.TestQueue is { } q ? q with { WaitMinutes = q.WaitMinutes / 5, BusyPercent = 0 } : null,
        Agents = [.. report.Agents.Select(a => a with
        {
            HttpAddress = a.HttpAddress is { } use ? new HttpAddressUse(use.FirstSeen, use.FirstSeen, 0) : null,
            // CB-4263: a run that goes on is no news, another run is: its start stands in for the seconds, which grow all the time.
            Run = a.Run is { } run ? run with { Seconds = run.StartedAt.ToUnixTimeMilliseconds() } : null,
        })],
    };

    public async Task ReportAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.Project is null || cfg.DeviceId is not { } deviceId)
        {
            return;
        }

        await _one.WaitAsync(ct);
        try
        {
            var report = builder.BuildClient();
            if (address is not null) report = await address.AddToAsync(report, ct);
            var body = JsonSerializer.Serialize(Compared(report), Json);
            var now = clock.GetUtcNow();
            var refresh = report.Agents.Any(a => a.Gate is not null) || report.TestQueue is { Waiting: > 0 } ? GateRefresh : Refresh;
            if (_sent is { } last && last.Body == body && now - last.At < refresh)
            {
                return;
            }

            // CB-1958: AuthHandler sends the device token and renews it after a 401.
            await api.ReportClientAsync(BoardBearer.Device, cfg.Project, deviceId, report, ct);
            _sent = (body, now);
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException or TimeoutException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.Write(LogKinds.Error, null, $"client report failed: {e.Message}");
        }
        finally
        {
            _one.Release();
        }
    }
}
