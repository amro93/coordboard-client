using System.Text.Json;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>
/// What the client remembers of an agent's console across a restart: its id, the last event number used, the ACP session.
/// CB-2525: also whether a turn is open (<paramref name="TurnOpen"/>) and the end events the board has not accepted yet
/// (<paramref name="Unsent"/>), so the board always hears that a turn ended.
/// </summary>
public sealed record RememberedConsole(Guid ConsoleSessionId, long LastSequence, string? AcpSessionId, DateTimeOffset SavedAt = default,
    bool TurnOpen = false, IReadOnlyList<ConsoleEventUpload>? Unsent = null);

/// <summary>
/// Keeps each agent's console session (<see cref="RememberedConsole"/>) in <c>console-sessions.json</c> beside client.json, so
/// a client that restarts (an update, a redeploy, a crash) continues the same console and the agent's conversation on the
/// next prompt instead of starting both again. Without a config file (tests) it only remembers in memory. A file it cannot
/// read or write is treated as empty: the console then starts fresh, as it did before.
/// </summary>
public sealed class ConsoleSessionMemory
{
    public const string FileName = "console-sessions.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string? _path;
    private readonly object _gate = new();
    private Dictionary<string, RememberedConsole>? _entries;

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
            return Load().GetValueOrDefault(handle) is { } r && now - r.SavedAt <= MaxAge ? r : null;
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
            return [.. Load().Where(kv => kv.Value.TurnOpen || kv.Value.Unsent is { Count: > 0 }).Select(kv => (kv.Key, kv.Value.ConsoleSessionId))];
        }
    }

    /// <summary>CB-2525: the end events of this console the board has not accepted yet, oldest first.</summary>
    public IReadOnlyList<ConsoleEventUpload> UnsentOf(string handle, Guid consoleSessionId)
    {
        lock (_gate)
        {
            return Load().GetValueOrDefault(handle) is { } known && known.ConsoleSessionId == consoleSessionId ? known.Unsent ?? [] : [];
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

    private Dictionary<string, RememberedConsole> Load()
    {
        if (_entries is not null) return _entries;
        _entries = new Dictionary<string, RememberedConsole>(StringComparer.OrdinalIgnoreCase);
        if (_path is null || !File.Exists(_path)) return _entries;
        try
        {
            var read = JsonSerializer.Deserialize<Dictionary<string, RememberedConsole>>(File.ReadAllText(_path), Json);
            if (read is not null)
            {
                foreach (var (handle, console) in read) _entries[handle] = console;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable file is an empty memory: the next console simply starts fresh.
        }

        return _entries;
    }

    private void Write(Dictionary<string, RememberedConsole> entries)
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: losing it only means the next console after a restart starts fresh.
        }
    }
}
