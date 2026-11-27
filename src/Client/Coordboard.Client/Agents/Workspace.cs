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
/// card's commits exist in the agent's workspace. A missing commit refuses the call locally, naming what is missing.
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
        log.Write(LogKinds.Info, handle, $"merge preflight refused {commits.Card}: missing {string.Join(", ", missing)}");
        return $"{handle}'s folder {local.WorkDir} doesn't have {string.Join(", ", missing)}, which merging {commits.Card} needs. " +
               "Fetch them first (git fetch), or leave the merge to an integrator whose folder has them. merge_claim was not sent.";
    }
}
