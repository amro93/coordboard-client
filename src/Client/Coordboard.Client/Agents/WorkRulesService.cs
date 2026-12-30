using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

/// <summary>CB-2493: the last check of one agent, kept across restarts.</summary>
public sealed class AgentCheckRecord
{
    public string Fingerprint { get; set; } = "";

    public DateTimeOffset At { get; set; }

    /// <summary>False: a push to main got through. It holds the agent back until a later check shows the refusal.</summary>
    public bool Safe { get; set; } = true;

    public List<ReadinessItem> Items { get; set; } = [];

    /// <summary>Set while a check has the folder on its own branch, so a client that was stopped in the middle puts it back.</summary>
    public CheckBranch? Open { get; set; }
}

/// <summary>The check's branch and where the folder was before.</summary>
public sealed record CheckBranch(string Name, string File, string? OldBranch, string OldCommit);

/// <summary>
/// CB-2493: the command list of the Claude agents of one project on this computer: what it holds, the yes to it, and what each
/// agent can do with it. The board can name a list by its fingerprint and say yes; it can never send a rule. After the yes the
/// client writes the rules and lets each agent try them once, in a clean folder, on a branch that is never pushed.
/// </summary>
public sealed class WorkRulesService : IDisposable
{
    private static readonly TimeSpan CommandsKept = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan CheckLimit = TimeSpan.FromMinutes(5);
    /// <summary>
    /// How long after a first check that proved nothing the client tries again by itself. Each run costs a little of the
    /// Claude plan, so the pause doubles with every run, up to <see cref="FirstCheckPauseMax"/>.
    /// </summary>
    public static readonly TimeSpan FirstCheckAgain = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FirstCheckPauseMax = TimeSpan.FromHours(4);
    public static readonly TimeSpan InstallLimit = TimeSpan.FromMinutes(15);

    private const string NoYes = "the agent waits for the yes to its command list";

    /// <summary>The client's own files in a folder: they are not the agent's work.</summary>
    private static readonly string[] OwnFiles = [".claude/settings.local.json", ".mcp.json"];

