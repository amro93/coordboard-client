using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coordboard.Client;

/// <summary>
/// CB-2304 (review item 1): <c>coordboard-client headless-rules show | approve | approve-project | revoke | read-folder</c>. The device's sponsor says yes once,
/// in a terminal on this device, to the full list of command rules for headless Claude agents. Nothing is written before
/// that yes; an agent or a script cannot give it (no terminal, or the input is not typed by a person, means a refusal).
/// </summary>
public static class HeadlessRulesCommand
{
    public static Task<int> ExecuteAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error) =>
        ExecuteAsync(rest, store, output, error, Console.IsInputRedirected, Console.In);

    /// <summary>The testable form: <paramref name="inputRedirected"/> and <paramref name="input"/> stand for the terminal.</summary>
    public static async Task<int> ExecuteAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error, bool inputRedirected, TextReader input,
        string? claudeHome = null, IGitCommands? git = null)
    {
        var action = rest.Length > 0 && !rest[0].StartsWith('-') ? rest[0] : "show";
        switch (action)
        {
            case "show":
                await ShowAsync(store, output, claudeHome).ConfigureAwait(false);
                return 0;

            case "approve":
            {
                if (inputRedirected)
                {
                    await error.WriteLineAsync("headless-rules approve needs a terminal on this device: type the answer yourself. "
                        + "No agent or script can give it.").ConfigureAwait(false);
                    return 2;
                }

                await ShowAsync(store, output, claudeHome).ConfigureAwait(false);
                await output.WriteLineAsync().ConfigureAwait(false);
                await output.WriteAsync("Type yes to allow these rules for the Claude agents on this device: ").ConfigureAwait(false);
                var answer = (await input.ReadLineAsync().ConfigureAwait(false))?.Trim();
                if (!string.Equals(answer, "yes", StringComparison.Ordinal))
                {
                    await output.WriteLineAsync("not approved: nothing was written.").ConfigureAwait(false);
                    return 1;
                }

                var failed = new List<string>();
                var hash = HeadlessPermissions.ListHash();
                store.Update(c =>
                {
                    c.HeadlessPermissionsApproved = true;
                    c.HeadlessPermissionsListHash = hash;
                });
                foreach (var (cfg, handle, agent) in ClaudeAgents(store))
                {
                    var folder = agent.WorkDir!;
                    if (!Directory.Exists(folder)) continue; // its rules are written when it gets a folder
                    // CB-2493: this yes has no project commands. Those of a board's yes that still stands stay; those of one that was
                    // taken back, or (CB-2919) that was for another client's list, go.
                    var old = WorkRules.BoardYesStands(cfg) ? [] : WorkRules.WrittenBefore(cfg);
                    string? copy = null;
                    HeadlessPermissionResult result;
                    try
                    {
                        result = HeadlessPermissions.Apply(folder, McpConfigWriter.ClaudeAllowedTools, sponsorApproved: true, handle, old, c => copy = c);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        // One folder that can't be written must not keep the others on their old rules.
                        failed.Add(handle);
                        await output.WriteLineAsync($"{handle}: not written: {e.Message}").ConfigureAwait(false);
                        continue;
                    }

                    await output.WriteLineAsync($"{handle}: {(result == HeadlessPermissionResult.Written ? "rules written to" : "not written:")} "
                        + Path.Combine(folder, ".claude", "settings.local.json")).ConfigureAwait(false);
                    if (result != HeadlessPermissionResult.Written) continue;
                    if (copy is not null) await output.WriteLineAsync($"  older rules were taken out; the old file is kept as {copy}").ConfigureAwait(false);

                    // CB-2304 (review item 9): the self-test runs after the write, so its result is shown for the rules just written.
                    foreach (var test in HeadlessPermissions.SelfTest(folder, claudeHome))
                    {
                        await output.WriteLineAsync($"  self-test {test.Name} ({test.Command}): {(test.Allowed ? "ok" : "refused")}").ConfigureAwait(false);
                    }
                }

                if (failed.Count > 0)
                {
                    await error.WriteLineAsync($"approved, but these agents keep their old rules: {string.Join(", ", failed)}. Put their settings file right and approve again.").ConfigureAwait(false);
                    return 1;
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
                foreach (var (_, handle, agent) in ClaudeAgents(store))
                {
                    foreach (var file in HeadlessPermissions.RemainingRules(agent.WorkDir!))
                    {
                        any = true;
                        await output.WriteLineAsync($"  {handle}: {file}").ConfigureAwait(false);
                    }
                }

                if (!any) await output.WriteLineAsync("  (none)").ConfigureAwait(false);
                return 0;
            }

            case "approve-project":
                return await ApproveProjectAsync(rest, store, output, error, inputRedirected, input, git ?? new GitCli(TimeSpan.FromMinutes(1))).ConfigureAwait(false);

            case "read-folder":
                return await ReadFolderAsync(rest, store, output, error, inputRedirected, input).ConfigureAwait(false);

            default:
                await error.WriteLineAsync("headless-rules actions: show, approve, approve-project, revoke, read-folder.").ConfigureAwait(false);
                return 2;
        }
    }

    /// <summary>
    /// CB-3501: the yes to one project's whole list: the standard rules and what the project's own file on main asks for
    /// (<see cref="ProjectCommands"/>). It is the same yes the board can pass on, given in a terminal; it counts for exactly the list shown.
    /// </summary>
    private static async Task<int> ApproveProjectAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error, bool inputRedirected, TextReader input, IGitCommands git)
    {
        if (inputRedirected)
        {
            await error.WriteLineAsync("headless-rules approve-project needs a terminal on this device: type the answer yourself. No agent or script can give it.").ConfigureAwait(false);
            return 2;
        }

        var projects = RulesOverview.Projects(store.Current).Where(c => !string.IsNullOrEmpty(c.Project)).ToList();
        var chosen = rest is [_, "--project", { Length: > 0 } key] ? projects.Where(c => string.Equals(c.Project, key, StringComparison.OrdinalIgnoreCase)).ToList()
            : rest.Length == 1 ? projects : [];
        if (chosen is not [{ } project])
        {
            await error.WriteLineAsync("headless-rules approve-project --project <KEY>. Projects here: " + string.Join(", ", projects.Select(c => c.Project))).ConfigureAwait(false);
            return 2;
        }

        var agents = ClaudeAgents(store).Where(a => a.Config.EnrolmentKey == project.EnrolmentKey && Directory.Exists(a.Agent.WorkDir)).ToList();
        if (agents.Count == 0)
        {
            await error.WriteLineAsync($"no Claude agent of {project.Project} has a work folder here, so its list can't be read.").ConfigureAwait(false);
            return 2;
        }

        var skipped = new List<string>();
        var commands = ProjectCommands.Read(git, agents[0].Agent.WorkDir!, skipped.Add);
        foreach (var why in skipped) await error.WriteLineAsync(why).ConfigureAwait(false);
        await output.WriteLineAsync($"The command list of {project.Project}: the standard rules and what its {ProjectCommands.FileName} asks for").ConfigureAwait(false);
        foreach (var group in WorkRules.Groups(commands))
        {
            await output.WriteLineAsync((group.Refused ? "Refused" : "Allowed") + $" ({group.Key}):").ConfigureAwait(false);
            foreach (var line in group.Commands) await output.WriteLineAsync("  " + line).ConfigureAwait(false);
        }

        await output.WriteLineAsync("The project's own part:").ConfigureAwait(false);
        foreach (var line in commands.SelectMany(c => c == ProjectCommands.Reading ? ProjectCommands.ReadingLines : [c]).DefaultIfEmpty("(nothing)"))
            await output.WriteLineAsync("  " + line).ConfigureAwait(false);
        await output.WriteLineAsync("What the rules can't do:").ConfigureAwait(false);
        foreach (var limit in WorkRules.Limits) await output.WriteLineAsync("  " + limit).ConfigureAwait(false);
        await output.WriteAsync($"Type yes to allow this list for the Claude agents of {project.Project} on this device: ").ConfigureAwait(false);
        if (!string.Equals((await input.ReadLineAsync().ConfigureAwait(false))?.Trim(), "yes", StringComparison.Ordinal))
        {
            await output.WriteLineAsync("not approved: nothing was written.").ConfigureAwait(false);
            return 1;
        }

        var before = WorkRules.WrittenBefore(project);
        store.Update(c =>
        {
            if (project.EnrolmentKey is null)
            {
                c.WorkRulesFingerprint = WorkRules.Fingerprint(commands);
                c.WorkRulesCommands = [.. commands];
                c.WorkRulesWritten = [.. c.WorkRulesWritten.Union(commands, StringComparer.Ordinal)];
            }
            else if (c.Projects.FirstOrDefault(p => p.Key == project.EnrolmentKey) is { } enrolment)
            {
                enrolment.WorkRulesFingerprint = WorkRules.Fingerprint(commands);
                enrolment.WorkRulesCommands = [.. commands];
                enrolment.WorkRulesWritten = [.. enrolment.WorkRulesWritten.Union(commands, StringComparer.Ordinal)];
            }
        });

        var failed = false;
        foreach (var (_, handle, agent) in agents)
        {
            try
            {
                HeadlessPermissions.Apply(agent.WorkDir!, WorkRules.Allow(commands), sponsorApproved: true, handle, before);
                await output.WriteLineAsync($"{handle}: rules written").ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failed = true;
                await error.WriteLineAsync($"{handle}: not written: {e.Message}").ConfigureAwait(false);
            }
        }

        await output.WriteLineAsync(failed ? "approved, but not every agent has the rules: put its settings file right and approve again." : "approved.").ConfigureAwait(false);
        return failed ? 1 : 0;
    }

    /// <summary>
    /// CB-3501: names a folder that reading commands may read without asking, for example another repository's checkout; with
    /// <c>--remove</c> it is taken out again. Only a person at the terminal does this.
    /// </summary>
    private static async Task<int> ReadFolderAsync(string[] rest, ConfigStore store, TextWriter output, TextWriter error, bool inputRedirected, TextReader input)
    {
        var remove = rest.Contains("--remove", StringComparer.Ordinal);
        if (rest.Skip(1).Where(a => a != "--remove").ToList() is not [{ Length: > 0 } named])
        {
            await error.WriteLineAsync("headless-rules read-folder <folder> [--remove]").ConfigureAwait(false);
            return 2;
        }

        if (inputRedirected)
        {
            await error.WriteLineAsync("headless-rules read-folder needs a terminal on this device: type the answer yourself. No agent or script can give it.").ConfigureAwait(false);
            return 2;
        }

        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(named));
        if (!remove)
        {
            if (!Directory.Exists(folder))
            {
                await error.WriteLineAsync($"there is no folder {folder}").ConfigureAwait(false);
                return 2;
            }

            await output.WriteLineAsync($"Claude agents on this device could read everything in {folder} without asking, except files that hold secrets. "
                + "It counts for projects whose command list has reading switched on.").ConfigureAwait(false);
            await output.WriteAsync("Type yes to allow it: ").ConfigureAwait(false);
            if (!string.Equals((await input.ReadLineAsync().ConfigureAwait(false))?.Trim(), "yes", StringComparison.Ordinal))
            {
                await output.WriteLineAsync("not allowed: nothing was changed.").ConfigureAwait(false);
                return 1;
            }
        }

        store.Update(c =>
        {
            c.WorkRulesReadFolders.RemoveAll(f => GitCheckout.SamePath(f, folder));
            if (!remove) c.WorkRulesReadFolders.Add(folder);
        });
        await output.WriteLineAsync(remove ? $"{folder} is not on the list any more." : $"allowed: {folder}").ConfigureAwait(false);
        return 0;
    }

    private static async Task ShowAsync(ConfigStore store, TextWriter output, string? claudeHome)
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
        foreach (var (_, handle, _) in ClaudeAgents(store)) await output.WriteLineAsync($"  {handle}: " + string.Join(", ", HeadlessPermissions.OwnBranchPush(handle))).ConfigureAwait(false);
        await output.WriteLineAsync("Refused (a deny beats an allow):").ConfigureAwait(false);
        foreach (var rule in HeadlessPermissions.AllDenies()) await output.WriteLineAsync("  " + rule).ConfigureAwait(false);

        if (store.Current.WorkRulesReadFolders.Count > 0)
        {
            await output.WriteLineAsync("Folders that may be read without asking, beside an agent's own work copies (where a project's list has reading switched on):").ConfigureAwait(false);
            foreach (var folder in store.Current.WorkRulesReadFolders) await output.WriteLineAsync("  " + folder).ConfigureAwait(false);
        }

        await output.WriteLineAsync("What the yes changes:").ConfigureAwait(false);
        await output.WriteLineAsync("  A general rule to change files (Edit, Write) in an agent's own settings file is replaced: only in its work folder. A copy of the old file is kept.").ConfigureAwait(false);
        await output.WriteLineAsync("What the rules can't do:").ConfigureAwait(false);
        foreach (var limit in WorkRules.Limits) await output.WriteLineAsync("  " + limit).ConfigureAwait(false);

        foreach (var (cfg, handle, agent) in ClaudeAgents(store))
        {
            var folder = agent.WorkDir!;
            var tests = HeadlessPermissions.SelfTest(folder, claudeHome);
            var rules = RulesOverview.Of(cfg, handle, agent, claudeHome);
            var status = rules is null ? "its work folder is missing" : !rules.CanWork ? "gets no work: " + rules.Why : rules.WaitsForYes ? "works with old rules, waits for your yes" : "can run commands";
            await output.WriteLineAsync($"{handle} ({folder}): {status}; self-test: "
                + string.Join(", ", tests.Select(t => $"{t.Name} {(t.Allowed ? "ok" : "refused")}"))).ConfigureAwait(false);
            if (rules?.Wider is { } wider)
                await output.WriteLineAsync($"  The limit to the work folder has no effect for it: {wider}. The client does not change that; take it out by hand if you want the limit.").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The Claude Code agents on this device (the handle without a project prefix), with their project's settings. CB-2919: of every project the
    /// client serves, because the yes typed here counts for all of them.
    /// </summary>
    private static IEnumerable<(ClientConfig Config, string Handle, AgentLocalConfig Agent)> ClaudeAgents(ConfigStore store) =>
        RulesOverview.Projects(store.Current).SelectMany(c => c.Agents
            .Where(a => a.Value.App == "claude-code" && !string.IsNullOrWhiteSpace(a.Value.WorkDir))
            .Select(a => (c, a.Key.Contains('/') ? a.Key[(a.Key.IndexOf('/') + 1)..] : a.Key, a.Value)));
}
