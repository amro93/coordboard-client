using System.Diagnostics;

namespace Coordboard.Client.Agents;

/// <summary>What a stopped run left in the agent's worktree (CB-363).</summary>
/// <param name="Commit">The WIP commit that keeps the changes; null when they could not be committed (see <paramref name="Why"/>).</param>
/// <param name="Branch">The branch the worktree is on (null when detached).</param>
/// <param name="Files">The changed, added, deleted and untracked paths, as git status lists them.</param>
/// <param name="Why">Why nothing was committed, when <paramref name="Commit"/> is null.</param>
/// <param name="Skipped">Files left out of the WIP commit because they look like local config or hold a secret (CB-453).</param>
public sealed record Leftovers(string? Commit, string? Branch, IReadOnlyList<string> Files, string? Why, IReadOnlyList<string>? Skipped = null)
{
    /// <summary>The paragraph the next run's prompt starts with.</summary>
    public string PromptNote()
    {
        var shown = Files.Count <= 20 ? string.Join(", ", Files) : string.Join(", ", Files.Take(20)) + $" and {Files.Count - 20} more";
        var skipped = SkippedNote() is { } s ? $" {s}" : "";
        return Commit is not null
            ? $"A previous run stopped with uncommitted changes. The client kept them as WIP commit {Commit[..Math.Min(12, Commit.Length)]} on {Branch} ({Files.Count} file(s): {shown}).{skipped} Continue from them, or reset them deliberately (git reset --hard {Commit[..Math.Min(12, Commit.Length)]}~1) if they are wrong. Squash or reword the WIP commit before you hand the card over.\n\n"
            : $"A previous run stopped with uncommitted changes in your folder ({Files.Count} file(s): {shown}). They were NOT committed ({Why}).{skipped} Look at them first: continue from them or reset them deliberately.\n\n";
    }

    /// <summary>"Not committed: looks like local config: ..." when files were left out, else null (also for the card note).</summary>
    public string? SkippedNote() =>
        Skipped is { Count: > 0 } s ? $"Not committed, looks like local config or holds a secret: {string.Join(", ", s.Take(20))}{(s.Count > 20 ? $" and {s.Count - 20} more" : "")}." : null;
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
            .Select(l => l.Length > 3 ? l[3..].Trim() : l.Trim())
            .Select(f => f.Contains(" -> ", StringComparison.Ordinal) ? f[(f.IndexOf(" -> ", StringComparison.Ordinal) + 4)..] : f) // a rename: the new path
            .Select(f => f.Trim('"'))
            .Where(f => f.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (files.Count == 0) return null;

        var branch = git.Run(workDir, "symbolic-ref", "--short", "-q", "HEAD");
        if (string.IsNullOrWhiteSpace(branch)) return new Leftovers(null, null, files, "the folder is on a detached HEAD");
        if (Trunks.Contains(branch, StringComparer.OrdinalIgnoreCase))
            return new Leftovers(null, branch, files, $"the folder is on {branch}, the trunk, which the client never commits to");
        if (git.Run(workDir, "rev-parse", "-q", "--verify", "MERGE_HEAD") is not null
            || git.Run(workDir, "rev-parse", "-q", "--verify", "REBASE_HEAD") is not null)
            return new Leftovers(null, branch, files, "a merge or rebase is in progress in the folder");

        // CB-453: never stage local config or a file holding a secret (a link backup such as .mcp.json.bak-x carries the agent's
        // MCP secret since CB-334): stage the rest by path, and name what was left out.
        var skipped = files.Where(f => LooksLocal(workDir, f)).ToList();
        var keep = files.Where(f => !skipped.Contains(f, StringComparer.Ordinal)).ToList();
        if (keep.Count == 0) return new Leftovers(null, branch, files, "only local config was left (nothing to keep)", skipped);
        if (git.Run(workDir, ["add", "-A", "--", .. keep]) is null) return new Leftovers(null, branch, keep, "git add failed", skipped);
        var message = $"WIP {card ?? "(no card)"} (left by run {previousRunId?.ToString() ?? "unknown"}, stopped: {Short(stopReason)})";
        // Hooks stay on (never --no-verify); a hook that refuses leaves the changes staged and the prompt says so.
        if (git.Run(workDir, "commit", "-q", "-m", message) is null)
            return new Leftovers(null, branch, keep, "git commit failed (a hook or the git identity); the changes are staged", skipped);
        var head = git.Run(workDir, "rev-parse", "HEAD");
        return head is null ? new Leftovers(null, branch, keep, "the commit could not be read back", skipped) : new Leftovers(head, branch, keep, null, skipped);
    }

    /// <summary>
    /// A file that is this machine's local config, or holds a secret, and must never be committed (CB-453): an app's MCP
    /// setting or any copy of it (.mcp.json*, kilo.json*, mcp_config.json*), a backup (*.bak, *.bak-*), an env file (.env*),
    /// a local override (*.local.*), or a text file containing an Authorization header, a bearer token or a coordboard secret
    /// (cbs_, cbp_).
    /// </summary>
    public static bool LooksLocal(string workDir, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith(".mcp.json", StringComparison.Ordinal) || lower.StartsWith("kilo.json", StringComparison.Ordinal)
            || lower.StartsWith("mcp_config.json", StringComparison.Ordinal) || lower.StartsWith(".env", StringComparison.Ordinal)
            || lower.EndsWith(".bak", StringComparison.Ordinal) || lower.Contains(".bak-", StringComparison.Ordinal)
            || lower.Contains(".local.", StringComparison.Ordinal))
            return true;
        try
        {
            var full = Path.Combine(workDir, path);
            var info = new FileInfo(full);
            if (!info.Exists || info.Length > 1_000_000) return false;
            var text = File.ReadAllText(full);
            return text.Contains("Authorization", StringComparison.OrdinalIgnoreCase) || text.Contains("Bearer ", StringComparison.Ordinal)
                   || text.Contains("cbs_", StringComparison.Ordinal) || text.Contains("cbp_", StringComparison.Ordinal);
        }
#pragma warning disable CA1031 // unreadable: judged by its name only
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    private static string Short(string? reason)
    {
        var r = string.IsNullOrWhiteSpace(reason) ? "unknown" : reason.Replace('\n', ' ').Trim();
        return r.Length <= 120 ? r : r[..120] + "…";
    }
}
