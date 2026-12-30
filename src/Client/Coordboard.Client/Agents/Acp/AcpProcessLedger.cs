using System.Collections.Concurrent;
using System.Diagnostics;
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
/// ended, what is left of its process group is ended if <see cref="StartedBy"/> proves whose it is (CB-4053). An agent app may
/// give each command a process group of its own (Claude Code does), so on Linux every process with that mark is looked for too.
/// A database that can't be read or written never stops the client or an agent: that is said once.
/// </summary>
public sealed class AcpProcessLedger
{
    /// <summary>How long the processes left behind may take to be gone.</summary>
    private static readonly TimeSpan ReapLimit = TimeSpan.FromSeconds(5);

    /// <summary>CB-4246: how long a program without a name is asked for it again.</summary>
    private static readonly TimeSpan NameLimit = TimeSpan.FromSeconds(2);

    /// <summary>
    /// CB-4053: the environment variable that tells which client (<see cref="ProcessIdentity.Key"/>) started an agent. What the agent
    /// starts inherits it, so a process group can be told from a later one that got the same number.
    /// </summary>
    internal const string StartedBy = "COORDBOARD_STARTED_BY";

    private readonly AgentStateStore _store;
    private readonly ActivityLog _log;
    private readonly string _client;
    private readonly int _self;
    private readonly Func<int, ProcessIdentity?> _look;
    private int _failureSaid;
    private int _known;

    public AcpProcessLedger(AgentStateStore store, ActivityLog log) : this(store, log, ProcessIdentity.Of(Environment.ProcessId)?.Key ?? "")
    {
    }

    // self: the client's own process; look: how a process left behind is looked at. Tests name others.
    internal AcpProcessLedger(AgentStateStore store, ActivityLog log, string client, int? self = null, Func<int, ProcessIdentity?>? look = null)
    {
        _look = look ?? ProcessIdentity.Of;
        _self = self ?? Environment.ProcessId;
        _store = store;
        _log = log;
        _client = client;
    }

    /// <summary>
    /// CB-4053: the agent about to start, and all it starts, carries this client in <see cref="StartedBy"/>. CB-3303: the client is
    /// written down before its first one, for a program may outlive its agent, whose own row is gone then.
    /// </summary>
    internal void Mark(ProcessStartInfo agent)
    {
        if (_client.Length == 0) return; // it can't be told apart from others
        agent.Environment[StartedBy] = _client;
        if (_store.Path is null || !Directory.Exists("/proc") || Interlocked.Exchange(ref _known, 1) != 0) return;
        if (!Try(() => _store.SaveAcpClient(_client))) Volatile.Write(ref _known, 0);
    }

    /// <summary>Writes a process that has just started; null when it can't be told apart from others, or has ended already.</summary>
    internal AcpProcessRow? Add(int pid, AcpProcessOwner? owner)
    {
        if (_store.Path is null || _client.Length == 0 || ProcessIdentity.Of(pid) is not { } id) return null;
        var row = new AcpProcessRow(pid, id.Started, id.Program, owner?.Project ?? "", owner?.Handle ?? "", owner?.RunId, _client);
        return Try(() => _store.SaveAcpProcess(row)) ? row : null;
    }

    /// <summary>
    /// Not Windows: a process becomes another program without a new number (setsid, then a script's <c>env</c>, then node), so what
    /// it is by the time it answers is written again. Windows may not name a program right after its start (CB-3303): then the same.
    /// </summary>
    internal AcpProcessRow? Refresh(AcpProcessRow row)
    {
        if (ProcessIdentity.Of(row.Pid) is not { } id || id.Started != row.Started || id.Program.Length == 0 || id.Program == row.Program) return row;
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
        List<string> known = [];
        if (!Try(() => (rows, known) = (_store.LoadAcpProcesses(), _store.LoadAcpClients()))) return;
        // CB-4053: an agent's shell may have started a client, this one too: that is no part of what is ended.
        var all = rows.Select(r => r.Client).Concat(known).Distinct().ToLookup(c => c == _client || Runs(c));
        int[] clients = [_self, .. all[true].Where(c => c != _client).Select(c => PidOf(c)!.Value)];
        var kept = new Kept();
        await Task.WhenAll(rows.Where(r => all[false].Contains(r.Client)).Select(r => ReapAsync(r, clients, kept))).ConfigureAwait(false);
        foreach (var client in all[false])
        {
            // An agent that is left running keeps its programs, and which of them are its own can't be told.
            if (kept.Agents.ContainsKey(client) || await ReapMarkedAsync(client, clients, kept).ConfigureAwait(false)) Try(() => _store.DeleteAcpClient(client));
        }
    }

    /// <summary>What is left running on purpose: the clients with an agent this one was started from, and the processes already named in the log.</summary>
    private sealed class Kept
    {
        public ConcurrentDictionary<string, bool> Agents { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<int, bool> Said { get; } = new();
    }

