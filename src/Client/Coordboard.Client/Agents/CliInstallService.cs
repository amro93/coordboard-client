using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>CB-656: what an install did. Outcome: installed, already-available, refused, approval-pending, missing-prerequisite or failed.</summary>
public sealed record CliInstallResult(string Cli, string Outcome, string Detail, string? Path = null, string? Version = null,
    string? SignIn = null, IReadOnlyList<string>? Output = null)
{
    public bool Ok => Outcome is "installed" or "already-available";
}

/// <summary>
/// CB-656: installs one missing agent CLI the way the board asks: a prerequisite is checked first (an install the person asks
/// for never installs Node.js; only the automatic Claude ACP adapter install brings a private copy, CB-2286), the PO approves on the board, the pinned package (or the vendor's official script when it has no
/// package) runs, then <c>--version</c>, the installed path is saved through CB-655, the status is refreshed and the user is
/// told how to sign in (signing in stays the user's: the tool never handles credentials). Every step is in the console Audit
/// log and, when online, on the board.
/// </summary>
public sealed class CliInstallService(
    AgentCliRegistry clis,
    CliPathService paths,
    IProcessRunner runner,
    IInstallApproval approval,
    AgentStateStore store,
    ConfigStore config,
    TimeProvider clock,
    ClientActionQueue? queue = null,
    Func<CliInstallRecipe, CancellationToken, Task<IReadOnlyList<string>>>? locations = null,
    AgentHost? host = null,
    AcpDiscovery? acpDiscovery = null)
{
    private readonly Func<CliInstallRecipe, CancellationToken, Task<IReadOnlyList<string>>> _locations =
        locations ?? ((recipe, ct) => CliInstallCatalog.LocationsAsync(recipe, runner, ct));
    public const string Installed = "installed";
    public const string AlreadyAvailable = "already-available";
    public const string Refused = "refused";
    public const string ApprovalPending = "approval-pending";
    public const string MissingPrerequisite = "missing-prerequisite";
    public const string Failed = "failed";

    private static readonly TimeSpan PrerequisiteTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(30);
    private const int OutputLinesKept = 20;
    private const int MaxResult = 500;

    /// <param name="cli">The CLI to install (a recipe name).</param>
    /// <param name="who">Who asked, for the audit log; the console's person when null.</param>
    /// <param name="ct">Cancels the install.</param>
    /// <param name="progress">CB-1448: told the install's step once the person has approved it (the board's card shows "installing" from then on).</param>
    public async Task<CliInstallResult> InstallAsync(string cli, string? who = null, CancellationToken ct = default, Func<string, Task>? progress = null)
    {
        var recipe = CliInstallCatalog.TryGet(cli)
                     ?? throw new InvalidOperationException($"the client has no install recipe for {cli}; it can install "
                         + string.Join(", ", CliInstallCatalog.All.Select(r => r.Cli)));
        who ??= ConsoleAudit.Person;
        var name = recipe.Cli;

        // CB-1448: no fixed version can be promised here, so nothing is asked and nothing is installed.
        if (!CliInstallCatalog.InstallableHere(recipe))
        {
            var reason = $"{recipe.DisplayName} is not installed by the client on this computer: its installer here takes no version, so the pinned {recipe.Version} cannot be guaranteed. Install it with the command the setup page shows.";
            Record(name, "install-requested", reason, false, who);
            return new(name, Failed, reason);
        }

        // CB-3177: looked for again now: nobody is asked to approve an app that was installed by hand meanwhile.
        var present = await clis.CheckNowAsync(name, ct).ConfigureAwait(false) ?? await CurrentAsync(name, ct).ConfigureAwait(false);
        var upgrade = present is { Available: true } && CliInstallCatalog.IsNewerPinned(present.Version, recipe.Version);
        if (present is { Available: true } && !upgrade)
        {
            Record(name, "install", $"{recipe.DisplayName} is already installed at {present.Path}", true, who);
            return new(name, AlreadyAvailable, $"{recipe.DisplayName} is already installed.", present.Path, present.Version, SignIn(recipe));
        }

        if (CliInstallCatalog.PrerequisiteSpec(recipe) is { } prerequisite)
        {
            var (prerequisiteExit, lines) = await CliInstallCatalog.RunAsync(runner, prerequisite, PrerequisiteTimeout, ct).ConfigureAwait(false);
            if (prerequisiteExit != 0)
            {
                var minNode = recipe.MinNodeMajor ?? 18;
                var detail = recipe.Prerequisite == "npm"
                    ? $"npm is required to install {recipe.DisplayName} with npm (Node.js {minNode}+). Install Node.js {minNode} or newer first; the client does not install it."
                    : recipe.Prerequisite + " is required to install " + recipe.DisplayName + ". Install it first; the client does not install it.";
                Record(name, "install-requested", detail, false, who);
                return new(name, MissingPrerequisite, detail, Output: Tail(lines));
            }
        }

        if (recipe.MinNodeMajor is { } minNodeVersion && CliInstallCatalog.NodeVersionSpec(recipe) is { } nodeSpec)
        {
            var (nodeExit, lines) = await CliInstallCatalog.RunAsync(runner, nodeSpec, PrerequisiteTimeout, ct).ConfigureAwait(false);
            var reported = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
            var major = nodeExit == 0 ? CliInstallCatalog.NodeMajor(reported) : null;
            if (major is null || major < minNodeVersion)
            {
                var detail = major is null
                    ? $"Node.js {minNodeVersion}+ is required to install {recipe.DisplayName} with npm; it was not found or did not report a version. Install Node.js {minNodeVersion} or newer first; the client does not install it."
                    : $"Node.js {minNodeVersion}+ is required to install {recipe.DisplayName} with npm (found Node.js {reported}). Install Node.js {minNodeVersion} or newer first; the client does not install it.";
                Record(name, "install-requested", detail, false, who);
                return new(name, MissingPrerequisite, detail, Output: Tail(lines));
            }
        }

        var fromVersion = upgrade ? present!.Version : null;
        Record(name, "install-requested", $"{recipe.Source} (asks the PO's approval; nothing is {(upgrade ? "changed" : "installed")} yet)", true, who);
        InstallApproval decision;
        try
        {
            decision = await approval.RequestAsync(recipe, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or ServerApiException or HttpRequestException or IOException)
        {
            var detail = "the board could not be asked for approval: " + e.Message;
            Record(name, "install-requested", detail, false, who);
            return new(name, Failed, detail);
        }

        if (decision.Approved)
        {
            Record(name, "install-approved", decision.Number is { } n ? $"approval #{n} approved" : "approved", true, who);
            if (progress is not null) await progress($"installing {recipe.DisplayName}").ConfigureAwait(false);
        }
        else if (decision.Pending)
        {
            var detail = "asked the PO for approval" + (decision.Number is { } pn ? $" #{pn}" : "")
                + $", and no answer came within {(int)BoardInstallApproval.ApprovalWindow.TotalMinutes} minutes: nothing was installed. Press Install again to ask for a new approval.";
            Record(name, "install-requested", detail, false, who);
            return new(name, ApprovalPending, detail);
        }
        else
        {
            var detail = "the PO refused the install" + (decision.Number is { } rn ? $" (approval #{rn})" : "")
                + (string.IsNullOrWhiteSpace(decision.Message) ? "; nothing was installed." : $": {decision.Message} Nothing was installed.");
            Record(name, "install-refused", detail, false, who);
            return new(name, Refused, detail);
        }

        var (exit, output) = await CliInstallCatalog.RunAsync(runner, CliInstallCatalog.InstallSpec(recipe), InstallTimeout, ct).ConfigureAwait(false);
        var tail = Tail(output);
        if (exit != 0)
        {
            var detail = $"the installer exited {exit}; nothing was saved." + (tail.Count > 0 ? " Output: " + string.Join(" | ", tail) : "");
            Record(name, "install", detail, false, who);
            return new(name, Failed, detail, Output: tail);
        }

        // CB-2286: npm upgraded the global package; the client's own older copy must not stay the saved path.
        if (upgrade && IsOwnCopy(present!.Path)) paths.Clear(name);
        var (status, savedPath) = await LocateAndSaveAsync(recipe, ct).ConfigureAwait(false);
        var refreshed = await CurrentAsync(name, ct).ConfigureAwait(false);
        var version = refreshed?.Version ?? status?.Version ?? recipe.Version;
        var path = savedPath ?? refreshed?.Path;
        if (path is null)
        {
            // A clean exit that leaves no program behind is a failure, not "installed": the page must not say it is ready.
            var detail = $"{recipe.DisplayName} did not appear after the installer finished (exit 0), so nothing was saved; the client could not find it."
                + TailText(tail);
            Record(name, "install", detail, false, who);
            return new(name, Failed, detail, Output: tail);
        }

        var installed = upgrade && fromVersion is { Length: > 0 }
            ? $"{recipe.DisplayName} upgraded from {fromVersion} to {version ?? ""} at {path}; its path is saved and the status is refreshed."
            : $"{recipe.DisplayName} {version ?? ""} installed at {path}; its path is saved and the status is refreshed.";
        Record(name, "install", installed + TailText(tail), true, who);
        await RediscoverAcpAsync(name, ct).ConfigureAwait(false);
        return new(name, Installed, installed, path, version, SignIn(recipe, refreshed), tail);
    }

    /// <summary>
    /// CB-2286: installs the pinned Claude ACP adapter into the client's own data folder, for the automatic install: no
    /// approval (the PO's standing one, this recipe only), no admin rights, no change to the person's global npm packages. With
    /// npm and Node.js 22+ present those run it; otherwise the private Node.js is installed first and the adapter starts with
    /// it. npm works in a staging folder that is moved into place last. The caller checks that a session opens and records it.
    /// </summary>
    internal async Task<CliInstallResult> InstallAdapterCopyAsync(string dataFolder, PrivateNodeRuntime nodes, CancellationToken ct)
    {
        var recipe = CliInstallCatalog.TryGet(AcpRegistry.ClaudeAdapter)!;
        PrivateNode? node = null;
        if (!await HasNodeAsync(recipe, ct).ConfigureAwait(false))
        {
            try
            {
                node = await nodes.EnsureAsync(Path.Combine(dataFolder, "runtime"), ct).ConfigureAwait(false);
            }
            catch (PrivateNodeException e)
            {
                return new(recipe.Cli, Failed, $"{recipe.DisplayName} needs Node.js {recipe.MinNodeMajor}+: {e.Message}");
            }
        }

        var root = Path.Combine(dataFolder, recipe.Cli);
        var target = Path.Combine(root, recipe.Version!);
        var staging = Path.Combine(root, ".staging-" + Guid.NewGuid().ToString("N"));
        IReadOnlyList<string> tail = [];
        try
        {
            if (Directory.Exists(root))
            {
                // Left-overs and older versions go; the copy in use stays until the install after this one.
                var inUse = paths.Get(recipe.Cli);
                foreach (var old in Directory.EnumerateDirectories(root).Where(d => d != target && inUse?.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.Ordinal) != true))
                    DeleteFolder(old);
            }

            Directory.CreateDirectory(staging);
            var (exit, output) = await CliInstallCatalog.RunAsync(runner, CliInstallCatalog.PrivateInstallSpec(recipe, staging, node), InstallTimeout, ct)
                .ConfigureAwait(false);
            tail = Tail(output);
            if (exit != 0) return new(recipe.Cli, Failed, $"npm exited {exit}; nothing was installed." + TailText(tail), Output: tail);
            CliInstallCatalog.WriteLauncher(recipe, staging, target, node);
            Swap(staging, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(recipe.Cli, Failed, $"{recipe.DisplayName} could not be installed in {root}: {e.Message}", Output: tail);
        }
        finally
        {
            DeleteFolder(staging);
        }

        var path = CliInstallCatalog.PrivateCommandPath(recipe, target, node);
        var status = await SaveAsync(recipe.Cli, path, ct).ConfigureAwait(false);
        if (status is null) return new(recipe.Cli, Failed, $"{recipe.DisplayName} was installed at {path} but does not run --version; its path was not saved." + TailText(tail), Output: tail);
        var with = node is null ? "" : $" with a private Node.js {node.Version}";
        return new(recipe.Cli, Installed, $"{recipe.DisplayName} {status.Version ?? recipe.Version} installed at {path}{with}.", path, status.Version, Output: tail);
    }

    /// <summary>CB-2286: an automatic install or repair in the console Audit log and on the board, marked automatic.</summary>
    internal void RecordAutomatic(string action, string result, bool ok) =>
        Record(AcpRegistry.ClaudeAdapter, action, "Automatic: " + result, ok, ConsoleAudit.Automatic);

    /// <summary>Whether the person's own npm and Node.js can install and run the recipe.</summary>
    private async Task<bool> HasNodeAsync(CliInstallRecipe recipe, CancellationToken ct)
    {
        var (npmExit, _) = await CliInstallCatalog.RunAsync(runner, CliInstallCatalog.PrerequisiteSpec(recipe)!, PrerequisiteTimeout, ct).ConfigureAwait(false);
        if (npmExit != 0) return false;
        var (nodeExit, lines) = await CliInstallCatalog.RunAsync(runner, CliInstallCatalog.NodeVersionSpec(recipe)!, PrerequisiteTimeout, ct).ConfigureAwait(false);
        return nodeExit == 0 && CliInstallCatalog.NodeMajor(lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))) >= recipe.MinNodeMajor;
    }

    /// <summary>CB-2286: whether the path is the copy <see cref="InstallAdapterCopyAsync"/> made in this client's data folder.</summary>
    internal bool IsOwnCopy(string? path) =>
        path is not null && config.Path is { } file
        && path.StartsWith(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, AcpRegistry.ClaudeAdapter) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Puts the new folder in place; when that fails the old one is put back, so a saved path never dangles.</summary>
    private static void Swap(string staging, string target)
    {
        if (!Directory.Exists(target))
        {
            Directory.Move(staging, target);
            return;
        }

        var old = target + ".old-" + Guid.NewGuid().ToString("N");
        Directory.Move(target, old);
        try
        {
            Directory.Move(staging, target);
        }
        catch
        {
            Directory.Move(old, target);
            throw;
        }

        DeleteFolder(old);
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still in use (an adapter that runs from it on Windows): the next install removes it.
        }
    }

    /// <summary>CB-2205: after installing the Claude ACP adapter, re-run ACP discovery for the agents (no client restart).</summary>
    private async Task RediscoverAcpAsync(string cli, CancellationToken ct)
    {
        if (acpDiscovery is null || host is null || !string.Equals(cli, AcpRegistry.ClaudeAdapter, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var agents = host.Agents.Select(a => (a.Handle, a.App)).ToList();
            await acpDiscovery.ReportAsync(agents, force: true, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or ServerApiException or HttpRequestException or IOException)
        {
            // The worker's next loop rechecks too: the resolved adapter path is part of discovery's key.
        }
    }

    /// <summary>
    /// The CLI's current status, after one shared self-check (it is not run again while it is valid). A CLI with no run
    /// adapter yet is still checked from its recipe (its saved path, then PATH); its saved path is validated directly.
    /// </summary>
    private async Task<CliStatus?> CurrentAsync(string cli, CancellationToken ct)
    {
        await clis.EnsureCheckedAsync(ct).ConfigureAwait(false);
        await clis.EnsureRecipesCheckedAsync(ct).ConfigureAwait(false);
        var status = clis.AllStatuses.FirstOrDefault(s => Same(s.Name, cli));
        if (status is not null) return status;
        if (paths.Get(cli) is not { Length: > 0 } saved || !File.Exists(saved)) return null;
        try
        {
            return await paths.CheckAsync(cli, saved, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The path the installer produced: the status first (PATH/detection), then the installer's own places, each saved only when --version runs.</summary>
    private async Task<(CliStatus? Status, string? Path)> LocateAndSaveAsync(CliInstallRecipe recipe, CancellationToken ct)
    {
        clis.Invalidate();
        // The reset has started these checks again: wait for them instead of starting every app a second time.
        var statuses = (await clis.EnsureCheckedAsync(ct).ConfigureAwait(false))
            .Concat(await clis.EnsureRecipesCheckedAsync(ct).ConfigureAwait(false))
            .ToList();
        var status = statuses.FirstOrDefault(s => Same(s.Name, recipe.Cli) && s.Available && s.Path is not null);
        if (status?.Path is { } found)
        {
            return (await SaveAsync(recipe.Cli, found, ct).ConfigureAwait(false), found);
        }

        foreach (var candidate in await _locations(recipe, ct).ConfigureAwait(false))
        {
            if (!File.Exists(candidate)) continue;
            var saved = await SaveAsync(recipe.Cli, candidate, ct).ConfigureAwait(false);
            if (saved is not null) return (saved, candidate);
        }

        return (null, null);
    }

    private async Task<CliStatus?> SaveAsync(string cli, string path, CancellationToken ct)
    {
        try
        {
            return await paths.SetAsync(cli, path, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool Same(string? a, string b) =>
        string.Equals(DefaultAdapters.NormalizeApp(a ?? ""), DefaultAdapters.NormalizeApp(b), StringComparison.OrdinalIgnoreCase);

    private static string SignIn(CliInstallRecipe recipe, CliStatus? status = null) =>
        status?.Reason == "signed out"
            ? $"the CLI still needs signing in: run `{recipe.SignIn[0]}` in a terminal and sign in (the client never handles your credentials)."
            : $"run `{recipe.SignIn[0]}` in a terminal and sign in if it asks (the client never handles your credentials).";

    private static IReadOnlyList<string> Tail(IReadOnlyList<string> lines) =>
        lines.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(OutputLinesKept).ToList();

    /// <summary>The output tail as the audit row keeps it (the console page stays short).</summary>
    private static string TailText(IReadOnlyList<string> tail) =>
        tail.Count > 0 ? " Output: " + string.Join(" | ", tail) : "";

    private void Record(string cli, string action, string result, bool ok, string who)
    {
        var at = clock.GetUtcNow();
        var clipped = result.Length > MaxResult ? result[..MaxResult] : result;
        store.AddAction(config.Current.Project, $"cli:{cli}", at, action, clipped, ok, who);
        if (queue is not null && config.Current is { Project: { } project, DeviceId: { } device })
        {
            queue.Enqueue(project, device, new ClientActionReport($"cli:{cli}", action, clipped, ok, who, null, at));
        }
    }
}