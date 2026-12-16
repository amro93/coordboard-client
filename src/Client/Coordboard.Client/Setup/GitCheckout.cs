using Coordboard.Client.Agents;

namespace Coordboard.Client.Setup;

/// <summary>What <see cref="GitCheckout.Classify"/> found about a folder.</summary>
/// <param name="Repo">True when the folder is in a git checkout (false: no git, not a repository, or a bare repository).</param>
/// <param name="Main">True when it is the repository's main checkout (its git dir is the common git dir), not a worktree.</param>
/// <param name="MainTop">The main checkout's top folder (null when unknown, or the repository is bare).</param>
/// <param name="Worktrees">How many linked worktrees the repository has (the main checkout not counted).</param>
/// <param name="CommonDir">The repository's common git dir (the same for the main checkout and all its worktrees).</param>
/// <param name="Top">The checkout's own top folder.</param>
public sealed record GitCheckoutInfo(bool Repo, bool Main, string? MainTop, int Worktrees, string? CommonDir = null, string? Top = null)
{
    public static readonly GitCheckoutInfo None = new(false, false, null, 0);

    /// <summary>
    /// CB-1304: the main checkout of a repository that has worktrees: agents work in their own worktrees, so a board link
    /// here makes every session opened in the trunk attach as (and take over) the linked agent.
    /// </summary>
    public bool IsTrunkWithWorktrees => Repo && Main && Worktrees > 0;

    /// <summary>True when both folders are checkouts of one repository (the same common git dir).</summary>
    public bool SameRepo(GitCheckoutInfo other) =>
        Repo && other is { Repo: true } && CommonDir is not null && other.CommonDir is not null && GitCheckout.SamePath(CommonDir, other.CommonDir);
}

/// <summary>
/// CB-1304: tells a repository's main checkout (the trunk) from its worktrees, so the client never links an agent to the
/// trunk and refuses a session that runs there as an agent that works in a worktree.
/// </summary>
public static class GitCheckout
{
    /// <summary>
    /// Classifies <paramref name="folder"/>: a main checkout when <c>git rev-parse --path-format=absolute --git-dir</c> equals
    /// <c>--git-common-dir</c>; worktrees are counted from <c>git worktree list --porcelain</c>. No git, or a bare repository,
    /// is <see cref="GitCheckoutInfo.None"/> (nothing is refused for it).
    /// </summary>
    public static GitCheckoutInfo Classify(IGitCommands git, string folder)
    {
        ArgumentNullException.ThrowIfNull(git);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return GitCheckoutInfo.None;
        }

        // A bare repository has no top folder: it is no checkout.
        if (git.Run(folder, "rev-parse", "--show-toplevel") is not { Length: > 0 } top
            || git.Run(folder, "rev-parse", "--path-format=absolute", "--git-dir") is not { Length: > 0 } gitDir
            || git.Run(folder, "rev-parse", "--path-format=absolute", "--git-common-dir") is not { Length: > 0 } commonDir)
        {
            return GitCheckoutInfo.None;
        }

        var main = SamePath(gitDir, commonDir);
        var listed = Listed(git.Run(folder, "worktree", "list", "--porcelain"));
        var mainTop = listed.Count > 0 && !listed[0].Bare
            ? listed[0].Path
            : main ? top : null;
        var worktrees = Math.Max(0, listed.Count - 1);
        return new GitCheckoutInfo(true, main, mainTop is null ? null : Normal(mainTop), worktrees, Normal(commonDir), Normal(top));
    }

    /// <summary>The repository's name: its main checkout's folder name (a worktree's own folder is named after its agent).</summary>
    public static string RepoName(GitCheckoutInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.MainTop is { } m)
        {
            return Path.GetFileName(m);
        }

        if (info.CommonDir is { } c)
        {
            var leaf = Path.GetFileName(c);
            return leaf.Equals(".git", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(Path.GetDirectoryName(c) ?? c) : Path.GetFileNameWithoutExtension(leaf);
        }

        return info.Top is { } t ? Path.GetFileName(t) : "";
    }

    internal static bool SamePath(string a, string b) =>
        string.Equals(Normal(a), Normal(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Normal(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);
        return full.Length > (root?.Length ?? 0) ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    private static List<(string Path, bool Bare)> Listed(string? porcelain)
    {
        var list = new List<(string Path, bool Bare)>();
        if (string.IsNullOrEmpty(porcelain))
        {
            return list;
        }

        foreach (var raw in porcelain.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                list.Add((line["worktree ".Length..], false));
            }
            else if (line == "bare" && list.Count > 0)
            {
                list[^1] = (list[^1].Path, true);
            }
        }

        return list;
    }
}
