using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-727: applies the run settings the board keeps for an agent (app, model, folder, run recipe) on this device, so
/// nobody edits client.json or kilo.json by hand when a model or folder changes:
/// <list type="bullet">
/// <item>the folder and the app go into the agent's client.json entry (a folder that does not exist here is refused and
/// logged; the agent keeps its old one);</item>
/// <item>a Kilo agent's model goes into its folder's kilo.json (the model a new conversation starts on) and, for a live
/// Kilo session, onto its next prompt (<see cref="KiloSessionPusher.RequestModel"/>), so the next turn runs it; the
/// folder's kilo.json also gets the board MCP server when it has none (CB-1583), so a Kilo session started there has the
/// board tools;</item>
/// <item>a client-started run takes the board's model from the agent list on its next start (its adapter's model
/// arguments); the run recipe is kept on the agent for the fallback launcher (CB-721).</item>
/// </list>
/// A change to the folder or app reaches a running session at its next start: nothing is restarted here.
/// </summary>
public sealed class RunSettingsApplier(ConfigStore config, ActivityLog log, string? clientExe = null, string? configPath = null)
{
    private readonly string _clientExe = clientExe ?? Environment.ProcessPath ?? "coordboard-client";
    private readonly string? _configPath = configPath ?? config.FilePath;

    /// <summary>True when the board has a run-settings version this device has not applied yet.</summary>
    public static bool Pending(AgentInfo info, int appliedHere) =>
        info.SettingsVersion > Math.Max(info.AppliedSettingsVersion, appliedHere);

    /// <summary>Applies <paramref name="info"/>'s run settings for its agent. Returns what changed here, for the log.</summary>
    public IReadOnlyList<string> Apply(AgentInfo info, KiloSessionPusher? pusher)
    {
        ArgumentNullException.ThrowIfNull(info);
        var changed = new List<string>();
        var handle = info.Handle;
        var local = config.Current.Agents.GetValueOrDefault(handle);

        if (!string.IsNullOrWhiteSpace(info.WorkDir) && !SamePath(info.WorkDir, local?.WorkDir))
        {
            if (!Directory.Exists(info.WorkDir))
            {
                log.Write(LogKinds.Error, handle, $"the board's folder {info.WorkDir} does not exist on this device: the agent keeps {local?.WorkDir ?? "its folder"}");
            }
            else if (!InsideWorkRoot(config.Current, info.WorkDir))
            {
                // CB-1463: the board never points an agent outside this machine's work roots (another user's profile).
                log.Write(LogKinds.Error, handle, $"the board's folder {info.WorkDir} is outside this device's agent work roots ({string.Join(", ", WorkRoots(config.Current))}; agentWorkRoots in client.json): the agent keeps {local?.WorkDir ?? "its folder"}");
            }
            else
            {
                config.Update(c => Entry(c, handle).SetWorkDir(info.WorkDir));
                changed.Add($"folder {info.WorkDir}");
            }
        }

        // The app: an attached-only agent keeps its marker (it is never started by the client either way).
        if (!string.IsNullOrWhiteSpace(info.App) && local?.App != AgentLocalConfig.AttachedSessionApp
            && DefaultAdapters.NormalizeApp(info.App) is var app && !string.Equals(app, local?.App is null ? null : DefaultAdapters.NormalizeApp(local.App), StringComparison.Ordinal))
        {
            config.Update(c => Entry(c, handle).App = app);
            changed.Add($"app {app}");
        }

        local = config.Current.Agents.GetValueOrDefault(handle);
        var isKilo = local?.KiloSessionPort is not null
            || DefaultAdapters.NormalizeApp(local?.App ?? info.App ?? "") == "kilo-code";
        var model = SplitModel(info.Model);
        if (isKilo)
        {
            if (local?.WorkDir is { Length: > 0 } dir && Directory.Exists(dir))
            {
                var kiloJson = Path.Combine(dir, "kilo.json");
                try
                {
                    if (model is not null && WriteKiloModel(kiloJson, info.Model!))
                    {
                        changed.Add($"kilo.json model {info.Model}");
                    }

                    // CB-1583: the board server and its tool permission must be there even when only the model was set.
                    if (AgentLink.EnsureKiloBoardServer(kiloJson, _clientExe, FolderOwner.Address(handle, config.Current), _configPath))
                    {
                        changed.Add("kilo.json board server coordboard");
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    log.Write(LogKinds.Error, handle, $"could not update kilo.json: {e.Message}");
                }
            }

            if (model is not null && local?.KiloSessionPort is not null && pusher is not null)
            {
                pusher.RequestModel(handle, model.Value.Provider, model.Value.Model);
                changed.Add($"next prompt runs {info.Model}");
            }
        }

        log.Write(LogKinds.Info, handle, changed.Count == 0
            ? $"run settings v{info.SettingsVersion} from the board: nothing to change on this device"
            : $"run settings v{info.SettingsVersion} from the board applied: {string.Join(", ", changed)}");
        return changed;
    }

    /// <summary>
    /// CB-1463: the folders the board may put an agent's work folder under: <c>agentWorkRoots</c>, else the parent folders
    /// of this machine's agents' own work folders. Empty when neither exists (nothing is accepted then).
    /// </summary>
    internal static IReadOnlyList<string> WorkRoots(ClientConfig c)
    {
        var configured = c.AgentWorkRoots.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        if (configured.Count > 0)
        {
            return configured;
        }

        return c.Agents.Values
            .Select(a => a.WorkDir)
            .Where(d => !string.IsNullOrWhiteSpace(d) && Path.IsPathFullyQualified(d))
            .Select(d => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(d!))))
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>True when <paramref name="folder"/> is one of the work roots or inside one (after resolving '..').</summary>
    internal static bool InsideWorkRoot(ClientConfig c, string folder)
    {
        if (!Path.IsPathFullyQualified(folder))
        {
            return false;
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        foreach (var root in WorkRoots(c))
        {
            if (!Path.IsPathFullyQualified(root))
            {
                continue;
            }

            var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (string.Equals(full, r, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(r + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Sets <c>model</c> in a kilo.json, keeping every other setting. Returns false when it already named it.</summary>
    internal static bool WriteKiloModel(string path, string model)
    {
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var root = string.IsNullOrWhiteSpace(existing)
            ? []
            : JsonNode.Parse(existing, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
              ?? throw new InvalidOperationException("kilo.json is not a JSON object");
        if (root["model"] is JsonValue v && v.TryGetValue<string>(out var current) && current == model)
        {
            return false;
        }

        root["model"] = model;
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return true;
    }

    /// <summary>A Kilo model name is "provider/model"; anything else cannot be named on a prompt.</summary>
    internal static (string Provider, string Model)? SplitModel(string? value)
    {
        var v = value?.Trim();
        var slash = v?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        return v is not null && slash > 0 && slash < v.Length - 1 ? (v[..slash], v[(slash + 1)..]) : null;
    }

    private static AgentLocalConfig Entry(ClientConfig c, string handle)
    {
        if (!c.Agents.TryGetValue(handle, out var entry))
        {
            entry = new AgentLocalConfig();
            c.Agents[handle] = entry;
        }

        return entry;
    }

    private static bool SamePath(string a, string? b) =>
        b is not null && string.Equals(Path.TrimEndingDirectorySeparator(a.Trim()), Path.TrimEndingDirectorySeparator(b.Trim()),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
