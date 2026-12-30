using System.Collections.Concurrent;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>What <see cref="AgentFolders.EnsureAsync"/> found: the agent's folder, or why there is none.</summary>
/// <param name="Folder">The agent's work folder on this device (null: none, see <paramref name="Problem"/>).</param>
/// <param name="Problem">Why there is no folder (null when there is one).</param>
/// <param name="Created">True when this call set the folder up (made or adopted it, linked it and recorded it).</param>
public sealed record AgentFolderResult(string? Folder, string? Problem, bool Created);

/// <summary>
/// CB-1254: an agent homed on this device works without hand edits to client.json. When the agent has no work folder
/// here, the client sets one up:
/// <list type="bullet">
/// <item>the folder is <c>&lt;projects root&gt;/&lt;repo&gt;-&lt;handle&gt;</c>; the root is the common parent of the device's other
/// agents' folders, else <c>~/projects</c>;</item>
/// <item>when another agent's folder is in a git repository, it is a <c>git worktree</c> of that repository on the branch
/// <c>agent/&lt;handle&gt;-home</c>, made from the remote's default branch. CB-3386: with no repository on the device yet the
/// client starts one, <c>&lt;projects root&gt;/&lt;project&gt;</c> with a first commit, and the folder is a worktree of that; without
/// git on the device it is an empty folder;</item>
/// <item>a folder already there is reused, never overwritten. CB-3608: one without git that holds only the client's link files
/// is made a worktree first, and one with other files in it is refused, before the first run;</item>
/// <item>it is linked to the board the way <c>coordboard-client link --folder</c> does (<see cref="AgentLink.Link"/>), and
/// <c>agents.&lt;handle&gt;.workDir</c> and <c>app</c> are recorded through the config writer;</item>
/// <item>one client log line says so.</item>
/// </list>
/// A failure (git missing, no permission) leaves nothing half-written: what this call made is removed again, and the agent
/// gets one health finding (sent by the doctor) that says how to fix it by hand. The finding goes once the agent has a
/// folder. A failed set-up is tried again after <see cref="RetryAfter"/>, not on every wake. CB-3633: a recorded folder that was
/// deleted is made again without a wake, before the doctor's run (<see cref="AgentHost.RestoreFoldersAsync"/>).
/// </summary>
public sealed class AgentFolders(
    ConfigStore config,
    IGitCommands git,
    string? clientExe = null,
    string? configPath = null,
    ActivityLog? log = null,
    TimeProvider? clock = null,
    string? userHome = null,
    Func<string, bool>? canWrite = null,
    IAgentAppCatalog? apps = null)
{
    public const string FindingCheck = "agent work folder";

    private readonly IAgentAppCatalog _apps = apps ?? AgentAppCatalog.Default;

    /// <summary>The first commit of a repository the client starts, the same as the local page's (ProjectFolder); it tells the client's own again.</summary>
    public const string FirstCommit = "coordboard: workspace created";

    /// <summary>How long a failed set-up waits before the client tries again (a hand fix is seen at once).</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (string Problem, DateTimeOffset At, string App)> _problems = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// CB-1327: the last check of each agent's recorded folder. A good one is kept <see cref="RetryAfter"/>, or until the folder
    /// or the agent's app changes (CB-3444: an app found after connecting needs its own link in the folder); CB-3386: a refused
    /// folder is looked at again on every wake, so a repair counts at once.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Folder, string App, string? Problem, DateTimeOffset At)> _checked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// CB-3386: a folder refused before is good now (seen by the doctor's run, once a minute): the host wakes the agent, as
    /// nothing else does for the work that waited. After a failed link only once the folder needs no new try (CB-3635): else it
    /// would wake the agent every minute.
    /// </summary>
    public Action<string>? Repaired { get; set; }

    /// <summary>
    /// CB-3386: a folder was refused for a new reason: the doctor reports it at once, not with its next run up to a minute
    /// later, in which the project's setup would show the agent as online.
    /// </summary>
    public event Action<string>? Refused;

    internal const string LinkFailed = "linking ";

    /// <summary>CB-3461: whether an agent still works on this computer (the host's list). Without a host every agent counts as here.</summary>
    public Func<string, bool> AtHome { get; set; } = _ => true;

    /// <summary>The device's name as the board knows it (the finding and the notice name it).</summary>
    private string Device => config.Current.DeviceName is { Length: > 0 } name ? name : Environment.MachineName;

    /// <summary>The branch a made worktree is on.</summary>
    public static string HomeBranch(string handle) => $"agent/{FolderName(handle)}-home";

    /// <summary>The <c>--app</c> value of <c>coordboard-client link</c> for an app key (claude-code: claude).</summary>
    public static string LinkApp(string? app) => AgentAppCatalog.Default.LinkArgument(app);

    /// <summary>The Open window refusal for an agent with no work folder on this computer (CB-1254 acceptance 1).</summary>
    public static string NoFolderRefusal(string handle, string? app, ClientConfig cfg) =>
        $"@{handle} has no work folder on this computer: set it up on this computer's local page, or run coordboard-client link {FolderOwner.Address(handle, cfg)} --app {LinkApp(app)} --folder DIR";

    /// <summary>How a person gives the agent a folder by hand: the command, or the local page.</summary>
    public static string FixHint(string handle, string? app) =>
        $"run coordboard-client link {handle} --app {LinkApp(app)} --folder DIR, or set it up on this computer's local page";

    /// <summary>The finding's title: "@handle needs a work folder on &lt;device&gt;".</summary>
    public static string FindingTitle(string handle, string device) => $"@{handle} needs a work folder on {device}";

    /// <summary>The agent's work folder on this device, set up when it has none (see the class summary).</summary>
    /// <param name="handle">The agent.</param>
    /// <param name="app">The agent's app (client.json's, else the board's); recorded only when client.json has none.</param>
    /// <param name="ct">Cancels the wait for another set-up.</param>
    public async Task<AgentFolderResult> EnsureAsync(string handle, string? app, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var appKey = RecordedApp(app);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        AgentFolderResult result;
        try
        {
            var cfg = config.Current;
            var configured = cfg.Agents.GetValueOrDefault(handle)?.WorkDir;
            if (configured is { Length: > 0 } own && Directory.Exists(own))
            {
                // CB-1304: a recorded folder that is the main checkout of a repository with worktrees is not the agent's
                // work folder: nothing is linked there, and the finding says how to give the agent its own worktree.
                // CB-1327: the check runs before every headless run, so a run never starts in the trunk or in a folder
                // other agents share; a good verdict is kept for RetryAfter (no git calls on every wake), and a new folder,
                // one refused before (CB-3386) or one checked for another app (CB-3444) is checked at once.
                // CB-1576: and for what a folder on a new device can be wrong about (not a repository, another repository,
                // another agent's folder, no write access, linked to another project); one that only lacks the board link
                // is linked here, the others are never changed.
                var now = _clock.GetUtcNow();
                var ownApp = cfg.Agents.GetValueOrDefault(handle)?.App is { Length: > 0 } recordedApp ? recordedApp : appKey;
                if (!_checked.TryGetValue(handle, out var seen) || !GitCheckout.SamePath(seen.Folder, own) || seen.App != ownApp
                    || seen.Problem is not null || now - seen.At >= RetryAfter
                    || FolderOwner.Other(handle, ownApp, own, cfg.Project, configPath, _apps) is not null) // CB-3461: linked for another agent since
                {
                    seen = (own, ownApp, FolderProblem(handle, own, cfg) ?? NoWorktreeProblem(handle, ownApp, own, cfg) ?? LinkProblem(handle, ownApp, own, cfg), now);
                    _checked[handle] = seen;
                }

                if (seen.Problem is { } refused)
                {
                    // CB-3386: no message of the client's own. The doctor's finding reaches the board, and the board tells
                    // the agent's sponsor and shows it in the project's setup.
                    return Problem(handle, appKey, refused);
                }

                _problems.TryRemove(handle, out _);
                return new(own, null, false);
            }

            if (_problems.TryGetValue(handle, out var last) && _clock.GetUtcNow() - last.At < RetryAfter)
            {
                return new(null, last.Problem, false);
            }

            result = SetUp(handle, appKey, cfg, configured);
        }
        finally
        {
            _gate.Release();
        }

        Said(handle, result);
        return result;
    }

    // CB-4169: no message on the board: this computer may not send one, an agent can't write to itself, and it starts in the folder.
    private void Said(string handle, AgentFolderResult result)
    {
        if (result.Folder is not null)
        {
            log?.Write(LogKinds.Info, handle, $"set up a work folder for @{handle} on {Device}: {result.Folder}");
        }
    }

    /// <summary>
    /// CB-2493: a person asked for the folder now: a failure seen a moment ago is not waited out. CB-3608: when the recorded
    /// folder stays refused, the agent gets a new one next to the others; the refused one is left as it is. What waited for
    /// the folder starts by itself.
    /// </summary>
    public async Task<AgentFolderResult> RetryAsync(string handle, string? app, CancellationToken ct = default)
    {
        var waited = _problems.TryRemove(handle, out _);
        _checked.TryRemove(handle, out _);
        var result = await EnsureAsync(handle, app, ct).ConfigureAwait(false);
        if (result.Folder is null && config.Current.Agents.GetValueOrDefault(handle)?.WorkDir is { Length: > 0 } refused && Directory.Exists(refused))
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                result = SetUp(handle, RecordedApp(config.Current.Agents.GetValueOrDefault(handle)?.App is { Length: > 0 } own ? own : app), config.Current, configured: null, instead: true);
            }
            finally
            {
                _gate.Release();
            }

            Said(handle, result);
        }

        if (waited && result.Folder is not null)
        {
            Repaired?.Invoke(handle);
        }

        return result;
    }

    /// <summary>One finding per agent the client could not give a folder (the doctor sends them to the board).</summary>
    public IReadOnlyList<DoctorFinding> HealthFindings()
    {
        var agents = config.Current.Agents;
        foreach (var handle in _problems.Keys.Where(h => agents.GetValueOrDefault(h)?.WorkDir is { Length: > 0 } w && Directory.Exists(w)
                     && FolderProblem(h, w, config.Current) is null
                     && !(StillNoWorktree(h, w) && WorkFolderCheck.CanBecomeAWorktree(git, w)) // CB-3608: only the next try can tell
                     && !StillNotLinked(h, w)
                     && OtherProject(h, AppOf(h), w) is null
                     && !(FolderOwner.Other(h, AppOf(h), w, config.Current.Project, configPath, _apps) is { } other && AtHome(other))).ToList())
        {
            // given a folder by hand (link, the local page), or its folder repaired: the finding goes
            if (_problems.TryRemove(handle, out _))
            {
                Repaired?.Invoke(handle);
            }
        }

        // The app the refusal was judged by: client.json's, else the board's.
        string? AppOf(string handle) => agents.GetValueOrDefault(handle)?.App is { Length: > 0 } recorded ? recorded
            : _problems.TryGetValue(handle, out var p) ? p.App : null;

        var device = Device;
        return
        [
            .. _problems.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new DoctorFinding(
                $"agent-needs-work-folder:{p.Key}", FindingCheck, p.Key, Severities.High,
                FindingTitle(p.Key, device), p.Value.Problem, FixHint(FolderOwner.Address(p.Key, config.Current), p.Value.App), FixKinds.Manual)),
        ];
    }

    // CB-3608: "instead" replaces a refused folder, so a name that is in use already gets a number behind it.
    private AgentFolderResult SetUp(string handle, string app, ClientConfig cfg, string? configured, bool instead = false)
    {
        var others = cfg.Agents
            .Where(a => !string.Equals(a.Key, handle, StringComparison.OrdinalIgnoreCase) && a.Value.WorkDir is { Length: > 0 } w && Directory.Exists(w))
            .OrderBy(a => a.Key, StringComparer.Ordinal)
            .Select(a => Path.GetFullPath(a.Value.WorkDir!))
            .ToList();
        var repo = Repository(others.Concat(cfg.MergeWorker.WorkDir is { Length: > 0 } m && Directory.Exists(m) ? [Path.GetFullPath(m)] : []));
        var name = repo?.Name ?? (cfg.Project is { Length: > 0 } p ? p.ToLowerInvariant() : "coordboard");
        var folder = configured is { Length: > 0 } c
            ? Path.GetFullPath(c) // client.json names a folder that is not there (yet): it is made there
            : Path.Combine(ProjectsRoot(others), $"{FolderName(name)}-{FolderName(handle)}");
        if (instead)
        {
            var first = folder;
            for (var n = 2; !CanTake(folder); n++)
            {
                folder = $"{first}-{n}";
            }
        }

        // An empty name, or a good folder of the agent's own from before (its branch is checked out there, so no second worktree could be).
        bool CanTake(string f) => IsMissingOrEmpty(f)
            || (FolderProblem(handle, f, cfg) is null && OtherProject(handle, app, f) is null
                && FolderOwner.Other(handle, app, f, cfg.Project, configPath, _apps) is null);

        // CB-3608: a folder already there is judged now as the next wake judges it, not taken for one run and refused after it.
        if (!IsMissingOrEmpty(folder) && (WorkFolderCheck.NotARepository(git, folder) ?? NoWorktreeProblem(handle, app, folder, cfg)) is { } unfit)
        {
            return Problem(handle, app, unfit);
        }

        var undo = new List<Action>();
        try
        {
            if (Directory.Exists(folder) && TrunkProblem(handle, folder) is { } trunk)
            {
                throw new InvalidOperationException(trunk); // CB-1304: never linked
            }

            if (repo is null && IsMissingOrEmpty(folder))
            {
                repo = StartRepository(handle, Path.GetDirectoryName(folder)!, FolderName(name), undo);
            }

            MakeFolder(handle, folder, repo, undo);
            if (_apps.For(app).Linkable)
            {
                Snapshot([.. _apps.LinkedFiles(app, folder)], undo);
                AgentLink.Link(app, FolderOwner.Address(handle, cfg), folder, clientExe ?? Environment.ProcessPath ?? "coordboard-client", configPath,
                    headlessRules: Setup.HeadlessPermissions.RulesIfApproved(config.Current), replacedRules: Setup.WorkRules.WrittenBefore(config.Current));
            }

            config.Update(c =>
            {
                var entry = c.Agents.GetValueOrDefault(handle) ?? new AgentLocalConfig();
                entry.SetWorkDir(folder);
                if (string.IsNullOrWhiteSpace(entry.App))
                {
                    entry.App = app;
                }

                c.Agents[handle] = entry;
            });
            _problems.TryRemove(handle, out _);
            return new(folder, null, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            for (var i = undo.Count - 1; i >= 0; i--)
            {
                Try(undo[i]);
            }

            return Problem(handle, app, SetUpFailed(folder) + e.Message);
        }
    }

    /// <summary>Records why the agent has no folder (logged once per new reason): the doctor sends it as the finding.</summary>
    private AgentFolderResult Problem(string handle, string app, string problem)
    {
        var isNew = !_problems.TryGetValue(handle, out var last) || last.Problem != problem;
        _problems[handle] = (problem, _clock.GetUtcNow(), app);
        if (isNew)
        {
            log?.Write(LogKinds.Error, handle, $"no work folder on this device, so no run starts: {problem}");
            Refused?.Invoke($"work folder refused: {handle}");
        }

        return new(null, problem, false);
    }

    /// <summary>
    /// Every check of a recorded folder that changes nothing: the trunk (CB-1304), a shared default-branch folder (CB-1327),
    /// then CB-1576's: not a repository, inside another agent's folder, another repository, no write access.
    /// </summary>
    private string? FolderProblem(string handle, string folder, ClientConfig cfg) =>
        TrunkProblem(handle, folder)
        ?? SharedProblem(handle, folder, cfg)
        ?? WorkFolderCheck.NotARepository(git, folder)
        ?? WorkFolderCheck.Nested(handle, folder, cfg)
        ?? WorkFolderCheck.OtherRepository(git, folder, WorkFolderCheck.References(handle, cfg))
        ?? WorkFolderCheck.NotWritable(folder, canWrite);

    /// <summary>CB-3608: why no run starts for the agent on this computer now (its folder is refused or could not be set up); null: nothing known.</summary>
    public string? Refusal(string handle) => _problems.TryGetValue(handle, out var p) ? p.Problem : null;

    /// <summary>
    /// CB-3635: the last try to link this folder failed, and the next one would have to try again (<see cref="LinkProblem"/>): the
    /// finding stays until then. A folder linked by hand meanwhile needs no try, so its finding goes and the agent is woken.
    /// CB-3432: so does one whose obstacle is gone, for the agent's wake tries again. Only an obstacle that was seen when the link
    /// failed counts: after any other failure the files look writable all the time, and the agent would be woken every minute.
    /// </summary>
    private bool StillNotLinked(string handle, string folder)
    {
        if (!_problems.TryGetValue(handle, out var p) || !p.Problem.StartsWith($"{LinkFailed}{folder} to the board ", StringComparison.Ordinal)) return false;
        var cfg = config.Current;
        var app = cfg.Agents.GetValueOrDefault(handle)?.App is { Length: > 0 } recorded ? recorded : p.App;
        var needsATry = !WorkFolderCheck.BoardLink(app, folder, cfg.Project, configPath).Linked || LacksRules(app, folder, cfg)
            || FolderOwner.Other(handle, app, folder, cfg.Project, configPath, _apps) is not null || FolderOwner.LacksProject(handle, app, folder, config, _apps);
        return needsATry && !(_linkBlocked.GetValueOrDefault(handle) && WorkFolderCheck.CanWriteLink(_apps.LinkedFiles(app, folder), canWrite));
    }

    /// <summary>CB-3432: agents whose link failed last, and whether <see cref="WorkFolderCheck.CanWriteLink"/> saw what was in the way.</summary>
    private readonly ConcurrentDictionary<string, bool> _linkBlocked = new(StringComparer.OrdinalIgnoreCase);

    private void NoteWhatBlocks(string handle, string app, string folder) =>
        _linkBlocked[handle] = !WorkFolderCheck.CanWriteLink(_apps.LinkedFiles(app, folder), canWrite);

    /// <summary>CB-3635: the list has its yes, but a Claude agent's folder has none of its rules: the agent could not work there.</summary>
    private bool LacksRules(string app, string folder, ClientConfig cfg) =>
        _apps.For(app).Key == "claude-code" && Setup.HeadlessPermissions.RulesIfApproved(cfg) is { } rules
        && Setup.HeadlessPermissions.HasNoneOf(folder, rules, userHome is null ? null : Path.Combine(userHome, ".claude"));

    internal static string SetUpFailed(string folder) => $"setting up {folder} failed: ";

    /// <summary>CB-3608: when the client last tried to make an agent's folder a worktree.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _worktreeTried = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>CB-3608: the last try to make this folder a worktree failed.</summary>
    private bool StillNoWorktree(string handle, string folder) =>
        _problems.TryGetValue(handle, out var p) && p.Problem.StartsWith(SetUpFailed(folder), StringComparison.Ordinal);

    /// <summary>
    /// CB-3608: a recorded folder without git that holds nothing but the client's link files becomes a worktree, as one the
    /// client sets up itself does; left alone it would pass here and be refused after the agent's own first file. The link
    /// files are put aside for it and put back, so a person's own rules in them stay. Null when it is a worktree now, or needs
    /// none; else why not, and the folder is as it was. A failed try is repeated after <see cref="RetryAfter"/>.
    /// </summary>
    private string? NoWorktreeProblem(string handle, string app, string folder, ClientConfig cfg)
    {
        if (!WorkFolderCheck.CanBecomeAWorktree(git, folder)
            || OtherProject(handle, app, folder) is not null // refused by LinkProblem, untouched
            || (FolderOwner.Other(handle, app, folder, cfg.Project, configPath, _apps) is { } other && AtHome(other)))
        {
            return null;
        }

        // The time of the try, not of the problem: that one is renewed by every wake, so a busy agent's folder was never tried again.
        if (StillNoWorktree(handle, folder) && _worktreeTried.TryGetValue(handle, out var tried) && _clock.GetUtcNow() - tried < RetryAfter)
        {
            return Refusal(handle);
        }

        _worktreeTried[handle] = _clock.GetUtcNow();
        var own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var aside = $"{own}.coordboard-{Guid.NewGuid():N}";
        var undo = new List<Action>();
        try
        {
            var repo = Repository(WorkFolderCheck.References(handle, cfg).Where(Directory.Exists).Select(Path.GetFullPath).Order(StringComparer.Ordinal));
            Directory.CreateDirectory(aside);
            undo.Add(() =>
            {
                Directory.CreateDirectory(own);
                MoveInto(aside, own);
            });
            foreach (var entry in Directory.EnumerateFileSystemEntries(own).ToList())
            {
                Directory.Move(entry, Path.Combine(aside, Path.GetFileName(entry))); // moves a file too
            }

            if (repo is null)
            {
                var root = Path.GetDirectoryName(own) ?? own;
                var name = FolderName(cfg.Project is { Length: > 0 } p ? p.ToLowerInvariant() : "coordboard");
                repo = StartRepository(handle, root, GitCheckout.SamePath(Path.Combine(root, name), own) ? name + "-repository" : name, undo)
                       ?? throw new InvalidOperationException($"no repository could be started in {root}");
            }

            MakeFolder(handle, own, repo, undo);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            for (var i = undo.Count - 1; i >= 0; i--)
            {
                Try(undo[i]);
            }

            return SetUpFailed(folder) + e.Message + (Directory.Exists(aside) ? $" Its link files are in {aside}." : "");
        }

        // From here on it is a good worktree: what can't be put back stays aside, and is never deleted.
        Try(() =>
        {
            // They were linked before there was a git to keep them out of: they hold this computer's paths, so never in a commit.
            foreach (var file in _apps.All.SelectMany(a => a.LinkedFiles).Distinct(StringComparer.Ordinal).Where(f => Path.Exists(Path.Combine(aside, f))))
            {
                AgentLink.ExcludeFromGit(own, "/" + file);
                AgentLink.ExcludeFromGit(own, "/" + file + "*"); // and its backups, as link does
            }

            MoveInto(aside, own);
        });
        log?.Write(LogKinds.Info, handle, $"made @{handle}'s work folder {folder} a git worktree on {Device} (it had no git)"
            + (Directory.Exists(aside) ? $"; files the checkout has too, or that could not be put back, are in {aside}" : ""));
        return null;
    }

    /// <summary>Moves what is in <paramref name="from"/> into <paramref name="to"/>; what is there already is not replaced and stays behind. An emptied folder goes.</summary>
    private static void MoveInto(string from, string to)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(from).ToList())
        {
            var target = Path.Combine(to, Path.GetFileName(entry));
            if (!Path.Exists(target))
            {
                Directory.Move(entry, target);
            }
            else if (Directory.Exists(entry) && Directory.Exists(target) && !File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
            {
                MoveInto(entry, target);
            }
        }

        if (!Directory.EnumerateFileSystemEntries(from).Any())
        {
            Directory.Delete(from);
        }
    }

    /// <summary>The other project the folder is linked for; null: this one's, or not linked.</summary>
    private string? OtherProject(string handle, string? app, string folder) =>
        FolderOwner.LacksProject(handle, app, folder, config, _apps) ? null // CB-4040: this agent's own link, repaired by LinkProblem
            : WorkFolderCheck.BoardLink(app, folder, config.Current.Project, configPath).OtherProject;

    /// <summary>
    /// CB-1576 check 3: a folder linked for another project is refused and left as it is; one with no board link is linked
    /// the way CB-1254 links a folder it sets up (Claude Code and Kilo Code; Antigravity's setting is machine-wide).
    /// </summary>
    private string? LinkProblem(string handle, string app, string folder, ClientConfig cfg)
    {
        var link = WorkFolderCheck.BoardLink(app, folder, cfg.Project, configPath);
        if (OtherProject(handle, app, folder) is { } other)
        {
            return WorkFolderCheck.OtherProjectLink(folder, other, cfg.Project);
        }

        // CB-3461: a folder taken over from another agent.
        if (FolderOwner.Settle(handle, app, folder, config, clientExe ?? Environment.ProcessPath ?? "coordboard-client", configPath, AtHome, log, _apps) is { } others)
        {
            NoteWhatBlocks(handle, app, folder);
            return others;
        }

        if (!_apps.For(app).Linkable || (link.Linked && !LacksRules(app, folder, cfg)))
        {
            return null;
        }

        try
        {
            var rules = Setup.HeadlessPermissions.RulesIfApproved(config.Current);
            if (link.Linked)
            {
                // Only the rules: the link stays as it is, it may name the agent with its project (CB-342).
                if (rules is null) return null; // the yes was taken back a moment ago
                Setup.HeadlessPermissions.Apply(folder, rules, sponsorApproved: true, handle, Setup.WorkRules.WrittenBefore(config.Current));
                log?.Write(LogKinds.Info, handle, $"wrote the approved rules into @{handle}'s work folder {folder} on {Device} (it had none)");
                return null;
            }

            AgentLink.Link(app, FolderOwner.Address(handle, cfg), folder, clientExe ?? Environment.ProcessPath ?? "coordboard-client", configPath,
                headlessRules: rules, replacedRules: Setup.WorkRules.WrittenBefore(config.Current));
            log?.Write(LogKinds.Info, handle, $"linked @{handle}'s work folder {folder} to the board on {Device} (it had no board link)");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            NoteWhatBlocks(handle, app, folder);
            // CB-4068: the board knows this sentence by its words and says the next step in the reader's language: don't reword it.
            return $"{LinkFailed}{folder} to the board failed: {e.Message.TrimEnd('.')}. Repair that, then press Start on @{handle}'s page: the client tries again";
        }
    }


    /// <summary>
    /// CB-1304: why <paramref name="folder"/> is no work folder for the agent when it is the main checkout of a repository
    /// with worktrees (a link there makes every session opened in the trunk attach as the agent); null otherwise.
    /// </summary>
    private string? TrunkProblem(string handle, string folder)
    {
        var checkout = GitCheckout.Classify(git, folder);
        return checkout.IsTrunkWithWorktrees
            ? $"{folder} is the main checkout of {GitCheckout.RepoName(checkout)}, not a worktree of its own: a board link there would make every session " +
              $"opened in the trunk attach as @{handle} and take it over (CB-1304). Give @{handle} its own worktree."
            : null;
    }

    /// <summary>
    /// CB-1327: why <paramref name="folder"/> is no work folder for the agent when another agent on this device (or the
    /// merge worker) records the same folder and it is on the repository's default branch: runs there overwrite each
    /// other's work on the shared branch (claude-builder ran 11 times in the trunk on 2026-12-11). Null otherwise.
    /// </summary>
    private string? SharedProblem(string handle, string folder, ClientConfig cfg)
    {
        var sharers = cfg.Agents
            .Where(a => !string.Equals(a.Key, handle, StringComparison.OrdinalIgnoreCase) && a.Value.WorkDir is { Length: > 0 } w && GitCheckout.SamePath(w, folder))
            .Select(a => "@" + a.Key)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        if (cfg.MergeWorker.WorkDir is { Length: > 0 } m && GitCheckout.SamePath(m, folder))
        {
            sharers.Add("the merge worker");
        }

        if (sharers.Count == 0
            || git.Run(folder, "rev-parse", "--show-toplevel") is not { Length: > 0 } top
            || git.Run(folder, "rev-parse", "--abbrev-ref", "HEAD") is not { Length: > 0 } branch
            || !string.Equals(branch, DefaultBranchName(top), StringComparison.Ordinal))
        {
            return null;
        }

        return $"{folder} is on the default branch {branch} and is also the work folder of {string.Join(", ", sharers)} on this device: " +
               $"runs there overwrite each other's work on the shared branch (CB-1327). Give @{handle} its own worktree.";
    }

    /// <summary>The default branch's local name (origin/main: main).</summary>
    private string DefaultBranchName(string top)
    {
        var remote = DefaultRemoteBranch(top);
        return remote.StartsWith("origin/", StringComparison.Ordinal) ? remote["origin/".Length..] : remote;
    }

    private static bool IsMissingOrEmpty(string folder) => !Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any();

    /// <summary>
    /// CB-3386: the project's repository on a computer that has none yet: <c>&lt;root&gt;/&lt;project&gt;</c> with a first commit. The
    /// agents' folders are worktrees of it, as with a repository that was there before: git in the first agent's own folder
    /// would make that the trunk as soon as a second agent comes, and the first one would be refused (CB-1304). One the
    /// client started earlier is used again; a folder of somebody else is left alone and the next name is taken. Null when
    /// git can't start one (not installed): the agent then gets an empty folder, as before.
    /// </summary>
    private (string Top, string Name)? StartRepository(string handle, string root, string name, List<Action> undo)
    {
        foreach (var top in new[] { Path.Combine(root, name), Path.Combine(root, name + "-repository") })
        {
            if (!IsMissingOrEmpty(top))
            {
                if (Path.Exists(Path.Combine(top, ".git")) && git.Run(top, "log", "--max-parents=0", "--format=%s", "HEAD") == FirstCommit)
                {
                    return (top, name);
                }

                continue;
            }

            var made = Directory.Exists(top) ? Path.Combine(top, ".git") : TopMissing(top);
            Directory.CreateDirectory(top);
            void Remove() => DeleteTree(made);
            if (git.Run(top, "init") is not null && Identity(top, "user.name", "coordboard-client") && Identity(top, "user.email", "coordboard-client@localhost")
                && git.Run(top, "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", FirstCommit) is not null)
            {
                undo.Add(Remove);
                log?.Write(LogKinds.Info, handle, $"started a repository for the project in {top}");
                return (top, name);
            }

            Try(Remove);
            break;
        }

        log?.Write(LogKinds.Info, handle, $"no repository could be started in {root} (is git installed?): @{handle} gets a folder without git");
        return null;
    }

    /// <summary>The person's own git name and address stay; only a computer without them gets the client's, for this repository.</summary>
    private bool Identity(string top, string key, string value) =>
        git.Run(top, "config", key) is { Length: > 0 } || git.Run(top, "config", key, value) is not null;

    /// <summary>Deletes what the client made; git's object files are read-only, which Windows refuses to delete.</summary>
    private static void DeleteTree(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(dir, recursive: true);
    }

    /// <summary>Makes (or adopts) the folder; every step it takes is undone on a later failure.</summary>
    private void MakeFolder(string handle, string folder, (string Top, string Name)? repo, List<Action> undo)
    {
        var exists = Directory.Exists(folder);
        if (exists && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            return; // reused as it is: a worktree from before, or a folder someone made
        }

        if (repo is not { } r)
        {
            if (!exists)
            {
                var made = TopMissing(folder);
                Directory.CreateDirectory(folder);
                undo.Add(() => Directory.Delete(made, recursive: true));
            }

            return;
        }

        var parent = Path.GetDirectoryName(folder);
        if (parent is not null && !Directory.Exists(parent))
        {
            var top = TopMissing(parent);
            Directory.CreateDirectory(parent);
            undo.Add(() => Directory.Delete(top, recursive: true));
        }

        // CB-3633: git still lists a recorded worktree whose folder was deleted, and makes none there until it is off the list.
        // Its branch stays.
        if (!exists && config.Current.Agents.GetValueOrDefault(handle)?.WorkDir is { Length: > 0 } recorded && GitCheckout.SamePath(recorded, folder))
        {
            git.Run(r.Top, "worktree", "remove", "--force", folder);
        }

        var branch = HomeBranch(handle);
        var newBranch = git.Run(r.Top, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch) is null;
        var added = newBranch
            ? git.Run(r.Top, "worktree", "add", "-b", branch, folder, DefaultRemoteBranch(r.Top))
            : git.Run(r.Top, "worktree", "add", folder, branch);
        if (added is null || !Directory.Exists(folder))
        {
            throw new InvalidOperationException($"git worktree add of {r.Top} on {branch} failed (is git installed, and may the client write to {parent}?)");
        }

        undo.Add(() =>
        {
            git.Run(r.Top, "worktree", "remove", "--force", folder);
            if (newBranch)
            {
                git.Run(r.Top, "branch", "-D", branch);
            }

            if (!exists && Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        });
    }

    /// <summary>The first of the folders that is in a git repository: its top folder and the repository's name.</summary>
    private (string Top, string Name)? Repository(IEnumerable<string> folders)
    {
        foreach (var dir in folders)
        {
            if (git.Run(dir, "rev-parse", "--show-toplevel") is not { Length: > 0 } top)
            {
                continue;
            }

            top = Path.GetFullPath(top);
            // A worktree's own folder is named after its agent: the repository's name is its main checkout's (or bare) folder.
            var common = git.Run(dir, "rev-parse", "--path-format=absolute", "--git-common-dir");
            var name = common is { Length: > 0 }
                ? Path.GetFileName(common.TrimEnd('/', '\\')) is var leaf && leaf.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileName(Path.GetDirectoryName(common.TrimEnd('/', '\\')) ?? top)
                    : Path.GetFileNameWithoutExtension(leaf)
                : Path.GetFileName(top);
            return (top, string.IsNullOrWhiteSpace(name) ? Path.GetFileName(top) : name);
        }

        return null;
    }

    /// <summary>The remote's default branch (origin/HEAD), else origin/main or origin/master, else the local HEAD.</summary>
    private string DefaultRemoteBranch(string top)
    {
        if (git.Run(top, "rev-parse", "--abbrev-ref", "origin/HEAD") is { Length: > 0 } head && head != "origin/HEAD")
        {
            return head;
        }

        foreach (var candidate in new[] { "origin/main", "origin/master" })
        {
            if (git.Run(top, "rev-parse", "--verify", "--quiet", "refs/remotes/" + candidate) is not null)
            {
                return candidate;
            }
        }

        return "HEAD";
    }

    /// <summary>The common parent of the other agents' folders, else ~/projects.</summary>
    private string ProjectsRoot(List<string> others)
    {
        var parents = others.Select(Path.GetDirectoryName).OfType<string>().ToList();
        if (parents.Count > 0)
        {
            var common = parents.Aggregate(CommonAncestor);
            // Folders on different drives, or with only the drive root in common: the first agent's parent.
            return string.IsNullOrEmpty(common) || Path.GetPathRoot(common) == common ? parents[0] : common;
        }

        var home = userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "projects");
    }

    private static string CommonAncestor(string a, string b)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var x = a.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (!string.IsNullOrEmpty(x))
        {
            var y = b.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (y.Equals(x, comparison) || y.StartsWith(x + Path.DirectorySeparatorChar, comparison))
            {
                return x;
            }

            var up = Path.GetDirectoryName(x);
            if (up is null)
            {
                return x; // a root
            }

            x = up;
        }

        return "";
    }

    /// <summary>The outermost missing folder on the way to <paramref name="dir"/> (what creating it makes).</summary>
    private static string TopMissing(string dir)
    {
        var top = dir;
        while (Path.GetDirectoryName(top) is { } up && !Directory.Exists(up))
        {
            top = up;
        }

        return top;
    }

    /// <summary>Keeps the files as they are, so a failed set-up puts them back (or removes the ones it wrote).</summary>
    private static void Snapshot(IReadOnlyList<string> files, List<Action> undo)
    {
        foreach (var file in files)
        {
            if (File.Exists(file))
            {
                var bytes = File.ReadAllBytes(file);
                undo.Add(() => File.WriteAllBytes(file, bytes));
            }
            else
            {
                var dir = Path.GetDirectoryName(file)!;
                var dirExisted = Directory.Exists(dir);
                undo.Add(() =>
                {
                    File.Delete(file);
                    if (!dirExisted && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                });
            }
        }
    }

    private static void Try(Action step)
    {
        try
        {
            step();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // best effort: the rest of the undo still runs
        }
    }

    /// <summary>The app recorded for an agent with none in client.json: the board's agent app, else Claude Code.</summary>
    private static string RecordedApp(string? app)
    {
        var key = string.IsNullOrWhiteSpace(app) ? "" : DefaultAdapters.NormalizeApp(app);
        return key is "" or "generic" || key == AgentLocalConfig.AttachedSessionApp ? "claude-code" : key;
    }

    private static string FolderName(string name) =>
        new([.. name.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '-')]);
}
