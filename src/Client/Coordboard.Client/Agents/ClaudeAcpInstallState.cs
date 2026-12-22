using System.Text.Json;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-2286: the machine's state of the automatic Claude ACP adapter install, shared by every project this client serves: one
/// install at a time, and after a failure the time of the next try. It is kept in the client's data folder, so restarting
/// the client does not retry early; a client with another pinned version starts over.
/// </summary>
public sealed class ClaudeAcpInstallState
{
    public const string FileName = "claude-acp-install.json";

    /// <summary>The wait after the first, second, third and every later failure in a row.</summary>
    public static readonly IReadOnlyList<TimeSpan> Backoff =
        [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24)];

    private readonly Lock _lock = new();
    private readonly string _pin;
    private readonly TimeProvider _clock;
    private Failure? _failure;

    /// <param name="folder">The client's data folder; null (an in-memory config) turns automatic installs off.</param>
    /// <param name="clock">The clock the waits are measured with.</param>
    public ClaudeAcpInstallState(string? folder, TimeProvider clock)
    {
        Folder = folder;
        _clock = clock;
        _pin = $"{CliInstallCatalog.TryGet(Acp.AcpRegistry.ClaudeAdapter)?.Version}/{PrivateNodeRuntime.Version}";
        _failure = Read();
    }

    /// <summary>A failed automatic install: how many in a row, the last cause and when the next try is due.</summary>
    public sealed record Failure(string Pin, int Count, string Reason, DateTimeOffset NextAttemptAt);

    public static ClaudeAcpInstallState For(ConfigStore config, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new(config.Path is { } path ? Path.GetDirectoryName(Path.GetFullPath(path)) : null, clock);
    }

    public string? Folder { get; }

    /// <summary>Held while an install runs: a second project (or loop) skips instead of installing beside it.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public Failure? LastFailure
    {
        get
        {
            lock (_lock) return _failure;
        }
    }

    public bool IsDue => LastFailure is not { } f || _clock.GetUtcNow() >= f.NextAttemptAt;

    public void Failed(string reason)
    {
        lock (_lock)
        {
            var count = (_failure?.Count ?? 0) + 1;
            _failure = new Failure(_pin, count, reason, _clock.GetUtcNow() + Backoff[Math.Min(count, Backoff.Count) - 1]);
            Write();
        }
    }

    public void Succeeded()
    {
        lock (_lock)
        {
            _failure = null;
            Write();
        }
    }

    private string? FilePath => Folder is null ? null : Path.Combine(Folder, FileName);

    private Failure? Read()
    {
        try
        {
            if (FilePath is not { } file || !File.Exists(file)) return null;
            var saved = JsonSerializer.Deserialize<Failure>(File.ReadAllText(file), ConfigStore.Json);
            return saved?.Pin == _pin ? saved : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void Write()
    {
        try
        {
            if (FilePath is not { } file) return;
            if (_failure is null) File.Delete(file);
            else File.WriteAllText(file, JsonSerializer.Serialize(_failure, ConfigStore.Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The wait still holds in memory until the client restarts.
        }
    }
}
