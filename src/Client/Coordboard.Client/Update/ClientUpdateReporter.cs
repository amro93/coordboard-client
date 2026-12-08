using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Update;

/// <summary>
/// CB-728: on start, reports the last update's outcome (updated, or rolled back with its reason) to the board once, as the
/// client action <c>client.update</c> on the device, and keeps the same row in the local action log. Marked reported only
/// when the board took it, so an update that finished while the board was unreachable is reported when it is back.
/// </summary>
public sealed class ClientUpdateReporter(IServerApi api, IDeviceTokenSource tokens, ConfigStore config, TimeProvider clock,
    AgentStateStore? store = null, ActivityLog? log = null) : BackgroundService
{
    public const string Action = "client.update";
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var logged = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ReportOnceAsync(ClientBuilds.PathFor(config.FilePath), api, tokens, config, logged ? null : store, stoppingToken).ConfigureAwait(false))
                {
                    return;
                }

                logged = true;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log?.Write(LogKinds.Info, null, $"update outcome not reported yet: {e.Message}");
            }

            try
            {
                await Task.Delay(Retry, clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Reports an unreported last update; true when there is nothing (left) to report, false when the client is not
    /// connected to a project yet (try again later). A board error throws and leaves it unreported.
    /// </summary>
    public static async Task<bool> ReportOnceAsync(string? pointerPath, IServerApi api, IDeviceTokenSource tokens, ConfigStore config,
        AgentStateStore? store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(config);
        if (pointerPath is null || ClientBuilds.Read(pointerPath)?.LastUpdate is not { Reported: false } last) return true;
        if (config.Current is not { Project: { } project, DeviceId: { } device }) return false;
        var ok = last.Outcome == ClientUpdateOutcomes.Updated;
        var result = Describe(last);
        store?.AddAction(project, ConsoleAudit.Device, last.At, Action, result, ok, "client");
        var token = await tokens.GetAsync(ct).ConfigureAwait(false);
        await api.RecordClientActionAsync(token, project, device,
            new ClientActionReport(ConsoleAudit.Device, Action, result, ok, "client", last.Reason, last.At), ct).ConfigureAwait(false);
        ClientBuilds.MarkReported(pointerPath);
        return true;
    }

    /// <summary>The one line the board and the console show for an outcome.</summary>
    public static string Describe(ClientUpdateOutcome o)
    {
        ArgumentNullException.ThrowIfNull(o);
        return o.Outcome == ClientUpdateOutcomes.Updated
            ? $"updated from {o.From} to {o.To}"
            : $"update to {o.To} rolled back to {o.From}: {o.Reason ?? "the new build did not start"}";
    }
}
