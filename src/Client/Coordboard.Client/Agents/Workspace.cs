using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>What git says about an agent's folder: a repository with commits, its remote and its HEAD.</summary>
public sealed record WorkspaceFacts(bool Repo, string? Remote, string? Head);

/// <summary>Reads an agent's workspace with git (SOP 17 "Who can merge", CB-97). Replaceable for tests.</summary>
public interface IWorkspaceProbe
{
    WorkspaceFacts Probe(string dir);

    /// <summary>CB-1708: true when the folder exists (test probes say yes unless a test says otherwise).</summary>
    bool FolderExists(string dir) => true;

    /// <summary>True when the commit exists in the repository at <paramref name="dir"/>.</summary>
    bool HasCommit(string dir, string hash);

    /// <summary>The trunk: its branch name (main), the ref to test against and its head; null when none.</summary>
    (string Branch, string Ref, string Head)? Trunk(string dir);

    /// <summary>True when the commit is on <paramref name="trunkRef"/> (git merge-base --is-ancestor).</summary>
    bool IsOnTrunk(string dir, string hash, string trunkRef);

    /// <summary>CB-357: the checked-out branch (null when detached, not a repository, or unknown).</summary>
    string? Branch(string dir) => null;

    /// <summary>
    /// CB-1262: whether the commit is on the remote (origin): it is a remote branch's tip or in its history. Null when that
    /// can't be told: the commit isn't in this folder, there is no origin, or the remote can't be reached.
    /// </summary>
    bool? IsOnRemote(string dir, string hash) => null;

    /// <summary>
    /// CB-1598: the tip of <paramref name="branch"/> on origin, read live (<c>git ls-remote --heads origin</c>): its full hash,
    /// "" when origin has no such branch, null when that can't be told (no folder, no origin, unreachable).
    /// </summary>
    string? RemoteBranchTip(string dir, string branch) => null;

    /// <summary>
    /// CB-1598: whether <paramref name="hash"/> is in <paramref name="tip"/>'s history (or is it); null when either commit is
    /// not in this folder.
    /// </summary>
    bool? Contains(string dir, string tip, string hash) => null;

    /// <summary>
    /// CB-2866: the local branches under refs/heads/agent/ that have <paramref name="hash"/> in their history, from one git
    /// call however many branches there are; null when that can't be told (no folder, the commit is not in it, git failed).
    /// </summary>
    IEnumerable<string>? AgentBranchesContaining(string dir, string hash) => null;
}

public sealed class GitWorkspaceProbe : IWorkspaceProbe
{
    /// <inheritdoc />
    public bool FolderExists(string dir) => Directory.Exists(dir);

    public WorkspaceFacts Probe(string dir)
    {
        if (!Directory.Exists(dir)) return new WorkspaceFacts(false, null, null);
        // An empty repository (git init, no commits) can't merge anything: rev-parse HEAD fails there.
        var head = Git(dir, "rev-parse", "HEAD");
        if (head is null) return new WorkspaceFacts(false, null, null);
        return new WorkspaceFacts(true, Git(dir, "remote", "get-url", "origin"), head);
    }

    public bool HasCommit(string dir, string hash) =>
        Directory.Exists(dir) && Git(dir, "cat-file", "-e", hash + "^{commit}") is not null;

    /// <summary>Local main, else master, else the remote's default branch: this team commits to the local trunk.</summary>
    public (string Branch, string Ref, string Head)? Trunk(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        foreach (var (branch, rf) in new[] { ("main", "refs/heads/main"), ("master", "refs/heads/master") })
        {
            if (Git(dir, "rev-parse", "--verify", "--quiet", rf) is { } head) return (branch, rf, head);
        }

        if (Git(dir, "rev-parse", "--abbrev-ref", "origin/HEAD") is { } remote && Git(dir, "rev-parse", "--verify", "--quiet", remote) is { } rh)
        {
            var name = remote.StartsWith("origin/", StringComparison.Ordinal) ? remote["origin/".Length..] : remote;
            return (name, remote, rh);
        }

        return null;
    }

    public bool IsOnTrunk(string dir, string hash, string trunkRef) =>
        Directory.Exists(dir) && Git(dir, "merge-base", "--is-ancestor", hash, trunkRef) is not null;

