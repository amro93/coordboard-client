using System.Globalization;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>
/// CB-1974: a console session that has a process of its own, or is starting one. <c>Console</c> is what its owner knows it by.
/// <c>Busy</c>: a turn runs or waits, or the session is only starting, so it is not closed to make room.
/// </summary>
internal sealed record ConsoleUse(object Console, string Handle, bool Busy, DateTimeOffset LastActivityAt, Func<TreeUse?> Memory);

/// <summary>CB-1974: one project's consoles, as the budget of the computer sees them.</summary>
internal interface IConsoleOwner
{
    IReadOnlyList<ConsoleUse> Sessions();

    /// <summary>Closes the session, and waits until its process is gone. False when it has a turn by now and <paramref name="alsoInTurn"/> is not set.</summary>
    Task<bool> CloseAsync(ConsoleUse session, string code, string reason, bool alsoInTurn, CancellationToken ct);
}

/// <summary>
/// CB-1974: keeps the console sessions of all projects on this computer within <see cref="AcpLimits"/>. Over a limit for all,
/// the session that did nothing for the longest closes; a running turn ends only when its own agent is over its own limit.
/// </summary>
public sealed class ConsoleBudget(ConfigStore config, TimeProvider clock, ActivityLog log)
{
    /// <summary>How often the memory is read, whichever project's round asks.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<IConsoleOwner> _owners = [];
    private DateTimeOffset? _checkedAt;
    private string _problems = "";
    private bool _saidUnreadable;
    private bool _saidBusy;

    /// <summary>The limits in client.json now. A wrong value is written to the log once, until it changes.</summary>
    public AcpLimits Limits
    {
        get
        {
            var (limits, problems) = AcpLimits.Read(config.Current.Acp);
            var text = string.Join("; ", problems);
            lock (_gate)
            {
                if (text == _problems) return limits;
                _problems = text;
            }

            if (text.Length > 0) log.Write(LogKinds.Error, null, text);
            return limits;
        }
    }

    internal void Leave(IConsoleOwner owner)
    {
        lock (_gate) _owners.Remove(owner);
    }

    /// <summary>
    /// Room for one more session: closes the idlest one when the limit is reached. <paramref name="take"/> marks the place as
    /// taken, before anybody else is asked. Returns why there is none, or null.
    /// </summary>
    internal async Task<string?> TakePlaceAsync(IConsoleOwner owner, string handle, Action take, CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (!_owners.Contains(owner)) _owners.Add(owner);
            }

            var max = Limits.MaxSessions;
            var tried = new HashSet<object>();
            while (true)
            {
                var others = Sessions().FindAll(s => !(ReferenceEquals(s.Owner, owner) && string.Equals(s.Use.Handle, handle, StringComparison.OrdinalIgnoreCase)));
                if (others.Count < max)
                {
                    take();
                    return null;
                }

                if (Idlest(others.Where(s => !tried.Contains(s.Use.Console))) is not { } idlest)
                {
                    return $"{Count(others.Count, "console session")} on this computer {(others.Count == 1 ? "is" : "are")} in the middle of a turn, and no more than {max} may be open "
                        + "(acp.maxSessions in client.json): try again when one is done";
                }

                tried.Add(idlest.Use.Console);
                var used = idlest.Use.Memory() is { } use ? $"; it used {Size(use.Bytes)}" : "";
                await CloseAsync(idlest, "session_limit",
                    $"@{handle}'s console needed the place: {Count(max, "session")} may be open on this computer, and this one was idle the longest{used}", false, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Reads what the sessions use and closes what is over a limit.</summary>
    internal async Task CheckAsync(CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            if (_checkedAt is { } last && now - last < Every) return; // another project's round did it
            _checkedAt = now;

            var limits = Limits;
            var all = Sessions();
            var read = new List<(Session Session, TreeUse Use)>();
            foreach (var session in all)
            {
                if (session.Use.Memory() is { } use) read.Add((session, use));
            }

            SayUnreadable(all, read.Count);
            foreach (var (session, use) in read.Where(r => r.Use.Bytes > Mb(limits.MaxTreeMb)).ToList())
            {
                var reason = $"the agent and what it started used {Size(use.Bytes)} of memory in {Count(use.Processes, "process")}; one agent may use {Size(Mb(limits.MaxTreeMb))} (acp.maxTreeRssMb)";
                if (await CloseAsync(session, "memory_limit", reason, true, ct).ConfigureAwait(false)) read.Remove((session, use));
            }

            var total = read.Sum(r => r.Use.Bytes);
            while (total > Mb(limits.MaxTotalMb))
            {
                if (Idlest(read.Select(r => r.Session)) is not { } idlest)
                {
                    if (!_saidBusy) log.Write(LogKinds.Info, null, $"console: the sessions use {Size(total)} of memory together, more than {Size(Mb(limits.MaxTotalMb))}, but each is in a turn: none is closed");
                    _saidBusy = true;
                    return;
                }

                var one = read.Find(r => r.Session == idlest);
                read.Remove(one);
                var reason = $"the console sessions on this computer used {Size(total)} of memory together, {Size(Mb(limits.MaxTotalMb))} are allowed (acp.maxTotalRssMb); "
                    + $"this one was idle the longest and used {Size(one.Use.Bytes)}";
                if (await CloseAsync(idlest, "memory_limit", reason, false, ct).ConfigureAwait(false)) total -= one.Use.Bytes;
            }

            _saidBusy = false;
        }
        finally
        {
            _turn.Release();
        }
    }

    private sealed record Session(IConsoleOwner Owner, ConsoleUse Use);

    private List<Session> Sessions()
    {
        List<IConsoleOwner> owners;
        lock (_gate) owners = [.. _owners];
        return [.. owners.SelectMany(o => o.Sessions().Select(s => new Session(o, s)))];
    }

    private static Session? Idlest(IEnumerable<Session> sessions) => sessions.Where(s => !s.Use.Busy).MinBy(s => s.Use.LastActivityAt);

    private async Task<bool> CloseAsync(Session session, string code, string reason, bool alsoInTurn, CancellationToken ct)
    {
        try
        {
            return await session.Owner.CloseAsync(session.Use, code, reason, alsoInTurn, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.Write(LogKinds.Error, session.Use.Handle, $"console: the session was not closed cleanly: {e.Message}");
            return true; // it is closed for the board; its process is the supervisor's
        }
    }

    /// <summary>Said once: a session that is only starting has nothing to read yet and does not count.</summary>
    private void SayUnreadable(List<Session> all, int read)
    {
        if (_saidUnreadable || read > 0 || all.TrueForAll(s => s.Use.Busy)) return;
        _saidUnreadable = true;
        log.Write(LogKinds.Error, null, "console: this system does not tell how much memory the agents use, so the limits by memory (acp.maxTreeRssMb, acp.maxTotalRssMb) do nothing here");
    }

    private static long Mb(int mb) => mb * 1024L * 1024;

    /// <summary>1.8 GB, or 950 MB below one GB.</summary>
    internal static string Size(long bytes) => bytes >= Mb(1024)
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)Mb(1024):0.0} GB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes / Mb(1)} MB");

    private static string Count(int n, string what) => string.Create(CultureInfo.InvariantCulture, $"{n} {what}{(n == 1 ? "" : what.EndsWith('s') ? "es" : "s")}");
}
