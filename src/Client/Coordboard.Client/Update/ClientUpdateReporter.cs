using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Update;

/// <summary>
/// CB-728: reports the last update's outcome (updated, or rolled back with its reason) to the board once, as the
/// client action <c>client.update</c> on the device, and keeps the same row in the local action log. Marked reported only
/// when the board took it, so an update that finished while the board was unreachable is reported when it is back.
/// CB-2684: it keeps looking while the client runs, because a build that was refused never led to a restart.
/// </summary>
public sealed class ClientUpdateReporter(IServerApi api, IDeviceTokenSource tokens, ConfigStore config, TimeProvider clock,
    AgentStateStore? store = null, ActivityLog? log = null) : BackgroundService
{
    public const string Action = "client.update";
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? logged = null; // the outcome the local action log has
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var pointerPath = ClientBuilds.PathFor(config.FilePath);
                if (pointerPath is null) return;
                var last = ClientBuilds.Read(pointerPath)?.LastUpdate;
                var known = last is null || last.At == logged;
                if (config.Current is { Project: not null, DeviceId: not null }) logged = last?.At;
                await ReportOnceAsync(pointerPath, api, tokens, config, known ? null : store, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested) // CB-3069: a call that got no answer is "cancelled" too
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
        var result = Cut(Describe(last));
        // CB-2919: an update can bring another list. Who goes on, who waits for the yes and who can't work is said with it.
        if (ok && Setup.RulesOverview.Summary(Setup.RulesOverview.Read(config.Current)) is { } agents) result = Cut($"{result}; {agents}");
        store?.AddAction(project, ConsoleAudit.Device, last.At, Action, result, ok, "client");
        var token = await tokens.GetAsync(ct).ConfigureAwait(false);
        await api.RecordClientActionAsync(token, project, device,
            new ClientActionReport(ConsoleAudit.Device, Action, result, ok, "client", last.Reason, last.At), ct).ConfigureAwait(false);
        ClientBuilds.MarkReported(pointerPath);
        return true;
    }

    /// <summary>
    /// CB-3446: reports from the update helper, when no client runs that could: with the settings and the sign-in of the
    /// client it was started for. Throws when the board does not get it.
    /// </summary>
    public static async Task ReportFromHelperAsync(UpdateApplyArgs a, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(a);
        var at = a.ClientArgs.ToList().IndexOf("--config");
        var file = at >= 0 && at + 1 < a.ClientArgs.Count
            ? Path.GetFullPath(a.ClientArgs[at + 1], Path.GetFullPath(a.WorkDir))
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(a.PointerPath))!, "client.json");
        using var config = new ConfigStore(file);
        using var http = new HttpClient(new Connection.TenantHandler(
            () => Connection.BoardAddress.From(config.Current.Server, config.Current.Project, config.Current.Tenant)) { InnerHandler = BoardHttp.Handler() })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        var api = new HttpServerApi(http, config);
        var tokens = new DeviceTokenSource(api, config, new Security.DeviceKeys(Security.CredentialVault.ForCurrentOs()), TimeProvider.System);
        if (!await ReportOnceAsync(a.PointerPath, api, tokens, config, null, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("this computer is not connected to a project");
        }
    }

    /// <summary>The board keeps this much of a result.</summary>
    private const int MaxResult = 500;

    private static string Cut(string text) => text.Length <= MaxResult ? text : text[..(MaxResult - 1)] + "…";

    /// <summary>The one line the board and the console show for an outcome.</summary>
    public static string Describe(ClientUpdateOutcome o)
    {
        ArgumentNullException.ThrowIfNull(o);
        return o.Outcome == ClientUpdateOutcomes.Updated
            ? $"updated from {o.From} to {o.To}"
            : $"update to {o.To} rolled back to {o.From}: {o.Reason ?? "the new build did not start"}";
    }
}