    public string? Branch(string dir) =>
        Directory.Exists(dir) && Git(dir, "rev-parse", "--abbrev-ref", "HEAD") is { Length: > 0 } b && b != "HEAD" ? b : null;

    public string? RemoteBranchTip(string dir, string branch)
    {
        if (!Directory.Exists(dir) || Git(dir, "ls-remote", "--heads", "origin", "refs/heads/" + branch) is not { } line) return null;
        return line.Length == 0 ? "" : line.Split('\t', 2)[0].Trim();
    }

    public bool? Contains(string dir, string tip, string hash)
    {
        if (!Directory.Exists(dir)
            || Git(dir, "rev-parse", "--verify", "--quiet", tip + "^{commit}") is not { Length: > 0 } t
            || Git(dir, "rev-parse", "--verify", "--quiet", hash + "^{commit}") is not { Length: > 0 } h)
        {
            return null;
        }

        // Both commits are here: is-ancestor exits 0 (in the history) or 1 (not), which Git() reads as "" or null.
        return Git(dir, "merge-base", "--is-ancestor", h, t) is not null;
    }

    public IEnumerable<string>? AgentBranchesContaining(string dir, string hash)
    {
        if (!Directory.Exists(dir) || Git(dir, "rev-parse", "--verify", "--quiet", hash + "^{commit}") is not { Length: > 0 } full) return null;
        // CB-1262 style: one call for every branch (--contains), not one per branch.
        if (Git(dir, "for-each-ref", "--contains", full, "--format=%(refname:short)", "refs/heads/agent/") is not { } names) return null;
        return names.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public bool? IsOnRemote(string dir, string hash)
    {
        if (!Directory.Exists(dir) || Git(dir, "rev-parse", "--verify", "--quiet", hash + "^{commit}") is not { Length: > 0 } full) return null;
        // The remote's branch tips, read live: a commit pushed as its branch's tip is one of them. A failed read (no origin,
        // offline, no access) can't tell.
        if (Git(dir, "ls-remote", "--heads", "origin") is not { } heads) return null;
        foreach (var line in heads.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(line.Split('\t', 2)[0], full, StringComparison.OrdinalIgnoreCase)) return true;
        }
        // CB-1262 review: an earlier commit is in a remote branch's history. One git call, whatever the branch count (origin
        // has hundreds; a call per branch took tens of seconds on Windows): a push updates the local tracking ref, so a
        // commit pushed from this folder (or another worktree of its repository) is in some refs/remotes/origin/* branch.
        return Git(dir, "for-each-ref", "--contains", full, "--count=1", "--format=%(refname)", "refs/remotes/origin") is { Length: > 0 };
    }

    /// <summary>CB-496: the commit checked out in <paramref name="dir"/>, or null (no folder, no repository, no commit yet).</summary>
    public static string? Head(string? dir) =>
        dir is not null && Directory.Exists(dir) ? Git(dir, "rev-parse", "HEAD") : null;

