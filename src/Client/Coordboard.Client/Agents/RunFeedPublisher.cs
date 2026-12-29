using System.Threading.Channels;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-516 (sop-v2/16 §6): a supervised run's best-effort feed. <see cref="Add"/> never blocks the run: a bounded
/// channel drops the oldest line under load, a background task batches and posts, and a failed post is dropped (the
/// board's stale fence check is authoritative). Secrets are masked here, before a line leaves the host.
/// </summary>
public sealed class RunFeedPublisher : IAsyncDisposable
{
    public const int Capacity = 500;
    public const int MaxLines = 300;
    private readonly Channel<RunFeedLineDto> _channel;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly TimeSpan _batchDelay;
    private int _dropped;

    public RunFeedPublisher(IServerApi api, Func<CancellationToken, Task<string>> token, string project, string handle, string card, Guid runId,
        long fence, TimeProvider clock, TimeSpan? batchDelay = null)
    {
        _batchDelay = batchDelay ?? TimeSpan.FromMilliseconds(500);
        _channel = Channel.CreateBounded<RunFeedLineDto>(
            new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
        _loop = Task.Run(async () =>
        {
            var reader = _channel.Reader;
            while (await reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                var batch = new List<RunFeedLineDto>(20);
                while (batch.Count < 20 && reader.TryRead(out var line)) batch.Add(line);
                if (batch.Count == 0) continue;
                try
                {
                    var accessToken = await token(_stop.Token).ConfigureAwait(false);
                    await api.PostRunFeedAsync(accessToken, project, handle, card, runId, fence, batch, _stop.Token).WaitAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException || !_stop.IsCancellationRequested)
                {
                    // Feed is best effort; the run and its report are not affected.
                }
                if (batch.Count < 20) await Task.Delay(_batchDelay, clock, _stop.Token).ConfigureAwait(false);
            }
        });
    }

    /// <summary>Lines dropped because the board kept up poorly (diagnostics only).</summary>
    public int Dropped => Volatile.Read(ref _dropped);

    /// <summary>Masks and enqueues one line; returns at once, never waits for the board.</summary>
    public void Add(string? line, string kind = "output")
    {
        var text = (ReportRedactor.Redact(line ?? "") ?? "").Trim();
        if (text.Length == 0) return;
        if (text.Length > MaxLines) text = text[..MaxLines];
        _channel.Writer!.TryWrite(new RunFeedLineDto(kind, text));
    }

    public async ValueTask DisposeAsync()
    {
        // CB-516 review: let the last lines drain for up to two seconds before cancelling the batch loop.
        _channel.Writer.TryComplete();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _stop.Cancel();
            try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        catch (OperationCanceledException)
        {
            // normal stop
        }
        _stop.Dispose();
    }
}
