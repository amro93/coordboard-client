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

/// <summary>The real git CLI (10 s per command unless given; a failure is null, never an exception).</summary>
public sealed class GitCli(TimeSpan? timeout = null, string executable = "git") : IGitCommands
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);

    public string? Run(string dir, params string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        try
        {
            // .NET 11 RunAndCaptureText drains stdout and stderr together and handles the timeout (kill + wait).
            var psi = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                InheritedHandles = [],
            };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(dir);
            foreach (var a in args) psi.ArgumentList.Add(a);
            var result = Process.RunAndCaptureText(psi, _timeout);
            return !result.ExitStatus.Canceled && result.ExitStatus.ExitCode == 0 ? result.StandardOutput.TrimEnd() : null;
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
/// files, and nothing is lost either way. CB-3708: a folder where only the client's own settings files changed is no leftover.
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
        var entries = status.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Entry).Where(e => e.Path.Length > 0).ToList();
        var files = entries.Select(e => e.Path).Distinct(StringComparer.Ordinal).ToList();
        if (files.Count == 0) return null;
        // CB-3708: the client writes its settings before an agent's first run; told to look at them, the agent asks for commands.
        if (entries.TrueForAll(e => IsClientsOwn(workDir, e.Path, untracked: e.Code == "??"))) return null;

        var branch = git.Run(workDir, "symbolic-ref", "--short", "-q", "HEAD");
        if (string.IsNullOrWhiteSpace(branch)) return new Leftovers(null, null, files, "the folder is on a detached HEAD");
        if (Trunks.Contains(branch, StringComparer.OrdinalIgnoreCase))
            return new Leftovers(null, branch, files, $"the folder is on {branch}, the trunk, which the client never commits to");
        if (git.Run(workDir, "rev-parse", "-q", "--verify", "MERGE_HEAD") is not null
            || git.Run(workDir, "rev-parse", "-q", "--verify", "REBASE_HEAD") is not null)
            return new Leftovers(null, branch, files, "a merge or rebase is in progress in the folder");

        // CB-453: never stage local config or a file holding a secret (a link backup such as .mcp.json.bak-x carries the agent's
        // MCP secret since CB-334): stage the rest by path, and name what was left out.
        var skipped = entries.Where(e => LooksLocal(workDir, e.Path, untracked: e.Code == "??")).Select(e => e.Path).Distinct(StringComparer.Ordinal).ToList();
        var kept = entries.Where(e => !skipped.Contains(e.Path, StringComparer.Ordinal)).ToList();
        var keep = kept.Select(e => e.Path).Distinct(StringComparer.Ordinal).ToList();
        if (keep.Count == 0) return new Leftovers(null, branch, files, "only local config was left (nothing to keep)", skipped);
        if (git.Run(workDir, ["add", "-A", "--", .. keep]) is null) return new Leftovers(null, branch, keep, "git add failed", skipped);
        // A rename is committed on both sides: the old path's removal is staged too (review CB-453). It is gone from the folder,
        // so `git add` would refuse it as an unmatched path; rm --cached --ignore-unmatch stages the removal or does nothing.
        var renamedFrom = kept.Select(e => e.OldPath).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (renamedFrom.Count > 0 && git.Run(workDir, ["rm", "--cached", "-r", "-q", "--ignore-unmatch", "--", .. renamedFrom]) is null)
            return new Leftovers(null, branch, keep, "git rm --cached failed for a rename's old path", skipped);
        var message = $"WIP {card ?? "(no card)"} (left by run {previousRunId?.ToString() ?? "unknown"}, stopped: {Short(stopReason)})";
        // Hooks stay on (never --no-verify); a hook that refuses leaves the changes staged and the prompt says so.
        if (git.Run(workDir, "commit", "-q", "-m", message) is null)
            return new Leftovers(null, branch, keep, "git commit failed (a hook or the git identity); the changes are staged", skipped);
        var head = git.Run(workDir, "rev-parse", "HEAD");
        return head is null ? new Leftovers(null, branch, keep, "the commit could not be read back", skipped) : new Leftovers(head, branch, keep, null, skipped);
    }

    /// <summary>The settings files only the client (or a person) has a reason to write in an agent's folder.</summary>
    private static readonly string[] OwnFiles = [".claude/settings.local.json", ".mcp.json", "kilo.json"];

    /// <summary>App settings the client writes too, but which a project may have of its own.</summary>
    private static readonly string[] SharedFiles = ["opencode.json", ".gemini/settings.json", ".codex/config.toml"];

    /// <summary>
    /// CB-3708: a file the client wrote itself, by its path from the top of the folder: its own settings file or the copy it
    /// keeps of one, or an untracked app setting that names the board server.
    /// </summary>
    private static bool IsClientsOwn(string workDir, string path, bool untracked)
    {
        if (OwnFiles.Contains(path, StringComparer.Ordinal)
            || path.StartsWith(OwnFiles[0] + Setup.HeadlessPermissions.CopySuffix, StringComparison.Ordinal)) return true;
        if (!untracked || !SharedFiles.Contains(path, StringComparer.Ordinal)) return false;
        try
        {
            return File.ReadAllText(Path.Combine(workDir, path)).Contains(Setup.AgentLink.ServerName, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // unreadable: named like any other file
        }
    }

    /// <summary>One line of <c>git status --porcelain=v1</c>: its two-letter code, the path and, for a rename, the old path.</summary>
    private static (string Code, string Path, string? OldPath) Entry(string line)
    {
        var code = line.Length >= 2 ? line[..2] : line;
        var rest = (line.Length > 3 ? line[3..] : "").Trim();
        var arrow = rest.IndexOf(" -> ", StringComparison.Ordinal);
        return arrow >= 0
            ? (code, rest[(arrow + 4)..].Trim('"'), rest[..arrow].Trim('"'))
            : (code, rest.Trim('"'), null);
    }

    /// <summary>A bearer token, or a coordboard secret (cbs_ local MCP, cbp_ personal), with a real-length value.</summary>
    private static readonly System.Text.RegularExpressions.Regex SecretValue = new(
        @"Bearer\s+[A-Za-z0-9._~+/=-]{20,}|\bcb[sp]_[A-Za-z0-9_-]{16,}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Files whose text is config, where a secret is a value (not source code that only names a header).</summary>
    private static readonly HashSet<string> ConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".json", ".jsonc", ".env", ".yaml", ".yml", ".ini", ".toml", ".txt", ".cfg", ".conf", ".config", ".properties", ".xml",
    };

    /// <summary>
    /// A file that is this machine's local config, or holds a secret, and must never be committed (CB-453): an app's MCP
    /// setting or any copy of it (.mcp.json*, kilo.json*, mcp_config.json*), a backup (*.bak, *.bak-*), an env file (.env*),
    /// a local override (*.local.*), or an untracked or config-like file holding a secret value (a bearer token or a
    /// cbs_/cbp_ secret of real length). Tracked source code that only mentions a header or a prefix is never skipped.
    /// </summary>
    public static bool LooksLocal(string workDir, string path, bool untracked = true)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith(".mcp.json", StringComparison.Ordinal) || lower.StartsWith("kilo.json", StringComparison.Ordinal)
            || lower.StartsWith("mcp_config.json", StringComparison.Ordinal) || lower.StartsWith(".env", StringComparison.Ordinal)
            || lower.EndsWith(".bak", StringComparison.Ordinal) || lower.Contains(".bak-", StringComparison.Ordinal)
            || lower.Contains(".local.", StringComparison.Ordinal))
            return true;
        if (!untracked && !ConfigExtensions.Contains(Path.GetExtension(name))) return false; // tracked source: by our rules it holds no secret
        try
        {
            var full = Path.Combine(workDir, path);
            var info = new FileInfo(full);
            if (!info.Exists || info.Length > 1_000_000) return false;
            return SecretValue.IsMatch(File.ReadAllText(full));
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
