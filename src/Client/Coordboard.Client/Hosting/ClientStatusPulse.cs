using Coordboard.Client.Agents;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-724: keeps the board's Devices page live. Every <see cref="Interval"/> it releases hand-started runs whose window was
/// closed (the same sweep the worker runs on its 30 s sync) and, when an agent's status changed, sends the client report at
/// once, so closing an agent's window shows on the board within seconds instead of at the next sync.
/// </summary>
public sealed class ClientStatusPulse(AgentHost host, AgentReportBuilder builder, ClientReporter reporter, TimeProvider clock, ActivityLog log)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(4);
    private string? _last;

    /// <summary>One pulse; true when the status changed and the report was sent.</summary>
    public async Task<bool> TickAsync(CancellationToken ct)
    {
        await host.ReleaseLostRunsAsync().ConfigureAwait(false);
        var now = builder.StatusSignature();
        if (_last is null)
        {
            _last = now; // the worker sends the first report on its own sync
            return false;
        }

        if (now == _last)
        {
            return false;
        }

        _last = now;
        await reporter.ReportAsync(ct).ConfigureAwait(false);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await TickAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested) // CB-3069: a call that got no answer is "cancelled" too
                {
                    log.Write(LogKinds.Error, null, $"status pulse failed: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }
}
