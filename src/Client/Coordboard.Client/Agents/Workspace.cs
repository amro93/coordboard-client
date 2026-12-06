using System.Collections.Concurrent;
using System.Diagnostics;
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

    /// <summary>True when the commit exists in the repository at <paramref name="dir"/>.</summary>
    bool HasCommit(string dir, string hash);

    /// <summary>The trunk: its branch name (main), the ref to test against and its head; null when none.</summary>
    (string Branch, string Ref, string Head)? Trunk(string dir);

    /// <summary>True when the commit is on <paramref name="trunkRef"/> (git merge-base --is-ancestor).</summary>
    bool IsOnTrunk(string dir, string hash, string trunkRef);

    /// <summary>CB-357: the checked-out branch (null when detached, not a repository, or unknown).</summary>
    string? Branch(string dir) => null;
}

public sealed class GitWorkspaceProbe : IWorkspaceProbe
{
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
            var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(dir);
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            if (!p.WaitForExit(10_000))
            {
                p.Kill(true);
                return null;
            }

            return p.ExitCode == 0 ? output.Trim() : null;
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
                if (!facts.Repo) log.Write(LogKinds.Info, handle, $"workspace {local.WorkDir} has no git repository with commits: the board will not offer it merges");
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
