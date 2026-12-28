using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Claude;
using Coordboard.Client.Config;

namespace Coordboard.Client.Setup;

/// <summary>CB-2919: one Claude Code agent the client starts itself, and what its rules mean for it now.</summary>
/// <param name="Handle">The agent, as the client's settings name it.</param>
/// <param name="Folder">Its work folder.</param>
/// <param name="CanWork">Its rules let it change files and commit.</param>
/// <param name="Why">Why not; null when it can.</param>
/// <param name="WaitsForYes">Nobody has said yes to this client's list for its project.</param>
/// <param name="Wider">What lets it change files outside its work folder (<see cref="ClaudeWorkCheck.WiderThanFolder"/>).</param>
public sealed record AgentRules(string Handle, string Folder, bool CanWork, string? Why, bool WaitsForYes, string? Wider);

/// <summary>
/// CB-2919: who works, who waits for the yes and who can't work, read from the folders. <c>status</c>, the local page, the
/// update's result and the board's report all take it from here, so they name the same agents.
/// </summary>
public static class RulesOverview
{
    private const int NamesShown = 8;

    /// <summary>Every such agent, of this project and of the other projects this client serves.</summary>
    public static IReadOnlyList<AgentRules> Read(ClientConfig config, string? claudeHome = null, Func<string, bool>? bypass = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return
        [
            .. Projects(config).SelectMany(c => c.Agents.Where(a => !a.Value.IsAttachedOnly).Select(a => Of(c, a.Key, a.Value, claudeHome, bypass?.Invoke(a.Key) ?? false)))
                .OfType<AgentRules>().OrderBy(a => a.Handle, StringComparer.Ordinal),
        ];
    }

    /// <summary>The config as each project sees it: the first one, then the others.</summary>
    public static IEnumerable<ClientConfig> Projects(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new[] { config }.Concat(config.Projects.Select(p => ConfigStore.Compose(config, p.Key)).OfType<ClientConfig>());
    }

    /// <summary>One agent; null when it is no Claude Code agent or has no folder here.</summary>
    public static AgentRules? Of(ClientConfig config, string handle, AgentLocalConfig agent, string? claudeHome = null, bool bypass = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.App is null || DefaultAdapters.NormalizeApp(agent.App) != "claude-code" || string.IsNullOrWhiteSpace(agent.WorkDir) || !Directory.Exists(agent.WorkDir)) return null;
        // CB-3615: as the client starts it: with checks unless the board said bypass, whatever a settings file says.
        var args = ClaudeStartArgs.RunArgs(DefaultAdapters.Resolve(config, agent.App).FreshArgs, bypass);
        var (allowed, why) = HeadlessPermissions.Assess(agent.WorkDir, args, claudeHome);
        var approved = WorkRules.IfApproved(config) is not null;
        return new(handle, agent.WorkDir, allowed, allowed ? null : WithYes(config, why), !approved,
            ClaudeWorkCheck.WiderThanFolder(agent.WorkDir, claudeHome ?? HeadlessPermissions.DefaultClaudeHome, args, acpMode: null, approved));
    }

    /// <summary>The reason an agent can't work, with what to type as long as nobody has said yes to the list.</summary>
    public static string? WithYes(ClientConfig config, string? why)
    {
        if (why is null || WorkRules.IfApproved(config) is not null) return why;
        const int room = ClaudeWorkCheck.MaxReason - 160;
        return why == HeadlessPermissions.NoRulesReason ? WorkRules.WaitsReason : $"{(why.Length <= room ? why : why[..room] + "…")}; it {WorkRules.WaitsReason}";
    }

    /// <summary>Who goes on, who waits and who can't work, in one line; null when no such agent is here.</summary>
    public static string? Summary(IReadOnlyList<AgentRules> agents)
    {
        ArgumentNullException.ThrowIfNull(agents);
        if (agents.Count == 0) return null;
        List<AgentRules> work = [.. agents.Where(a => a.CanWork)], waiting = [.. work.Where(a => a.WaitsForYes)], stopped = [.. agents.Where(a => !a.CanWork)];
        var parts = new List<string> { $"{work.Count} of {agents.Count} Claude agent(s) go on working" };
        if (waiting.Count > 0) parts.Add($"{waiting.Count} of them with old rules, waiting for your yes ({Names(waiting)})");
        if (stopped.Count > 0) parts.Add($"{stopped.Count} can't work ({Names(stopped)})");
        if (agents.Any(a => a.WaitsForYes)) parts.Add($"to say yes, run {WorkRules.ApproveCommand} in a terminal on this computer");
        return string.Join("; ", parts);
    }

    private static string Names(List<AgentRules> agents) =>
        string.Join(", ", agents.Take(NamesShown).Select(a => a.Handle)) + (agents.Count > NamesShown ? $" and {agents.Count - NamesShown} more" : "");
}