    /// <summary>
    /// CB-767: the work in progress in <paramref name="dir"/> for a hand-over note: its branch, last commit and uncommitted
    /// files (at most 10 named). Null when the folder is not a repository.
    /// </summary>
    public static string? WipSummary(string? dir)
    {
        if (dir is null || !Directory.Exists(dir) || Git(dir, "rev-parse", "--is-inside-work-tree") is not "true") return null;
        var branch = Git(dir, "rev-parse", "--abbrev-ref", "HEAD") ?? "?";
        var last = Git(dir, "log", "-1", "--format=%h %s") ?? "no commit yet";
        // Names only (Git trims its output, which would cut a porcelain status column): changed tracked files, then new ones.
        static IEnumerable<string> Lines(string? text) =>
            (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var files = Lines(Git(dir, "diff", "--name-only", "HEAD"))
            .Concat(Lines(Git(dir, "ls-files", "--others", "--exclude-standard"))).Distinct().ToList();
        var shown = files.Count == 0 ? "none" : string.Join(", ", files.Take(10)) + (files.Count > 10 ? $" and {files.Count - 10} more" : "");
        return $"branch {branch}, last commit {last}, {files.Count} uncommitted file(s): {shown}";
    }

    /// <summary>Runs git in <paramref name="dir"/>; the trimmed output on success, null on any failure.</summary>
    private static string? Git(string dir, params string[] args)
    {
        try
        {
            // .NET 11: drains stdout and stderr together (a child flooding stderr cannot deadlock), with a 10 s timeout.
            var psi = new ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                InheritedHandles = [],
            };
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0"; // CB-1262: ls-remote never waits on a credential prompt
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(dir);
            foreach (var a in args) psi.ArgumentList.Add(a);
            var result = Process.RunAndCaptureText(psi, TimeSpan.FromSeconds(10));
            return !result.ExitStatus.Canceled && result.ExitStatus.ExitCode == 0 ? result.StandardOutput.Trim() : null;
        }
#pragma warning disable CA1031 // git missing or not runnable: the workspace counts as unknown
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}

/// <summary>
/// Reports each homed agent's workspace to the board on every sync (CB-97): only a change, or once every 30 minutes.
/// The board offers merges only to agents whose workspace is a repository with commits.
/// </summary>
public sealed class WorkspaceReporter(IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, IWorkspaceProbe probe, TimeProvider clock, ActivityLog log)
{
    public static readonly TimeSpan Refresh = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, (WorkspaceFacts Facts, DateTimeOffset At)> _sent = new(StringComparer.Ordinal);

    public async Task ReportAsync(IEnumerable<string> handles, CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.Project is null) return;
        string? token = null;
        foreach (var handle in handles)
        {
            if (!cfg.Agents.TryGetValue(handle, out var local) || string.IsNullOrWhiteSpace(local.WorkDir)) continue;
            var facts = probe.Probe(local.WorkDir);
            var now = clock.GetUtcNow();
            if (_sent.TryGetValue(handle, out var last) && last.Facts == facts && now - last.At < Refresh) continue;
            try
            {
                token ??= await deviceTokens.GetAsync(ct);
                await api.ReportWorkspaceAsync(token, cfg.Project, handle, new WorkspaceReport(facts.Repo, facts.Remote, facts.Head), ct);
                _sent[handle] = (facts, now);
                if (!facts.Repo) log.Write(LogKinds.Info, handle, $"workspace {local.WorkDir} has no commits yet: make a first commit to let this agent merge");
            }
            catch (Exception e) when (e is ServerApiException or HttpRequestException)
            {
                log.Write(LogKinds.Error, handle, $"workspace report failed: {e.Message}");
            }
        }
    }
}

/// <summary>
/// The client's merge preflight (SOP 17, CB-97): before an agent's merge_claim reaches the board, the client checks that the
/// card's commits exist in the agent's workspace. When none of them is there the call is refused locally, naming what is
/// missing; when only some are missing (stale hashes in older hand-over notes, CB-425) it goes through and the log names them.
/// </summary>
public sealed class MergePreflight(IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, IWorkspaceProbe probe, ActivityLog log)
{
    /// <summary>Why the agent can't claim this merge, or null to let the call through.</summary>
    public async Task<string?> CheckAsync(string handle, string? card, CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.Project is null) return null;
        if (!cfg.Agents.TryGetValue(handle, out var local) || string.IsNullOrWhiteSpace(local.WorkDir))
        {
            return $"{handle} has no workspace folder set on this device (client.json agents.{handle}.workDir), so the client can't check that it holds the commits to merge. merge_claim was not sent.";
        }

        var facts = probe.Probe(local.WorkDir);
        if (!facts.Repo)
        {
            return $"{handle}'s folder {local.WorkDir} is not a git repository with commits: it can't merge. Leave the merge to an integrator whose folder holds the repository. merge_claim was not sent.";
        }

        MergeCommits commits;
        try
        {
            commits = await api.GetMergeCommitsAsync(await deviceTokens.GetAsync(ct), cfg.Project, handle, card, ct);
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException)
        {
            // The board still refuses agents without a repository; let it decide.
            log.Write(LogKinds.Error, handle, $"merge preflight: could not read the card's commits: {e.Message}");
            return null;
        }

