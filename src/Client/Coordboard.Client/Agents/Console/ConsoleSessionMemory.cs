using System.Text.Json;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>
/// What the client remembers of an agent's console across a restart: its id, the last event number used, the ACP session.
/// CB-2525: also whether a turn is open (<paramref name="TurnOpen"/>) and the end events the board has not accepted yet
/// (<paramref name="Unsent"/>), so the board always hears that a turn ended. CB-1974: <paramref name="Closed"/> is why the client
/// closed the console by itself.
/// </summary>
public sealed record RememberedConsole(Guid ConsoleSessionId, long LastSequence, string? AcpSessionId, DateTimeOffset SavedAt = default,
    bool TurnOpen = false, IReadOnlyList<ConsoleEventUpload>? Unsent = null, string? Closed = null);

/// <summary>
/// Keeps each agent's console session (<see cref="RememberedConsole"/>) in <c>console-sessions.json</c> beside client.json, so
/// a client that restarts (an update, a redeploy, a crash) continues the same console and the agent's conversation on the
/// next prompt instead of starting both again. Without a config file (tests) it only remembers in memory. A busy file is tried
/// again for a short time; a file that stays unreadable is read again on the next call, and a change that cannot be written yet
/// is written by a later call (CB-2796). A corrupt file is treated as empty: the console then starts fresh, as it did before.
/// </summary>
public sealed class ConsoleSessionMemory
{
    public const string FileName = "console-sessions.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string? _path;
    private readonly object _gate = new();
    private Dictionary<string, RememberedConsole>? _entries;
    private bool _dirty;
    private bool _unreadable;

    /// <summary>
    /// A busy file is tried this many times, <see cref="Pause"/> ms apart. One call (read or write, under the lock) waits at most
    /// about 0.3 s for it, and a write only after a read that worked.
    /// </summary>
    private const int Attempts = 15;
    private const int Pause = 20;

    public ConsoleSessionMemory(string? path) => _path = path;

