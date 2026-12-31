namespace Coordboard.Client.Config;

/// <summary>
/// CB-4427: which agent <c>mcp</c> and <c>wait</c> serve when their command line names none, so that one setting (a plugin's)
/// fits every computer, also one that is not signed in yet. It is read from client.json, where a sign-in and <c>link</c>
/// write the agent: that needs neither a running client nor its key.
/// </summary>
internal static class OnlyAgent
{
    /// <summary>How often a command that found no agent looks again.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(2);

    /// <param name="config">client.json as it is now.</param>
    /// <param name="command">The command, for the advice.</param>
    /// <param name="project">Only agents of this project; null: of every project this client serves.</param>
    /// <returns>The one agent; or why there is none to take, and whether a person has to choose between several.</returns>
    public static (AgentAddress? Agent, string Why, bool Several) In(ClientConfig config, string command, string? project = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        List<AgentAddress> agents =
        [
            .. Wanted(config.Project) ? config.Agents.Keys.Select(h => new AgentAddress(null, h)) : [],
            .. config.Projects.Where(p => Wanted(p.Project)).SelectMany(p => p.Agents.Keys.Select(h => new AgentAddress(p.Project, h))),
        ];
        return agents switch
        {
            [var one] => (one, "", false),
            [] when !config.IsConfigured => (null, "This computer is not connected to the board yet. Its agent is taken by itself after the sign-in.", false),
            [] => (null, $"There is no agent{(project is null ? "" : $" of project {project}")} on this computer yet. It is taken by itself once there is one.", false),
            _ => (null, $"Several agents are on this computer: {string.Join(", ", agents)}. Name the one that is meant: coordboard-client {command} {agents[0]}", true),
        };

        bool Wanted(string? key) => project is null || string.Equals(key, project, StringComparison.OrdinalIgnoreCase);
    }
}
