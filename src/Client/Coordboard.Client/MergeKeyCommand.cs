using System.Security.Cryptography;
using Coordboard.Client.Config;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// CB-676: <c>coordboard-client merge-key</c>. Generates the push credential a project's merge worker keeps on this device
/// (in the OS credential store, never in client.json), prints the handle to register on the board, and turns the local
/// worker on or off. The secret is printed once, for registering it with the remote/repository.
/// </summary>
public static class MergeKeyCommand
{
    public static async Task<int> ExecuteAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error)
    {
        var action = rest.Length > 0 && !rest[0].StartsWith('-') ? rest[0] : "status";
        var project = (Option(rest, "--project") ?? store.Current.Project ?? "").Trim().ToUpperInvariant();
        if (project.Length == 0)
        {
            await error.WriteLineAsync("merge-key needs --project KEY (or a connected project).").ConfigureAwait(false);
            return 2;
        }

        var credentialStore = CredentialStoreFactory.CreateForCurrentOs();
        var current = store.Current.MergeWorker.CredentialHandle;
        switch (action)
        {
            case "generate":
            {
                var handle = (Option(rest, "--handle") ?? $"merge-{project.ToLowerInvariant()}-{RandomHex(4)}").Trim();
                var token = RandomToken();
                var header = "AUTHORIZATION: bearer " + token;
                await credentialStore.SetStringAsync(CredentialKeys.MergeCredential(project, handle), header).ConfigureAwait(false);
                store.Update(c => c.MergeWorker.CredentialHandle = handle);
                await output.WriteLineAsync($"merge credential {handle} saved in the OS credential store for {project}.").ConfigureAwait(false);
                await output.WriteLineAsync($"token (shown once; register it on the remote as a deploy token with write access to the mirror branch):").ConfigureAwait(false);
                await output.WriteLineAsync(token).ConfigureAwait(false);
                await output.WriteLineAsync($"Give the board this handle (project admin: PUT /api/v1/coord/projects/{project}/ui/merge-worker with"
                    + $" credentialHandle={handle}, the device id and the repository/branch), then turn the worker on here:"
                    + " coordboard-client merge-key enable --project " + project).ConfigureAwait(false);
                return 0;
            }
            case "set-handle":
            {
                var handle = Option(rest, "--handle")?.Trim();
                if (string.IsNullOrEmpty(handle))
                {
                    await error.WriteLineAsync("merge-key set-handle needs --handle NAME (the handle the project admin registered).").ConfigureAwait(false);
                    return 2;
                }
                if (!string.IsNullOrEmpty(current) && !string.Equals(current, handle, StringComparison.Ordinal))
                {
                    var secret = await credentialStore.GetStringAsync(CredentialKeys.MergeCredential(project, current)).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(secret))
                    {
                        await credentialStore.SetStringAsync(CredentialKeys.MergeCredential(project, handle), secret).ConfigureAwait(false);
                        _ = await credentialStore.DeleteAsync(CredentialKeys.MergeCredential(project, current)).ConfigureAwait(false);
                    }
                }
                store.Update(c => c.MergeWorker.CredentialHandle = handle);
                await output.WriteLineAsync($"{project}: merge credential handle is now {handle}.").ConfigureAwait(false);
                return 0;
            }
            case "enable":
            case "disable":
            {
                var enabled = action == "enable";
                store.Update(c => c.MergeWorker.Enabled = enabled);
                await output.WriteLineAsync(enabled
                    ? $"{project}: the client merge worker is ON (off unless the board names this device as its merge worker)."
                    : $"{project}: the client merge worker is OFF; nothing merges on this machine.").ConfigureAwait(false);
                return 0;
            }
            case "set-workdir":
            {
                var dir = Option(rest, "--dir");
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    await error.WriteLineAsync("merge-key set-workdir needs --dir DIR (an existing project checkout).").ConfigureAwait(false);
                    return 2;
                }
                store.Update(c => c.MergeWorker.WorkDir = Path.GetFullPath(dir));
                await output.WriteLineAsync($"{project}: merge work folder is {Path.GetFullPath(dir)}.").ConfigureAwait(false);
                return 0;
            }
            case "status":
            {
                var merge = store.Current.MergeWorker;
                var secret = string.IsNullOrEmpty(merge.CredentialHandle)
                    ? null
                    : await credentialStore.GetStringAsync(CredentialKeys.MergeCredential(project, merge.CredentialHandle)).ConfigureAwait(false);
                await output.WriteLineAsync($"{project}: merge worker {(merge.Enabled ? "ON" : "OFF (default)")}; handle {merge.CredentialHandle ?? "-"};"
                    + $" secret {(secret is null ? "missing" : "stored")}; work folder {merge.WorkDir ?? "the first agent folder"}; poll {merge.PollSeconds}s.")
                    .ConfigureAwait(false);
                return 0;
            }
            default:
                await error.WriteLineAsync("merge-key actions: generate, set-handle, enable, disable, set-workdir, status.").ConfigureAwait(false);
                return 2;
        }
    }

    private static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private static string RandomToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}