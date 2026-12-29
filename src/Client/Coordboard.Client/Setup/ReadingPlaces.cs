using System.Text.RegularExpressions;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-3501: the folders an agent may read without asking, and the files in them that always ask: names that hold secrets,
/// and what the <c>Read(...)</c> refusals of the agent's settings name. A path is judged as written and with its links followed.
/// </summary>
public sealed class ReadingPlaces
{
    private const int MaxEntries = 200_000;
    private const int MaxMatches = 2_000;
    private const int MaxEntriesOfAll = 500_000;

    private static readonly StringComparison Same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh", ".env", ".claude", ".git", ".aws", ".azure", ".gnupg", ".kube", ".docker", ".coordboard", ".netrc", ".pgpass", ".npmrc", ".pypirc",
        ".git-credentials", ".mcp.json", "client.json",
    };

    private static readonly string[] SecretEnds = [".pem", ".key", ".pfx", ".p12", ".kdbx"];
    private static readonly string[] SecretStarts = [".env.", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519"];

    private readonly List<(string Path, string Real)> _roots = [];
    private readonly List<Regex[]> _refused;
    private readonly List<Regex> _refusedPaths;
    private readonly bool _linkedRoots;
    private readonly Lazy<(List<Asking> Files, List<Asking> FolderLinks)?> _asking;

    /// <summary>A file that always asks, or a link to a folder. Path: below its place, with <c>/</c> between the names.</summary>
    private sealed record Asking(string Root, string Path, bool IsLink);

    /// <param name="folders">The folders; one that is missing is left out.</param>
    /// <param name="denies">Every refusal of the agent's settings; those for Read count.</param>
    public ReadingPlaces(IEnumerable<string> folders, IEnumerable<string> denies)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(denies);
        foreach (var f in folders.Where(Directory.Exists))
        {
            var full = Full(f);
            if (Real(full) is { } real && !_roots.Any(r => string.Equals(r.Path, full, Same))) _roots.Add((full, real));
        }

        _refused = [.. denies.Where(d => d.StartsWith("Read(", StringComparison.Ordinal) && d.EndsWith(')')).Select(d => Tail(d[5..^1])).Where(p => p.Length > 0).Select(p => p.Select(RefusedName).ToArray())];
        _refusedPaths = [.. denies.Where(d => d.StartsWith("Read(", StringComparison.Ordinal) && d.EndsWith(')')).Select(d => WholePath(d[5..^1])).OfType<Regex>()];
        _linkedRoots = _roots.Any(r => r.Path != r.Real);
        _asking = new(FindAsking);
        ReadsNothing = denies.Any(d => d is "Read" or "Read(*)" or "Read(**)" or "Read(/**)" or "Read(./**)");
    }

    /// <summary>The settings refuse every read.</summary>
    public bool ReadsNothing { get; }

    /// <summary>
    /// The path a word names when the shell stands in <paramref name="from"/>; null when it may not be read without asking. A
    /// <c>..</c> behind a link is one folder by its name and another one on the disk: which one counts depends on the program.
    /// </summary>
    public string? Find(string from, string word, bool mustExist = true)
    {
        ArgumentNullException.ThrowIfNull(from);
        if (string.IsNullOrEmpty(word)) return null;
        if (OperatingSystem.IsWindows() && Regex.Match(word, "^/([A-Za-z])(/.*)?$") is { Success: true } drive) word = $"{drive.Groups[1].Value}:{(drive.Groups[2].Success ? drive.Groups[2].Value : "/")}";
        string asWritten;
        try
        {
            asWritten = Path.Combine(from, word);
        }
        catch (ArgumentException)
        {
            return null;
        }

        var full = Full(asWritten);
        if (!MayBeRead(full, r => r.Path)) return null; // before the disk is touched
        if (Real(asWritten) is not { } real || Real(full) != real || !MayBeRead(real, r => r.Real)) return null;
        return !mustExist || Path.Exists(real) ? full : null;
    }

    /// <summary>
    /// Whether git, started at <paramref name="path"/>, works with the repository of the place that holds it. A folder on the way
    /// up that git takes for a repository may be one of its own, whose settings can name programs git then starts.
    /// </summary>
    public bool InWorkCopy(string path)
    {
        if (Real(path) is not { } real || Within(real, r => r.Real) is not { } inside) return false;
        var root = real[..^inside.Length];
        if (!Path.Exists(Path.Combine(root, ".git"))) return false;
        for (var at = Directory.Exists(real) ? real : Path.GetDirectoryName(real); at is not null && at.Length > root.Length; at = Path.GetDirectoryName(at))
        {
            if (Directory.Exists(at) && MayBeRepository(Entries(at).Select(e => Path.GetFileName(e)!))) return false;
        }

        return true;
    }

    /// <summary>
    /// Whether some folder of the places may be a repository of its own. A Bash call begins where the one before it ended, which
    /// the client doesn't see: git without a full path may then run in any folder of any place.
    /// </summary>
    public bool HoldsAnotherRepository() => _roots.Any(r => HasInnerRepository(r.Real, modulesToo: true));

    /// <summary>
    /// Whether the place that holds <paramref name="path"/> has a repository inside whose settings the agent may have written. A
    /// submodule checked out by git is none: its settings lie with the outer repository's own, outside every place.
    /// </summary>
    public bool HoldsAnUnknownRepository(string path) =>
        Real(path) is not { } real || Within(real, r => r.Real) is not { } inside || HasInnerRepository(real[..^inside.Length], modulesToo: false);

    /// <summary>Whether the <c>.git</c> of a folder is a pointer into the modules of the outer repository, outside every place.</summary>
    private bool IsModuleOf(string root, string folder) =>
        PointsTo(folder) is { } inner && (PointsTo(root) ?? Real(Path.Combine(root, ".git"))) is { } outer
        && inner.StartsWith(Path.Combine(outer, "modules") + Path.DirectorySeparatorChar, Same) && Within(inner, r => r.Real) is null && Within(inner, r => r.Path) is null;

    /// <summary>The folder that a <c>.git</c> file names (<c>gitdir: ...</c>); null when it is no such file.</summary>
    private static string? PointsTo(string folder)
    {
        const string start = "gitdir: ";
        var file = new FileInfo(Path.Combine(folder, ".git"));
        if (!file.Exists || file.LinkTarget is not null || file.Length > 4096) return null;
        var text = File.ReadAllText(file.FullName).TrimEnd('\r', '\n');
        return text.StartsWith(start, StringComparison.Ordinal) && !text.Contains('\n', StringComparison.Ordinal) ? Real(Path.Combine(folder, text[start.Length..])) : null;
    }

    private bool HasInnerRepository(string root, bool modulesToo)
    {
        var folders = new Stack<string>([root]);
        var seen = 0;
        while (folders.TryPop(out var folder))
        {
            var names = new List<string>();
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", AllEntries))
            {
                if (++seen > MaxEntries) return true;
                if (folder == root && entry.Name == ".git") continue; // its own
                names.Add(entry.Name);
                if (entry is DirectoryInfo && entry.LinkTarget is null) folders.Push(entry.FullName);
            }

            if (folder != root && MayBeRepository(names) && (modulesToo || !IsModuleOf(root, folder))) return true;
        }

        return false;
    }

    /// <summary>What git takes for a repository: a <c>.git</c>, or a <c>HEAD</c> beside its objects or a pointer to them.</summary>
    private static bool MayBeRepository(IEnumerable<string> names)
    {
        var all = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all.Contains(".git") || (all.Contains("HEAD") && (all.Contains("objects") || all.Contains("refs") || all.Contains("commondir")));
    }

    /// <summary>Whether a name inside a git revision (or a path of it) is one that always asks.</summary>
    public bool IsSecret(string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        var names = NamesOf(relative);
        return names.Any(IsSecretName) || _refused.Any(p => Names(p, names));
    }

    private static string[] NamesOf(string relative) => [.. relative.Split('/', '\\').Where(n => n.Length > 0 && n != ".")];

    /// <summary>The files an open word stands for; null when one of them may not be read, or when it can't be said.</summary>
    public IReadOnlyList<string>? Expand(string from, ShellWord word)
    {
        ArgumentNullException.ThrowIfNull(word);
        if (word.Raw[0] is ShellWord.Star or ShellWord.One or '-') return null; // it could become an option
        var found = new List<string> { word.Raw[0] == '/' ? "/" : "" };
        foreach (var name in word.Raw.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var open = new ShellWord(name).IsOpen;
            if (open && name[0] == '.') return null; // it can mean the folder above
            var next = new List<string>();
            foreach (var at in found)
            {
                if (!open)
                {
                    next.Add(at + name + "/");
                    continue;
                }

                if (Find(from, at.Length == 0 ? "." : at, mustExist: false) is not { } dir) return null;
                if (!Directory.Exists(dir)) continue;
                var pattern = new Regex("^" + string.Concat(name.Select(c => c switch { ShellWord.Star => ".*", ShellWord.One => ".", _ => Regex.Escape(c.ToString()) })) + "$", RegexOptions.Singleline);
                next.AddRange(Entries(dir).Select(e => Path.GetFileName(e)!).Where(n => n[0] != '.' && pattern.IsMatch(n)).Select(n => at + n + "/"));
                if (next.Count > MaxMatches) return null;
            }

            found = next;
        }

        var paths = found.Select(f => f.TrimEnd('/')).ToList();
        return paths.All(p => !p.StartsWith('-') && Find(from, p, mustExist: false) is not null) ? [.. paths.Where(p => Path.Exists(Path.Combine(from, p)))] : null;
    }

    /// <summary>Whether a search through everything below <paramref name="path"/> meets no file that always asks.</summary>
    public bool TreeIsPlain(string path, IReadOnlyList<Regex> only, IReadOnlyList<string> withoutFolders)
    {
        if (!Directory.Exists(path)) return true;
        if (Real(path) is not { } start) return false; // a link named in the command is followed: the names behind it count too
        var folders = new Stack<string>([start]);
        var seen = 0;
        while (folders.TryPop(out var folder))
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                if (++seen > MaxEntries) return false;
                if (entry.LinkTarget is not null) continue; // a search with -r doesn't follow it
                if (entry is FileInfo && entry.Name == ".git") continue; // a worktree's or submodule's pointer to its repository
                if (entry is DirectoryInfo)
                {
                    if (!withoutFolders.Contains(entry.Name, StringComparer.Ordinal)) folders.Push(entry.FullName);
                }
                else if ((only.Count == 0 || only.Any(o => o.IsMatch(entry.Name)))
                         && !(MayBeRead(entry.FullName, r => r.Real) && MayBeRead(path + entry.FullName[start.Length..], r => r.Path)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a word without a full path could lead to a file that always asks when the shell stands in another folder of the
    /// places than <paramref name="start"/>. <paramref name="before"/>: the folders this command went into from there, each a
    /// possible one. <paramref name="tree"/>: a folder is read with the files in it. <paramref name="git"/>: a path of git, whose
    /// signs are its own and which goes through no link.
    /// </summary>
    public bool MayMeetSecret(string start, IEnumerable<string> before, ShellWord word, bool tree, IReadOnlyList<Regex>? only = null, IReadOnlyList<string>? withoutFolders = null, bool git = false)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(word);
        if (_asking.Value is not { } asking) return true;
        const string anyFolder = @"^(?:(?!\.git/)[^/]*/)*";
        var below = !tree ? "" : withoutFolders is { Count: > 0 } ? $"(?<below>(?:/(?!(?-i:{string.Join('|', withoutFolders.Select(Regex.Escape))})/)[^/]*)*)" : "(?<below>(?:/[^/]*)*)";
        foreach (var way in before)
        {
            var names = new List<string>();
            foreach (var name in (way + "/" + word.Raw).Split('/', Path.DirectorySeparatorChar))
            {
                if (name == "..") names.Clear(); // the folder above any folder is any folder
                else if (name is not ("" or ".")) names.Add(NamePattern(name, git));
            }

            if (git && word.Raw.AsSpan().IndexOfAny('[', '\\') >= 0) names.Clear(); // not read here: every file counts
            if (names.Count == 0)
            {
                if (tree && asking.Files.Any(f => !f.IsLink && Counts(f.Path))) return true;
                continue;
            }

            var whole = Matcher(string.Join('/', names) + below);
            if (asking.Files.Any(f => whole.Match(f.Path) is { Success: true } m && (m.Groups["below"].Length == 0 || (!f.IsLink && Counts(f.Path))))) return true;
            if (git) continue;
            var from = Real(start);
            for (var k = tree ? names.Count : names.Count - 1; k > 0; k--)
            {
                var through = Matcher(string.Join('/', names.Take(k)));
                if (asking.FolderLinks.Any(l => through.IsMatch(l.Path) && !string.Equals(Above(l, k), from, Same))) return true;
            }
        }

        return false;

        bool Counts(string path) => only is not { Count: > 0 } || only.Any(o => o.IsMatch(path[(path.LastIndexOf('/') + 1)..]));

        static Regex Matcher(string pattern) => new(anyFolder + pattern + "$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

        // The folder in which the first of the last k names of a path stands.
        static string Above(Asking link, int k) => Path.TrimEndingDirectorySeparator(Path.Combine([link.Root, .. link.Path.Split('/').SkipLast(k)]));
    }

    /// <summary>One name of a path as a pattern. The shell's signs stay in one name and leave a dot at its start out; git's don't.</summary>
    private static string NamePattern(string name, bool git) =>
        (!git && name[0] is ShellWord.Star or ShellWord.One ? @"(?!\.)" : "") + string.Concat(name.Select(c => c switch
        {
            ShellWord.Star => git ? ".*" : "[^/]*",
            ShellWord.One => git ? "." : "[^/]",
            '*' when git => ".*",
            '?' when git => ".",
            _ => Regex.Escape(c.ToString()),
        }));

    /// <summary>Every file of the places that always asks, and every link to a folder; null when there is too much to look at.</summary>
    private (List<Asking> Files, List<Asking> FolderLinks)? FindAsking()
    {
        var files = new List<Asking>();
        var links = new List<Asking>();
        var seen = 0;
        foreach (var root in _roots)
        {
            var folders = new Stack<string>([root.Real]);
            while (folders.TryPop(out var folder))
            {
                var inFolder = Path.GetRelativePath(root.Real, folder) is var relative && relative == "." ? "" : relative;
                var real = Look(folder, r => r.Real);
                var written = _linkedRoots ? Look(Path.Combine(root.Path, inFolder), r => r.Path) : null; // the same paths otherwise
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Readable))
                {
                    if (++seen > MaxEntriesOfAll) return null;
                    var full = entry.FullName;
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null)
                    {
                        if (Directory.Exists(full)) links.Add(new(root.Real, Below(), true));
                        else if (Real(full) is not { } target || !MayBeRead(target, r => r.Real) || !Plain()) files.Add(new(root.Real, Below(), true));
                    }
                    else if (entry is DirectoryInfo)
                    {
                        folders.Push(full);
                    }
                    else if (entry.Name != ".git" && !Plain())
                    {
                        files.Add(new(root.Real, Below(), false));
                    }

                    bool Plain() => MayBeRead(real, entry.Name) && (written is null || MayBeRead(written, entry.Name));
                    string Below() => Path.Combine(inFolder, entry.Name).Replace(Path.DirectorySeparatorChar, '/');
                }
            }
        }

        return (files, links);
    }

    /// <summary>What the agent's account can't open, its commands can't read either.</summary>
    private static readonly EnumerationOptions Readable = new() { AttributesToSkip = 0, IgnoreInaccessible = true };

    private static readonly EnumerationOptions AllEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    private static IEnumerable<string> Entries(string dir) => Directory.EnumerateFileSystemEntries(dir, "*", AllEntries);

    /// <summary>A full path that lies in a place, and that no secret name and no refusal names.</summary>
    private bool MayBeRead(string full, Func<(string Path, string Real), string> side) =>
        Within(full, side) is { } inside && !IsSecret(inside) && !(_refusedPaths.Count > 0 && Slashes(full) is var path && _refusedPaths.Any(r => r.IsMatch(path)));

    /// <summary>
    /// CB-3663: what a folder says about every file in it, found once for the folder. Path: the folder, with <c>/</c> only;
    /// Names: its names below the innermost place. Always: no file in it may be read without asking.
    /// </summary>
    private sealed record Looked(string Path, string[] Names, bool Always);

    private Looked Look(string folder, Func<(string Path, string Real), string> side) =>
        Within(folder, side) is { } inside && NamesOf(inside) is var names
            ? new(Slashes(folder).TrimEnd('/'), names, names.Any(IsSecretName) || _refused.Any(p => Names(p, names)))
            : new("", [], true);

    /// <summary>The same answer as for the full path of a file in that folder: a file is never a place itself.</summary>
    private bool MayBeRead(Looked folder, string name)
    {
        if (folder.Always) return false;
        if (name.Contains('\\', StringComparison.Ordinal))
        {
            string[] names = [.. folder.Names, .. NamesOf(name)]; // counts as several names, as in every other path
            if (names.Any(IsSecretName) || _refused.Any(p => Names(p, names))) return false;
        }
        else if (IsSecretName(name) || _refused.Any(p => NamesLast(p, folder.Names, name)))
        {
            return false;
        }

        return _refusedPaths.Count == 0 || (folder.Path + "/" + name.Replace('\\', '/') is var path && !_refusedPaths.Any(r => r.IsMatch(path)));
    }

    private static bool IsSecretName(string name) =>
        SecretNames.Contains(name) || SecretEnds.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) || SecretStarts.Any(s => name.StartsWith(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>The path below the innermost folder that holds it ("" for the folder itself); null when none does.</summary>
    private string? Within(string path, Func<(string Path, string Real), string> side) =>
        _roots.Select(side).Where(r => string.Equals(path, r, Same) || path.StartsWith(r + Path.DirectorySeparatorChar, Same))
            .OrderByDescending(r => r.Length).Select(r => path[r.Length..]).FirstOrDefault();

    /// <summary>
    /// A refusal that names whole paths (<c>//folder/**</c>, <c>~/folder/**</c>, <c>**/folder/**</c>): it may name a folder above
    /// the place. Null for one that counts from the agent's folder. <c>/folder</c> does too, but some mean the whole path by it.
    /// </summary>
    private static Regex? WholePath(string pattern)
    {
        var p = Slashes(pattern.StartsWith("~/", StringComparison.Ordinal) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + pattern[1..] : pattern);
        if (p.StartsWith("//", StringComparison.Ordinal)) p = p[1..];
        if (Regex.IsMatch(p, "^/[A-Za-z]:")) p = Slashes(p[1..]); // //C:/work
        if (!p.StartsWith('/') && !p.StartsWith("**", StringComparison.Ordinal)) return null;
        if (p.EndsWith("/**", StringComparison.Ordinal)) p = p[..^3];
        var regex = Regex.Escape(p).Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal).Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace(@"\?", "[^/]", StringComparison.Ordinal);
        return new Regex($"^{regex}(/.*)?$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking); // else it starts again at every / of a path
    }

    /// <summary>A path with <c>/</c> only, and a drive as Git Bash writes it: <c>/c/work</c>.</summary>
    private static string Slashes(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]) ? "/" + p[0] + p[2..] : p;
    }

    /// <summary>
    /// The names of a refusal after its last <c>**</c>. Where the shell stands is not known for sure, so a refusal counts from its
    /// end: <c>config/keys.txt</c> refuses that file below any folder, and <c>keys.txt</c> alone.
    /// </summary>
    private static string[] Tail(string pattern)
    {
        var names = pattern.Split('/', '\\').Where(n => n is not ("" or "." or "~")).ToList();
        while (names.Count > 0 && names[^1] is "**" or "*") names.RemoveAt(names.Count - 1); // a whole folder: its name
        var last = names.LastIndexOf("**");
        return [.. names.Skip(last + 1)];
    }

    /// <summary>One name of a refusal as a pattern. Made once: a work copy has a hundred thousand names to compare with it (CB-3663).</summary>
    private static Regex RefusedName(string name) =>
        new("^" + Regex.Escape(name).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase);

    /// <summary>Whether a refusal names the path, or a folder it is in.</summary>
    private static bool Names(Regex[] refused, string[] path)
    {
        for (var end = path.Length; end > 0; end--)
        {
            if (NamesLast(refused, path.AsSpan(0, end - 1), path[end - 1])) return true;
        }

        return false;
    }

    /// <summary>Whether a refusal names the path that ends with <paramref name="name"/> in <paramref name="folder"/>; the folders above are not looked at for themselves.</summary>
    private static bool NamesLast(Regex[] refused, ReadOnlySpan<string> folder, string name)
    {
        if (!refused[^1].IsMatch(name)) return false;
        for (var k = 2; k <= Math.Min(folder.Length + 1, refused.Length); k++)
        {
            if (!refused[^k].IsMatch(folder[^(k - 1)])) return false;
        }

        return true;
    }

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>The path the system opens: every link followed, and <c>..</c> counted from where the link leads. Null: a loop or unreadable.</summary>
    private static string? Real(string path)
    {
        try
        {
            var start = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(start)) return null;
            var names = new Stack<string>(Split(path[start.Length..]));
            var at = Path.GetFullPath(start);
            for (var links = 0; names.TryPop(out var name);)
            {
                if (name == ".") continue;
                if (name == "..")
                {
                    at = Path.GetDirectoryName(at) ?? at;
                    continue;
                }

                var next = Path.Combine(at, name);
                if (new FileInfo(next).LinkTarget is not { } target)
                {
                    at = next;
                    continue;
                }

                if (++links > 40) return null;
                if (Path.GetPathRoot(target) is { Length: > 0 } root)
                {
                    at = Path.GetFullPath(root);
                    target = target[root.Length..];
                }

                foreach (var n in Split(target)) names.Push(n);
            }

            return Path.TrimEndingDirectorySeparator(at);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        static IEnumerable<string> Split(string p) =>
            p.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Reverse();
    }
}
