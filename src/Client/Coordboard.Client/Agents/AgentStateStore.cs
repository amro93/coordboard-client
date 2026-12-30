using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Microsoft.Data.Sqlite;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-414: one metric of one agent ("*" = the whole client) in one minute (unix minutes): how many events, their sum,
/// smallest and largest value (a latency in ms, a duration in s, a token count, a gauge reading).
/// </summary>
public sealed record MetricPoint(string Series, string Agent, long Minute, long Count, double Sum, double Min, double Max)
{
    public double Average => Count == 0 ? 0 : Sum / Count;
}

/// <summary>What the client keeps of one agent across restarts (SOP 25 "Restarts and updates").</summary>
public sealed class SavedAgent
{
    public Guid? SessionId { get; set; }
    public string? CliSessionId { get; set; }

    /// <summary>CB-1145: the folder the conversation was made in.</summary>
    public string? CliSessionDir { get; set; }
    public DateTimeOffset? SessionStartedAt { get; set; }
    public string? SessionCard { get; set; }
    public long? LastContextTokens { get; set; }

    /// <summary>CB-2624: the session's cost so far, so the first run after a restart does not get all of it.</summary>
    public SessionCostMark? SessionCost { get; set; }
    public bool ForceFresh { get; set; }
    public bool SessionNeverBegan { get; set; }
    public string? NewConversationBecause { get; set; }
    public bool InterruptedUnseen { get; set; }

    /// <summary>CB-2973: a claim without an answer, and what a claim gave that no run has yet.</summary>
    public DateTimeOffset? ClaimUnansweredSince { get; set; }
    public List<long> ClaimedMessages { get; set; } = [];
    public string? ClaimedCard { get; set; }
    public bool LastStartFailed { get; set; }

    public int StartFailures { get; set; }
    public string? LastProgressNote { get; set; }
    public string? LastRunFingerprint { get; set; }
    public int SameUnreadRepeats { get; set; }
    public bool StuckReported { get; set; }
    public string? StuckReason { get; set; }
    public int BackoffLevel { get; set; }
    public DateTimeOffset? BackoffUntil { get; set; }
    public bool LocalPaused { get; set; }
    public DateTimeOffset? LimitUntil { get; set; }
    public DateTimeOffset? LastWakeAt { get; set; }

    /// <summary>The run going when the state was saved; at load it was cut off by the restart.</summary>
    public Guid? RunId { get; set; }

    public bool ResumeInterrupted { get; set; }
    public string? InterruptedCard { get; set; }
    public List<long> InterruptedMessages { get; set; } = [];

    /// <summary>CB-3801: runs in a row whose program ended by itself with an error.</summary>
    public int DiedRuns { get; set; }

    /// <summary>CB-2351: what ran in the background when the state was saved, and what the last stop ended.</summary>
    public List<string> Background { get; set; } = [];
    public LostBackground? LostBackground { get; set; }
    public List<DateTimeOffset> RunStarts { get; set; } = [];

    /// <summary>Kept in their own tables, not in the agent row.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<RunRecord> Runs { get; set; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public List<QueueItem> Queue { get; set; } = [];
}

/// <summary>
/// A hand-started run kept across a client restart (SOP 25 "Hand-started runs"): the wrapper's process and the
/// SHA-256 hash of its local token, never the token.
/// </summary>
public sealed record AttachedRunRow(Guid RunId, string Project, string Handle, Guid SessionId, string TokenHash, int? OwnerPid, DateTimeOffset StartedAt);

/// <summary>
/// CB-722: a hand-attached <c>coordboard-client run</c> remembered across a client restart or crash (no token or secret).
/// </summary>
public sealed record RememberedRunRow(string Project, string Handle, string FileName, IReadOnlyList<string> Args, string WorkDir, DateTimeOffset SavedAt);

