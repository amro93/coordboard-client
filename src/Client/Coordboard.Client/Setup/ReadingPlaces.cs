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

    private static readonly StringComparison Same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh", ".env", ".claude", ".git", ".aws", ".azure", ".gnupg", ".kube", ".docker", ".coordboard", ".netrc", ".pgpass", ".npmrc", ".pypirc",
        ".git-credentials", ".mcp.json", "client.json",
    };

    private static readonly string[] SecretEnds = [".pem", ".key", ".pfx", ".p12", ".kdbx"];
    private static readonly string[] SecretStarts = [".env.", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519"];

    private readonly List<(string Path, string Real)> _roots = [];
    private readonly List<string[]> _refused;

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

        _refused = [.. denies.Where(d => d.StartsWith("Read(", StringComparison.Ordinal) && d.EndsWith(')')).Select(d => Tail(d[5..^1])).Where(p => p.Length > 0)];
        ReadsNothing = denies.Any(d => d is "Read" or "Read(*)" or "Read(**)" or "Read(/**)" or "Read(./**)");
    }

    /// <summary>The settings refuse every read.</summary>
    public bool ReadsNothing { get; }

    /// <summary>The path a word names when the shell stands in <paramref name="from"/>; null when it may not be read without asking.</summary>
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
        if (Within(full, r => r.Path) is not { } inside || IsSecret(inside)) return null; // before the disk is touched
        if (Real(asWritten) is not { } real || Within(real, r => r.Real) is not { } insideReal || IsSecret(insideReal)) return null;
        return !mustExist || Path.Exists(real) ? full : null;
    }

    /// <summary>
    /// Whether git, started at <paramref name="path"/>, works with the repository of the place that holds it. A folder on the way
    /// up with a <c>.git</c> or a <c>HEAD</c> may be a repository of its own, whose settings can name programs git then starts.
    /// </summary>
    public bool InWorkCopy(string path)
    {
        if (Real(path) is not { } real || Within(real, r => r.Real) is not { } inside) return false;
        var root = real[..^inside.Length];
        if (!Path.Exists(Path.Combine(root, ".git"))) return false;
        for (var at = Directory.Exists(real) ? real : Path.GetDirectoryName(real); at is not null && at.Length > root.Length; at = Path.GetDirectoryName(at))
        {
            if (!Directory.Exists(at)) continue;
            if (Entries(at).Select(e => Path.GetFileName(e)!).Any(n => n.Equals(".git", StringComparison.OrdinalIgnoreCase) || n.Equals("HEAD", StringComparison.OrdinalIgnoreCase))) return false;
        }

        return true;
    }

    /// <summary>Whether a name inside a git revision (or a path of it) is one that always asks.</summary>
    public bool IsSecret(string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        var names = relative.Split('/', '\\').Where(n => n.Length > 0 && n != ".").ToArray();
        return names.Any(IsSecretName) || _refused.Any(p => Names(p, names));
    }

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
        var folders = new Stack<string>([path]);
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
                         && (Within(entry.FullName, r => r.Path) is not { } inside || IsSecret(inside)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static IEnumerable<string> Entries(string dir) => Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions { AttributesToSkip = 0 });

    private static bool IsSecretName(string name) =>
        SecretNames.Contains(name) || SecretEnds.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) || SecretStarts.Any(s => name.StartsWith(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>The path below the innermost folder that holds it ("" for the folder itself); null when none does.</summary>
    private string? Within(string path, Func<(string Path, string Real), string> side) =>
        _roots.Select(side).Where(r => string.Equals(path, r, Same) || path.StartsWith(r + Path.DirectorySeparatorChar, Same))
            .OrderByDescending(r => r.Length).Select(r => path[r.Length..]).FirstOrDefault();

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

    /// <summary>Whether a refusal names the path, or a folder it is in.</summary>
    private static bool Names(string[] refused, string[] path)
    {
        for (var end = path.Length; end > 0; end--)
        {
            var n = Math.Min(end, refused.Length);
            if (Enumerable.Range(1, n).All(k => Regex.IsMatch(path[end - k], "^" + Regex.Escape(refused[^k]).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase)))
                return true;
        }

        return false;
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
