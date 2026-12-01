namespace Coordboard.Client.Config;

/// <summary>
/// CB-342: an agent as the CLI names it: <c>handle</c> (an agent of the client's first project, as before) or
/// <c>PROJECT/handle</c> (an agent of any project the client serves; handles repeat across projects).
/// </summary>
public sealed record AgentAddress(string? Project, string Handle)
{
    public static AgentAddress Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var v = value.Trim();
        var slash = v.IndexOf('/', StringComparison.Ordinal);
        return slash > 0 && slash < v.Length - 1 ? new AgentAddress(v[..slash], v[(slash + 1)..]) : new AgentAddress(null, v);
    }

    /// <summary>"/projects/{key}" when a project is named (the client serves every project there, the first one too), else "".</summary>
    public string Prefix => Project is null ? "" : "/projects/" + Uri.EscapeDataString(Project);

    /// <summary>
    /// The local path prefix of the agent's project: "" for the first project (or no project named), else
    /// "/projects/{key}".
    /// </summary>
    public string PrefixIn(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Project is null || string.Equals(Project, config.Project, StringComparison.OrdinalIgnoreCase)
            ? ""
            : "/projects/" + Uri.EscapeDataString(Project);
    }

    /// <summary>
    /// The config the agent's project sees: the store itself for the first project, else that project's view.
    /// Throws when the client does not serve the named project.
    /// </summary>
    public ConfigStore StoreIn(ConfigStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (PrefixIn(store.Current) == "") return store;
        var e = store.Current.Projects.FirstOrDefault(p => string.Equals(p.Project, Project, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"this client does not serve project {Project} (add it with: coordboard-client connect --add --server URL --project {Project})");
        return store.ForEnrolment(e.Key);
    }

    public override string ToString() => Project is null ? Handle : $"{Project}/{Handle}";
}
