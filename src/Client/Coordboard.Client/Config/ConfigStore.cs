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

    // CB-342: a view of one more project (an entry of Projects) over the machine's store; null for the store itself.
    private readonly ConfigStore? _machine;
    private readonly string? _enrolment;
    private ClientConfig _current;
    private string? _lastText;
    private FileSystemWatcher? _watcher;

    public string? FilePath => _path;

    private int? _listeningOn;

    /// <summary>
    /// CB-3462: set by the running client to the port it bound at its start. The number in client.json may change while it
    /// runs; the client goes on listening where it started.
    /// </summary>
    public int? ListeningOn
    {
        get => _machine is not null ? _machine.ListeningOn : _listeningOn;
        set
        {
            if (_machine is not null)
            {
                _machine.ListeningOn = value;
            }
            else
            {
                _listeningOn = value;
            }
        }
    }

    /// <summary>
    /// CB-3462: where the client is reached: inside the running client the port it bound; in another command the port the
    /// running client left beside client.json (<see cref="Hosting.ListeningPort"/>); with no client running, the saved one.
    /// </summary>
    public int LocalPort => RunningPort ?? Current.Port;

    /// <summary>CB-3632: the port the client that runs with this config listens on; null when none runs.</summary>
    public int? RunningPort =>
        ListeningOn
        ?? ((_machine?._path ?? _path) is { } file ? Hosting.ListeningPort.Read(file) : null);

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

    /// <summary>
    /// CB-342: the config as one more project sees it (<see cref="ClientConfig.Projects"/> entry <paramref name="key"/>):
    /// its server, tenant, project, device and agents, with the machine settings (port, adapters, run slots, limits)
    /// of the top level. Updates go back into that entry (and the machine settings), in the same file.
    /// </summary>
    public ConfigStore ForEnrolment(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (_machine is not null) throw new InvalidOperationException("a project view has no projects of its own");
        return new ConfigStore(this, key);
    }

    private ConfigStore(ConfigStore machine, string key)
    {
        _machine = machine;
        _enrolment = key;
        _path = machine._path;
        _current = Compose(machine.Current, key) ?? throw new InvalidOperationException($"no project {key} in client.json");
        machine.Changed += c =>
        {
            if (Compose(c, key) is { } view)
            {
                lock (_gate)
                {
                    _current = view;
                }

                Changed?.Invoke(view);
            }
        };
    }

    /// <summary>The key of the project this view shows; null for the machine's own store (the first project).</summary>
    public string? EnrolmentKey => _enrolment;

    /// <summary>The machine's own config (the first project), also from the view of a further one.</summary>
    public ClientConfig Machine => (_machine ?? this).Current;

    /// <summary>The view of entry <paramref name="key"/>, or null when client.json no longer has it.</summary>
    public static ClientConfig? Compose(ClientConfig machine, string key)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var e = machine.Projects.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.Ordinal));
        if (e is null) return null;
        var view = machine.Clone();
        view.Server = e.Server;
        view.Tenant = e.Tenant;
        view.Project = e.Project;
        view.DeviceId = e.DeviceId;
        view.DeviceName = e.DeviceName ?? machine.DeviceName;
        view.Fingerprint = e.Fingerprint;
        view.Agents = new Dictionary<string, AgentLocalConfig>(e.Agents, StringComparer.OrdinalIgnoreCase);
        view.WorkRulesFingerprint = e.WorkRulesFingerprint; // CB-2493: a yes counts for its own project only
        view.WorkRulesCommands = [.. e.WorkRulesCommands];
        view.WorkRulesWritten = [.. e.WorkRulesWritten];
        view.CardCommandsAllowed = [.. e.CardCommandsAllowed]; // CB-3067: a yes counts for its own project only
        view.Projects = [];
        view.EnrolmentKey = key;
        return view;
    }

    private static void WriteBack(ClientConfig machine, ClientConfig view, string key)
    {
        var e = machine.Projects.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"project {key} was removed from client.json");
        // The enrolment's own fields; server, tenant and project name the enrolment and never change in a view.
        e.DeviceId = view.DeviceId;
        e.DeviceName = view.DeviceName;
        e.Fingerprint = view.Fingerprint;
        e.Agents = view.Agents;
        e.WorkRulesFingerprint = view.WorkRulesFingerprint;
        e.WorkRulesCommands = view.WorkRulesCommands;
        e.WorkRulesWritten = view.WorkRulesWritten;
        e.CardCommandsAllowed = view.CardCommandsAllowed;
        machine.HeadlessPermissionsApproved = view.HeadlessPermissionsApproved; // CB-2493: taking the yes back holds for the terminal's too
        machine.HeadlessPermissionsListHash = view.HeadlessPermissionsListHash;
        // Machine settings changed through a project view are the machine's.
        machine.Port = view.Port;
        machine.ContextLimitTokens = view.ContextLimitTokens;
        machine.MaxRunMinutes = view.MaxRunMinutes;
        machine.BatchSize = view.BatchSize;
        machine.Adapters = view.Adapters;
        machine.RunSlots = view.RunSlots;
        machine.AgentClis = view.AgentClis; // CB-2286: a CLI installed through another project's client keeps its saved path
        machine.AutoInstallClaudeAcp = view.AutoInstallClaudeAcp;
        machine.HttpAgentAddress = view.HttpAgentAddress; // CB-3350
        machine.Installation = view.Installation; // CB-4139
    }

    /// <summary>Follows hand edits of the file while the client runs.</summary>
    public void Watch()
    {
        if (_machine is not null)
        {
            _machine.Watch();
            return;
        }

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
        if (_machine is not null) return _machine.Reload();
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

    /// <summary>
    /// CB-2966: this store's file as another program must be told it (<c>--config</c>), or null when that program finds it by
    /// itself. A file named by COORDBOARD_CLIENT_CONFIG counts as an own one: a new terminal window may not have that variable.
    /// </summary>
    public string? OwnFilePath
    {
        get
        {
            if (_path is null) return null;
            var full = System.IO.Path.GetFullPath(_path);
            return string.Equals(full, System.IO.Path.GetFullPath(UserPath()), StringComparison.Ordinal) ? null : full;
        }
    }

    public static string DefaultPath()
    {
        var env = Environment.GetEnvironmentVariable("COORDBOARD_CLIENT_CONFIG");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env;
        }

        return UserPath();
    }

    private static string UserPath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
        return System.IO.Path.Combine(root, "coordboard", "client.json");
    }

    public ClientConfig Update(Action<ClientConfig> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (_machine is not null)
        {
            var key = _enrolment!;
            ClientConfig? mine = null;
            _machine.Update(m =>
            {
                var view = Compose(m, key) ?? throw new InvalidOperationException($"project {key} was removed from client.json");
                change(view);
                WriteBack(m, view, key);
                mine = Compose(m, key);
            });
            return mine!; // Changed was raised through the machine's store
        }

        var text = ReadText(_path);
        ClientConfig next;
        lock (_gate)
        {
            SyncFromDisk(text); // a hand edit not seen yet is kept, not overwritten
            next = _current.Clone();
            change(next);
            // CB-2919: the board's yes is for one project. Another project (or board) in its place starts without it. What was
            // written into folders stays known (WorkRulesWritten), so the next yes still takes those commands out.
            if (_current.Project is { } was && (!string.Equals(was, next.Project, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_current.Server?.TrimEnd('/'), next.Server?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
            {
                next.WorkRulesFingerprint = null;
                next.WorkRulesCommands = [];
                next.CardCommandsAllowed = []; // CB-3067: the yes to a project's commands is for that project
            }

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
