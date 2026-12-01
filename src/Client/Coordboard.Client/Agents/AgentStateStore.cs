using System.Text.Json;
using Coordboard.Client.Config;
using Microsoft.Data.Sqlite;

namespace Coordboard.Client.Agents;

/// <summary>What the client keeps of one agent across restarts (SOP 25 "Restarts and updates").</summary>
public sealed class SavedAgent
{
    public Guid? SessionId { get; set; }
    public DateTimeOffset? SessionStartedAt { get; set; }
    public string? SessionCard { get; set; }
    public long? LastContextTokens { get; set; }
    public bool ForceFresh { get; set; }
    public bool LastStartFailed { get; set; }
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

public sealed class SavedAgents
{
    public Dictionary<string, SavedAgent> Agents { get; set; } = new(StringComparer.Ordinal);
}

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

    /// <param name="path">The database file; null keeps nothing (tests).</param>
    public AgentStateStore(string? path) => _path = path;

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

    /// <summary>CB-342: forgets everything saved for one project (its enrolment was removed from this client).</summary>
    public void DeleteProject(string project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        WithDb(db =>
        {
            foreach (var table in new[] { "agents", "runs", "queue", "attached_runs" })
            {
                Exec(db, null, $"DELETE FROM {table} WHERE project = $p", ("$p", project));
            }
        });
    }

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
            """);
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
