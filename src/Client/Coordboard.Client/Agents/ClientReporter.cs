using System.Text.Json;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-357: sends the client report (<see cref="AgentReportBuilder"/>) on every sync: only when it changed, or every
/// <see cref="Refresh"/> so the board can tell the report is current. The board replaces the stored report each time.
/// </summary>
public sealed class ClientReporter(IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, AgentReportBuilder builder, TimeProvider clock, ActivityLog log)
{
    public static readonly TimeSpan Refresh = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Lock _gate = new();
    private (string Body, DateTimeOffset At)? _sent;

    public async Task ReportAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.Project is null || cfg.DeviceId is not { } deviceId)
        {
            return;
        }

        var report = builder.BuildClient();
        var body = JsonSerializer.Serialize(report, Json);
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (_sent is { } last && last.Body == body && now - last.At < Refresh)
            {
                return;
            }
        }

        try
        {
            await api.ReportClientAsync(await deviceTokens.GetAsync(ct), cfg.Project, deviceId, report, ct);
            lock (_gate)
            {
                _sent = (body, now);
            }
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException)
        {
            log.Write(LogKinds.Error, null, $"client report failed: {e.Message}");
        }
    }
}
