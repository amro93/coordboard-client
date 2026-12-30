using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-3461: for whom a work folder is linked to the board. The app starts <c>coordboard-client mcp &lt;handle&gt;</c> from the
/// folder's own setting, so in a folder taken over from another agent it would join the board as that one: read its inbox and
/// claim cards under its name. Before an agent starts there, the folder is linked again for it when the other agent no longer
/// works on this computer; while that one does, nothing is rewritten and the start is refused.
/// </summary>
public static class FolderOwner
{
    // CB-3636: windows of different agents open side by side, and two of them may take over the same folder.
    private static readonly Lock Linking = new();

    /// <summary>The other agent of this project that <paramref name="folder"/> is linked for; null when it is not, or not linked at all.</summary>
    public static string? Other(string handle, string? app, string folder, string? project, string? configPath = null, IAgentAppCatalog? apps = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var link = WorkFolderCheck.BoardLink(app, folder, project, configPath, apps);
        return link.OtherProject is null && link.Agent is { } agent && !Same(agent, handle) ? agent : null;
    }

    /// <summary>True when Claude Code, started in the folder with the folder's own setting, joins this project's board as the agent.</summary>
    public static bool ClaudeJoinsAs(string handle, string? folder, string? project)
    {
        if (!AgentLink.FolderLinksBoard(folder)) return false;
        var link = WorkFolderCheck.BoardLink("claude-code", folder!, project);
        // The setup page's link names no agent: the run gives it the address and the key.
        return link.OtherProject is null && (link.Agent is null || Same(link.Agent, handle));
    }

    /// <summary>Why the agent can't start in the folder: it is linked for another one that still works here. Changes nothing.</summary>
    public static string? HeldByOther(string handle, string app, string folder, ConfigStore config, Func<string, bool> atHome, IAgentAppCatalog? apps = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(atHome);
        return Other(handle, app, folder, config.Current.Project, config.FilePath, apps) is { } other && atHome(other)
            ? Refusal(handle, other, folder, Address(handle, config.Current), app)
            : null;
    }

    /// <summary>CB-342: an agent of a further project is named PROJECT/handle.</summary>
    public static string Address(string handle, ClientConfig cfg) => cfg.EnrolmentKey is null ? handle : new AgentAddress(cfg.Project, handle).ToString();

    /// <summary>
    /// CB-4040: the folder is linked for this agent of a further project, but without the project, so a session there would join
    /// the first project's board. Not when the link is another client's (its own client.json), nor when the first project has an
    /// agent of the same name in this very folder: then it is that one's.
    /// </summary>
    public static bool LacksProject(string handle, string? app, string folder, ConfigStore config, IAgentAppCatalog? apps = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Current.EnrolmentKey is null || WorkFolderCheck.BareLink(app, folder, apps) is not { } link || !Same(link.Handle, handle))
        {
            return false;
        }

        if (config.FilePath is { } own
                ? !GitCheckout.SamePath(Path.GetFullPath(own), Path.GetFullPath(link.Config ?? ConfigStore.DefaultPath()))
                : link.Config is not null)
        {
            return false;
        }

        return !(config.Machine.Agents.GetValueOrDefault(handle)?.WorkDir is { Length: > 0 } first && GitCheckout.SamePath(first, folder));
    }

    /// <summary>
    /// Makes the folder's link right for the agent before it starts. Null: it is, or the folder has no link that names an
    /// agent. Otherwise why the agent can't start there; nothing was changed then.
    /// </summary>
    /// <param name="handle">The agent that is to start.</param>
    /// <param name="app">Its app.</param>
    /// <param name="folder">The folder it starts in.</param>
    /// <param name="config">The client's config (the project's view for a further project).</param>
    /// <param name="clientExe">This client's program, which the link starts; null: nothing is linked.</param>
    /// <param name="configPath">The <c>--config</c> the link names; null for the default one.</param>
    /// <param name="atHome">Whether an agent still works on this computer.</param>
    /// <param name="log">The client's log.</param>
    /// <param name="apps">The apps the client knows.</param>
    public static string? Settle(string handle, string app, string folder, ConfigStore config, string? clientExe, string? configPath,
        Func<string, bool> atHome, ActivityLog? log, IAgentAppCatalog? apps = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(atHome);
        lock (Linking)
        {
            return SettleCore(handle, app, folder, config, clientExe, configPath, atHome, log, apps);
        }
    }

    private static string? SettleCore(string handle, string app, string folder, ConfigStore config, string? clientExe, string? configPath,
        Func<string, bool> atHome, ActivityLog? log, IAgentAppCatalog? apps)
    {
        var cfg = config.Current;
        var address = Address(handle, cfg);
        if (LacksProject(handle, app, folder, config, apps))
        {
            return clientExe is null ? null
                : Relink($"it was linked without the project, for an agent of {config.Machine.Project}", $"linked again as {address}: without the project it was a link to {config.Machine.Project}");
        }

        if (Other(handle, app, folder, cfg.Project, config.FilePath, apps) is not { } other)
        {
            return null;
        }

        if (atHome(other))
        {
            return Refusal(handle, other, folder, address, app);
        }

        if (clientExe is null)
        {
            return null;
        }

        return Relink($"it is linked for @{other}", $"it was linked for @{other}, who no longer works on this computer");

        string? Relink(string before, string done)
        {
            try
            {
                AgentLink.Link(app, address, folder, clientExe!, configPath,
                    headlessRules: HeadlessPermissions.RulesIfApproved(cfg), replacedRules: WorkRules.WrittenBefore(cfg));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                return $"{AgentFolders.LinkFailed}{folder} to the board for @{handle} failed ({before}): {e.Message}";
            }

            log?.Write(LogKinds.Info, handle, $"linked {folder} to the board for @{handle}: {done}");
            return null;
        }
    }

    /// <summary>Why an agent can't start in a folder linked for another one that still works here, and what to do.</summary>
    public static string Refusal(string handle, string other, string folder, string address, string? app) =>
        $"{folder} is linked to the board for @{other}, who still works on this computer: @{handle} would join the board there as @{other}. " +
        $"Give @{handle} a folder of its own, or, if this folder is @{handle}'s now, link it again: " +
        $"coordboard-client link {address} --app {AgentFolders.LinkApp(app)} --folder \"{folder}\"";

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
