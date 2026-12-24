using Coordboard.Client.Config;
using Coordboard.Client.Update;

namespace Coordboard.Client.Security;

/// <summary>
/// CB-1968: moves this client's secrets from their old names. The start copies and checks; the old names go only later, when
/// the client has run longer than an update may take to roll back, because the older build knows no other name.
/// </summary>
public static class CredentialNameMove
{
    /// <summary>Longer than <see cref="UpdateApplier.StartTimeout"/>, after which the update helper has kept or rolled back this build.</summary>
    public static readonly TimeSpan DeleteAfter = UpdateApplier.StartTimeout + TimeSpan.FromMinutes(2);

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

    /// <summary>
    /// Waits until no update can roll back to the older build, then deletes the old names. False when it left them: this
    /// build was started by an update that is not recorded as done (the next start tries again).
    /// </summary>
    public static async Task<bool> DeleteOldNamesWhenSafeAsync(ICredentialVault vault, Func<ClientConfig> config, string? pointerPath,
        bool startedByUpdate, TimeProvider clock, Action<string> log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);
        var started = clock.GetUtcNow();
        await Task.Delay(DeleteAfter, clock, ct).ConfigureAwait(false);
        if (startedByUpdate
            && !(ClientBuilds.Read(pointerPath)?.LastUpdate is { Outcome: ClientUpdateOutcomes.Updated } last && last.At >= started))
        {
            return false; // no outcome yet, rolled back, or the outcome of an earlier update
        }

        Report(await vault.DeleteOldNamesAsync(NamesOf(config()), ct).ConfigureAwait(false), "old name removed", "old name kept, tried again at the next start", log);
        return true;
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
