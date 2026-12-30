using System.Globalization;
using Coordboard.Client.Hosting;
using Microsoft.Data.Sqlite;

namespace Coordboard.Client.Agents.Acp;

/// <summary>CB-1971: for whom an agent process runs.</summary>
public sealed record AcpProcessOwner(string Project, string Handle, Guid? RunId);

/// <summary>
/// CB-1971: one agent process this client started, as kept in <c>coordboard.db</c>. <paramref name="Started"/> is the start in the
/// system's own count and <paramref name="Client"/> the client that started it (<see cref="ProcessIdentity.Key"/>).
/// </summary>
public sealed record AcpProcessRow(int Pid, string Started, string Program, string Project, string Handle, Guid? RunId, string Client);

/// <summary>
/// CB-1971: the agent processes of this computer's clients, so that a client that starts can end what a crashed one left:
/// those of console sessions and, since CB-3303, those of ordinary runs. A process is ended only when its number and its start are
/// the ones that were written, and its program is too or (Linux) it carries that client's mark: a number the system
/// has given to something else is never touched, and neither is a process of a client that still runs. When the agent itself has
/// ended, what is left of its process group is ended if <see cref="StartedBy"/> proves whose it is (CB-4053).
/// A database that can't be read or written never stops the client or an agent: that is said once.
/// </summary>
public sealed class AcpProcessLedger
{
    /// <summary>How long the processes left behind may take to be gone.</summary>
    private static readonly TimeSpan ReapLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// CB-4053: the environment variable that tells which client (<see cref="ProcessIdentity.Key"/>) started an agent. What the agent
    /// starts inherits it, so a process group can be told from a later one that got the same number.
    /// </summary>
    internal const string StartedBy = "COORDBOARD_STARTED_BY";

    private readonly AgentStateStore _store;
    private readonly ActivityLog _log;
    private readonly string _client;
    private readonly int _self;
    private int _failureSaid;

    public AcpProcessLedger(AgentStateStore store, ActivityLog log) : this(store, log, ProcessIdentity.Of(Environment.ProcessId)?.Key ?? "")
    {
    }

    // self: the client's own process; tests name another one.
    internal AcpProcessLedger(AgentStateStore store, ActivityLog log, string client, int? self = null)
    {
        _self = self ?? Environment.ProcessId;
        _store = store;
        _log = log;
        _client = client;
    }

    /// <summary>CB-4053: the client as its agents carry it in <see cref="StartedBy"/>; empty when it can't be told apart from others.</summary>
    internal string Client => _client;

    /// <summary>Writes a process that has just started; null when it can't be told apart from others, or has ended already.</summary>
    internal AcpProcessRow? Add(int pid, AcpProcessOwner? owner)
    {
        if (_store.Path is null || _client.Length == 0 || ProcessIdentity.Of(pid) is not { } id) return null;
        var row = new AcpProcessRow(pid, id.Started, id.Program, owner?.Project ?? "", owner?.Handle ?? "", owner?.RunId, _client);
        return Try(() => _store.SaveAcpProcess(row)) ? row : null;
    }

    /// <summary>
    /// Not Windows: a process becomes another program without a new number (setsid, then a script's <c>env</c>, then node), so what
    /// it is by the time it answers is written again.
    /// </summary>
    internal AcpProcessRow? Refresh(AcpProcessRow row)
    {
        if (ProcessIdentity.Of(row.Pid) is not { } id || id.Started != row.Started || id.Program == row.Program) return row;
        var now = row with { Program = id.Program };
        return Try(() => _store.SaveAcpProcess(now)) ? now : row;
    }

    /// <summary>CB-3303, Linux: whether something the agent started still runs in the process group it led.</summary>
    internal static bool LeftSomething(AcpProcessRow row) =>
        ProcessIdentity.CountOfThisBoot(row.Started) is { } since && AgentTree.GroupOf(row.Pid, since).Count > 0;

    internal void Remove(AcpProcessRow row) => Try(() => _store.DeleteAcpProcess(row.Pid, row.Started));

    /// <summary>Ends what clients that are gone have left, each with a line in the log. Called once, before the first agent starts.</summary>
    public async Task ReapAsync()
    {
        List<AcpProcessRow> rows = [];
        if (!Try(() => rows = _store.LoadAcpProcesses())) return;
        // CB-4053: an agent's shell may have started a client, this one too: that is no part of what is ended.
        int[] clients = [_self, .. rows.Where(r => Runs(r.Client)).Select(r => PidOf(r.Client)!.Value).Distinct()];
        await Task.WhenAll(rows.Where(r => r.Client != _client && !Runs(r.Client)).Select(r => ReapAsync(r, clients))).ConfigureAwait(false);
    }

