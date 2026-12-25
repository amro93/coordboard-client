using Coordboard.Client.Config;

namespace Coordboard.Client.Security;

/// <summary>
/// CB-1968: gives this client's secrets their new names at the start. CB-2926: the old names stay, because another client of the
/// same person may be an older build that knows no other name (<see cref="CredentialVault"/>).
/// </summary>
public static class CredentialNameMove
{
    /// <summary>Every secret client.json names: each project's device key and sign-in, its agents' secrets, the merge credential and the page secret.</summary>
    public static IReadOnlyList<CredentialName> NamesOf(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        List<CredentialName> names = [CredentialKeys.PageSecret];
        Add(config.ServerUri, config.Project, null, config.Agents.Keys);
        foreach (var e in config.Projects)
        {
            Add(Uri.TryCreate(e.Server?.TrimEnd('/'), UriKind.Absolute, out var server) ? server : null, e.Project, e.Key, e.Agents.Keys);
        }

        return names;

        void Add(Uri? server, string? project, string? enrolment, IEnumerable<string> handles)
        {
            if (server is not null)
            {
                names.Add(CredentialKeys.RefreshToken(server, enrolment));
                if (project is { Length: > 0 }) names.Add(CredentialKeys.DeviceKey(server, project));
            }

            if (project is { Length: > 0 } && config.MergeWorker.CredentialHandle?.Trim() is { Length: > 0 } merge)
            {
                names.Add(CredentialKeys.MergeCredential(project, merge));
            }

            foreach (var handle in handles)
            {
                names.Add(CredentialKeys.AgentMcpSecret(handle, enrolment));
                if (project is { Length: > 0 }) names.Add(CredentialKeys.KiloSessionPassword(project, handle));
            }
        }
    }

    /// <summary>One line per secret: its kind and new name, never the secret.</summary>
    public static void Report(CredentialMove move, string done, string failed, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(move);
        ArgumentNullException.ThrowIfNull(log);
        foreach (var name in move.Done) log($"credential {name}: {done}");
        foreach (var name in move.Failed) log($"credential {name}: {failed}");
    }
}