public sealed class SavedAgents
{
    public Dictionary<string, SavedAgent> Agents { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// CB-416: one action the local console ran, with its result. Kept per project and agent in the client's state db.
/// CB-420: <c>Handle</c> is the target (an agent, a project key, or <c>device</c>) and <c>Who</c> the person
/// (<c>&lt;user&gt; (console)</c> or <c>(cli)</c>; null in rows written before CB-420).
/// </summary>
public sealed record ActionRecord(long Id, string Project, string Handle, DateTimeOffset At, string Action, string Result, bool Ok, string? Who = null);

/// <summary>
/// The client's local database: one SQLite file next to <c>client.json</c> (<c>coordboard.db</c>), with the agents'
/// state, their recent runs and queue rows per project. Every save is one transaction in WAL mode, so a restart, a
/// crash, a killed process or an update continues the same sessions. No file when the config has no path (tests use
/// an in-memory store).
/// </summary>
public sealed class AgentStateStore : IDisposable
{
    public const int KeepRuns = 50;
    public const int KeepQueue = 100;
    public const string FileName = "coordboard.db";

    private readonly string? _path;
    private readonly Lock _gate = new();
    private SqliteConnection? _db;
    private bool _disposed;
    private readonly Dictionary<string, long> _memoryLastSeq = new(StringComparer.Ordinal);

    private readonly int _keepActions;

    /// <param name="path">The database file; null keeps nothing (tests).</param>
    /// <param name="keepActions">CB-420: the console actions kept per project (tests use a small number).</param>
    public AgentStateStore(string? path, int keepActions = KeepActions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keepActions, 1);
        _path = path;
        _keepActions = keepActions;
    }

    public static AgentStateStore For(ConfigStore config) =>
        new(config.Path is { } p ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(p)!, FileName) : null);

    public static AgentStateStore InMemory() => new(null);

    public string? Path => _path;

    /// <summary>The saved agents of one project (each project's agents are kept apart: handles repeat across projects).</summary>
    public SavedAgents Load(string? project)
    {
        var state = new SavedAgents();
        if (_path is null || string.IsNullOrEmpty(project))
        {
            return state;
        }

        var t = (Db: _path, Project: project);

        lock (_gate)
        {
            if (_disposed)
            {
                return state;
            }

            var db = Db(t.Db);
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT handle, state FROM agents WHERE project = $p";
                cmd.Parameters.AddWithValue("$p", t.Project);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (TryRead<SavedAgent>(r.GetString(1)) is { } a)
                    {
                        state.Agents[r.GetString(0)] = a;
                    }
                }
            }

