using System.Text.Json;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>CB-3067: the commands a card's run started with (their fingerprint), kept with the claim's fence.</summary>
/// <param name="Fence">The fence of the claim the run belongs to.</param>
/// <param name="Fingerprint">The name of the command list the run started with.</param>
/// <param name="Order">When it was written, counted up: the oldest starts make room first.</param>
public sealed record CommandStart(long Fence, string Fingerprint, long Order = 0);

/// <summary>CB-3067: a card (or the merge step, <see cref="CardCommandLedger.MergeKey"/>) that waits for the owner's yes, with the commands it asked for.</summary>
public sealed record CommandsWaiting(string Project, string Card, IReadOnlyList<CardCommand> Commands, DateTimeOffset At);

/// <summary>
/// CB-3067: what this client remembers about the commands of the cards it drives, in a file beside client.json so it outlives
/// a restart: the commands each run started with, and what was refused here (for the local page and the terminal command).
/// It holds no yes: the allowed list is in client.json, and only the terminal command writes it.
/// </summary>
public sealed class CardCommandLedger
{
    public const string FileName = "card-commands.json";
    public const string MergeKey = "(merge)";
    private const int KeepWaiting = 50;
    private const int KeepStarts = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string? _path;
    private readonly Lock _gate = new();
    private State _state;

    private sealed class State
    {
        public Dictionary<string, CommandStart> Starts { get; set; } = new(StringComparer.Ordinal);
        /// <summary>The order number of the newest start. A dictionary keeps no order of its own once an entry was removed.</summary>
        public long LastOrder { get; set; }
        public List<CommandsWaiting> Waiting { get; set; } = [];
    }

    /// <summary>A card (or the merge step) was refused with commands it was not refused with before.</summary>
    public event Action<CommandsWaiting>? NewlyRefused;

    public CardCommandLedger(string? path = null)
    {
        _path = path;
        _state = Read(path);
    }

    public static CardCommandLedger For(ConfigStore config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Path is not { } p) return new(null);
        // Each project this client serves has its own client part, and so its own file: they never write over each other.
        var name = config.EnrolmentKey is { } key
            ? $"card-commands-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant()}.json"
            : FileName;
        return new(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(p)!, name));
    }

    private static string Key(string project, string card) => $"{project.ToUpperInvariant()}/{card.ToUpperInvariant()}";

    /// <summary>The commands the card's run under this fence started with; null when this client holds none for it.</summary>
    public string? StartOf(string project, string card, long fence)
    {
        lock (_gate)
        {
            return _state.Starts.TryGetValue(Key(project, card), out var s) && s.Fence == fence ? s.Fingerprint : null;
        }
    }

    /// <summary>Remembers what the run under this fence starts with. A start already held for the same fence stays.</summary>
    public string Start(string project, string card, long fence, string fingerprint)
    {
        lock (_gate)
        {
            var key = Key(project, card);
            if (_state.Starts.TryGetValue(key, out var s) && s.Fence == fence) return s.Fingerprint;
            _state.Starts[key] = new CommandStart(fence, fingerprint, ++_state.LastOrder);
            if (_state.Starts.Count > KeepStarts)
            {
                // The oldest by their order number, never by the dictionary's own order: it puts a new key into the place of
                // a removed one, so the start just written was the one dropped (review of CB-3067).
                var oldest = _state.Starts.Where(kv => kv.Key != key).OrderBy(kv => kv.Value.Order).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Take(_state.Starts.Count - KeepStarts).Select(kv => kv.Key).ToList();
                foreach (var old in oldest) _state.Starts.Remove(old);
            }

            _state.Waiting.RemoveAll(w => Same(w, project, card)); // it runs: it no longer waits
            Save();
            return fingerprint;
        }
    }

    /// <summary>A card (or the merge step) was not run here: it waits for the owner's yes to these commands.</summary>
    public void Refused(string project, string card, IReadOnlyList<CardCommand> commands, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(commands);
        CommandsWaiting waiting;
        lock (_gate)
        {
            if (_state.Waiting.FirstOrDefault(w => Same(w, project, card)) is { } had
                && had.Commands.SequenceEqual(commands)) return; // the merge step asks at every poll
            _state.Waiting.RemoveAll(w => Same(w, project, card));
            waiting = new CommandsWaiting(project, card, [.. commands], at);
            _state.Waiting.Add(waiting);
            if (_state.Waiting.Count > KeepWaiting) _state.Waiting.RemoveRange(0, _state.Waiting.Count - KeepWaiting);
            Save();
        }

        NewlyRefused?.Invoke(waiting);
    }

    /// <summary>Nothing waits for this card (or the merge step) any more.</summary>
    public void Settled(string project, string card)
    {
        lock (_gate)
        {
            if (_state.Waiting.RemoveAll(w => Same(w, project, card)) > 0) Save();
        }
    }

    /// <summary>What waits for a yes in this project, oldest first, with the commands still missing from <paramref name="config"/>'s list.</summary>
    public IReadOnlyList<CommandsWaiting> Waiting(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            return
            [
                .. _state.Waiting.Where(w => string.Equals(w.Project, config.Project, StringComparison.OrdinalIgnoreCase))
                    .Where(w => CardCommands.NotAllowed(config, w.Commands).Count > 0),
            ];
        }
    }

    /// <summary>The commands this client last refused for the card; null when it refused none.</summary>
    public IReadOnlyList<CardCommand>? RefusedFor(string project, string card)
    {
        lock (_gate)
        {
            return _state.Waiting.FirstOrDefault(w => Same(w, project, card))?.Commands;
        }
    }

    private static bool Same(CommandsWaiting w, string project, string card) =>
        string.Equals(w.Project, project, StringComparison.OrdinalIgnoreCase) && string.Equals(w.Card, card, StringComparison.OrdinalIgnoreCase);

    private static State Read(string? path)
    {
        if (path is null || !File.Exists(path)) return new State();
        try
        {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json) ?? new State();
            // A file written before the order was kept, or by hand: no new start gets a number an old one has.
            if (state.Starts.Count > 0) state.LastOrder = Math.Max(state.LastOrder, state.Starts.Values.Max(s => s.Order));
            return state;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            // A file that can't be read holds no start: the allowed list alone decides, which is the check that counts.
            return new State();
        }
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_state, Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept in memory for this run; the check itself never depends on the file.
        }
    }
}