    /// <summary>The memory beside <paramref name="config"/>'s file (memory only when the config has no file).</summary>
    public static ConsoleSessionMemory For(Config.ConfigStore config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new ConsoleSessionMemory(config.Path is { } p ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(p)!, FileOf(config.EnrolmentKey)) : null);
    }

    /// <summary>
    /// CB-2525: each project the client serves has a file of its own. They all share client.json, and with one file for all
    /// of them each project's memory would overwrite the others'.
    /// </summary>
    internal static string FileOf(string? enrolmentKey)
    {
        if (enrolmentKey is null) return FileName;
        var safe = string.Concat(enrolmentKey.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
        return $"console-sessions.{safe}.json";
    }

    /// <summary>A console remembered longer ago than this is ignored: its conversation is too old to continue silently.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>The console remembered for <paramref name="handle"/>, or null when none is, or it is older than <see cref="MaxAge"/>.</summary>
    public RememberedConsole? Get(string handle, DateTimeOffset now)
    {
        lock (_gate)
        {
            return Synced().GetValueOrDefault(handle) is { } r && now - r.SavedAt <= MaxAge ? r : null;
        }
    }

    public void Save(string handle, RememberedConsole console)
    {
        lock (_gate)
        {
            var entries = Load();
            if (entries.TryGetValue(handle, out var known) && known.ConsoleSessionId == console.ConsoleSessionId)
            {
                // The open turn and the unsent end events have methods of their own; numbers already used are never given back.
                console = console with { TurnOpen = known.TurnOpen, Unsent = known.Unsent, LastSequence = Math.Max(known.LastSequence, console.LastSequence) };
            }

            if (known is not null && known with { SavedAt = default } == console with { SavedAt = default }
                && console.SavedAt - known.SavedAt < TimeSpan.FromMinutes(5)) return;
            entries[handle] = console;
            Write(entries);
        }
    }

    /// <summary>Forgets <paramref name="handle"/>'s console, only if it is still <paramref name="consoleSessionId"/> (a newer one stays).</summary>
    public void Forget(string handle, Guid consoleSessionId)
    {
        lock (_gate)
        {
            var entries = Load();
            if (entries.TryGetValue(handle, out var known) && known.ConsoleSessionId == consoleSessionId && entries.Remove(handle)) Write(entries);
        }
    }

    /// <summary>CB-2525: a turn starts in this console: remembered at once, so a client that dies in it can report it lost.</summary>
    public void TurnStarted(string handle, RememberedConsole console)
    {
        lock (_gate)
        {
            var entries = Load();
            var known = entries.GetValueOrDefault(handle);
            if (known?.ConsoleSessionId != console.ConsoleSessionId) known = null;
            entries[handle] = console with
            {
                TurnOpen = true,
                Unsent = known?.Unsent,
                LastSequence = Math.Max(known?.LastSequence ?? 0, console.LastSequence),
            };
            Write(entries);
        }
    }

    /// <summary>CB-2525: keeps an end event until <see cref="Delivered"/>. A console that is not remembered (any more) keeps nothing.</summary>
    public void EndQueued(string handle, Guid consoleSessionId, ConsoleEventUpload end) =>
        Change(handle, consoleSessionId, known => known with
        {
            TurnOpen = false,
            Unsent = [.. known.Unsent ?? [], end],
            LastSequence = Math.Max(known.LastSequence, end.Sequence),
        });

    /// <summary>
    /// CB-2525: the board accepted <paramref name="events"/> (or refused them for good). An accepted <c>session.closed</c>
    /// also ends the turn that was open.
    /// </summary>
    public void Delivered(string handle, Guid consoleSessionId, IReadOnlyCollection<ConsoleEventUpload> events) =>
        Change(handle, consoleSessionId, known =>
        {
            var numbers = events.Select(e => e.Sequence).ToHashSet();
            var left = known.Unsent?.Where(e => !numbers.Contains(e.Sequence)).ToList();
            var sameCount = (left?.Count ?? 0) == (known.Unsent?.Count ?? 0);
            return known with
            {
                Unsent = sameCount ? known.Unsent : left is { Count: > 0 } ? left : null,
                TurnOpen = known.TurnOpen && !events.Any(e => e.Kind == "session.closed"),
            };
        });

    /// <summary>
    /// CB-2525: the turn that was open when the client went away can't be followed any more: <paramref name="lost"/> becomes an
    /// unsent end event, once. It is numbered <paramref name="gap"/> past the last number remembered, so it never takes the
    /// number of an event that was sent but not remembered.
    /// </summary>
    public void LoseOpenTurn(string handle, Guid consoleSessionId, long gap, JsonElement lost) =>
        Change(handle, consoleSessionId, known => !known.TurnOpen ? known : known with
        {
            TurnOpen = false,
            LastSequence = known.LastSequence + gap,
            Unsent = [.. known.Unsent ?? [], new ConsoleEventUpload(known.LastSequence + gap, "session.lost", lost)],
        });

    /// <summary>CB-2525: the consoles with an open turn or an unsent end event, however long ago they were saved.</summary>
    public IReadOnlyList<(string Handle, Guid ConsoleSessionId)> Unfinished()
    {
        lock (_gate)
        {
            return [.. Synced().Where(kv => kv.Value.TurnOpen || kv.Value.Unsent is { Count: > 0 }).Select(kv => (kv.Key, kv.Value.ConsoleSessionId))];
        }
    }

    /// <summary>CB-2525: the end events of this console the board has not accepted yet, oldest first.</summary>
    public IReadOnlyList<ConsoleEventUpload> UnsentOf(string handle, Guid consoleSessionId)
    {
        lock (_gate)
        {
            return Synced().GetValueOrDefault(handle) is { } known && known.ConsoleSessionId == consoleSessionId ? known.Unsent ?? [] : [];
        }
    }

    private void Change(string handle, Guid consoleSessionId, Func<RememberedConsole, RememberedConsole> change)
    {
        lock (_gate)
        {
            var entries = Load();
            if (!entries.TryGetValue(handle, out var known) || known.ConsoleSessionId != consoleSessionId) return;
            var next = change(known);
            if (next == known) return;
            entries[handle] = next;
            Write(entries);
        }
    }

    /// <summary>
    /// The memory, read from the file when it has not been read yet, or again after a read that failed. A file that is busy
    /// (another program reads or scans it) is tried again for a moment. A file that still cannot be read is not taken for an
    /// empty memory for good: the next call reads it again, and nothing is written over it until it can be read. What Save and
    /// TurnStarted changed meanwhile is kept and merged into what the file then holds (<see cref="Merge"/>). EndQueued,
    /// Delivered and LoseOpenTurn change nothing for a console that is not known yet, and Forget cannot remove an entry
    /// that is only in the file; a client always starts a turn before it ends one, so that does not arise.
    /// </summary>
    private Dictionary<string, RememberedConsole> Load()
    {
        if (_entries is not null && !_unreadable) return _entries;

        var pending = _entries;
        var entries = new Dictionary<string, RememberedConsole>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (_path is not null && File.Exists(_path))
            {
                var read = JsonSerializer.Deserialize<Dictionary<string, RememberedConsole>>(ReadFile(_path), Json);
                if (read is not null)
                {
                    foreach (var (handle, console) in read) entries[handle] = console;
                }
            }

            _unreadable = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _unreadable = true;
        }
        catch (JsonException)
        {
            // A corrupt file is an empty memory: the next console simply starts fresh.
            _unreadable = false;
        }

        if (_unreadable)
        {
            // Only changes made while the file was unreadable: they are written once it can be read again.
            _entries = pending ?? entries;
            return _entries;
        }

        if (pending is not null)
        {
            foreach (var (handle, mine) in pending)
            {
                entries[handle] = entries.TryGetValue(handle, out var stored) ? Merge(stored, mine) : mine;
            }

            _dirty = true;
        }

        _entries = entries;
        return _entries;
    }

    /// <summary>
    /// The memory as <see cref="Load"/> gives it, with a change still waiting for the file written first. Read-only calls use
    /// this, so a change that could not be written is written by the next read as well, not only by the next write.
    /// </summary>
    private Dictionary<string, RememberedConsole> Synced()
    {
        var entries = Load();
        if (_dirty) TryFlush(entries);
        return entries;
    }

    /// <summary>
    /// A console that changed while the file was unreadable, and the same console as the file holds it: the unsent ends of both
    /// (by sequence number), the later number, and the open turn as the changed console has it. Another console's entry is
    /// simply the changed one.
    /// </summary>
    private static RememberedConsole Merge(RememberedConsole stored, RememberedConsole mine)
    {
        if (stored.ConsoleSessionId != mine.ConsoleSessionId) return mine;
        var unsent = (stored.Unsent ?? Array.Empty<ConsoleEventUpload>()).Concat(mine.Unsent ?? Array.Empty<ConsoleEventUpload>())
            .GroupBy(e => e.Sequence).Select(g => g.First()).OrderBy(e => e.Sequence).ToList();
        return mine with
        {
            Unsent = unsent.Count > 0 ? unsent : null,
            LastSequence = Math.Max(stored.LastSequence, mine.LastSequence),
        };
    }

    private static string ReadFile(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < Attempts)
            {
                System.Threading.Thread.Sleep(Pause);
            }
        }
    }

    private void Write(Dictionary<string, RememberedConsole> entries)
    {
        _dirty = true;
        TryFlush(entries);
    }

    /// <summary>
    /// Puts <paramref name="entries"/> on disk: the file is replaced, and when another program holds it for a moment the replace
    /// is tried again, for a bounded time (under the lock). Best effort: after the last try it stays dirty, and the next call
    /// writes it. No exception goes to the caller.
    /// </summary>
    private void TryFlush(Dictionary<string, RememberedConsole> entries)
    {
        if (_path is null)
        {
            _dirty = false;
            return;
        }

        if (_unreadable) return;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(entries, Json));
                File.Move(temp, _path, overwrite: true);
                _dirty = false;
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= Attempts) return;
                System.Threading.Thread.Sleep(Pause);
            }
        }
    }
}
