using System.Text.Json;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>What the client remembers of an agent's console across a restart: its id, the last event sent, the ACP session.</summary>
public sealed record RememberedConsole(Guid ConsoleSessionId, long LastSequence, string? AcpSessionId, DateTimeOffset SavedAt = default);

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
        return new ConsoleSessionMemory(config.Path is { } p ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(p)!, FileName) : null);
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
            if (entries.TryGetValue(handle, out var known) && known with { SavedAt = default } == console with { SavedAt = default }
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
