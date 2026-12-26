using System.Text;
using System.Text.RegularExpressions;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Setup;

/// <summary>What was done to get the project folder ready.</summary>
public sealed record PreparedFolder(string Folder, bool Created, bool GitInit, bool Cloned);

/// <summary>
/// CB-1450: the project folder of a new agent, for a person who may never have heard of a repository. They use a folder they
/// have (<see cref="Choose"/>), let the client make an empty one (<see cref="Create"/>), or copy a project from a web address
/// (<see cref="Clone"/>). Every refusal is one plain sentence that says what to do next, and comes before anything is
/// changed; files somebody already has are never touched.
/// </summary>
public sealed partial class ProjectFolder(IProcessRunner processes, ActivityLog log, IGitCommands? git = null)
{
    public const string Choose = "choose";
    public const string Create = "create";
    public const string Clone = "clone";

    /// <summary>A copy of a large project takes minutes; after this it is stopped and cleaned up.</summary>
    public static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(15);

    private readonly IGitCommands _git = git ?? new GitCli();

    /// <summary>
    /// Where project folders go by default: the person's Documents, then <c>coordboard</c>. CB-3433: when Documents lies in
    /// OneDrive (its backup moves it there), the user folder instead: a synced repository is uploaded with every build, and
    /// sync can lock files while git writes.
    /// </summary>
    public static string Root() => Root(PathOf(Environment.SpecialFolder.MyDocuments), PathOf(Environment.SpecialFolder.UserProfile), Environment.GetEnvironmentVariable);

    internal static string Root(string documents, string userFolder, Func<string, string?> variable) =>
        Path.Combine(documents.Length > 0 && !InOneDrive(documents, variable) ? documents : userFolder, "coordboard");

    private static string PathOf(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    /// <summary>
    /// Windows names a person's OneDrive folders in these variables. The usual folder names (<c>OneDrive</c>,
    /// <c>OneDrive - Company</c>) count too, for a client that was started without the variables.
    /// </summary>
    private static bool InOneDrive(string folder, Func<string, string?> variable)
    {
        static string Slashes(string path) => path.Replace('\\', '/').TrimEnd('/') + "/";
        var path = Slashes(folder);
        return path.Split('/').Any(part => part.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) || part.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase))
            || new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(variable)
                .Any(root => !string.IsNullOrWhiteSpace(root) && path.StartsWith(Slashes(root), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The suggested folder: the project's name in <see cref="Root()"/>, with a number when another agent works there.</summary>
    public static string Suggested(ClientConfig cfg, string? root = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        var name = (cfg.Project is { Length: > 0 } p ? p : "project").ToLowerInvariant();
        root ??= Root();
        for (var n = 1; ; n++)
        {
            var folder = Path.Combine(root, n == 1 ? name : $"{name}-{n}");
            if (!cfg.Agents.Values.Any(a => a.WorkDir is { Length: > 0 } w && GitCheckout.SamePath(w, folder)))
            {
                return folder;
            }
        }
    }

    /// <summary>
    /// The web address of a project as git takes it, or a refusal in plain words. Only <c>https</c> and <c>ssh</c> (also the
    /// <c>git@host:owner/name</c> form): git's other address kinds can run a program or read this computer's own files.
    /// </summary>
    public static string CloneAddress(string? typed)
    {
        var url = (typed ?? "").Trim();
        if (url.StartsWith("git clone ", StringComparison.OrdinalIgnoreCase))
        {
            url = url["git clone ".Length..].Trim(); // the whole command, as many project pages show it
        }

        if (url.Length == 0)
        {
            throw new InvalidOperationException("Paste the web address of the project, for example https://github.com/owner/project.");
        }

        if (ScpAddress().IsMatch(url))
        {
            return url;
        }

        if (url.Any(char.IsWhiteSpace) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "ssh") || uri.Host.Length == 0 || uri.Host[0] == '-'
            || uri.AbsolutePath.Trim('/').Length == 0)
        {
            throw new InvalidOperationException("This is not the web address of a project. It starts with https://, for example https://github.com/owner/project.");
        }

        if (uri.Scheme == "https" ? uri.UserInfo.Length > 0 : uri.UserInfo.Contains(':', StringComparison.Ordinal))
        {
            // Not repeated: git would keep it in the folder and it would reach the log.
            throw new InvalidOperationException("The address holds a user name or password. Paste it without them: git asks for the sign-in itself when it needs one.");
        }

        return url;
    }

    /// <summary>
    /// Gets <paramref name="folder"/> (a full path) ready. <paramref name="source"/> null keeps the older meaning, for the
    /// terminal wizard: an existing folder is used, a missing one is made.
    /// </summary>
    public async Task<PreparedFolder> PrepareAsync(string? source, string folder, string? cloneUrl, string? handle, ClientConfig cfg, CancellationToken ct)
    {
        var exists = Directory.Exists(folder);
        if (!exists && File.Exists(folder))
        {
            throw new InvalidOperationException($"{folder} is a file, not a folder. Choose a folder.");
        }

        var refusal = exists ? AgentSetupService.FolderRefusal(_git, folder, handle, cfg) : WorkFolderCheck.Nested(handle ?? "", folder, cfg);
        if (refusal is not null)
        {
            throw new InvalidOperationException(refusal);
        }

        switch (source)
        {
            case Clone:
                var url = CloneAddress(cloneUrl);
                return OtherProject(url, handle, cfg) is { } other
                    ? throw new InvalidOperationException(other)
                    : await CloneAsync(url, folder, exists, ct).ConfigureAwait(false);
            case Choose when !exists:
                throw new InvalidOperationException($"There is no folder {folder}. Choose another one, or let the client create a new folder.");
            case Create when exists && !IsUnused(folder):
                throw new InvalidOperationException($"{folder} already has files in it. Give the new folder another name, or use this folder with \"Use a folder I have\".");
            case null or Choose or Create:
                break;
            default:
                throw new InvalidOperationException($"Unknown folder choice '{source}': one of {Choose}, {Create}, {Clone}.");
        }

        if (!exists)
        {
            MakeFolder(folder);
        }

        // A worktree has a .git file, and a folder inside a repository belongs to it: neither gets a repository of its own.
        if (Path.Exists(Path.Combine(folder, ".git")) || (exists && _git.Run(folder, "rev-parse", "--show-toplevel") is { Length: > 0 }))
        {
            return new PreparedFolder(folder, !exists, GitInit: false, Cloned: false);
        }

        await GitInitAsync(folder, ct).ConfigureAwait(false);
        return new PreparedFolder(folder, !exists, GitInit: true, Cloned: false);
    }

    /// <summary>
    /// The agents of one project on a computer work on one repository (<see cref="WorkFolderCheck.OtherRepository"/>): said
    /// before a long copy, not after it.
    /// </summary>
    private string? OtherProject(string url, string? handle, ClientConfig cfg)
    {
        var theirs = WorkFolderCheck.References(handle, cfg).Where(Directory.Exists)
            .Select(f => _git.Run(f, "remote", "get-url", "origin")).Where(o => o is { Length: > 0 }).Select(o => o!).ToList();
        return theirs.Count == 0 || theirs.Any(o => WorkFolderCheck.NormalizeRemote(o) == WorkFolderCheck.NormalizeRemote(url))
            ? null
            : $"Your other agents on this computer work on {theirs[0]}. An agent of the same board project uses the same address.";
    }

    /// <summary>Nothing in it, or only the repository an earlier try of this step made.</summary>
    private static bool IsUnused(string folder) =>
        Directory.EnumerateFileSystemEntries(folder).All(e => string.Equals(Path.GetFileName(e), ".git", StringComparison.OrdinalIgnoreCase));

    private void MakeFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException($"This computer does not let the client make {folder}: {e.Message} Choose a folder inside your own Documents.", e);
        }

