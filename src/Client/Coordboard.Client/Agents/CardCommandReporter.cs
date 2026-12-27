using Coordboard.Client.Connection;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-3067: tells the board's audit what this computer did with commands from the board: its owner allowed some, took the
/// yes back, or a card or the merge step was not run. Only a report: nothing here waits for the board, and what may run is
/// decided by the list in client.json alone. A report that can't be sent is logged and not sent again.
/// </summary>
public static class CardCommandReporter
{
    public const string Allowed = "allowed";
    public const string Refused = "refused";
    public const string Revoked = "revoked";

    /// <summary>Starts reporting for <paramref name="ledger"/> and <paramref name="config"/>; returns the ledger.</summary>
    public static CardCommandLedger Attach(CardCommandLedger ledger, ConfigStore config, IServerApi api, ActivityLog log)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(log);
        var gate = new Lock();
        List<string> last = [.. config.Current.CardCommandsAllowed];
        config.Changed += next =>
        {
            List<string> added, removed;
            lock (gate)
            {
                added = [.. next.CardCommandsAllowed.Except(last, StringComparer.Ordinal)];
                removed = [.. last.Except(next.CardCommandsAllowed, StringComparer.Ordinal)];
                last = [.. next.CardCommandsAllowed];
            }

            if (added.Count > 0) Send(api, next, log, new CardCommandsReport(Allowed, null, added));
            if (removed.Count > 0) Send(api, next, log, new CardCommandsReport(Revoked, null, removed));
        };
        ledger.NewlyRefused += w => Send(api, config.Current, log,
            new CardCommandsReport(Refused, w.Card, [.. CardCommands.NotAllowed(config.Current, w.Commands).Select(c => c.Text)]));
        return ledger;
    }

    private static void Send(IServerApi api, ClientConfig cfg, ActivityLog log, CardCommandsReport report)
    {
        if (cfg.Project is not { } project || cfg.DeviceId is not { } device) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await api.ReportCardCommandsAsync(BoardBearer.Device, project, device, report, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // a report for the audit never takes the client down or holds a run
            catch (Exception e)
#pragma warning restore CA1031
            {
                log.Write(LogKinds.Error, null, $"the board was not told of commands {report.Action} here ({report.Commands.Count}): {e.Message}");
            }
        });
    }
}
