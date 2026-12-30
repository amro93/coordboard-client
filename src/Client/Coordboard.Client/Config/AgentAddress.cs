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

    /// <summary>
    /// CB-4318: the agent a command names, as <c>PROJECT/handle</c> or as a handle with <c>--project KEY</c>. Null without a
    /// name; <paramref name="problem"/> says it when the two name different projects.
    /// </summary>
    public static AgentAddress? From(string? name, string? project, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var address = Parse(name);
        if (string.IsNullOrWhiteSpace(project)) return address;
        if (address.Project is not null && !string.Equals(address.Project, project, StringComparison.OrdinalIgnoreCase))
        {
            problem = $"{address} is an agent of project {address.Project}, but --project says {project}: name one project";
        }

        return address with { Project = address.Project ?? project };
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

    /// <summary>
    /// CB-3503: this address, read from a running process or a setting, is <paramref name="handle"/> of the project that
    /// <paramref name="config"/> shows. Without a project it means the client's first one, so an agent of a further project is
    /// only meant when its project is named; the same handle in another project is another agent.
    /// </summary>
    public bool Means(string handle, ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return string.Equals(Handle, handle, StringComparison.OrdinalIgnoreCase)
               && (Project is null ? config.EnrolmentKey is null : string.Equals(Project, config.Project, StringComparison.OrdinalIgnoreCase));
    }

    public override string ToString() => Project is null ? Handle : $"{Project}/{Handle}";
}
