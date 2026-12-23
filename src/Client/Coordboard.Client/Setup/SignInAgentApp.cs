using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-2364: gives an agent its app. A device sign-in creates the agent as "other", an app the board cannot start; only this
/// computer knows which agent app is installed. The app is the one the person named (<c>connect --app</c>), else the first
/// one found here. With none installed the agent waits (<see cref="AgentLocalConfig.PendingApp"/>) and the client's loop sets
/// it once one is there. Only the agent's home device may tell the board (its device token).
/// </summary>
public sealed class SignInAgentApp(IServerApi api, IDeviceTokenSource tokens, ConfigStore config, IAppLocator locator, ActivityLog log)
{
    /// <summary>The <see cref="AgentLocalConfig.PendingApp"/> value for "whichever app is found first".</summary>
    public const string AnyApp = "any";

    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the board has no real app for the agent: none, or the "other" of a device sign-in.</summary>
    public static bool IsUnset([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] string? app) =>
        string.IsNullOrWhiteSpace(app) || DefaultAdapters.NormalizeApp(app) is "other" or "generic";

    /// <summary>Right after a device sign-in: sets the new agent's app and returns the lines that tell the person.</summary>
    public async Task<IReadOnlyList<string>> ChooseAsync(string handle, string? wanted, CancellationToken ct)
    {
        var named = string.IsNullOrWhiteSpace(wanted) ? null : AgentApps.Find(wanted);
        config.Update(c => Entry(c, handle).PendingApp = named?.Key ?? AnyApp);
        var found = AgentApps.Detect(locator, config.Current).Where(a => a.Found).ToList();
        var key = named?.Key ?? found.FirstOrDefault()?.Key;
        if (key is null)
        {
            return
            [
                "No AI agent app was found on this computer, so the board cannot start this agent yet.",
                $"Install one ({string.Join(", ", AgentApps.Known.Select(a => a.Name))}): while this client runs, it sets the agent's app by itself.",
            ];
        }

        var name = AgentApps.Find(key)!.Name;
        if (!await TrySetAsync(handle, key, ct).ConfigureAwait(false))
        {
            return [$"The board did not take {name} as {handle}'s app yet; this client keeps trying. You can also set it on the agent's page."];
        }

        var others = found.Where(a => a.Key != key).ToList();
        var why = named is null ? "found on this computer" : found.Any(a => a.Key == key) ? "as you chose" : "as you chose; it is not installed here yet";
        List<string> lines = [$"Agent app: {name} ({why})."];
        if (named is null && others.Count > 0)
        {
            lines.Add($"Also found: {string.Join(", ", others.Select(a => a.Name))}. To use another one, run in the agent's folder: " +
                $"coordboard-client link {handle} --app {string.Join("|", others.Select(a => Agents.AgentAppCatalog.Default.LinkArgument(a.Key)))}");
        }

        return lines;
    }

    /// <summary>The client's loop: sets the app of each agent that still waits for one. An app chosen on the board wins.</summary>
    public async Task EnsureAsync(IReadOnlyList<AgentInfo> agents, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agents);
        foreach (var info in agents)
        {
            if (config.Current.Agents.GetValueOrDefault(info.Handle) is not { PendingApp: { Length: > 0 } pending } local) continue;
            if (info.Retired || !IsUnset(info.App) || local.IsAttachedOnly)
            {
                config.Update(c => Entry(c, info.Handle).PendingApp = null);
                continue;
            }

            var key = pending == AnyApp ? AgentApps.Detect(locator, config.Current).FirstOrDefault(a => a.Found)?.Key : pending;
            if (key is not null) await TrySetAsync(info.Handle, key, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> TrySetAsync(string handle, string key, CancellationToken ct)
    {
        try
        {
            var token = await tokens.GetAsync(ct).ConfigureAwait(false);
            await api.SetAgentAppAsync(token, config.Current.Project!, handle, key, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException or InvalidOperationException
            || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Kept waiting: the next loop tries again. Said once, not every 30 seconds.
            bool first;
            lock (_failed) first = _failed.Add(handle);
            if (first) log.Write(LogKinds.Error, handle, $"could not set the app {key} on the board, trying again: {e.Message}");
            return false;
        }

        lock (_failed) _failed.Remove(handle);
        Record(config, handle, key);
        log.Write(LogKinds.Info, handle, $"app {key} set on the board");
        return true;
    }

    /// <summary>The app the board now has, in client.json. An agent that only runs in hand-attached sessions keeps that marker.</summary>
    public static void Record(ConfigStore config, string handle, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Update(c =>
        {
            var entry = Entry(c, handle);
            if (entry.App != AgentLocalConfig.AttachedSessionApp) entry.App = key;
            entry.PendingApp = null;
        });
    }

    private static AgentLocalConfig Entry(ClientConfig c, string handle)
    {
        if (!c.Agents.TryGetValue(handle, out var entry)) c.Agents[handle] = entry = new AgentLocalConfig();
        return entry;
    }
}