        var missing = commits.Commits.Where(h => !probe.HasCommit(local.WorkDir, h)).ToList();
        if (missing.Count == 0) return null;
        if (missing.Count < commits.Commits.Count)
        {
            // CB-425: the card's work is here; the missing hashes come from older hand-over notes (a superseded or mistyped
            // hash, which can't be edited away). The merge cherry-picks only the card-key commits it finds.
            log.Write(LogKinds.Info, handle, $"merge preflight let {commits.Card} through: stale hashes in its notes not in the folder: {string.Join(", ", missing)}");
            return null;
        }

        log.Write(LogKinds.Info, handle, $"merge preflight refused {commits.Card}: missing {string.Join(", ", missing)}");
        return $"{handle}'s folder {local.WorkDir} doesn't have {string.Join(", ", missing)}, which merging {commits.Card} needs. " +
               "Fetch them first (git fetch), or leave the merge to an integrator whose folder has them. merge_claim was not sent.";
    }
}

/// <summary>
/// Already on the trunk (SOP 17, CB-99): on each sync the client takes a homed agent whose workspace holds the repository, asks
/// the board which cards to check (merge queue, merging, or past the merge with no merge recorded) and reports every card whose
/// commits are all on the trunk. The board then records the merge itself: code already on main needs no integrator.
/// </summary>
public sealed class TrunkVerifier(IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, IWorkspaceProbe probe, ActivityLog log)
{
    // Cards already reported with the same commits are not reported again.
    private readonly ConcurrentDictionary<string, string> _reported = new(StringComparer.Ordinal);

    public async Task VerifyAsync(IEnumerable<string> handles, CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.Project is null) return;
        // The first homed agent whose folder is a repository with a trunk does the check.
        foreach (var handle in handles)
        {
            if (!cfg.Agents.TryGetValue(handle, out var local) || string.IsNullOrWhiteSpace(local.WorkDir)) continue;
            if (!probe.Probe(local.WorkDir).Repo || probe.Trunk(local.WorkDir) is not { } trunk) continue;
            await CheckAsync(cfg.Project, handle, local.WorkDir, trunk, ct);
            return;
        }
    }

    private async Task CheckAsync(string project, string handle, string dir, (string Branch, string Ref, string Head) trunk, CancellationToken ct)
    {
        IReadOnlyList<TrunkCandidate> candidates;
        string token;
        try
        {
            token = await deviceTokens.GetAsync(ct);
            candidates = await api.GetTrunkCandidatesAsync(token, project, handle, ct);
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException)
        {
            log.Write(LogKinds.Error, handle, $"trunk check: could not read the cards: {e.Message}");
            return;
        }

        var repo = Path.GetFileName(dir.TrimEnd('/', Path.DirectorySeparatorChar));
        foreach (var c in candidates)
        {
            if (c.Commits.Count == 0) continue;
            var key = string.Join(",", c.Commits.Order(StringComparer.Ordinal));
            if (_reported.TryGetValue(c.Card, out var done) && done == key) continue;
            if (!c.Commits.All(h => probe.HasCommit(dir, h) && probe.IsOnTrunk(dir, h, trunk.Ref))) continue;
            try
            {
                var result = await api.ReportOnTrunkAsync(token, project, handle, new OnTrunkReport(c.Card, trunk.Branch, trunk.Head, repo, c.Commits), ct);
                _reported[c.Card] = key;
                log.Write(LogKinds.Info, handle, $"trunk check: {result}");
            }
            catch (Exception e) when (e is ServerApiException or HttpRequestException)
            {
                log.Write(LogKinds.Error, handle, $"trunk check: {c.Card} not recorded: {e.Message}");
            }
        }
    }
}

/// <summary>
/// CB-1262 (retro action of CB-1171, decisions #94/#95): before an agent's hand-over to code review reaches the board, the
/// client checks that the commits its note names are on GitHub (origin), so a review and a merge never wait on this device
/// being online. A commit this folder has that origin lacks refuses the hand-over locally; anything the client can't tell
/// (no folder, a hash it doesn't have, no origin, GitHub unreachable) lets the call through.
/// </summary>
public sealed partial class HandoverPreflight(ConfigStore config, IWorkspaceProbe probe, ActivityLog log)
{
    /// <summary>CB-2933: what hands a card over on a board that does not say (before it sent handoverStatuses).</summary>
    private static readonly string[] OlderBoard = ["code_review", "review", "handed"];

