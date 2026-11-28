using System.Diagnostics;

namespace Coordboard.Client.Agents;

/// <summary>What a stopped run left in the agent's worktree (CB-363).</summary>
/// <param name="Commit">The WIP commit that keeps the changes; null when they could not be committed (see <paramref name="Why"/>).</param>
/// <param name="Branch">The branch the worktree is on (null when detached).</param>
/// <param name="Files">The changed, added, deleted and untracked paths, as git status lists them.</param>
/// <param name="Why">Why nothing was committed, when <paramref name="Commit"/> is null.</param>
public sealed record Leftovers(string? Commit, string? Branch, IReadOnlyList<string> Files, string? Why)
{
    /// <summary>The paragraph the next run's prompt starts with.</summary>
    public string PromptNote()
    {
        var shown = Files.Count <= 20 ? string.Join(", ", Files) : string.Join(", ", Files.Take(20)) + $" and {Files.Count - 20} more";
        return Commit is not null
            ? $"A previous run stopped with uncommitted changes. The client kept them as WIP commit {Commit[..Math.Min(12, Commit.Length)]} on {Branch} ({Files.Count} file(s): {shown}). Continue from them, or reset them deliberately (git reset --hard {Commit[..Math.Min(12, Commit.Length)]}~1) if they are wrong. Squash or reword the WIP commit before you hand the card over.\n\n"
            : $"A previous run stopped with uncommitted changes in your folder ({Files.Count} file(s): {shown}). They were NOT committed ({Why}). Look at them first: continue from them or reset them deliberately.\n\n";
    }
}

/// <summary>Runs git in a folder: the trimmed output, or null when git fails or is missing.</summary>
public interface IGitCommands
{
    string? Run(string dir, params string[] args);
}

/// <summary>The real git CLI (10 s per command; a failure is null, never an exception).</summary>
public sealed class GitCli : IGitCommands
{
    public string? Run(string dir, params string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        try
        {
            var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(dir);
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(10_000))
            {
                p.Kill(true);
                return null;
            }
            return p.ExitCode == 0 ? stdout.GetAwaiter().GetResult().TrimEnd() : null;
        }
#pragma warning disable CA1031 // git missing or not runnable: treated as "nothing found"
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}

/// <summary>
/// CB-363: before each run of an agent with a git worktree, the client looks for changes a stopped run left behind
/// (a loop stop, the time limit, a pause, a crash). Dirty: everything is committed as
/// <c>WIP &lt;card&gt; (left by run &lt;id&gt;, stopped: &lt;reason&gt;)</c> on the agent's branch, and the next prompt names the commit
/// and the files. The trunk (main or master) and a detached HEAD are never committed to: the prompt then only names the
/// files, and nothing is lost either way.
/// </summary>
public sealed class WorktreeLeftovers(IGitCommands git)
{
    /// <summary>Branches the client never commits to.</summary>
    private static readonly string[] Trunks = ["main", "master", "develop", "trunk"];

    /// <summary>Null when the folder is clean, not a repository, or git is missing.</summary>
    public Leftovers? Keep(string? workDir, string? card, Guid? previousRunId, string? stopReason)
    {
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir)) return null;
        var status = git.Run(workDir, "status", "--porcelain=v1", "--untracked-files=all");
        if (string.IsNullOrWhiteSpace(status)) return null;
        var files = status.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Length > 3 ? l[3..].Trim().Trim('"') : l.Trim())
            .Where(f => f.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (files.Count == 0) return null;

        var branch = git.Run(workDir, "symbolic-ref", "--short", "-q", "HEAD");
        if (string.IsNullOrWhiteSpace(branch)) return new Leftovers(null, null, files, "the folder is on a detached HEAD");
        if (Trunks.Contains(branch, StringComparer.OrdinalIgnoreCase))
            return new Leftovers(null, branch, files, $"the folder is on {branch}, the trunk, which the client never commits to");
        if (git.Run(workDir, "rev-parse", "-q", "--verify", "MERGE_HEAD") is not null
            || git.Run(workDir, "rev-parse", "-q", "--verify", "REBASE_HEAD") is not null)
            return new Leftovers(null, branch, files, "a merge or rebase is in progress in the folder");

        if (git.Run(workDir, "add", "-A") is null) return new Leftovers(null, branch, files, "git add failed");
        var message = $"WIP {card ?? "(no card)"} (left by run {previousRunId?.ToString() ?? "unknown"}, stopped: {Short(stopReason)})";
        // Hooks stay on (never --no-verify); a hook that refuses leaves the changes staged and the prompt says so.
        if (git.Run(workDir, "commit", "-q", "-m", message) is null)
            return new Leftovers(null, branch, files, "git commit failed (a hook or the git identity); the changes are staged");
        var head = git.Run(workDir, "rev-parse", "HEAD");
        return head is null ? new Leftovers(null, branch, files, "the commit could not be read back") : new Leftovers(head, branch, files, null);
    }

    private static string Short(string? reason)
    {
        var r = string.IsNullOrWhiteSpace(reason) ? "unknown" : reason.Replace('\n', ' ').Trim();
        return r.Length <= 120 ? r : r[..120] + "…";
    }
}
