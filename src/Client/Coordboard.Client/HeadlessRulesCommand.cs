using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coordboard.Client;

/// <summary>
/// CB-2304 (review item 1): <c>coordboard-client headless-rules show | approve | revoke</c>. The device's sponsor says yes once,
/// in a terminal on this device, to the full list of command rules for headless Claude agents. Nothing is written before
/// that yes; an agent or a script cannot give it (no terminal, or the input is not typed by a person, means a refusal).
/// </summary>
public static class HeadlessRulesCommand
{
    public static Task<int> ExecuteAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error) =>
        ExecuteAsync(rest, store, output, error, Console.IsInputRedirected, Console.In);

    /// <summary>The testable form: <paramref name="inputRedirected"/> and <paramref name="input"/> stand for the terminal.</summary>
    public static async Task<int> ExecuteAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error, bool inputRedirected, TextReader input)
    {
        var action = rest.Length > 0 && !rest[0].StartsWith('-') ? rest[0] : "show";
        switch (action)
        {
            case "show":
                await ShowAsync(store, output).ConfigureAwait(false);
                return 0;

            case "approve":
            {
                if (inputRedirected)
                {
                    await error.WriteLineAsync("headless-rules approve needs a terminal on this device: type the answer yourself. "
                        + "No agent or script can give it.").ConfigureAwait(false);
                    return 2;
                }

                await ShowAsync(store, output).ConfigureAwait(false);
                await output.WriteLineAsync().ConfigureAwait(false);
                await output.WriteAsync("Type yes to allow these rules for the Claude agents on this device: ").ConfigureAwait(false);
                var answer = (await input.ReadLineAsync().ConfigureAwait(false))?.Trim();
                if (!string.Equals(answer, "yes", StringComparison.Ordinal))
                {
                    await output.WriteLineAsync("not approved: nothing was written.").ConfigureAwait(false);
                    return 1;
                }

                var hash = HeadlessPermissions.ListHash();
                store.Update(c =>
                {
                    c.HeadlessPermissionsApproved = true;
                    c.HeadlessPermissionsListHash = hash;
                });
                // CB-2493: this yes has no project commands; those of a yes that was taken back go, those of a standing one stay.
                var old = store.Current.WorkRulesFingerprint is not null ? ProjectCommands.Rules(store.Current.WorkRulesWritten).ToList() : [];
                foreach (var (handle, folder) in ClaudeFolders(store))
                {
                    var result = HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, handle, old);
                    await output.WriteLineAsync($"{handle}: {(result == HeadlessPermissionResult.Written ? "rules written to" : "not written:")} "
                        + Path.Combine(folder, ".claude", "settings.local.json")).ConfigureAwait(false);
                    if (result != HeadlessPermissionResult.Written) continue;

                    // CB-2304 (review item 9): the self-test runs after the write, so its result is shown for the rules just written.
                    foreach (var test in HeadlessPermissions.SelfTest(folder))
                    {
                        await output.WriteLineAsync($"  self-test {test.Name} ({test.Command}): {(test.Allowed ? "ok" : "refused")}").ConfigureAwait(false);
                    }
                }

                await output.WriteLineAsync("approved. Agents set up later on this device get the same rules.").ConfigureAwait(false);
                return 0;
            }

            case "revoke":
            {
                store.Update(c =>
                {
                    c.HeadlessPermissionsApproved = false;
                    c.HeadlessPermissionsListHash = null;
                    // CB-2493: and the yes given on the board, for every project here.
                    c.WorkRulesFingerprint = null;
                    c.WorkRulesCommands = [];
                    foreach (var p in c.Projects)
                    {
                        p.WorkRulesFingerprint = null;
                        p.WorkRulesCommands = [];
                    }
                });
                await output.WriteLineAsync("revoked: no further rules are written. Files that still hold rules (remove them by hand if you want):").ConfigureAwait(false);
                var any = false;
                foreach (var (handle, folder) in ClaudeFolders(store))
                {
                    foreach (var file in HeadlessPermissions.RemainingRules(folder))
                    {
                        any = true;
                        await output.WriteLineAsync($"  {handle}: {file}").ConfigureAwait(false);
                    }
                }

                if (!any) await output.WriteLineAsync("  (none)").ConfigureAwait(false);
                return 0;
            }

            default:
                await error.WriteLineAsync("headless-rules actions: show, approve, revoke.").ConfigureAwait(false);
                return 2;
        }
    }

    private static async Task ShowAsync(ConfigStore store, TextWriter output)
    {
        var approved = HeadlessPermissions.IsApproved(store.Current);
        await output.WriteLineAsync("Command rules for headless Claude agents on this device").ConfigureAwait(false);
        await output.WriteLineAsync(approved
            ? "  approved: yes (for this list)"
            : store.Current.HeadlessPermissionsApproved
                ? "  approved: no, the approval was for an older list: approve again to allow this one"
                : "  approved: no: no agent gets command rules until you approve").ConfigureAwait(false);
        await output.WriteLineAsync("Allowed:").ConfigureAwait(false);
        foreach (var rule in McpConfigWriter.ClaudeAllowedTools) await output.WriteLineAsync("  " + rule).ConfigureAwait(false);
        await output.WriteLineAsync("Own branch push only (agent/<handle>-*), for each agent:").ConfigureAwait(false);
        foreach (var (handle, _) in ClaudeFolders(store)) await output.WriteLineAsync($"  {handle}: " + string.Join(", ", HeadlessPermissions.OwnBranchPush(handle))).ConfigureAwait(false);
        await output.WriteLineAsync("Refused (a deny beats an allow):").ConfigureAwait(false);
        foreach (var rule in HeadlessPermissions.AllDenies()) await output.WriteLineAsync("  " + rule).ConfigureAwait(false);

        foreach (var (handle, folder) in ClaudeFolders(store))
        {
            var tests = HeadlessPermissions.SelfTest(folder);
            var status = HeadlessPermissions.HasRules(folder) ? "can run commands" : "can't run commands: no permissions set";
            await output.WriteLineAsync($"{handle} ({folder}): {status}; self-test: "
                + string.Join(", ", tests.Select(t => $"{t.Name} {(t.Allowed ? "ok" : "refused")}"))).ConfigureAwait(false);
        }
    }

    /// <summary>The Claude Code agents on this device with their folder: the handle without a project prefix.</summary>
    private static IEnumerable<(string Handle, string Folder)> ClaudeFolders(ConfigStore store) =>
        store.Current.Agents
            .Where(a => a.Value.App == "claude-code" && !string.IsNullOrWhiteSpace(a.Value.WorkDir))
            .Select(a => (Handle: a.Key.Contains('/') ? a.Key[(a.Key.IndexOf('/') + 1)..] : a.Key, Folder: a.Value.WorkDir!));
}