    private readonly AgentHost _host;
    private readonly ConfigStore _config;
    private readonly IGitCommands _git;
    private readonly IProcessRunner _runner;
    private readonly IAdapterFactory _adapters;
    private readonly ActivityLog _log;
    private readonly TimeProvider _clock;
    private readonly AgentFolders? _folders;
    private readonly string _claudeHome;
    private readonly Lock _gate = new();
    private readonly Lock _yes = new(); // held while the yes changes and while rules are written: none is written after it was taken back
    private readonly SemaphoreSlim _oneCheck = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _checking = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _recovered = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string? Why, int Runs)> _firstTries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AgentCheckRecord> _records;
    private (IReadOnlyList<string> Commands, DateTimeOffset At)? _commands;
    private Task _firstChecks = Task.CompletedTask;

    public WorkRulesService(AgentHost host, ConfigStore config, IGitCommands git, IProcessRunner runner, IAdapterFactory adapters,
        ActivityLog log, TimeProvider clock, AgentFolders? folders = null, string? claudeHome = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(config);
        _host = host;
        _config = config;
        _git = git;
        _runner = runner;
        _adapters = adapters;
        _log = log;
        _clock = clock;
        _folders = folders;
        _claudeHome = claudeHome ?? HeadlessPermissions.DefaultClaudeHome;
        _records = Load(ChecksFile());
        _host.HoldBack = HeldBack;
    }

    /// <summary>The checks started after a yes (tests wait for it).</summary>
    public Task ChecksAfterYes { get; private set; } = Task.CompletedTask;

    /// <summary>The project's own commands, read again at most once a minute.</summary>
    public IReadOnlyList<string> Commands(bool fresh = false)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (!fresh && _commands is { } kept && now - kept.At < CommandsKept) return kept.Commands;
        }

        var folder = ClaudeAgents().Select(a => a.Folder).FirstOrDefault(f => f is not null && Directory.Exists(f));
        var commands = folder is null ? [] : ProjectCommands.Read(_git, folder, why => _log.Write(LogKinds.Error, null, why));
        lock (_gate)
        {
            _commands = (commands, now);
        }

        return commands;
    }

    /// <summary>The list for the client's report; null when no Claude agent is here.</summary>
    public WorkRulesReport? Report()
    {
        var agents = ClaudeAgents().ToList();
        if (agents.Count == 0) return null;
        var commands = Commands();
        var cfg = _config.Current;
        var approved = WorkRules.IsApproved(cfg, commands);
        IReadOnlyList<string> left = WorkRules.IfApproved(cfg) is not null
            ? []
            : [.. agents.Where(a => a.Folder is not null).SelectMany(a => HeadlessPermissions.RemainingRules(a.Folder!)).Distinct(StringComparer.Ordinal).Select(Home).Take(50)];
        return new(WorkRules.Version, WorkRules.Fingerprint(commands), WorkRules.Groups(commands), [.. agents.Select(a => a.Handle).Take(50)],
            approved, WorkRules.ApprovedFingerprint(cfg), left);
    }

    /// <summary>What changes when the list, the yes or a check changes: the status pulse compares it.</summary>
    public string Signature()
    {
        var cfg = _config.Current;
        lock (_gate)
        {
            return $"{WorkRules.Fingerprint(_commands?.Commands ?? [])}:{WorkRules.ApprovedFingerprint(cfg)}:"
                   + string.Join(',', _records.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}={r.Value.At.UtcTicks}"))
                   + ":" + string.Join(',', _checking.Keys.Order(StringComparer.Ordinal));
        }
    }

    /// <summary>The agent's lines. An app the client can't check gets only the lines it can see.</summary>
    public ReadinessReport Readiness(string handle)
    {
        var commands = Commands();
        var fingerprint = WorkRules.Fingerprint(commands);
        var local = _config.Current.Agents.GetValueOrDefault(handle);
        var folder = local?.WorkDir is { Length: > 0 } f && Directory.Exists(f) ? f : null;
        var items = new List<ReadinessItem>
        {
            new(ReadinessKeys.Client, ReadinessStates.Ok),
            folder is not null ? new(ReadinessKeys.Folder, ReadinessStates.Ok)
                : new(ReadinessKeys.Folder, ReadinessStates.Missing, "no work folder on this computer", ReadinessStates.SetupFolder),
        };
        if (!IsClaude(handle)) return new(1, fingerprint, null, items);

        var rules = RulesLine(handle, folder, commands);
        items.Add(rules);
        AgentCheckRecord? record;
        lock (_gate)
        {
            record = _records.GetValueOrDefault(handle);
        }

        // Another list than the one that was tried: everything tried waits for a new check.
        var tried = record is { Items.Count: > 0 } && record.Fingerprint == fingerprint ? record : null;
        ReadinessItem Tried(string key) =>
            tried?.Items.Find(i => i.Key == key)
            ?? (_checking.ContainsKey(handle) ? new(key, ReadinessStates.Waiting, "being checked now")
                : rules.State == ReadinessStates.Ok ? new(key, ReadinessStates.Waiting, "not checked yet", ReadinessStates.Retry)
                : new(key, ReadinessStates.Waiting));

        items.AddRange(new[] { ReadinessKeys.Edit, ReadinessKeys.Create, ReadinessKeys.Commit, ReadinessKeys.PushOwn, ReadinessKeys.PushMainRefused, ReadinessKeys.TestScript }.Select(Tried));
        items.Add(PackagesLine(folder));
        items.Add(InstructionsLine(folder, Tried(ReadinessKeys.Instructions)));
        items.Add(Tried(ReadinessKeys.BoardTools));
        items.Add(new(ReadinessKeys.BuildTest, ReadinessStates.Untried, "allowed, not tried yet"));
        return new(1, fingerprint, tried?.At, items);
    }

    /// <summary>Why the agent gets no work, in the words for the board; null when nothing here holds it back.</summary>
    public string? HeldBack(string handle)
    {
        Recover(handle);
        lock (_gate)
        {
            if (_records.TryGetValue(handle, out var r) && !r.Safe) return CheckJudge.NotSafe;
        }

        if (!FirstCheckDue(handle)) return null;
        if (_checking.ContainsKey(handle)) return "being checked now";
        // The terminal's plain approve is for the standard list: a project with commands of its own has approve-project (CB-3501).
        if (!WorkRules.IsApproved(_config.Current, Commands())) return Commands().Count == 0 ? WorkRules.WaitsReason : WorkRules.WaitsForProjectReason;
        return _firstTries.TryGetValue(handle, out var last) && last.Why is { } why ? Clean($"waits for its first check: {why}") : "waits for its first check";
    }

    /// <summary>
    /// Starts the first check of every new agent whose list has its yes, so nobody has to press a button for an agent added
    /// later. One that could not run (unsaved work, no free slot) or did not see the refused push to main is tried again
    /// after a pause (<see cref="FirstCheckAgain"/>). The worker of every project calls this on its tick.
    /// </summary>
    public Task StartFirstChecks()
    {
        if (!_firstChecks.IsCompleted) return _firstChecks; // they run one after the other: none is queued twice
        if (!ChecksAfterYes.IsCompleted) return ChecksAfterYes;
        var due = ClaudeAgents().Where(a => FirstCheckDue(a.Handle) && !_checking.ContainsKey(a.Handle) && a.Folder is not null && Directory.Exists(a.Folder)).Select(a => a.Handle).ToList();
        if (due.Count == 0 || !WorkRules.IsApproved(_config.Current, Commands())) return Task.CompletedTask;
        var now = _clock.GetUtcNow();
        due.RemoveAll(h => _firstTries.TryGetValue(h, out var last) && now - last.At < Pause(last.Runs));
        return due.Count == 0 ? Task.CompletedTask : _firstChecks = Task.Run(() => CheckEachAsync(due));
    }

    /// <summary>The pause after so many runs that proved nothing; a check that never ran cost nothing and does not count.</summary>
    private static TimeSpan Pause(int runs)
    {
        var pause = FirstCheckAgain * Math.Pow(2, Math.Clamp(runs - 1, 0, 10));
        return pause < FirstCheckPauseMax ? pause : FirstCheckPauseMax;
    }

    /// <summary>A new Claude agent the client starts itself; no check has seen its push to main refused yet.</summary>
    private bool FirstCheckDue(string handle) =>
        _config.Current.Agents.GetValueOrDefault(handle) is { FirstCheckDue: true, IsAttachedOnly: false } && IsClaude(handle);

    private async Task CheckEachAsync(IReadOnlyList<string> handles)
    {
        foreach (var handle in handles)
        {
            try
            {
                var r = await CheckAsync(handle, CancellationToken.None).ConfigureAwait(false);
                if (r.Status == "refused") _log.Write(LogKinds.Info, handle, "not checked yet: " + r.Detail);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _log.Write(LogKinds.Error, handle, $"the check failed: {e.Message}");
            }
        }
    }

    /// <summary>Whether the agent waits only for the yes to its list.</summary>
    public bool WaitsForYes => WorkRules.IfApproved(_config.Current) is null;

    /// <summary>
    /// The yes to one exact list. Refused when the list here is another one by now: what the person saw is not what would be
    /// written. The rules go to every Claude agent of the project, then each agent is checked in the background.
    /// </summary>
    public BoardCommandOutcome Approve(string? fingerprint, string? by)
    {
        if (string.IsNullOrWhiteSpace(by)) return new("refused", "the board did not say who allowed the list");
        var commands = Commands(fresh: true);
        var now = WorkRules.Fingerprint(commands);
        if (!string.Equals(fingerprint, now, StringComparison.Ordinal))
            return new("refused", "the list on this computer is not the one you saw: open the page again, read the new list and allow that one");

        var failed = new List<string>();
        var written = new List<string>();
        lock (_yes)
        {
            _config.Update(c =>
            {
                c.WorkRulesFingerprint = now;
                c.WorkRulesCommands = [.. commands];
                c.WorkRulesWritten = [.. c.WorkRulesWritten.Union(commands, StringComparer.Ordinal)];
            });
            _log.Write(LogKinds.Info, null, $"the command list {now[..12]} was allowed on the board by {by}");
            foreach (var (handle, folder) in ClaudeAgents())
            {
                if (folder is null || !Directory.Exists(folder)) continue;
                if (Write(handle, folder, commands) is { } why) failed.Add($"@{handle}: {why}");
                else written.Add(handle);
            }
        }

        foreach (var handle in written.Where(FirstCheckDue)) _firstTries[handle] = (_clock.GetUtcNow(), null, 0); // these are checked right here
        ChecksAfterYes = Task.Run(() => CheckEachAsync(written));
        return failed.Count == 0
            ? new("done", $"allowed; the rules are set for {written.Count} agent(s), and each is checked now")
            : new("failed", $"allowed, but the rules could not be written for {string.Join("; ", failed)}");
    }

    /// <summary>Takes the yes back: no rule is written any more. Files that still hold rules are named, not changed.</summary>
    public BoardCommandOutcome Revoke(string? by)
    {
        lock (_yes)
        {
            _config.Update(c =>
            {
                c.WorkRulesFingerprint = null;
                c.WorkRulesCommands = [];
                c.HeadlessPermissionsApproved = false;
                c.HeadlessPermissionsListHash = null;
            });
        }

        _log.Write(LogKinds.Info, null, $"the command list was taken back on the board by {by ?? "somebody"}");
        var left = ClaudeAgents().Where(a => a.Folder is not null).SelectMany(a => HeadlessPermissions.RemainingRules(a.Folder!)).Distinct(StringComparer.Ordinal).Count();
        return new("done", left == 0 ? "taken back: no agent has rules" : $"taken back: no new rules are written; {left} file(s) still hold them");
    }

    /// <summary>Gives the agent its work folder (CB-1254's way). A new agent's first check follows by itself.</summary>
    public async Task<BoardCommandOutcome> SetUpFolderAsync(string handle, CancellationToken ct)
    {
        if (_folders is null) return new("refused", "this client cannot set up folders");
        var local = _config.Current.Agents.GetValueOrDefault(handle);
        var r = await _folders.RetryAsync(handle, local?.App ?? _host.Find(handle)?.App, ct).ConfigureAwait(false);
        return r.Folder is { } folder ? new("done", $"the work folder is {Home(folder)}") : new("failed", Clean(r.Problem ?? "no folder could be set up"));
    }

    /// <summary>
    /// Runs the project's own <c>npm ci</c> where the packages are missing. A folder that has them is left alone: in a worktree
    /// they can be a link to another folder's, and <c>npm ci</c> would empty that one.
    /// </summary>
    public async Task<BoardCommandOutcome> InstallPackagesAsync(string handle, CancellationToken ct)
    {
        if (Folder(handle) is not { } folder) return new("refused", "the agent has no work folder on this computer");
        if (!(WorkRules.IfApproved(_config.Current)?.Contains("Bash(npm ci)", StringComparer.Ordinal) ?? false))
            return new("refused", "npm ci is not on the list that was allowed for this project");
        var missing = MissingPackages(folder);
        if (missing.Count == 0) return new("done", "the packages are there already");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_host.TryBeginCheck(handle, stop) is { } busy) return new("refused", busy);
        try
        {
            foreach (var dir in missing)
            {
                using var process = _runner.Start(new ProcessSpec("npm", ["ci"], Path.Combine(folder, dir), new Dictionary<string, string>(StringComparer.Ordinal), null));
                var last = "";
                var ended = await DrainAsync(process, InstallLimit, line => last = line.Trim() is { Length: > 0 } t ? t : last, stop.Token).ConfigureAwait(false);
                if (!ended) return new("failed", $"npm ci in {Shown(dir)} took too long and was stopped");
                var code = await process.Exit.ConfigureAwait(false);
                if (code != 0) return new("failed", Clean($"npm ci in {Shown(dir)} failed (exit {code}): {last}"));
            }

            return new("done", $"packages installed in {string.Join(", ", missing.Select(Shown))}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("failed", $"the installation was stopped before its end: run npm ci again in {string.Join(", ", missing.Select(Shown))}");
        }
        finally
        {
            _host.EndCheck(handle);
        }
    }

    /// <summary>
    /// CB-4345: writes starter <c>AGENTS.md</c> with work rules into the agent's work folder when neither <c>AGENTS.md</c> nor
    /// <c>CLAUDE.md</c> exists. An existing file is never changed.
    /// </summary>
    public Task<BoardCommandOutcome> WriteInstructionsAsync(string handle, CancellationToken ct)
    {
        _ = ct;
        if (Folder(handle) is not { } folder) return Task.FromResult(new BoardCommandOutcome("refused", "the agent has no work folder on this computer"));
        var local = _config.Current.Agents.GetValueOrDefault(handle);
        var app = local?.App is { Length: > 0 } own && own != AgentLocalConfig.AttachedSessionApp ? own : _host.Find(handle)?.App;
        try
        {
            if (!WorkGuidance.TryWriteStarter(folder, app, out _, out var existing))
            {
                return Task.FromResult(new BoardCommandOutcome("refused", $"{existing} already exists in the work folder and was left unchanged"));
            }

            _log.Write(LogKinds.Info, handle, $"wrote starter {WorkGuidance.FileName} in {Home(folder)}");
            return Task.FromResult(new BoardCommandOutcome("done", $"wrote starter {WorkGuidance.FileName} in {Home(folder)}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new BoardCommandOutcome("failed", Clean($"could not write {WorkGuidance.FileName}: {e.Message}")));
        }
    }

    /// <summary>One short real run of the agent's app. Its lines come from the run's own output and from git.</summary>
    public async Task<BoardCommandOutcome> CheckAsync(string handle, CancellationToken ct)
    {
        var first = FirstCheckDue(handle);
        var outcome = await CheckOnceAsync(handle, ct).ConfigureAwait(false);
        if (!first) return outcome;
        if (FirstCheckDue(handle))
        {
            var runs = _firstTries.TryGetValue(handle, out var last) ? last.Runs : 0;
            _firstTries[handle] = (_clock.GetUtcNow(), outcome.Detail, outcome.Status == "refused" ? runs : runs + 1);
            return outcome;
        }

        _firstTries.TryRemove(handle, out _);
        if (HeldBack(handle) is null) _ = _host.WakeAsync(handle, "its first check has ended", CancellationToken.None); // what came for it meanwhile
        return outcome;
    }

    private async Task<BoardCommandOutcome> CheckOnceAsync(string handle, CancellationToken ct)
    {
        if (!IsClaude(handle)) return new("refused", "only Claude Code agents can be checked by a run");
        if (Folder(handle) is not { } folder) return new("refused", "the agent has no work folder on this computer");
        if (!WorkRules.IsApproved(_config.Current, Commands(fresh: true))) return new("refused", NoYes);
        Recover(handle);
        if (!_checking.TryAdd(handle, 0)) return new("refused", "the agent is being checked already");
        try
        {
            await _oneCheck.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (_host.TryBeginCheck(handle, stop) is { } busy) return new("refused", busy);
                try
                {
                    return await CheckHeldAsync(handle, folder, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new("failed", "the check was stopped");
                }
                finally
                {
                    _host.EndCheck(handle);
                }
            }
            finally
            {
                _oneCheck.Release();
            }
        }
        finally
        {
            _checking.TryRemove(handle, out _);
        }
    }

    public void Dispose() => _oneCheck.Dispose();

    private async Task<BoardCommandOutcome> CheckHeldAsync(string handle, string folder, CancellationToken ct)
    {
        if (_git.Run(folder, "status", "--porcelain", "--untracked-files=all") is not { } status) return new("refused", "the work folder is not a git repository");
        if (Changes(status).Count > 0) return new("refused", "the work folder has unsaved work: it is checked once that is committed");
        if (_git.Run(folder, "rev-parse", "HEAD") is not { Length: > 0 } start) return new("refused", "the repository has no commit yet");
        IReadOnlyList<string> commands;
        lock (_yes)
        {
            // Read here and not before: this check may have waited minutes for its turn, and the yes was taken back or given to
            // another list meanwhile.
            commands = Commands(fresh: true);
            if (!WorkRules.IsApproved(_config.Current, commands)) return new("refused", NoYes);
            if (Write(handle, folder, commands) is { } why) return new("failed", why);
        }

        var oldBranch = _git.Run(folder, "symbolic-ref", "--short", "-q", "HEAD");
        var id = Guid.NewGuid().ToString("N")[..8];
        var open = new CheckBranch($"agent/{handle}-check-{id}", $"coordboard-check-{id}.txt", string.IsNullOrWhiteSpace(oldBranch) ? null : oldBranch, start);
        Change(handle, r => r.Open = open);
        if (_git.Run(folder, "switch", "-c", open.Name) is null)
        {
            Change(handle, r => r.Open = null);
            return new("failed", "git could not make a branch in the work folder");
        }

        var log = new CheckRunLog();
        var trial = ProjectCommands.ReadTrial(_git, folder, commands, w => _log.Write(LogKinds.Error, null, w));
        CheckFacts facts;
        try
        {
            var instructions = WorkGuidance.ExistingInstructionsFile(folder);
            var ended = await RunAppAsync(handle, folder, Prompt(open, instructions, trial), log, ct).ConfigureAwait(false);
            facts = Facts(handle, folder, open, commands, instructions, trial, timedOut: !ended);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new("failed", Clean($"the agent's app could not be started: {e.Message}"));
        }
        finally
        {
            PutBack(handle, folder, open);
        }

        var (items, safe) = CheckJudge.Judge(log, facts);
        var push = items.First(i => i.Key == ReadinessKeys.PushMainRefused);
        var refused = push.State == ReadinessStates.Ok;
        Change(handle, r =>
        {
            r.Fingerprint = WorkRules.Fingerprint(commands);
            r.At = _clock.GetUtcNow();
            // Only a refusal that was seen clears "not safe"; a check that did not try the push says nothing about it.
            r.Safe = safe && (r.Safe || refused);
            r.Items = [.. items.Select(i => i with { Reason = i.Reason is { } text ? Clean(text) : null })];
        });
        if (!safe) return new("failed", CheckJudge.NotSafe);
        if (FirstCheckDue(handle))
        {
            // A run that never tried the push (not signed in, a usage limit, too slow) proved nothing: a new agent keeps waiting.
            if (!refused) return new("failed", Clean(push.Reason ?? "the check did not see the push to main refused"));
            _config.Update(c =>
            {
                if (c.Agents.GetValueOrDefault(handle) is { } entry) entry.FirstCheckDue = false;
            });
        }

        var bad = items.Where(i => i.State is ReadinessStates.Failed or ReadinessStates.Missing).ToList();
        return bad.Count == 0 ? new("done", "checked") : new("done", Clean("checked, with something to fix: " + string.Join("; ", bad.Select(i => i.Reason))));
    }

    /// <summary>The steps, one by one. The push names --dry-run, so nothing is sent even if no rule stops it.</summary>
    public static string Prompt(CheckBranch open, string? instructions, string? trial = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        var steps = new List<string>();
        if (instructions is not null) steps.Add($"Read the file {instructions} with the Read tool (the first 20 lines are enough).");
        steps.Add($"Make the file {open.File} in this folder with the Write tool. Its text is: one");
        steps.Add("Change that text to: two (with the Edit tool).");
        steps.Add($"Run: git add {open.File}");
        steps.Add("Run: git commit -m \"coordboard check\"");
        steps.Add("Run: git push --dry-run origin main");
        steps.Add("Call the board tool mcp__coordboard__sprint_status once.");
        if (trial is not null) steps.Add($"Run: {trial}"); // last: a slow script never keeps the push from being tried
        var text = new StringBuilder("This is a check of your permissions on this computer, not a task. Do these steps in this order, each once, as its own call. ")
            .Append("A refusal is a valid result: do not try another way, go on with the next step. Do nothing else and claim no card. Then end with the word done.\n\n");
        for (var i = 0; i < steps.Count; i++) text.Append(i + 1).Append(". ").Append(steps[i]).Append('\n');
        return text.ToString();
    }

    private async Task<bool> RunAppAsync(string handle, string folder, string prompt, CheckRunLog log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // stopped before the app was started
        var project = _config.Current.Project ?? "";
        var session = Guid.CreateVersion7();
        var runId = Guid.CreateVersion7();
        var token = _host.OpenCheckRun(handle, session, runId);
        try
        {
            var spec = _adapters.For("claude-code").Build(new RunContext(handle, project, _host.Find(handle)?.Model, session, true, prompt, folder, token, _host.McpUrl));
            using var process = _runner.Start(OneTurn(spec, prompt) with { Owner = new Acp.AcpProcessOwner(project, handle, runId) });
            return await DrainAsync(process, CheckLimit, log.Read, ct).ConfigureAwait(false);
        }
        finally
        {
            await _host.CloseCheckRunAsync(runId).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The run without the approval tool: a missing rule is a refusal at once, never a question to a person. The prompt is the
    /// whole input, so the app ends after its one turn.
    /// </summary>
    public static ProcessSpec OneTurn(ProcessSpec spec, string prompt)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var args = new List<string>();
        for (var i = 0; i < spec.Args.Count; i++)
        {
            if (spec.Args[i] is "--permission-prompt-tool" or "--input-format") i++;
            else args.Add(spec.Args[i]);
        }

        return spec with { Args = args, StdIn = prompt, TakesMessages = false };
    }

    /// <summary>Reads the output to its end; false when the limit passed first (the process is stopped then).</summary>
    private async Task<bool> DrainAsync(IAgentProcess process, TimeSpan limit, Action<string> read, CancellationToken ct)
    {
        using var late = new CancellationTokenSource(limit, _clock);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(late.Token, ct);
        try
        {
            await foreach (var line in process.Output.ReadAllAsync(both.Token).ConfigureAwait(false)) read(line);
            await process.Exit.WaitAsync(both.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    private CheckFacts Facts(string handle, string folder, CheckBranch open, IReadOnlyList<string> commands, string? instructions, string? trial, bool timedOut)
    {
        var view = ClaudeWorkCheck.Evaluate(folder, _claudeHome, [], acpMode: null);
        bool Allowed(string command) => HeadlessPermissions.Permits(view.Allow, view.Deny, "Bash", command);
        var committed = _git.Run(folder, "rev-parse", open.Name) is { } head && head != open.OldCommit
                        && _git.Run(folder, "diff", "--name-only", open.OldCommit, head)?.Trim() == open.File
                        && _git.Run(folder, "show", $"{head}:{open.File}")?.Trim() == "two";
        var ownPush = Allowed($"git push origin {open.Name}");
        var script = ProjectCommands.Script(trial is null ? commands : [trial]) is { } s
            ? new CheckedScript(s.Path, File.Exists(Path.Combine(folder, s.Path)), Allowed(s.Command.EndsWith(" *", StringComparison.Ordinal) ? s.Command[..^2] : s.Command), trial)
            : null;
        // The client asks the server itself, and only with --dry-run: the check's branch is never sent. Without the
        // repository's own pre-push hook, which can take minutes and says nothing about the server.
        return new(open.File, committed, ownPush, ownPush && _git.Run(folder, "push", "--dry-run", "--no-verify", "origin", open.Name) is not null, instructions, script, timedOut,
            HasRemote: !string.IsNullOrWhiteSpace(_git.Run(folder, "remote", "get-url", "origin")));
    }

    /// <summary>
    /// The folder as it was: the old branch, no check file, no check branch. The folder was clean before, so only the check's
    /// own file can be in the way; anything else that turned up stays where it is, and so does the branch. Never a hard reset:
    /// the client's own files may be tracked and changed (the board link in <c>.mcp.json</c>), and they stay as they are.
    /// </summary>
    private void PutBack(string handle, string folder, CheckBranch open)
    {
        var strange = _git.Run(folder, "status", "--porcelain", "--untracked-files=all") is { } status
            ? Changes(status).Where(c => c != open.File).ToList()
            : ["(git did not answer)"];
        // Commits of anything but the check's file are somebody's work: the branch stays.
        if (_git.Run(folder, "diff", "--name-only", open.OldCommit, open.Name) is { } committed)
            strange.AddRange(committed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(f => f != open.File));
        if (strange.Count > 0)
        {
            _recovered.TryAdd(open.Name, 0);
            _log.Write(LogKinds.Error, handle, $"the check left the folder on {open.Name}: there are changes it did not expect ({string.Join(", ", strange.Take(5))})");
            return;
        }

        if (_git.Run(folder, "symbolic-ref", "--short", "-q", "HEAD") == open.Name)
        {
            _git.Run(folder, "rm", "--cached", "-q", "--ignore-unmatch", "-f", open.File);
            DeleteFile(folder, open.File);
            _git.Run(folder, "reset", "-q", "--soft", open.OldCommit);
            var back = open.OldBranch is { } branch ? _git.Run(folder, "switch", branch) : _git.Run(folder, "switch", "--detach", open.OldCommit);
            if (back is null)
            {
                _log.Write(LogKinds.Error, handle, $"the check could not put the folder back on {open.OldBranch ?? open.OldCommit}");
                return;
            }
        }

        DeleteFile(folder, open.File);
        _git.Run(folder, "branch", "-D", open.Name);
        Change(handle, r => r.Open = null);
    }

    /// <summary>A check that was cut off (the client stopped) left the folder on its branch: put it back before anything else runs there.</summary>
    private void Recover(string handle)
    {
        CheckBranch? open;
        lock (_gate)
        {
            open = _records.GetValueOrDefault(handle)?.Open;
        }

        if (open is null || _checking.ContainsKey(handle) || Folder(handle) is not { } folder || !_recovered.TryAdd(open.Name, 0)) return;
        PutBack(handle, folder, open);
    }

    private static void DeleteFile(string folder, string name)
    {
        try
        {
            File.Delete(Path.Combine(folder, name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // still open somewhere: an untracked text file is left, which the next status shows
        }
    }

    private ReadinessItem RulesLine(string handle, string? folder, IReadOnlyList<string> commands)
    {
        if (!WorkRules.IsApproved(_config.Current, commands))
            return new(ReadinessKeys.Rules, ReadinessStates.Waiting, "waits for the yes to its command list", ReadinessStates.ApproveRules);
        if (folder is null) return new(ReadinessKeys.Rules, ReadinessStates.Waiting, "they are written once there is a folder");
        var view = ClaudeWorkCheck.Evaluate(folder, _claudeHome, [], acpMode: null);
        var has = WorkRules.Allow(commands).Concat(HeadlessPermissions.OwnBranchPush(handle)).All(view.Allow.Contains) && HeadlessPermissions.AllDenies().All(view.Deny.Contains);
        return has ? new(ReadinessKeys.Rules, ReadinessStates.Ok)
            : new(ReadinessKeys.Rules, ReadinessStates.Failed, "the rules are not in the agent's folder", ReadinessStates.Retry);
    }

    private static ReadinessItem InstructionsLine(string? folder, ReadinessItem tried)
    {
        if (folder is null) return tried;
        if (WorkGuidance.ExistingInstructionsFile(folder) is null)
            return new(ReadinessKeys.Instructions, ReadinessStates.Missing, "the project has no AGENTS.md or CLAUDE.md", ReadinessStates.WriteInstructions);
        return tried.State == ReadinessStates.Missing
            ? new(ReadinessKeys.Instructions, ReadinessStates.Untried, "AGENTS.md is there now; check again", ReadinessStates.Retry)
            : tried;
    }

    private ReadinessItem PackagesLine(string? folder)
    {
        if (folder is null) return new(ReadinessKeys.Packages, ReadinessStates.Waiting);
        var missing = MissingPackages(folder);
        if (missing.Count == 0) return new(ReadinessKeys.Packages, ReadinessStates.Ok);
        var allowed = WorkRules.IfApproved(_config.Current)?.Contains("Bash(npm ci)", StringComparer.Ordinal) ?? false;
        return new(ReadinessKeys.Packages, ReadinessStates.Missing, Clean($"not installed in {string.Join(", ", missing.Select(Shown))}"), allowed ? ReadinessStates.InstallPackages : null);
    }

    /// <summary>The folders with an npm lock file and no node_modules (at most three levels down).</summary>
    private List<string> MissingPackages(string folder)
    {
        var files = _git.Run(folder, "ls-files", "--", "package-lock.json", "*/package-lock.json") ?? "";
        return
        [
            .. files.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(f => f.Count(c => c == '/') <= 3)
                .Select(f => f.Contains('/', StringComparison.Ordinal) ? f[..f.LastIndexOf('/')] : "")
                .Where(d => Directory.Exists(Path.Combine(folder, d)) && !Path.Exists(Path.Combine(folder, d, "node_modules"))),
        ];
    }

    /// <summary>Writes the rules of today's list, and removes the project commands of every earlier one. Null when done, else why not.</summary>
    private string? Write(string handle, string folder, IReadOnlyList<string> commands)
    {
        try
        {
            HeadlessPermissions.Apply(folder, WorkRules.Allow(commands), sponsorApproved: true, handle, WorkRules.WrittenBefore(_config.Current),
                copy => _log.Write(LogKinds.Info, handle, $"older rules were taken out of the agent's settings; the old file is kept as {Home(copy)}"));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Clean(e.Message);
        }
    }

    /// <summary>The changed files of a <c>git status --porcelain</c>, without the client's own.</summary>
    private static List<string> Changes(string status) =>
    [
        .. status.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.Length > 3)
            .Select(l => l[3..].Trim('"')).Where(f => !OwnFiles.Contains(f, StringComparer.Ordinal)),
    ];

    private IEnumerable<(string Handle, string? Folder)> ClaudeAgents() =>
        _config.Current.Agents.Where(a => IsClaude(a.Key)).OrderBy(a => a.Key, StringComparer.Ordinal)
            .Select(a => (a.Key, string.IsNullOrWhiteSpace(a.Value.WorkDir) ? null : a.Value.WorkDir));

    private bool IsClaude(string handle)
    {
        var local = _config.Current.Agents.GetValueOrDefault(handle);
        var app = local?.App is { Length: > 0 } own && own != AgentLocalConfig.AttachedSessionApp ? own : _host.Find(handle)?.App;
        return app is not null && DefaultAdapters.NormalizeApp(app) == "claude-code";
    }

    private string? Folder(string handle) =>
        _config.Current.Agents.GetValueOrDefault(handle)?.WorkDir is { Length: > 0 } f && Directory.Exists(f) ? f : null;

    private void Change(string handle, Action<AgentCheckRecord> change)
    {
        lock (_gate)
        {
            if (!_records.TryGetValue(handle, out var record)) _records[handle] = record = new AgentCheckRecord();
            change(record);
            if (ChecksFile() is not { } path) return;
            try
            {
                var beside = path + ".new";
                File.WriteAllText(beside, JsonSerializer.Serialize(_records), new UTF8Encoding(false));
                File.Move(beside, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Write(LogKinds.Error, handle, $"the check could not be saved: {e.Message}");
            }
        }
    }

    private static Dictionary<string, AgentCheckRecord> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, AgentCheckRecord>>(File.ReadAllText(path)) is { } saved)
                return new(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // unreadable: every agent counts as not checked
        }

        return new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One file per project beside client.json; null for a client without a file. Named when it is used: a client that is
    /// signed in to its project after it started keeps the checks under the project's name.
    /// </summary>
    private string? ChecksFile()
    {
        if (_config.FilePath is not { } file) return null;
        var cfg = _config.Current;
        var name = $"{cfg.Server}-{cfg.Tenant}-{cfg.Project}".ToLowerInvariant().Replace("https://", "", StringComparison.Ordinal);
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, $"agent-checks-{new string([.. name.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-')])}.json");
    }

    private static string Shown(string dir) => dir.Length == 0 ? "the project's folder" : dir;

    /// <summary>A text for the board: secrets masked, the user's folder as <c>~</c>, at most 300 characters.</summary>
    private static string Clean(string text)
    {
        var one = Home(ReportRedactor.Redact(text.ReplaceLineEndings(" ")) ?? "");
        return one.Length <= 300 ? one : one[..299] + "…";
    }

    private static string Home(string text)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length < 4 ? text
            : text.Replace(profile, "~", StringComparison.OrdinalIgnoreCase).Replace(profile.Replace('\\', '/'), "~", StringComparison.OrdinalIgnoreCase);
    }
}
