using System.Threading.Channels;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>CB-1959: how many unsent actions a project keeps, and the waits between tries of a transient failure.</summary>
public sealed class ClientActionQueueOptions
{
    /// <summary>Unsent actions kept per project; past it the oldest is dropped (the local action log still has it).</summary>
    public int Capacity { get; init; } = 500;

    /// <summary>The wait before each retry of a transient failure; its length caps the retries.</summary>
    public IReadOnlyList<TimeSpan> Backoff { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    /// <summary>The longest one try may take.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// CB-583: sends the console actions the local log records to the board without making the console wait for a server
/// call (and without failing it when the board is offline). The Audit page still has the local row; the board copy
/// arrives within seconds while online.
/// CB-1959: one queue serves every project of the client, but each action goes to its own project's board with that
/// project's device token (the first project's from the app, the others' from <see cref="Enrolments"/>), through a lane
/// of its own per project, so one board offline never holds up another's. A lane is bounded (drop-oldest, counted and
/// logged), a transient failure is retried after a short capped backoff, a 401 renews the device token once, and any
/// other refusal is not retried: the local action log stays the audit of what the board did not get.
/// </summary>
public sealed partial class ClientActionQueue(IServerApi api, IDeviceTokenSource tokens, ConfigStore config, ILogger<ClientActionQueue> log,
    Enrolments? enrolments = null, ClientActionQueueOptions? options = null) : BackgroundService
{
    private readonly ClientActionQueueOptions _options = options ?? new ClientActionQueueOptions();
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private long _dropped;
    private long _unsent;
    private bool _disposed;

    /// <summary>Actions dropped because their project's lane was full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Actions the board never got: refused, still failing after the retries, or for a project no longer served.</summary>
    public long Unsent => Interlocked.Read(ref _unsent);

    public void Enqueue(string? project, Guid device, ClientActionReport action)
    {
        if (string.IsNullOrWhiteSpace(project)) return;
        Lane lane;
        lock (_sync)
        {
            if (_disposed || _stop.IsCancellationRequested) return;
            if (!_lanes.TryGetValue(project, out var found))
            {
                found = new Lane(project, this);
                _lanes[project] = found;
            }

            lane = found;
        }

        lane.Writer.TryWrite((device, action));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopping: the lanes end below
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Task[] running;
        lock (_sync)
        {
            running = [.. _lanes.Values.Select(l => l.Running)];
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(running).WaitAsync(cancellationToken).ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _stop.Cancel();
        _stop.Dispose();
        base.Dispose();
    }

    private sealed class Lane
    {
        public Lane(string project, ClientActionQueue owner)
        {
            var channel = Channel.CreateBounded<(Guid Device, ClientActionReport Action)>(
                new BoundedChannelOptions(Math.Max(1, owner._options.Capacity))
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                },
                dropped => owner.OnDropped(project, dropped.Action));
            Writer = channel.Writer;
            var stopping = owner._stop.Token;
            Running = Task.Run(() => owner.DrainAsync(project, channel.Reader, stopping), CancellationToken.None);
        }

        public ChannelWriter<(Guid Device, ClientActionReport Action)> Writer { get; }

        public Task Running { get; }
    }

    private void OnDropped(string project, ClientActionReport action)
    {
        var total = Interlocked.Increment(ref _dropped);
        LogDropped(project, action.Action, action.Agent, _options.Capacity, total);
    }

    private async Task DrainAsync(string project, ChannelReader<(Guid Device, ClientActionReport Action)> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var (device, action) in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await SendAsync(project, device, action, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // stopping: what is left stays in the local action log only
        }
    }

    private async Task SendAsync(string project, Guid device, ClientActionReport action, CancellationToken ct)
    {
        var renewed = false;
        var retries = 0;
        var attempts = 0;
        while (true)
        {
            if (SenderOf(project) is not { } sender)
            {
                LogNotServed(project, action.Action, action.Agent);
                Interlocked.Increment(ref _unsent); // after the log: a reader of Unsent finds the line written
                return;
            }

            attempts++;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.Timeout);
            try
            {
                var token = await sender.Tokens.GetAsync(timeout.Token).ConfigureAwait(false);
                await sender.Api.RecordClientActionAsync(token, project, device, action, timeout.Token).ConfigureAwait(false);
                return;
            }
            catch (ServerApiException e) when (e.IsUnauthorized && !renewed)
            {
                renewed = true; // one fresh device token, then the 401 counts as a refusal
                sender.Tokens.Invalidate();
            }
            catch (Exception e) when (!ct.IsCancellationRequested && IsTransient(e) && retries < _options.Backoff.Count)
            {
                await Task.Delay(_options.Backoff[retries++], ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) when (!ct.IsCancellationRequested)
            {
                // the project was removed (or the client is stopping) while its action waited
                LogNotServed(project, action.Action, action.Agent);
                Interlocked.Increment(ref _unsent); // after the log: a reader of Unsent finds the line written
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                LogUnsent(e, project, action.Action, action.Agent, attempts);
                Interlocked.Increment(ref _unsent); // after the log: a reader of Unsent finds the line written
                return;
            }
        }
    }

    /// <summary>The project's board and device token: the app's own for the first project, an enrolment's for the others.</summary>
    private (IServerApi Api, IDeviceTokenSource Tokens)? SenderOf(string project)
    {
        if (string.Equals(project, config.Current.Project, StringComparison.OrdinalIgnoreCase)) return (api, tokens);
        return enrolments?.ServicesOf(project) is { } services
            ? (services.GetRequiredService<IServerApi>(), services.GetRequiredService<IDeviceTokenSource>())
            : null;
    }

    /// <summary>Offline, a timeout, or the board busy (408/429/5xx): worth another try. Any other refusal is final.</summary>
    private static bool IsTransient(Exception e) => e switch
    {
        ServerApiException s => s.Status is 408 or 429 or >= 500,
        HttpRequestException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Console action {Action} on {Target} for project {Project} dropped: {Capacity} unsent actions already wait for the board ({Dropped} dropped so far); the local action log keeps it")]
    private partial void LogDropped(string project, string action, string? target, int capacity, long dropped);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Console action {Action} on {Target} for project {Project} not sent to the board after {Attempts} attempts; the local action log keeps it")]
    private partial void LogUnsent(Exception error, string project, string action, string? target, int attempts);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Console action {Action} on {Target} not sent: this client no longer serves project {Project}; the local action log keeps it")]
    private partial void LogNotServed(string project, string action, string? target);
}
