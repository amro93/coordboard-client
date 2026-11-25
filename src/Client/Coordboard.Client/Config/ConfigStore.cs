using System.Text.Json;
using System.Text.Json.Serialization;

namespace Coordboard.Client.Config;

/// <summary>
/// Loads and saves <c>client.json</c> in the per-user application data folder (never a project folder).
/// Holds the live copy; readers take <see cref="Current"/>, writers go through <see cref="Update"/>.
/// </summary>
public sealed class ConfigStore
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock _gate = new();
    private readonly string? _path;
    private ClientConfig _current;

    public ConfigStore(string? path, ClientConfig? initial = null)
    {
        _path = path;
        _current = initial ?? Load(path);
    }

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
        ClientConfig next;
        lock (_gate)
        {
            next = _current.Clone();
            change(next);
            _current = next;
            Save(next);
        }

        Changed?.Invoke(next);
        return next;
    }

    private static ClientConfig Load(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return new ClientConfig();
        }

        var text = File.ReadAllText(path);
        return JsonSerializer.Deserialize<ClientConfig>(text, Json) ?? new ClientConfig();
    }

    private void Save(ClientConfig config)
    {
        if (_path is null)
        {
            return;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, Json));
        File.Move(tmp, _path, overwrite: true);
    }
}