    /// <summary>
    /// CB-2933: whether a call that sets this status hands the card over. <paramref name="told"/> are the project's own names, as
    /// the board lists them. The status is read as the board reads it: 'Code review' and 'code-review' are one name.
    /// </summary>
    public static bool IsHandover(string status, IReadOnlyList<string>? told)
    {
        ArgumentNullException.ThrowIfNull(status);
        return (told ?? OlderBoard).Contains(status.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_'), StringComparer.Ordinal);
    }

    /// <summary>Why the hand-over can't go yet, or null to let the call through. <paramref name="tool"/> is the call that was not sent.</summary>
    public string? Check(string handle, string? card, string? note, string tool = "task_update")
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        if (!config.Current.Agents.TryGetValue(handle, out var local) || string.IsNullOrWhiteSpace(local.WorkDir)) return null;
        var dir = local.WorkDir;
        var facts = probe.Probe(dir);
        if (!facts.Repo || facts.Head is not { } head) return null;

        // CB-2866: "own" is HEAD's history or one of the agent's own branches (agent/<handle>, agent/<handle>-...); a commit of
        // other work (a joint run's, another agent's) that this folder has but origin lacks is not this agent's to push.
        var unpushed = new List<string>();
        foreach (var hash in Hashes(note))
        {
            var onRemote = probe.IsOnRemote(dir, hash);
            if (onRemote is null)
            {
                log.Write(LogKinds.Info, handle, $"hand-over check: could not tell whether {hash} is on origin; let through");
                continue;
            }
            if (onRemote is true) continue;

            switch (InOwnHistory(dir, head, handle, hash))
            {
                case true: unpushed.Add(hash); break;
                case null: log.Write(LogKinds.Info, handle, $"hand-over check: could not tell whether {hash} is in this branch's history; not named in the refusal"); break;
                case false: log.Write(LogKinds.Info, handle, $"hand-over check: {hash} is not on origin and not in this branch's history; not named in the refusal"); break;
            }
        }
        if (unpushed.Count == 0 && BranchProblem(handle, card, note, dir, head, tool) is { } branchProblem) return branchProblem;
        if (unpushed.Count == 0) return null;

        var branches = OwnBranchesWith(dir, handle, unpushed);
        var push = "git push origin " + (branches.Count == 0 ? $"<your agent/{handle}-... branch>" : string.Join(" ", branches));
        var which = unpushed.Count == 1 ? $"commit {unpushed[0]} is" : $"commits {string.Join(", ", unpushed)} are";
        return $"{card ?? "the card"}: {which} not on GitHub (origin) yet, so the reviewer and the merger can't see {(unpushed.Count == 1 ? "it" : "them")}. " +
               $"Push your own branch first ({push}; decision #94: own agent/{handle}-* branches only, never main, never force), then hand over again. {tool} was not sent.";
    }

    /// <summary>
    /// CB-2933: the agent's own branches that hold the commits, to be named in the push line: the folder's own when it has the
    /// commit, else one that does. Empty when a commit is on none of them: the folder can stand on another agent's branch.
    /// </summary>
    private List<string> OwnBranchesWith(string dir, string handle, List<string> commits)
    {
        var current = probe.Branch(dir);
        var found = new List<string>();
        foreach (var hash in commits)
        {
            var own = (probe.AgentBranchesContaining(dir, hash) ?? []).Where(b => IsOwn(handle, b)).ToList();
            if (own.Count == 0) return [];
            if (!own.Exists(found.Contains)) found.Add(current is not null && own.Contains(current) ? current : own[0]);
        }

        return found;
    }

