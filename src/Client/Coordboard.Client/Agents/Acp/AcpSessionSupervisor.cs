using System.Collections.Concurrent;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1970: the only way a live console session of an agent starts and ends. Each one is an entry of the
/// <see cref="ISessionRegistry"/>, and an agent has at most one process tree: a new session starts only when the old tree is gone.
/// </summary>
public interface IAcpSessionSupervisor
{
    /// <summary>
    /// The right to start the agent. A session it still has is ended first, also one that is only starting.
    /// <paramref name="wanted"/> is asked when it is this caller's turn: null when it is no longer wanted, and nothing is ended then.
    /// Throws <see cref="AcpStartException"/> when the old process can't be ended: a second one is never started beside it.
    /// </summary>
    Task<AcpLease?> AcquireAsync(string project, string handle, Func<bool>? wanted = null, CancellationToken ct = default);

    /// <summary>
    /// Ends the session and waits for the end: the agent's input is closed, it gets <see cref="AcpSessionSupervisor.Grace"/> to
    /// go, then its tree is ended. Every caller waits for the same end. False when something of it still runs.
    /// </summary>
    Task<bool> EndAsync(AcpLease lease, string reason);

    /// <summary>CB-4052: the client is stopping: from here on <see cref="AcquireAsync"/> answers null, so no agent starts any more.</summary>
    void RefuseNew();

    /// <summary>
    /// CB-4052: <see cref="RefuseNew"/>, then ends every session there still is and waits until their processes are gone: also one
    /// that is only starting, and one whose end somebody else has begun. Every caller waits for the same stop.
    /// </summary>
    Task StopAsync();
}

/// <inheritdoc cref="IAcpSessionSupervisor"/>
public sealed class AcpSessionSupervisor(ISessionRegistry sessions, TimeProvider clock, ActivityLog log) : IAcpSessionSupervisor
{
    /// <summary>How long an agent has to go by itself once its input is closed.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    /// <summary>One an agent, kept for as long as the client runs.</summary>
    private sealed class Seat
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);

        public AcpLease? Lease;
    }

    private readonly ConcurrentDictionary<string, Seat> _seats = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>CB-4052: a lease is taken under it, so the stop either sees the lease or has refused it.</summary>
    private readonly Lock _gate = new();
    private bool _refusing;
    private Task? _stop;

    public async Task<AcpLease?> AcquireAsync(string project, string handle, Func<bool>? wanted = null, CancellationToken ct = default)
    {
        var seat = SeatOf(project, handle);
        await seat.Turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Refusing || wanted?.Invoke() == false) return null;
            if (Volatile.Read(ref seat.Lease) is { } old && !await EndAsync(old, "replaced by a new session").ConfigureAwait(false)
                && !await old.EndAgainAsync().ConfigureAwait(false))
            {
                throw new AcpStartException(AcpFailure.StartFailed, "the agent's former process is still running and could not be ended: end it on this computer, then try again");
            }

            var lease = new AcpLease(new SessionEntry(Guid.CreateVersion7(), SessionKind.AcpConsole, project, handle, clock.GetUtcNow(), null), Grace);
            lock (_gate)
            {
                if (_refusing) return null; // the stop began while the old one was ending
                sessions.Register(lease.Entry, async _ => await lease.EndAsync().ConfigureAwait(false));
                Volatile.Write(ref seat.Lease, lease);
            }

            return lease;
        }
        finally
        {
            seat.Turn.Release();
        }
    }

    public async Task<bool> EndAsync(AcpLease lease, string reason)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var entry = lease.Entry;
        await sessions.EndAsync(entry.RunId, reason, CancellationToken.None).ConfigureAwait(false); // the first caller ends it
        bool gone;
        try
        {
            gone = await lease.EndAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // whatever the session's close failed with: only a tree that is known to be gone counts as gone
        catch (Exception)
#pragma warning restore CA1031
        {
            gone = false; // the register has logged it
        }

        if (gone) Interlocked.CompareExchange(ref SeatOf(entry.Project, entry.Handle).Lease, null, lease);
        else log.Write(LogKinds.Error, entry.Handle, "console: the agent's process did not end; no new one starts beside it");
        return gone;
    }

    private bool Refusing
    {
        get
        {
            lock (_gate) return _refusing;
        }
    }

    public void RefuseNew()
    {
        lock (_gate) _refusing = true;
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            _refusing = true;
            // A seat keeps its lease until the tree is gone, whoever ends it: so this list also has the ones already on their way out.
            return _stop ??= Task.WhenAll(_seats.Values.Select(s => Volatile.Read(ref s.Lease)).OfType<AcpLease>().Select(l => Task.Run(() => StopOneAsync(l))));
        }
    }

    private async Task StopOneAsync(AcpLease lease)
    {
        if (await EndAsync(lease, "client stopping").ConfigureAwait(false) || await lease.EndAgainAsync().ConfigureAwait(false)) return;
        log.Write(LogKinds.Error, lease.Entry.Handle, "console: the client stops, but the agent's process could not be ended: end it on this computer");
    }

    private Seat SeatOf(string project, string handle) => _seats.GetOrAdd($"{project}/{handle}", _ => new Seat());
}

