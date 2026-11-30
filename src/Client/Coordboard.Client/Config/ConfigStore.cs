using System.Text.Json;
using System.Text.Json.Serialization;

namespace Coordboard.Client.Config;

/// <summary>
/// Loads and saves <c>client.json</c> in the per-user application data folder (never a project folder).
/// Holds the live copy; readers take <see cref="Current"/>, writers go through <see cref="Update"/>.
/// A hand edit of the file is picked up while the client runs (SOP 25), and a save never writes an older copy over it.
/// </summary>
public sealed class ConfigStore : IDisposable
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock _gate = new();
    private readonly string? _path;
    private ClientConfig _current;
    private string? _lastText;
    private FileSystemWatcher? _watcher;

    public string? FilePath => _path;

    public bool FileExists => _path is null || File.Exists(_path);

    public static bool IsPackagedAppData(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var norm = path.Replace('/', '\\');
        return norm.Contains(@"\AppData\Local\Packages\", StringComparison.OrdinalIgnoreCase)
            && norm.Contains(@"\LocalCache\", StringComparison.OrdinalIgnoreCase);
    }

    public ConfigStore(string? path, ClientConfig? initial = null)
    {
        _path = path;
        if (initial is not null)
        {
            _current = initial;
        }
        else
        {
            _lastText = ReadText(path);
            _current = Parse(_lastText) ?? (string.IsNullOrWhiteSpace(_lastText)
                ? new ClientConfig()
                : throw new InvalidOperationException($"{path} is not valid JSON: fix or remove it (the client never overwrites it)."));
        }
    }

    /// <summary>Follows hand edits of the file while the client runs.</summary>
    public void Watch()
    {
        if (_path is null || _watcher is not null)
        {
            return;
        }

        var dir = System.IO.Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(dir);
        _watcher = new FileSystemWatcher(dir, System.IO.Path.GetFileName(_path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        _watcher.Changed += (_, _) => Reload();
        _watcher.Created += (_, _) => Reload();
        _watcher.Renamed += (_, _) => Reload();
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>Reads the file again; a changed, valid file becomes the live copy and raises <see cref="Changed"/>.</summary>
    public bool Reload()
    {
        var text = ReadText(_path); // outside the lock: readers of Current never wait on the file
        ClientConfig? next;
        lock (_gate)
        {
            next = SyncFromDisk(text);
        }

        if (next is null)
        {
            return false;
        }

        Changed?.Invoke(next);
        return true;
    }

    public void Dispose() => _watcher?.Dispose();

    public event Action<ClientConfig>? Changed;

    public string? Path => _path;

    public ClientConfig Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public static string DefaultPath()
    {
        var env = Environment.GetEnvironmentVariable("COORDBOARD_CLIENT_CONFIG");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env;
        }

        var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
        return System.IO.Path.Combine(root, "coordboard", "client.json");
    }

    public ClientConfig Update(Action<ClientConfig> change)
    {
        var text = ReadText(_path);
        ClientConfig next;
        lock (_gate)
        {
            SyncFromDisk(text); // a hand edit not seen yet is kept, not overwritten
            next = _current.Clone();
            change(next);
            _current = next;
            Save(next);
        }

        Changed?.Invoke(next);
        return next;
    }

    /// <summary>Under the gate: takes the file when it changed since the last load or save. Null when unchanged or invalid.</summary>
    private ClientConfig? SyncFromDisk(string? text)
    {
        if (_path is null || text is null || text == _lastText)
        {
            return null;
        }

        var parsed = Parse(text);
        if (parsed is null)
        {
            return null; // a half-written or broken edit: keep the live copy until the file is valid
        }

        _lastText = text;
        _current = parsed;
        return parsed;
    }

    private static string? ReadText(string? path)
    {
        if (path is null)
        {
            return null;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50); // the editor is still writing
            }
        }
    }

    private static ClientConfig? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ClientConfig>(text, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Save(ClientConfig config)
    {
        if (_path is null)
        {
            return;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var text = JsonSerializer.Serialize(config, Json);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, _path, overwrite: true);
        _lastText = text;
    }
}