            foreach (var (handle, a) in state.Agents)
            {
                a.Runs = ReadRows<RunRecord>(db, "SELECT data FROM runs WHERE project = $p AND handle = $h ORDER BY started_at, run_id", t.Project, handle);
                a.Queue = ReadRows<QueueItem>(db, "SELECT data FROM queue WHERE project = $p AND handle = $h ORDER BY seq", t.Project, handle);
            }
        }

        return state;
    }

    public void Save(string? project, SavedAgents state)
    {
        if (_path is null || string.IsNullOrEmpty(project))
        {
            return;
        }

        var t = (Db: _path, Project: project);
        lock (_gate)
        {
            if (_disposed)
            {
                return; // the client is gone; a late save must not reopen the file
            }

            var db = Db(t.Db);
            using var tx = db.BeginTransaction();
            foreach (var (handle, a) in state.Agents)
            {
                Exec(db, tx, """
                    INSERT INTO agents(project, handle, state, updated_at) VALUES ($p, $h, $s, $u)
                    ON CONFLICT(project, handle) DO UPDATE SET state = excluded.state, updated_at = excluded.updated_at
                    """, ("$p", t.Project), ("$h", handle), ("$s", JsonSerializer.Serialize(a, ConfigStore.Json)), ("$u", DateTimeOffset.UtcNow.ToString("O")));

                foreach (var run in a.Runs.TakeLast(KeepRuns))
                {
                    Exec(db, tx, """
                        INSERT INTO runs(run_id, project, handle, started_at, data) VALUES ($id, $p, $h, $at, $d)
                        ON CONFLICT(run_id) DO UPDATE SET data = excluded.data
                        """, ("$id", run.RunId.ToString()), ("$p", t.Project), ("$h", handle), ("$at", run.StartedAt.UtcDateTime.ToString("O")),
                        ("$d", JsonSerializer.Serialize(run, ConfigStore.Json)));
                }

                Exec(db, tx, """
                    DELETE FROM runs WHERE project = $p AND handle = $h AND run_id NOT IN
                      (SELECT run_id FROM runs WHERE project = $p AND handle = $h ORDER BY started_at DESC, run_id DESC LIMIT $n)
                    """, ("$p", t.Project), ("$h", handle), ("$n", KeepRuns));

                Exec(db, tx, "DELETE FROM queue WHERE project = $p AND handle = $h", ("$p", t.Project), ("$h", handle));
                var seq = 0;
                foreach (var q in a.Queue.TakeLast(KeepQueue))
                {
                    Exec(db, tx, "INSERT INTO queue(project, handle, seq, data) VALUES ($p, $h, $s, $d)",
                        ("$p", t.Project), ("$h", handle), ("$s", seq++), ("$d", JsonSerializer.Serialize(q, ConfigStore.Json)));
                }
            }

            tx.Commit();
        }
    }

    /// <summary>Keeps a hand-started run so its token survives a restart.</summary>
    public void SaveAttached(AttachedRunRow row)
    {
        WithDb(db => Exec(db, null, """
            INSERT INTO attached_runs(run_id, project, handle, session_id, token_hash, owner_pid, started_at) VALUES ($id, $p, $h, $s, $t, $o, $at)
            ON CONFLICT(run_id) DO UPDATE SET token_hash = excluded.token_hash, owner_pid = excluded.owner_pid
            """, ("$id", row.RunId.ToString()), ("$p", row.Project), ("$h", row.Handle), ("$s", row.SessionId.ToString()),
            ("$t", row.TokenHash), ("$o", row.OwnerPid is { } pid ? pid : DBNull.Value), ("$at", row.StartedAt.UtcDateTime.ToString("O"))));
    }

    /// <summary>CB-1971: keeps an agent process this client started, or what it has become.</summary>
    public void SaveAcpProcess(Acp.AcpProcessRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        WithDb(db => Exec(db, null, """
            INSERT INTO acp_processes(pid, start_time, exe, project, handle, run_id, client_instance) VALUES ($pid, $st, $e, $p, $h, $r, $c)
            ON CONFLICT(pid, start_time) DO UPDATE SET exe = excluded.exe
            """, ("$pid", row.Pid), ("$st", row.Started), ("$e", row.Program), ("$p", row.Project), ("$h", row.Handle),
            ("$r", row.RunId is { } run ? run.ToString() : DBNull.Value), ("$c", row.Client)));
    }

    /// <summary>CB-1971: the agent processes of every project whose end was not written.</summary>
    public List<Acp.AcpProcessRow> LoadAcpProcesses()
    {
        var rows = new List<Acp.AcpProcessRow>();
        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT pid, start_time, exe, project, handle, run_id, client_instance FROM acp_processes";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                rows.Add(new Acp.AcpProcessRow(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    !r.IsDBNull(5) && Guid.TryParse(r.GetString(5), out var run) ? run : null, r.GetString(6)));
            }
        });
        return rows;
    }

    /// <summary>CB-3303: a client that started agents; it stays known until a later one has ended what they left.</summary>
    public void SaveAcpClient(string client) =>
        WithDb(db => Exec(db, null, "INSERT INTO acp_clients(client_instance) VALUES ($c) ON CONFLICT DO NOTHING", ("$c", client)));

    public List<string> LoadAcpClients()
    {
        var clients = new List<string>();
        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT client_instance FROM acp_clients";
            using var r = cmd.ExecuteReader();
            while (r.Read()) clients.Add(r.GetString(0));
        });
        return clients;
    }

    public void DeleteAcpClient(string client) =>
        WithDb(db => Exec(db, null, "DELETE FROM acp_clients WHERE client_instance = $c", ("$c", client)));

    public void DeleteAcpProcess(int pid, string started) =>
        WithDb(db => Exec(db, null, "DELETE FROM acp_processes WHERE pid = $pid AND start_time = $st", ("$pid", pid), ("$st", started)));

    /// <summary>The hand-started runs saved for a project.</summary>
    public List<AttachedRunRow> LoadAttached(string? project)
    {
        var rows = new List<AttachedRunRow>();
        if (string.IsNullOrEmpty(project))
        {
            return rows;
        }

        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT run_id, handle, session_id, token_hash, owner_pid, started_at FROM attached_runs WHERE project = $p";
            cmd.Parameters.AddWithValue("$p", project);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (Guid.TryParse(r.GetString(0), out var runId) && Guid.TryParse(r.GetString(2), out var session)
                    && DateTimeOffset.TryParse(r.GetString(5), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                {
                    rows.Add(new AttachedRunRow(runId, project, r.GetString(1), session, r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4), at));
                }
            }
        });
        return rows;
    }

    /// <summary>Forgets saved hand-started runs: one run, every run of one agent in a project, or (both null) all of them.</summary>
    public void DeleteAttached(Guid? runId = null, string? project = null, string? handle = null)
    {
        WithDb(db =>
        {
            if (runId is { } id)
            {
                Exec(db, null, "DELETE FROM attached_runs WHERE run_id = $id", ("$id", id.ToString()));
            }
            else if (project is not null && handle is not null)
            {
                Exec(db, null, "DELETE FROM attached_runs WHERE project = $p AND handle = $h", ("$p", project), ("$h", handle));
            }
            else
            {
                Exec(db, null, "DELETE FROM attached_runs");
            }
        });
    }

    /// <summary>CB-3350: who called the old HTTP address, per agent.</summary>
    public Dictionary<string, HttpAddressUse> LoadHttpAddressUses(string? project)
    {
        var uses = new Dictionary<string, HttpAddressUse>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(project)) return uses;
        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT handle, first_seen, last_seen, calls FROM http_address WHERE project = $p";
            cmd.Parameters.AddWithValue("$p", project);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (Time(r.GetString(1)) is { } first && Time(r.GetString(2)) is { } last) uses[r.GetString(0)] = new HttpAddressUse(first, last, r.GetInt64(3));
            }
        });
        return uses;

        static DateTimeOffset? Time(string text) =>
            DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
    }

    public void SaveHttpAddressUses(string project, IReadOnlyDictionary<string, HttpAddressUse> uses)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentNullException.ThrowIfNull(uses);
        WithDb(db =>
        {
            foreach (var (handle, use) in uses)
            {
                Exec(db, null, """
                    INSERT INTO http_address(project, handle, first_seen, last_seen, calls) VALUES ($p, $h, $f, $l, $c)
                    ON CONFLICT(project, handle) DO UPDATE SET last_seen = excluded.last_seen, calls = excluded.calls
                    """, ("$p", project), ("$h", handle), ("$f", use.FirstSeen.UtcDateTime.ToString("O")), ("$l", use.LastSeen.UtcDateTime.ToString("O")), ("$c", use.Calls));
            }
        });
    }

    /// <summary>CB-722: remembers a hand-attached run so it can be restarted after a client restart or crash.</summary>
    public void SaveRememberedRun(RememberedRunRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var argsJson = JsonSerializer.Serialize(row.Args, ConfigStore.Json);
        WithDb(db => Exec(db, null, """
            INSERT INTO remembered_runs(project, handle, file_name, args, work_dir, saved_at)
            VALUES ($p, $h, $fn, $args, $wd, $at)
            ON CONFLICT(project, handle) DO UPDATE SET
                file_name = excluded.file_name,
                args = excluded.args,
                work_dir = excluded.work_dir,
                saved_at = excluded.saved_at
            """,
            ("$p", row.Project),
            ("$h", row.Handle),
            ("$fn", row.FileName),
            ("$args", argsJson),
            ("$wd", row.WorkDir),
            ("$at", row.SavedAt.UtcDateTime.ToString("O"))));
    }

    /// <summary>CB-722: all remembered hand-attached runs for a project.</summary>
    public List<RememberedRunRow> LoadRememberedRuns(string? project)
    {
        var rows = new List<RememberedRunRow>();
        if (string.IsNullOrEmpty(project))
        {
            return rows;
        }

        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT handle, file_name, args, work_dir, saved_at FROM remembered_runs WHERE project = $p";
            cmd.Parameters.AddWithValue("$p", project);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (DateTimeOffset.TryParse(r.GetString(4), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                {
                    var args = TryRead<List<string>>(r.GetString(2)) ?? [];
                    rows.Add(new RememberedRunRow(project, r.GetString(0), r.GetString(1), args, r.GetString(3), at));
                }
            }
        });
        return rows;
    }

    /// <summary>CB-722: forgets a remembered hand-attached run (or all for a project when handle is null).</summary>
    public void DeleteRememberedRun(string? project, string? handle = null)
    {
        if (string.IsNullOrEmpty(project))
        {
            return;
        }

        WithDb(db =>
        {
            if (handle is not null)
            {
                Exec(db, null, "DELETE FROM remembered_runs WHERE project = $p AND handle = $h", ("$p", project), ("$h", handle));
            }
            else
            {
                Exec(db, null, "DELETE FROM remembered_runs WHERE project = $p", ("$p", project));
            }
        });
    }

    /// <summary>CB-370: keeps the app conversation an agent was last seen working in (one per agent and project).</summary>
    public void SaveConversation(string project, string handle, AppConversation conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        WithDb(db => Exec(db, null, """
            INSERT INTO app_conversations(project, handle, app, conversation, work_dir, seen_at) VALUES ($p, $h, $a, $c, $w, $at)
            ON CONFLICT(project, handle) DO UPDATE SET app = excluded.app, conversation = excluded.conversation,
                work_dir = excluded.work_dir, seen_at = excluded.seen_at
            """, ("$p", project), ("$h", handle), ("$a", conversation.App), ("$c", conversation.Id), ("$w", conversation.WorkDir),
            ("$at", conversation.SeenAt.UtcDateTime.ToString("O"))));
    }

    /// <summary>
    /// CB-352: the last push sequence this client applied for a project (0 when it has none). Kept in the state database so
    /// a restart or a dropped stream resumes exactly where it stopped instead of loading everything again.
    /// </summary>
    public long LastSeq(string? project)
    {
        if (string.IsNullOrEmpty(project))
        {
            return 0;
        }

        if (_path is null)
        {
            lock (_gate)
            {
                return _memoryLastSeq.TryGetValue(project, out var seq) ? seq : 0;
            }
        }

        long value = 0;
        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT last_seq FROM push_state WHERE project = $p";
            cmd.Parameters.AddWithValue("$p", project);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                value = r.GetInt64(0);
            }
        });
        return value;
    }

    /// <summary>CB-352: keeps the last push sequence applied for a project (never moves backwards).</summary>
    public void SaveLastSeq(string? project, long seq)
    {
        if (string.IsNullOrEmpty(project) || seq < 0)
        {
            return;
        }

        if (_path is null)
        {
            lock (_gate)
            {
                if (seq > (_memoryLastSeq.TryGetValue(project, out var old) ? old : 0)) _memoryLastSeq[project] = seq;
            }

            return;
        }

        WithDb(db => Exec(db, null, """
            INSERT INTO push_state(project, last_seq, updated_at) VALUES ($p, $s, $u)
            ON CONFLICT(project) DO UPDATE SET last_seq = MAX(push_state.last_seq, excluded.last_seq), updated_at = excluded.updated_at
            """, ("$p", project), ("$s", seq), ("$u", DateTimeOffset.UtcNow.ToString("O"))));
    }

    /// <summary>CB-370: the app conversation an agent was last seen working in, or null.</summary>
    public AppConversation? LoadConversation(string project, string handle)
    {
        AppConversation? found = null;
        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT app, conversation, work_dir, seen_at FROM app_conversations WHERE project = $p AND handle = $h";
            cmd.Parameters.AddWithValue("$p", project);
            cmd.Parameters.AddWithValue("$h", handle);
            using var r = cmd.ExecuteReader();
            if (r.Read() && DateTimeOffset.TryParse(r.GetString(3), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
            {
                found = new AppConversation(r.GetString(0), r.GetString(1), r.GetString(2), at);
            }
        });
        return found;
    }

    // CB-414: a metric's (project, series, agent) is stored once (metric_keys), so a minute row is a few numbers.
    private readonly Dictionary<(string Project, string Series, string Agent), long> _metricKeys = [];
    private readonly Dictionary<string, long> _purgedBefore = new(StringComparer.Ordinal);

    /// <summary>
    /// CB-414: adds one second's aggregates to their minute rows (count and sum add up, min and max widen) and answers the
    /// minute rows as they are now, for the live stream. Minutes before <paramref name="keepFrom"/> are deleted, at most once
    /// a minute (the 24 h ring buffer). Without a file (tests, the migrator) nothing is kept and the given points are answered.
    /// </summary>
    public IReadOnlyList<MetricPoint> AddMetrics(string project, IReadOnlyList<MetricPoint> points, long keepFrom)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (_path is null)
        {
            return points;
        }

        var merged = new List<MetricPoint>(points.Count);
        var newKeys = new Dictionary<(string Project, string Series, string Agent), long>();
        WithDb(db =>
        {
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO metrics(key, minute, count, sum, min, max) VALUES($k, $m, $c, $sum, $min, $max)
                ON CONFLICT(key, minute) DO UPDATE SET count = count + excluded.count, sum = sum + excluded.sum,
                    min = MIN(min, excluded.min), max = MAX(max, excluded.max)
                RETURNING count, sum, min, max
                """;
            var k = cmd.Parameters.Add("$k", SqliteType.Integer);
            var m = cmd.Parameters.Add("$m", SqliteType.Integer);
            var c = cmd.Parameters.Add("$c", SqliteType.Integer);
            var sum = cmd.Parameters.Add("$sum", SqliteType.Real);
            var min = cmd.Parameters.Add("$min", SqliteType.Real);
            var max = cmd.Parameters.Add("$max", SqliteType.Real);
            foreach (var p in points)
            {
                k.Value = MetricKey(db, tx, project, p.Series, p.Agent, newKeys);
                m.Value = p.Minute;
                c.Value = p.Count;
                sum.Value = p.Sum;
                min.Value = p.Min;
                max.Value = p.Max;
                using var r = cmd.ExecuteReader();
                merged.Add(r.Read() ? p with { Count = r.GetInt64(0), Sum = r.GetDouble(1), Min = r.GetDouble(2), Max = r.GetDouble(3) } : p);
            }

            if (!_purgedBefore.TryGetValue(project, out var done) || done < keepFrom)
            {
                Exec(db, tx, "DELETE FROM metrics WHERE minute < $f AND key IN (SELECT id FROM metric_keys WHERE project = $p)", ("$f", keepFrom), ("$p", project));
                _purgedBefore[project] = keepFrom;
            }

            tx.Commit();
            // Cached only once committed: a rolled-back key id would point at no metric_keys row (review r1).
            foreach (var (key, id) in newKeys) _metricKeys[key] = id;
        });
        return merged;
    }

    /// <summary>CB-414: the minute rows of a project from <paramref name="from"/> to <paramref name="to"/> (unix minutes), optionally of some series.</summary>
    public List<MetricPoint> ReadMetrics(string project, long from, long to, IReadOnlyCollection<string>? series = null)
    {
        var rows = new List<MetricPoint>();
        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT k.series, k.agent, m.minute, m.count, m.sum, m.min, m.max FROM metrics m JOIN metric_keys k ON k.id = m.key
                WHERE k.project = $p AND m.minute >= $f AND m.minute <= $t ORDER BY m.minute, k.series, k.agent
                """;
            cmd.Parameters.AddWithValue("$p", project);
            cmd.Parameters.AddWithValue("$f", from);
            cmd.Parameters.AddWithValue("$t", to);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var s = r.GetString(0);
                if (series is { Count: > 0 } && !series.Contains(s)) continue;
                rows.Add(new MetricPoint(s, r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetDouble(4), r.GetDouble(5), r.GetDouble(6)));
            }
        });
        return rows;
    }

    // Under the gate (WithDb): the id of a (project, series, agent), created on first use.
    private long MetricKey(SqliteConnection db, SqliteTransaction tx, string project, string series, string agent,
        Dictionary<(string Project, string Series, string Agent), long> newKeys)
    {
        if (_metricKeys.TryGetValue((project, series, agent), out var id) || newKeys.TryGetValue((project, series, agent), out id)) return id;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO metric_keys(project, series, agent) VALUES($p, $s, $a) ON CONFLICT(project, series, agent) DO NOTHING;
            SELECT id FROM metric_keys WHERE project = $p AND series = $s AND agent = $a;
            """;
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$s", series);
        cmd.Parameters.AddWithValue("$a", agent);
        id = (long)cmd.ExecuteScalar()!;
        newKeys[(project, series, agent)] = id;
        return id;
    }

    /// <summary>CB-342: forgets everything saved for one project (its enrolment was removed from this client).</summary>
    public void DeleteProject(string project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        lock (_gate) _memoryLastSeq.Remove(project);
        WithDb(db =>
        {
            foreach (var table in new[] { "agents", "runs", "queue", "attached_runs", "app_conversations", "actions", "push_state", "http_address" })
            {
                Exec(db, null, $"DELETE FROM {table} WHERE project = $p", ("$p", project));
            }

            Exec(db, null, "DELETE FROM metrics WHERE key IN (SELECT id FROM metric_keys WHERE project = $p)", ("$p", project));
            Exec(db, null, "DELETE FROM metric_keys WHERE project = $p", ("$p", project));
            foreach (var key in _metricKeys.Keys.Where(k => k.Project == project).ToList()) _metricKeys.Remove(key);
            _purgedBefore.Remove(project);
        });
    }

    /// <summary>CB-416: records one console action and its result (the local audit trail; no token or secret in it).</summary>
    public void AddAction(string? project, string handle, DateTimeOffset at, string action, string result, bool ok, string? who = null)
    {
        if (string.IsNullOrEmpty(project) || string.IsNullOrEmpty(handle)) return;
        if (_path is null)
        {
            lock (_gate)
            {
                _memoryActions.Add(new ActionRecord(++_memoryActionId, project, handle, at, action, result, ok, who));
                if (_memoryActions.Count(a => a.Project == project) > _keepActions)
                {
                    _memoryActions.Remove(_memoryActions.First(a => a.Project == project));
                }
            }

            return;
        }

        // CB-420: the newest _keepActions of a project are kept. By position, not by id: ids are one sequence over every
        // project, so another project's rows sit between this project's (review r1).
        WithDb(db =>
        {
            using var tx = db.BeginTransaction();
            Exec(db, tx, "INSERT INTO actions(project, handle, at, action, result, ok, who) VALUES ($p, $h, $at, $a, $r, $ok, $w)",
                ("$p", project), ("$h", handle), ("$at", at.UtcDateTime.ToString("O")), ("$a", action), ("$r", result), ("$ok", ok ? 1 : 0),
                ("$w", (object?)who ?? DBNull.Value));
            Exec(db, tx, "DELETE FROM actions WHERE project = $p AND id NOT IN (SELECT id FROM actions WHERE project = $p ORDER BY id DESC LIMIT $keep)",
                ("$p", project), ("$keep", _keepActions));
            tx.Commit();
        });
    }

    /// <summary>CB-420: the console actions kept per project (the oldest go first).</summary>
    public const int KeepActions = 5000;

    /// <summary>CB-416: an agent's recent console actions, oldest first (the drawer and the Audit page).</summary>
    public IReadOnlyList<ActionRecord> Actions(string? project, string? handle = null, int max = 100)
    {
        if (string.IsNullOrEmpty(project)) return [];
        if (_path is null)
        {
            lock (_gate)
            {
                return _memoryActions
                    .Where(a => a.Project == project && (handle is null || a.Handle == handle))
                    .OrderByDescending(a => a.Id).Take(max).Reverse().ToList();
            }
        }

        var rows = new List<ActionRecord>();
        WithDb(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = handle is null
                ? "SELECT id, project, handle, at, action, result, ok, who FROM actions WHERE project = $p ORDER BY id DESC LIMIT $n"
                : "SELECT id, project, handle, at, action, result, ok, who FROM actions WHERE project = $p AND handle = $h ORDER BY id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$p", project);
            if (handle is not null) cmd.Parameters.AddWithValue("$h", handle);
            cmd.Parameters.AddWithValue("$n", max);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (DateTimeOffset.TryParse(r.GetString(3), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                {
                    rows.Add(new ActionRecord(r.GetInt64(0), r.GetString(1), r.GetString(2), at, r.GetString(4), r.GetString(5), r.GetInt32(6) != 0,
                        r.IsDBNull(7) ? null : r.GetString(7)));
                }
            }
        });
        rows.Reverse();
        return rows;
    }

    private readonly List<ActionRecord> _memoryActions = [];
    private long _memoryActionId;

    private void WithDb(Action<SqliteConnection> work)
    {
        if (_path is null)
        {
            return;
        }

        var path = _path;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            work(Db(path));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _db?.Dispose();
            _db = null;
        }
    }

    private SqliteConnection Db(string path)
    {
        if (_db is not null)
        {
            return _db;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Exec(_db, null, """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = FULL;
            CREATE TABLE IF NOT EXISTS agents(project TEXT NOT NULL, handle TEXT NOT NULL, state TEXT NOT NULL, updated_at TEXT NOT NULL,
                PRIMARY KEY(project, handle));
            CREATE TABLE IF NOT EXISTS runs(run_id TEXT PRIMARY KEY, project TEXT NOT NULL, handle TEXT NOT NULL, started_at TEXT NOT NULL, data TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS runs_agent ON runs(project, handle, started_at);
            CREATE TABLE IF NOT EXISTS queue(project TEXT NOT NULL, handle TEXT NOT NULL, seq INTEGER NOT NULL, data TEXT NOT NULL,
                PRIMARY KEY(project, handle, seq));
            CREATE TABLE IF NOT EXISTS attached_runs(run_id TEXT PRIMARY KEY, project TEXT NOT NULL, handle TEXT NOT NULL, session_id TEXT NOT NULL,
                token_hash TEXT NOT NULL, owner_pid INTEGER NULL, started_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS app_conversations(project TEXT NOT NULL, handle TEXT NOT NULL, app TEXT NOT NULL, conversation TEXT NOT NULL,
                work_dir TEXT NOT NULL, seen_at TEXT NOT NULL, PRIMARY KEY(project, handle));
            CREATE TABLE IF NOT EXISTS metric_keys(id INTEGER PRIMARY KEY, project TEXT NOT NULL, series TEXT NOT NULL, agent TEXT NOT NULL,
                UNIQUE(project, series, agent));
            CREATE TABLE IF NOT EXISTS metrics(key INTEGER NOT NULL, minute INTEGER NOT NULL,
                count INTEGER NOT NULL, sum REAL NOT NULL, min REAL NOT NULL, max REAL NOT NULL,
                PRIMARY KEY(key, minute)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS actions(id INTEGER PRIMARY KEY AUTOINCREMENT, project TEXT NOT NULL, handle TEXT NOT NULL,
                at TEXT NOT NULL, action TEXT NOT NULL, result TEXT NOT NULL, ok INTEGER NOT NULL, who TEXT NULL);
            CREATE INDEX IF NOT EXISTS actions_agent ON actions(project, handle, id);
            CREATE INDEX IF NOT EXISTS actions_project ON actions(project, id);
            CREATE TABLE IF NOT EXISTS push_state(project TEXT PRIMARY KEY, last_seq INTEGER NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS http_address(project TEXT NOT NULL, handle TEXT NOT NULL, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL,
                calls INTEGER NOT NULL, PRIMARY KEY(project, handle));
            CREATE TABLE IF NOT EXISTS remembered_runs(project TEXT NOT NULL, handle TEXT NOT NULL, file_name TEXT NOT NULL,
                args TEXT NOT NULL, work_dir TEXT NOT NULL, saved_at TEXT NOT NULL, PRIMARY KEY(project, handle));
            CREATE TABLE IF NOT EXISTS acp_clients(client_instance TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS acp_processes(pid INTEGER NOT NULL, start_time TEXT NOT NULL, exe TEXT NOT NULL, project TEXT NOT NULL,
                handle TEXT NOT NULL, run_id TEXT NULL, client_instance TEXT NOT NULL, PRIMARY KEY(pid, start_time));
            """);
        // CB-420: a database made before the who column gets it (SQLite has no ADD COLUMN IF NOT EXISTS).
        using (var cols = _db.CreateCommand())
        {
            cols.CommandText = "SELECT COUNT(*) FROM pragma_table_info('actions') WHERE name = 'who'";
            if ((long)cols.ExecuteScalar()! == 0)
            {
                Exec(_db, null, "ALTER TABLE actions ADD COLUMN who TEXT NULL");
            }
        }
        return _db;
    }

    private static void Exec(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] args)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        cmd.ExecuteNonQuery();
    }

    private static List<T> ReadRows<T>(SqliteConnection db, string sql, string project, string handle)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$p", project);
        cmd.Parameters.AddWithValue("$h", handle);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read())
        {
            if (TryRead<T>(r.GetString(0)) is { } item)
            {
                list.Add(item);
            }
        }

        return list;
    }

    private static T? TryRead<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, ConfigStore.Json);
        }
        catch (JsonException)
        {
            return default; // a damaged row is skipped, never fatal
        }
    }
}
