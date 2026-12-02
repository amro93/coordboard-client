using System.Threading.Channels;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-583: sends the console actions the local log records to the board without making the console wait for a server
/// call (and without failing it when the board is offline). The Audit page still has the local row; the board copy
/// arrives within seconds while online.
/// </summary>
public sealed class ClientActionQueue(IServerApi api, IDeviceTokenSource tokens) : BackgroundService
{
    private readonly Channel<(string Project, Guid Device, ClientActionReport Action)> _queue =
        Channel.CreateUnbounded<(string Project, Guid Device, ClientActionReport Action)>();

    public void Enqueue(string? project, Guid device, ClientActionReport action)
    {
        if (string.IsNullOrWhiteSpace(project)) return;
        _queue.Writer.TryWrite((project, device, action));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var (project, device, action) in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                var token = await tokens.GetAsync(stoppingToken);
                await api.RecordClientActionAsync(token, project, device, action, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // offline: the local action log is the audit until the board is reachable again
            }
        }
    }
}