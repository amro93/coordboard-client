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
/// CB-1971: the agent processes of this computer's clients, so that a client that starts can end what a crashed one left. A
/// process is ended only when its number, its start and its program are all the ones that were written: a number the system
/// has given to something else is never touched, and neither is a process of a client that still runs.
/// A database that can't be read or written never stops the client or an agent: that is said once.
/// </summary>
public sealed class AcpProcessLedger
{
    /// <summary>How long the processes left behind may take to be gone.</summary>
    private static readonly TimeSpan ReapLimit = TimeSpan.FromSeconds(5);

    private readonly AgentStateStore _store;
    private readonly ActivityLog _log;
    private readonly string _client;
    private int _failureSaid;

    public AcpProcessLedger(AgentStateStore store, ActivityLog log) : this(store, log, ProcessIdentity.Of(Environment.ProcessId)?.Key ?? "")
    {
    }

    internal AcpProcessLedger(AgentStateStore store, ActivityLog log, string client)
    {
        _store = store;
        _log = log;
        _client = client;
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
    /// it is by the time it answers is written again.
    /// </summary>
    internal AcpProcessRow? Refresh(AcpProcessRow row)
    {
        if (ProcessIdentity.Of(row.Pid) is not { } id || id.Started != row.Started || id.Program == row.Program) return row;
        var now = row with { Program = id.Program };
        return Try(() => _store.SaveAcpProcess(now)) ? now : row;
    }

    internal void Remove(AcpProcessRow row) => Try(() => _store.DeleteAcpProcess(row.Pid, row.Started));

    /// <summary>Ends what clients that are gone have left, each with a line in the log. Called once, before the first agent starts.</summary>
    public async Task ReapAsync()
    {
        List<AcpProcessRow> rows = [];
        if (!Try(() => rows = _store.LoadAcpProcesses())) return;
        await Task.WhenAll(rows.Where(r => r.Client != _client && !Runs(r.Client)).Select(ReapAsync)).ConfigureAwait(false);
    }

    private async Task ReapAsync(AcpProcessRow row)
    {
        if (ProcessIdentity.Of(row.Pid) is { } id && id.Started == row.Started && row.Program.Length > 0 && id.Program == row.Program)
        {
            var what = $"{Path.GetFileName(row.Program)} (process {row.Pid.ToString(CultureInfo.InvariantCulture)})";
            var agent = row.Handle.Length == 0 ? null : row.Handle;
            if (!await new AgentTree(row.Pid).GoneAsync(ReapLimit, kill: true).ConfigureAwait(false))
            {
                _log.Write(LogKinds.Error, agent, $"{what}, which an earlier client left running, could not be ended");
                return; // tried again at the next start
            }

            _log.Write(LogKinds.Info, agent, $"ended {what}, which an earlier client had left running");
        }

        Remove(row);
    }

    /// <summary>Whether the client that wrote a row still runs.</summary>
    private static bool Runs(string client) =>
        client.IndexOf('@', StringComparison.Ordinal) is > 0 and var at
        && int.TryParse(client.AsSpan(0, at), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
        && ProcessIdentity.Of(pid)?.Key == client;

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