    /// <summary>
    /// CB-1598 (retro of CB-1569/CB-1573: "commit c48ab804 on agent/kilo-xu-1-home", a branch never pushed): the branches the
    /// note names are checked on origin, live. The agent's own branch (<c>agent/&lt;handle&gt;</c>, <c>agent/&lt;handle&gt;-*</c>)
    /// missing on origin refuses the hand-over even when the commit is not in this folder; any named branch whose origin tip
    /// lacks a named commit this folder has refuses it too (an older tip was pushed). A branch written <c>repo:agent/...</c>
    /// is in another repository and is not checked; origin unreachable lets the call through (logged).
    /// </summary>
    private string? BranchProblem(string handle, string? card, string note, string dir, string head, string tool)
    {
        var hashes = Hashes(note).ToList();
        foreach (var branch in Branches(note))
        {
            var tip = probe.RemoteBranchTip(dir, branch);
            if (tip is null)
            {
                log.Write(LogKinds.Info, handle, $"hand-over check: could not read {branch} on origin; let through");
                continue;
            }

            if (tip.Length == 0)
            {
                if (!IsOwn(handle, branch)) continue; // another agent's branch, or one this agent only mentions
                return $"{card ?? "the card"}: branch {branch} is not on GitHub (origin), so the reviewer and the merger can't see it. " +
                       $"Push it first (git push origin {branch}; decision #94: own agent/{handle}-* branches only, never main, never force), " +
                       $"check that git ls-remote origin {branch} shows the commit you hand over, then hand over again. " +
                       $"If the branch is in another repository, write it as <repo>:{branch}. {tool} was not sent.";
            }

            // CB-2640: a commit the note names that is the branch's tip on origin is the one handed over; the other numbers in the
            // note (a joint run's commit, an earlier round) don't refuse it. An older tip, with no named commit at the tip, still does.
            if (hashes.Any(h => tip.StartsWith(h, StringComparison.OrdinalIgnoreCase))) continue;
            // CB-2866: only the agent's own commits are listed; a commit of other work that origin's tip lacks is not.
            var stale = hashes.Where(h => probe.HasCommit(dir, h) && probe.Contains(dir, tip, h) == false && InOwnHistory(dir, head, handle, h) is true).ToList();
            if (stale.Count > 0)
            {
                return $"{card ?? "the card"}: branch {branch} on GitHub (origin) is at {tip[..Math.Min(8, tip.Length)]}, which does not have " +
                       $"{string.Join(", ", stale)}: push the commit you hand over (git push origin {branch}; never force, use a new " +
                       $"branch name when a rebased push is refused), check it with git ls-remote origin {branch}, then hand over again. {tool} was not sent.";
            }
        }

        return null;
    }

    /// <summary>
    /// CB-2866: whether the commit is in the history of one of the agent's own tips (HEAD or its own branches). Null when no
    /// tip can tell (the commit or the tips are not in this folder), which is not the same as "not in the history".
    /// </summary>
    private bool? InOwnHistory(string dir, string head, string handle, string hash)
    {
        var inHead = probe.Contains(dir, head, hash);
        if (inHead is true) return true;
        // HEAD does not have it: one call asks every agent branch at once (CB-2866 review: a call per branch took minutes).
        if (probe.AgentBranchesContaining(dir, hash) is not { } branches) return null; // could not tell
        return branches.Any(b => IsOwn(handle, b));
    }

    /// <summary>The agent's own branch: agent/&lt;handle&gt; or agent/&lt;handle&gt;-anything (decision #94).</summary>
    private static bool IsOwn(string handle, string branch) =>
        branch.Equals("agent/" + handle, StringComparison.OrdinalIgnoreCase)
        || branch.StartsWith("agent/" + handle + "-", StringComparison.OrdinalIgnoreCase);

    /// <summary>The agent/... branches a note names, without a trailing dot or comma; one written repo:agent/... is skipped.</summary>
    internal static IEnumerable<string> Branches(string note) =>
        BranchPattern().Matches(note).Where(m => m.Index == 0 || note[m.Index - 1] != ':')
            .Select(m => m.Value.TrimEnd('.', ',', ';', ':', ')'))
            .Distinct(StringComparer.Ordinal);

    [GeneratedRegex(@"(?<![\w/.-])agent/[A-Za-z0-9][A-Za-z0-9._/-]*")]
    private static partial Regex BranchPattern();

    /// <summary>The commit hashes a note names: 7 to 40 hex characters with at least one letter (so counts never match).</summary>
    internal static IEnumerable<string> Hashes(string note) =>
        HashPattern().Matches(note).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<![0-9A-Za-z])(?=[0-9]*[a-f])[0-9a-f]{7,40}(?![0-9A-Za-z])")]
    private static partial Regex HashPattern();
}