    /// <summary>
    /// CB-3303, Linux: ends every process that carries the mark of a client that is gone, whatever process group it is in and
    /// whether or not its agent is still on the list. A client that runs is spared, with what it started, what it was started by
    /// and the rest of the command line it stands in. False when something could not be ended.
    /// </summary>
    private async Task<bool> ReapMarkedAsync(string client, int[] clients, Kept kept)
    {
        var ended = new Dictionary<int, string>();
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var spared = AgentTree.WithGroupsOf(clients);
            var marked = AgentTree.All().Where(p => Carries(p, client)).Order().ToList();
            var trees = marked.Where(p => !spared.Contains(p)).Select(p => (Pid: p, Tree: new AgentTree(p, clients))).Where(t => !t.Tree.Spares(t.Pid)).ToList();
            if (trees.Count == 0)
            {
                SayKept([.. marked.Where(p => !kept.Said.ContainsKey(p))], "that an agent of an earlier client started", null, kept);
                if (ended.Count > 0) _log.Write(LogKinds.Info, null, $"ended what agents of an earlier client had left running: {Listed(ended)}");
                return true;
            }

            foreach (var (pid, _) in trees) ended.TryAdd(pid, Path.GetFileName(ProcessIdentity.Of(pid)?.Program ?? ""));
            if (watch.Elapsed >= ReapLimit)
            {
                _log.Write(LogKinds.Error, null, $"what agents of an earlier client left running could not be ended: {Listed(trees.ToDictionary(t => t.Pid, t => ended[t.Pid]))}");
                return false; // tried again at the next start
            }

            // Looked at again after this: one of them may have started another just before its end.
            await Task.WhenAll(trees.Select(t => t.Tree.GoneAsync(ReapLimit - watch.Elapsed, kill: true))).ConfigureAwait(false);
        }
    }

    private static string Listed(Dictionary<int, string> processes)
    {
        const int most = 20;
        var named = processes.Take(most).Select(p => $"{(p.Value.Length == 0 ? "a program" : p.Value)} (process {p.Key.ToString(CultureInfo.InvariantCulture)})");
        return string.Join(", ", named) + (processes.Count > most ? $" and {(processes.Count - most).ToString(CultureInfo.InvariantCulture)} more" : "");
    }

    private async Task ReapAsync(AcpProcessRow row, int[] clients, Kept kept)
    {
        var agent = row.Handle.Length == 0 ? null : row.Handle;
        var now = await NamedAsync(row).ConfigureAwait(false);
        // CB-3303: an agent may be cut off before what it became was written (it is started as setsid). The client's mark proves it then.
        var marked = now is not null && now.Started == row.Started && Carries(row.Pid, row.Client);
        var name = marked && now!.Program.Length > 0 ? now.Program : row.Program;
        var what = $"{(name.Length == 0 ? "an agent" : Path.GetFileName(name))} (process {row.Pid.ToString(CultureInfo.InvariantCulture)})";
        if (now is null)
        {
            if (!await ReapGroupAsync(row, what, agent, clients, kept).ConfigureAwait(false)) return; // tried again at the next start
        }
        else if (marked || now.Is(row.Pid, row.Started, row.Program))
        {
            var tree = new AgentTree(row.Pid, clients);
            if (tree.Spares(row.Pid))
            {
                _log.Write(LogKinds.Info, agent, $"{what}, which an earlier client left running, is left running: this client was started from it");
                kept.Agents[row.Client] = true;
                Remove(row);
                return;
            }

            if (ProcessIdentity.CountOfThisBoot(row.Started) is { } since) SayKept([.. AgentTree.GroupOf(row.Pid, since).Where(tree.Spares)], $"in the process group of {what}, an agent of an earlier client", agent, kept);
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
            if (now.Program.Length == 0 && row.Program.Length > 0) return; // CB-4246: it may be the agent: looked at again at the next start
        }

        Remove(row);
    }

    /// <summary>
    /// CB-4246: the process as it is now. The system may not name the program of a process at one moment and name it at the next
    /// (Windows, while the program loads its parts), so the same process without a name is looked at again for a short while.
    /// </summary>
    private async Task<ProcessIdentity?> NamedAsync(AcpProcessRow row)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var now = _look(row.Pid);
            if (now is null || now.Started != row.Started || now.Program.Length > 0 || row.Program.Length == 0 || watch.Elapsed >= NameLimit) return now;
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// CB-4053: the agent itself has ended; what it started may still run in its process group. The group's number is not proof: once
    /// a group is empty the system may give its number away. One member that carries the client's mark is, and then it counts for all
    /// of them, since a number belongs to one group at a time. Without it nothing is ended. False when something could not be ended.
    /// </summary>
    private async Task<bool> ReapGroupAsync(AcpProcessRow row, string what, string? agent, int[] clients, Kept kept)
    {
        if (ProcessIdentity.CountOfThisBoot(row.Started) is not { } since || AgentTree.GroupOf(row.Pid, since) is not { Count: > 0 } left) return true;
        var tree = new AgentTree(row.Pid, since, clients);
        var spared = left.Where(tree.Spares).ToList();
        SayKept(spared, $"in the process group of {what}, an agent of an earlier client", agent, kept);
        if (spared.Count == left.Count) return true;
        var who = Named([.. left.Except(spared)]);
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

    private void SayKept(List<int> spared, string where, string? agent, Kept kept)
    {
        if (spared.Count == 0) return;
        foreach (var pid in spared) kept.Said[pid] = true;
        _log.Write(LogKinds.Info, agent, $"left running: {Named(spared)} {where}, because a client was started from there");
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