        log.Write(LogKinds.Info, null, $"created the project folder {folder}");
    }

    private async Task<PreparedFolder> CloneAsync(string url, string folder, bool exists, CancellationToken ct)
    {
        if (exists && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            // The copy an earlier try of this step made is used again; anything else is somebody's work.
            if (_git.Run(folder, "remote", "get-url", "origin") is { Length: > 0 } origin
                && WorkFolderCheck.NormalizeRemote(origin) == WorkFolderCheck.NormalizeRemote(url))
            {
                return new PreparedFolder(folder, Created: false, GitInit: false, Cloned: false);
            }

            throw new InvalidOperationException($"{folder} already has files in it, so the project cannot be copied there. Choose an empty or a new folder.");
        }

        var parent = Path.GetDirectoryName(folder) ?? throw new InvalidOperationException("Choose a folder, not a whole disk.");
        if (!Directory.Exists(parent))
        {
            MakeFolder(parent);
        }

        int code;
        string output;
        try
        {
            (code, output) = await RunGitAsync(parent, ["clone", "--", url, folder], CloneTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            RemoveUnfinished(folder, exists);
            if (ct.IsCancellationRequested) throw;
            throw new InvalidOperationException($"Copying {url} took longer than {CloneTimeout.TotalMinutes:0} minutes and was stopped. Try again on a faster connection.");
        }

        if (code != 0)
        {
            throw new InvalidOperationException(CloneProblem(url, output)); // git removes what it copied
        }

        log.Write(LogKinds.Info, null, $"copied {url} to {folder}");
        return new PreparedFolder(folder, !exists, GitInit: false, Cloned: true);
    }

    /// <summary>A stopped copy: it only holds what git just put into a folder that was empty or not there.</summary>
    private void RemoveUnfinished(string folder, bool existed)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            // Links are left out: a copied project may hold one that points outside the folder.
            var own = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(folder, "*", own))
            {
                File.SetAttributes(file, FileAttributes.Normal); // git's object files are read-only, which Windows refuses to delete
            }

            Directory.Delete(folder, recursive: true);
            if (existed) Directory.CreateDirectory(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write(LogKinds.Error, null, $"the unfinished copy in {folder} could not be removed: {e.Message}");
        }
    }

    /// <summary>Git's answer to a failed copy in words for a person who never used it.</summary>
    internal static string CloneProblem(string url, string output)
    {
        bool Has(params string[] any) => any.Any(a => output.Contains(a, StringComparison.OrdinalIgnoreCase));
        if (Has("IDENTIFICATION HAS CHANGED"))
        {
            return $"The site of {url} does not show the same ssh key as last time. It may have a new key, or it may be another site that pretends to be this one. Nothing was copied. Ask the people who run it before you try again.";
        }

        if (Has("Host key verification failed"))
        {
            // The check stays on: only the person can say that this really is their site.
            return $"This computer has not connected to {url} over ssh before, so it cannot tell whether that is the right site. Use the project's address that starts with https://, or connect to the site once with ssh yourself, then try again.";
        }

        if (Has("Authentication failed", "could not read Username", "terminal prompts disabled", "Permission denied", "HTTP Basic", "error: 403"))
        {
            return $"{url} needs a sign-in, or there is no project at this address. Check the address. For a private project, sign in to git on this computer first, then try again.";
        }

        if (Has("not found", "does not exist", "does not appear to be a git repository"))
        {
            return $"There is no project at {url}. Check the address and try again.";
        }

        if (Has("Could not resolve host", "Failed to connect", "Connection refused", "Connection timed out", "unable to access"))
        {
            return $"This computer could not reach {url}. Check the address and your internet connection, then try again.";
        }

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Git often adds advice below its reason; the reason is the line that says so.
        var last = lines.LastOrDefault(l => l.StartsWith("fatal:", StringComparison.Ordinal) || l.StartsWith("ERROR:", StringComparison.Ordinal))
            ?? lines.LastOrDefault() ?? "no reason given";
        return $"The project at {url} could not be copied: {last}";
    }

    private async Task GitInitAsync(string folder, CancellationToken ct)
    {
        await GitStepAsync(folder, "git init", ["init"], ct).ConfigureAwait(false);
        log.Write(LogKinds.Info, null, $"git init in {folder}");
        await IdentityAsync(folder, "user.name", "coordboard-client", ct).ConfigureAwait(false);
        await IdentityAsync(folder, "user.email", "coordboard-client@localhost", ct).ConfigureAwait(false);
        await GitStepAsync(folder, "git commit", ["commit", "--allow-empty", "-m", "coordboard: workspace created"], ct).ConfigureAwait(false);
        log.Write(LogKinds.Info, null, $"initial empty commit created in {folder}");
    }

    /// <summary>The person's own git name and address stay; only a computer without them gets the client's, for this folder.</summary>
    private async Task IdentityAsync(string folder, string key, string value, CancellationToken ct)
    {
        var (code, current) = await RunGitAsync(folder, ["config", key], GitTimeout, ct).ConfigureAwait(false);
        if (code != 0 || string.IsNullOrWhiteSpace(current))
        {
            await GitStepAsync(folder, $"git config {key}", ["config", key, value], ct).ConfigureAwait(false);
        }
    }

    private async Task GitStepAsync(string folder, string name, string[] args, CancellationToken ct)
    {
        var (code, output) = await RunGitAsync(folder, args, GitTimeout, ct).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException($"{name} failed in {folder} (exit {code}): {output}");
        }
    }

    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>No question on a terminal nobody sees, and no address kind but https and ssh, also after a redirect.</summary>
    private static readonly Dictionary<string, string> GitEnvironment = new()
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GIT_ALLOW_PROTOCOL"] = "https:ssh",
        ["LC_ALL"] = "C", // CloneProblem reads git's English text
    };

    private async Task<(int Code, string Output)> RunGitAsync(string folder, string[] args, TimeSpan limit, CancellationToken ct)
    {
        IAgentProcess started;
        try
        {
            started = processes.Start(new ProcessSpec("git", args, folder, GitEnvironment, null));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            throw new InvalidOperationException("Git is not installed on this computer. The client needs it to keep every version of your files: install it from https://git-scm.com/downloads, then try again.", e);
        }

        using var p = started;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        var output = new StringBuilder();
        try
        {
            await foreach (var line in p.Output.ReadAllAsync(timeout.Token).ConfigureAwait(false))
            {
                output.AppendLine(line);
            }

            return (await p.Exit.WaitAsync(timeout.Token).ConfigureAwait(false), output.ToString().Trim());
        }
        catch (OperationCanceledException)
        {
            p.Kill();
            await Task.WhenAny(p.Exit, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None)).ConfigureAwait(false);
            throw;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_][\w.-]*@[A-Za-z0-9][\w.-]*:[\w~][\w./~-]*$")]
    private static partial Regex ScpAddress();
}