    private async Task ReapAsync(AcpProcessRow row, int[] clients)
    {
        var agent = row.Handle.Length == 0 ? null : row.Handle;
        var now = ProcessIdentity.Of(row.Pid);
        // CB-3303: an agent may be cut off before what it became was written (it is started as setsid). The client's mark proves it then.
        var marked = now is not null && now.Started == row.Started && Carries(row.Pid, row.Client);
        var name = marked && now!.Program.Length > 0 ? now.Program : row.Program;
        var what = $"{(name.Length == 0 ? "an agent" : Path.GetFileName(name))} (process {row.Pid.ToString(CultureInfo.InvariantCulture)})";
        if (now is null)
        {
            if (!await ReapGroupAsync(row, what, agent, clients).ConfigureAwait(false)) return; // tried again at the next start
        }
        else if (marked || now.Is(row.Pid, row.Started, row.Program))
        {
            var tree = new AgentTree(row.Pid, clients);
            if (tree.Spares(row.Pid))
            {
                _log.Write(LogKinds.Info, agent, $"{what}, which an earlier client left running, is left running: this client was started from it");
                Remove(row);
                return;
            }

            if (ProcessIdentity.CountOfThisBoot(row.Started) is { } since) SayKept([.. AgentTree.GroupOf(row.Pid, since).Where(tree.Spares)], what, agent);
            if (!await tree.GoneAsync(ReapLimit, kill: true).ConfigureAwait(false))
            {
                _log.Write(LogKinds.Error, agent, $"{what}, which an earlier client left running, could not be ended");
                return; // tried again at the next start
            }

            _log.Write(LogKinds.Info, agent, $"ended {what}, which an earlier client had left running");
        }
        else if (now.Started == row.Started)
        {
            // CB-4053: the same process, but not provably the same program.
            var program = now.Program.Length == 0 ? "a program this client can't see" : now.Program;
            _log.Write(LogKinds.Error, agent, $"{what}, which an earlier client started, now runs {program}: it is left running, end it on this computer if you don't need it");
        }

        Remove(row);
    }

    /// <summary>
    /// CB-4053: the agent itself has ended; what it started may still run in its process group. The group's number is not proof: once
    /// a group is empty the system may give its number away. One member that carries the client's mark is, and then it counts for all
    /// of them, since a number belongs to one group at a time. Without it nothing is ended. False when something could not be ended.
    /// </summary>
    private async Task<bool> ReapGroupAsync(AcpProcessRow row, string what, string? agent, int[] clients)
    {
        if (ProcessIdentity.CountOfThisBoot(row.Started) is not { } since || AgentTree.GroupOf(row.Pid, since) is not { Count: > 0 } left) return true;
        var tree = new AgentTree(row.Pid, since, clients);
        var kept = left.Where(tree.Spares).ToList();
        SayKept(kept, what, agent);
        if (kept.Count == left.Count) return true;
        var who = Named([.. left.Except(kept)]);
        if (!left.Any(p => Carries(p, row.Client)))
        {
            _log.Write(LogKinds.Error, agent, $"{who} may be left from {what}, an agent of an earlier client that has ended. That is not certain, so nothing was ended: end it on this computer if you don't need it");
            return true;
        }

        if (!await tree.GoneAsync(ReapLimit, kill: true).ConfigureAwait(false))
        {
            _log.Write(LogKinds.Error, agent, $"{who}, started by {what}, which an earlier client left running, could not be ended");
            return false;
        }

        _log.Write(LogKinds.Info, agent, $"ended {who}, started by {what}, which an earlier client had left running");
        return true;
    }

    private void SayKept(List<int> kept, string what, string? agent)
    {
        if (kept.Count == 0) return;
        _log.Write(LogKinds.Info, agent, $"left running: {Named(kept)} in the process group of {what}, an agent of an earlier client, because a client was started from there");
    }

    private static string Named(List<int> pids) =>
        $"{(pids.Count == 1 ? "process" : "processes")} {string.Join(", ", pids.Select(p => p.ToString(CultureInfo.InvariantCulture)))}";

    /// <summary>Linux: whether the process was started with the mark of this client in its environment.</summary>
    private static bool Carries(int pid, string client)
    {
        if (client.Length == 0) return false;
        try
        {
            return File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/environ").Split('\0').Contains($"{StartedBy}={client}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // it has just ended, or it isn't ours to see
        }
    }

    /// <summary>Whether the client that wrote a row still runs.</summary>
    private static bool Runs(string client) => PidOf(client) is { } pid && ProcessIdentity.Of(pid)?.Key == client;

    private static int? PidOf(string client) =>
        client.IndexOf('@', StringComparison.Ordinal) is > 0 and var at
        && int.TryParse(client.AsSpan(0, at), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : null;

    private bool Try(Action work)
    {
        try
        {
            work();
            return true;
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (Interlocked.Exchange(ref _failureSaid, 1) == 0)
            {
                _log.Write(LogKinds.Error, null, $"the list of agent processes can't be used ({e.Message}): an agent this client leaves behind if it crashes has to be ended by hand");
            }

            return false;
        }
    }
}

/// <summary>CB-1971: ends the agent processes an earlier client left, before this one starts any.</summary>
public sealed class AcpLeftovers(AcpProcessLedger ledger, ActivityLog log) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() && GracefulStop.SetSid() is null)
        {
            log.Write(LogKinds.Info, null, "setsid is not installed: a program that an agent started may stay behind when the agent ends");
        }

        await ledger.ReapAsync().ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