/// <summary>CB-1970: one console session of an agent, from before its start until its process tree is gone.</summary>
public sealed class AcpLease
{
    /// <summary>A start that was told to stop ends the agent itself; past this it counts as still running.</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _ending = new();
    private readonly TimeSpan _grace;
    private Task<AcpOpenResult> _start = Task.FromResult(new AcpOpenResult(null, null));
    private Task<bool>? _end;

    internal AcpLease(SessionEntry entry, TimeSpan grace)
    {
        Entry = entry;
        _grace = grace;
    }

    public SessionEntry Entry { get; }

    /// <summary>Cancelled when the session is to end: a start or a pause before the next try stops at once.</summary>
    public CancellationToken Ending => _ending.Token;

    /// <summary>Starts the agent and opens its session. A session that is told to end meanwhile is ended, and this answers that it is.</summary>
    public async Task<AcpOpenResult> OpenAsync(Func<CancellationToken, Task<AcpOpenResult>> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        Task<AcpOpenResult> start;
        lock (_gate) start = _start;
        if ((await start.ConfigureAwait(false)).Left is { } left && !await left.EndAsync(TimeSpan.Zero).ConfigureAwait(false))
        {
            return new(null, AcpDelivery.Failed(AcpFailure.StartFailed, "the agent's former process is still running and could not be ended")) { Left = left };
        }

        lock (_gate)
        {
            if (Ending.IsCancellationRequested) return Ended();
            _start = start = Task.Run(() => open(Ending), CancellationToken.None);
        }

        try
        {
            var opened = await start.ConfigureAwait(false);
            return Ending.IsCancellationRequested ? Ended() : opened;
        }
        catch (OperationCanceledException) when (Ending.IsCancellationRequested)
        {
            return Ended();
        }
    }

    private static AcpOpenResult Ended() => new(null, AcpDelivery.Failed(AcpFailure.Cancelled, "the session was closed"));

    /// <summary>The one end of this session; whoever asks later waits for the same.</summary>
    internal Task<bool> EndAsync()
    {
        lock (_gate)
        {
            return _end ??= Task.Run(async () =>
            {
                await _ending.CancelAsync().ConfigureAwait(false);
                return await EndTreeAsync(_grace).ConfigureAwait(false);
            });
        }
    }

    /// <summary>One more try, without grace, when the first end left something running.</summary>
    internal async Task<bool> EndAgainAsync()
    {
        try
        {
            return await EndTreeAsync(TimeSpan.Zero).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // as above: not known to be gone
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    private async Task<bool> EndTreeAsync(TimeSpan grace)
    {
        Task<AcpOpenResult> start;
        lock (_gate) start = _start;
        IAcpSession? session;
        try
        {
            var opened = await start.WaitAsync(StartLimit).ConfigureAwait(false);
            session = opened.Session ?? opened.Left;
        }
        catch (TimeoutException)
        {
            return false;
        }
#pragma warning disable CA1031 // a start that failed left no session; the ACP client has ended its process
        catch (Exception)
#pragma warning restore CA1031
        {
            session = null;
        }

        return session is null || await session.EndAsync(grace).ConfigureAwait(false);
    }
}
