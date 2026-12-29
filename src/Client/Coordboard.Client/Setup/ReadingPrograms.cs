using System.Text.RegularExpressions;
using Coordboard.Client.Agents;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-3501: which programs only read, and with which options. Every option is named here: one that is not (a new one, an
/// abbreviated one, one that writes a file or starts a program) makes the command ask. So does a file that
/// <see cref="ReadingPlaces"/> does not give.
/// </summary>
public static partial class ReadingPrograms
{
    /// <summary>The options of one program.</summary>
    /// <param name="Flags">Letters that stand alone.</param>
    /// <param name="Valued">Letters with a value, attached or as the next word.</param>
    /// <param name="Long">Long options, whole; one that ends with <c>=</c> takes any value attached.</param>
    /// <param name="Attached">Other short forms, such as <c>-5</c> or <c>-U3</c>.</param>
    private sealed record Options(string Flags, string Valued = "", string[]? Long = null, Regex? Attached = null);

    /// <summary>A call taken apart. Paths: where in Rest the words after <c>--</c> begin; null without one.</summary>
    private sealed record Call(List<ShellWord> Rest, HashSet<string> Used, List<(string Name, string Value)> Values, int? Paths = null);

    private static readonly Options Cat = new("nAbsETvet");
    private static readonly Options HeadTail = new("qv", "nc", Attached: Number());
    private static readonly Options Wc = new("lwcmL");
    private static readonly Options Cut = new("sn", "cfdb");
    private static readonly Options Sort = new("rnufhVbgds", "kt");
    private static readonly Options Uniq = new("cdui", "fsw");
    private static readonly Options Ls = new("aAlhrtR1dSFpgoisG", Long: ["--all", "--almost-all", "--color=never", "--color=auto", "--human-readable", "--recursive"]);
    private static readonly Options Sed = new("nEr", "e", ["--quiet", "--silent", "--regexp-extended", "--expression="]);

    private static readonly Options Grep = new("nrilLcvwxohHEFPGsqaI", "ABCme",
        ["--include=", "--exclude=", "--exclude-dir=", "--color=never", "--color=auto", "--recursive", "--line-number", "--ignore-case", "--files-with-matches",
            "--files-without-match", "--count", "--invert-match", "--word-regexp", "--only-matching", "--no-filename", "--with-filename", "--extended-regexp",
            "--fixed-strings", "--perl-regexp", "--context=", "--after-context=", "--before-context=", "--max-count=", "--regexp="], Number());

    /// <summary>
    /// The options with which grep reads only its input when no file is named. ugrep searches the folder too, also with a pipe,
    /// for a number (<c>-3</c> is a depth there) and for an <c>--include</c> with a slash.
    /// </summary>
    private static readonly HashSet<string> GrepInput = new(StringComparer.Ordinal)
    {
        "n", "i", "l", "L", "c", "v", "w", "x", "o", "h", "H", "E", "F", "P", "G", "s", "q", "a", "I", "--color=", "--line-number", "--ignore-case",
        "--files-with-matches", "--files-without-match", "--count", "--invert-match", "--word-regexp", "--only-matching", "--no-filename", "--with-filename",
        "--extended-regexp", "--fixed-strings", "--perl-regexp", "--context=", "--after-context=", "--before-context=", "--max-count=", "--regexp=",
    };

    private static readonly string[] Show =
    [
        "--oneline", "--stat", "--stat=", "--shortstat", "--numstat", "--name-only", "--name-status", "--summary", "--patch", "--no-patch", "--graph", "--decorate", "--decorate=",
        "--no-decorate", "--all", "--branches", "--remotes", "--tags", "--merges", "--no-merges", "--first-parent", "--reverse", "--follow", "--cached", "--staged",
        "--no-color", "--color=never", "--word-diff", "--word-diff=", "--ignore-all-space", "--ignore-space-change", "--ignore-blank-lines", "--minimal", "--full-index", "--abbrev-commit",
        "--abbrev=", "--diff-filter=", "--date=", "--format=", "--pretty", "--pretty=", "--since=", "--until=", "--after=", "--before=", "--author=", "--committer=", "--grep=",
        "--max-count=", "--skip=", "--unified=", "--submodule", "--submodule=", "--no-renames", "--find-renames", "--no-ext-diff", "--no-textconv", "--merge-base", "--quiet",
        "--exit-code", "--check", "--cherry-pick", "--cherry-mark", "--left-right", "--left-only", "--right-only", "--count", "--topo-order", "--date-order", "--raw",
    ];

    private static readonly Dictionary<string, Options> Git = new(StringComparer.Ordinal)
    {
        ["status"] = new("sbuz", Long: ["--short", "--branch", "--porcelain", "--porcelain=", "--untracked-files", "--untracked-files=", "--ignored", "--long", "--show-stash", "--ahead-behind", "--ignore-submodules="],
            Attached: Untracked()),
        ["log"] = new("pswbiEFRz", "nSG", Show, Diff()),
        ["show"] = new("pswbiEFRz", "nSG", Show, Diff()),
        ["diff"] = new("pswbRz", "SG", [.. Show, "--ignore-submodules="], Diff()),
        ["grep"] = new("nilLcvwEFPGhHIoqpW", "ABCme",
            ["--cached", "--count", "--name-only", "--files-with-matches", "--line-number", "--ignore-case", "--word-regexp", "--extended-regexp", "--fixed-strings", "--perl-regexp",
                "--show-function", "--function-context", "--heading", "--break", "--no-color", "--color=never", "--context=", "--after-context=", "--before-context=", "--max-count=", "--max-depth=",
                "--and", "--or", "--not", "--all-match", "--recurse-submodules", "--full-name"], Number()),
        ["ls-files"] = new("scdmotuz", Long: ["--stage", "--cached", "--deleted", "--modified", "--others", "--exclude-standard", "--unmerged", "--full-name", "--error-unmatch", "--recurse-submodules"]),
        ["ls-tree"] = new("rtdlz", Long: ["--name-only", "--name-status", "--long", "--full-tree", "--full-name", "--abbrev", "--abbrev="]),
        ["ls-remote"] = new("htq", Long: ["--heads", "--branches", "--tags", "--refs", "--quiet", "--exit-code", "--symref"]),
        ["rev-parse"] = new("q", Long: ["--short", "--short=", "--verify", "--quiet", "--abbrev-ref", "--symbolic-full-name", "--show-toplevel", "--show-prefix", "--show-cdup", "--git-dir",
            "--git-common-dir", "--absolute-git-dir", "--is-inside-work-tree", "--path-format=absolute", "--path-format=relative"]),
        ["branch"] = new("arv", Long: ["--list", "--all", "--remotes", "--show-current", "--verbose", "--no-color", "--color=never", "--sort=", "--format=", "--contains", "--no-contains",
            "--merged", "--no-merged", "--contains=", "--no-contains=", "--merged=", "--no-merged=", "--points-at="]),
        ["worktree"] = new("vz", Long: ["--porcelain", "--verbose"]),
        ["submodule"] = new("", Long: ["--cached", "--recursive"]),
        ["fetch"] = new("q", Long: ["--quiet", "--no-recurse-submodules"]),
    };

    /// <summary>Options that make git print what is in the files.</summary>
    private static readonly string[] Contents = ["p", "--patch", "--unified=", "--word-diff", "--word-diff=", "--check"];

    /// <summary>Options that print something else than the files' contents, when none of <see cref="Contents"/> is there.</summary>
    private static readonly string[] NoContents = ["s", "--no-patch", "--stat", "--stat=", "--shortstat", "--numstat", "--name-only", "--name-status", "--summary", "--raw", "--quiet"];

    /// <summary>More options that only change how a commit is shown, and not which files are.</summary>
    private static readonly string[] Looks = ["z", "--oneline", "--graph", "--decorate", "--decorate=", "--format=", "--pretty", "--pretty=", "--left-right", "--exit-code", "--submodule", "--submodule="];

    [GeneratedRegex(@"^-\d+$")]
    private static partial Regex Number();

    [GeneratedRegex(@"^-(\d+|U\d+|[MC]\d*%?)$")]
    private static partial Regex Diff();

    [GeneratedRegex("^-u(no|normal|all)$")]
    private static partial Regex Untracked();

    /// <summary>sed prints lines by their numbers: no search, no other command (some write files or start programs).</summary>
    [GeneratedRegex(@"^\s*(\d+|\$)(\s*,\s*(\d+|\$|\+\d+))?\s*p\s*([;\n]\s*(\d+|\$)(\s*,\s*(\d+|\$|\+\d+))?\s*p\s*)*;?\s*$")]
    private static partial Regex PrintLines();

    /// <summary>
    /// CB-3958: whether one of a person's ask rules names the command or a part of it. Git is also compared without its
    /// options before the subcommand (<c>git -C folder log</c> is a <c>git log</c>). What can't be taken apart asks anyway.
    /// </summary>
    public static bool AsksFor(string command, IReadOnlyList<string> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Count == 0) return false;
        if (ShellLine.Read(command) is not { } parts) return true;
        var texts = new List<string> { command };
        foreach (var words in parts.SelectMany(p => p.Programs))
        {
            var text = words.Select(w => w.Text).ToList();
            texts.Add(string.Join(' ', text));
            if (text[0] != "git") continue;
            var i = 1;
            while (i < text.Count && text[i].StartsWith('-')) i += text[i] == "-C" ? 2 : 1;
            texts.Add(string.Join(' ', text.Skip(i).Prepend("git")));
        }

        // A rule's star stops at a line break, also one inside quotes.
        return texts.Select(t => t.ReplaceLineEndings(" ")).Any(t => rules.Any(r => r == "*" || HeadlessPermissions.Covers(r, "Bash", t)));
    }

    /// <summary>Whether the whole command only reads, starting in <paramref name="folder"/>. <paramref name="git"/> says which files a git command would print.</summary>
    public static bool OnlyReads(string command, string folder, ReadingPlaces places, IGitCommands git)
    {
        ArgumentNullException.ThrowIfNull(places);
        ArgumentNullException.ThrowIfNull(git);
        if (places.ReadsNothing || ShellLine.Read(command) is not { Count: > 0 } parts || places.Find(folder, ".") is not { } start) return false;
        // Every folder the shell may stand in. Known: named by its full path in this command. The first one is not: the call
        // before may have ended in another folder.
        IReadOnlyList<(string Path, bool Known)> at = [(start, false)];
        // The folders gone into from that first one: all that are possible, and those when every part joined by && went well.
        IReadOnlyList<string> all = [""], sure = all;
        foreach (var part in parts)
        {
            if (!part.After) sure = all;
            if (part.Programs is [[{ Raw: "cd" }, ..] cd])
            {
                if (cd.Count != 2 || cd[1].IsOpen || cd[1].Raw.StartsWith('-')) return false;
                var next = at.Select(a => (Path: places.Find(a.Path, cd[1].Text) ?? "", Known: a.Known || IsWhole(cd[1]))).ToList();
                if (next.Any(n => !Directory.Exists(n.Path))) return false;
                at = [.. (part.Always ? next : at.Concat(next)).Distinct()];
                sure = IsWhole(cd[1]) ? [] : [.. sure.Select(s => s + "/" + cd[1].Raw)];
                all = part.Always && IsWhole(cd[1]) ? [] : [.. all.Concat(sure).Distinct()];
                if (at.Count > 8 || all.Count > 16) return false;
                continue;
            }

            if (!part.Programs.All(p => at.All(a => Reads(p, new From(a.Path, a.Known, start, sure), places, git)))) return false;
        }

        return true;
    }

    /// <summary>A path from the root (<c>/c/work</c> too), the same wherever the shell stands.</summary>
    private static bool IsWhole(ShellWord word) => word.Raw.StartsWith('/') || Path.IsPathFullyQualified(word.Text);

    /// <summary>
    /// Where a program starts: the folder it is judged from. Not known: the shell may have stood in another folder than
    /// <paramref name="Start"/> before, and went from there into one of <paramref name="Before"/>.
    /// </summary>
    private sealed record From(string Path, bool Known, string Start, IReadOnlyList<string> Before);

    private static bool Reads(IReadOnlyList<ShellWord> words, From origin, ReadingPlaces places, IGitCommands git)
    {
        var at = origin.Path;
        if (words[0].IsOpen) return false;
        IReadOnlyList<ShellWord> args = [.. words.Skip(1)];
        return words[0].Raw switch
        {
            "echo" => args.All(a => !a.IsOpen),
            "pwd" => args.Count == 0,
            "cat" => Take(args, Cat) is { } cat && Prints(cat.Rest, origin, places),
            "head" or "tail" => Take(args, HeadTail) is { } ends && Prints(ends.Rest, origin, places),
            "wc" => Take(args, Wc) is { } wc && Files(wc.Rest, at, places),
            "cut" => Take(args, Cut) is { } cut && Prints(cut.Rest, origin, places),
            "ls" => Take(args, Ls) is { } ls && Files(ls.Rest, at, places),
            "sort" => Take(args, Sort) is { } sort && NoneOpen(sort.Rest) && Files(sort.Rest, at, places),
            "uniq" => Take(args, Uniq) is { } uniq && uniq.Rest.Count <= 1 && NoneOpen(uniq.Rest) && Files(uniq.Rest, at, places), // a second file is written
            "sed" => Take(args, Sed) is { } sed && SedReads(sed, at, places),
            "grep" => Take(args, Grep) is { } grep && GrepReads(grep, origin, places),
            "git" => GitReads(args, origin, places, git),
            _ => false,
        };
    }

    private static bool SedReads(Call call, string at, ReadingPlaces places)
    {
        if (!call.Used.Overlaps(["n", "--quiet", "--silent"]) || !NoneOpen(call.Rest)) return false;
        var scripts = call.Values.Select(v => v.Value).ToList();
        var files = call.Rest;
        if (scripts.Count == 0)
        {
            if (files.Count == 0) return false;
            scripts.Add(files[0].Text);
            files = files[1..];
        }

        return scripts.All(s => PrintLines().IsMatch(s)) && Files(files, at, places);
    }

    /// <summary>Claude Code's Bash has ugrep in place of grep: that one reads the files of a folder without -r too.</summary>
    private static bool GrepReads(Call call, From origin, ReadingPlaces places)
    {
        var at = origin.Path;
        if (AfterPattern(call) is not { } files || !Files(files, at, places)) return false;
        if (files.Count == 0 || files.Any(f => f.Raw == "-"))
        {
            if (!call.Used.IsSubsetOf(GrepInput)) files = [.. files, new ShellWord(".")];
            else if (files.Count == 0) return true;
        }

        var only = call.Values.Where(v => v.Name == "--include=")
            .Select(v => new Regex("^" + Regex.Escape(v.Value).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$", RegexOptions.Singleline)).ToList();
        // A file that no pattern names is read too, unless the first pattern is an --include.
        if (call.Values.FirstOrDefault(v => v.Name is "--include=" or "--exclude=").Name == "--exclude=") only.Clear();
        if (call.Values.Any(v => v.Name == "--include=" && v.Value.AsSpan().IndexOfAny('[', '\\', '/') >= 0)) only.Clear(); // not read here (ugrep holds a slash against the path): every file counts
        var without = call.Values.Where(v => v.Name == "--exclude-dir=").Select(v => v.Value).ToList();
        var paths = files.SelectMany(f => f.IsOpen ? places.Expand(at, f) ?? [] : [f.Text]).Select(f => Path.Combine(at, f));
        return paths.All(p => places.TreeIsPlain(Path.GetFullPath(p), only, without))
               && !(origin.Known ? [] : files.Where(f => !IsWhole(f) && f.Raw != "-")).Any(f => places.MayMeetSecret(origin.Start, origin.Before, f, tree: true, only, without));
    }

    private static bool GitReads(IReadOnlyList<ShellWord> args, From origin, ReadingPlaces places, IGitCommands git)
    {
        var at = origin.Path;
        var i = 0;
        for (; i < args.Count && args[i].Raw.StartsWith('-'); i++)
        {
            if (args[i].Raw == "--no-pager") continue;
            if (args[i].Raw != "-C" || i + 1 >= args.Count || args[i + 1].IsOpen || places.Find(at, args[i + 1].Text) is not { } folder || !Directory.Exists(folder)) return false;
            origin = IsWhole(args[i + 1]) ? origin with { Known = true } : origin with { Before = [.. origin.Before.Select(b => b + "/" + args[i + 1].Raw)] };
            at = folder;
            i++;
        }

        if (!places.InWorkCopy(at) || (!origin.Known && places.HoldsAnotherRepository())) return false;
        if (i >= args.Count || args[i].IsOpen || !Git.TryGetValue(args[i].Raw, out var options) || Take([.. args.Skip(i + 1)], options) is not { } call) return false;
        var rest = call.Rest;
        // Before anything is asked of git here: these look into the repositories below, whose settings can name a program too.
        if (LooksInside(args[i].Raw, call, at, git) && places.HoldsAnUnknownRepository(at)) return false;
        return args[i].Raw switch
        {
            "fetch" => rest.Select(r => r.Raw).ToList() is ["origin"] or ["origin", "main"], // only what the list names
            "ls-remote" => rest.Count > 0 && rest[0].Raw == "origin" && NoneOpen(rest),
            "worktree" => rest is [{ Raw: "list" }],
            "submodule" => rest.Count > 0 && rest[0].Raw == "status" && rest.Skip(1).All(r => InRepository(r, at, places)),
            // A name without one of these options makes a branch.
            // Its signature fields start gpg, a program of its own.
            "branch" => NoneOpen(rest) && !call.Values.Any(v => v.Value.Contains("signature", StringComparison.OrdinalIgnoreCase)) && (rest.Count == 0 || call.Used.Contains("--list")
                                           || (rest.Count == 1 && call.Used.Overlaps(["--contains", "--no-contains", "--merged", "--no-merged"]))),
            "grep" => AfterPattern(call) is { } where && where.All(r => InRepository(r, at, places)) && PrintsNoSecret("grep", call, origin with { Path = at }, places, git),
            // %G asks gpg, a program of its own; --submodule=diff prints files of another repository.
            _ => !call.Values.Any(v => v.Name is "--format=" or "--pretty=" && v.Value.Contains("%G", StringComparison.Ordinal))
                 && !call.Values.Any(v => v.Name == "--submodule=" && v.Value is not ("short" or "log"))
                 && rest.All(r => InRepository(r, at, places))
                 && PrintsNoSecret(args[i].Raw, call, origin with { Path = at }, places, git),
        };
    }

    /// <summary>
    /// Whether git asks the state of the repositories inside, and so starts what their <c>core.fsmonitor</c> names (seen with git
    /// 2.43 and 2.53): status, a diff with the files on the disk, and what goes through submodules. A diff of the index or of
    /// commits doesn't, nor do status and diff with --ignore-submodules=all or =dirty. fetch goes on to a submodule when the
    /// commits it got have moved it, and then runs that one's <c>remote.origin.uploadpack</c>.
    /// </summary>
    private static bool LooksInside(string name, Call call, string at, IGitCommands git)
    {
        if (call.Used.Overlaps(["--recurse-submodules", "--recursive"])) return true;
        if (name == "fetch") return !call.Used.Contains("--no-recurse-submodules");
        if (name is not ("status" or "diff")) return false;
        var ignored = call.Values.Where(v => v.Name == "--ignore-submodules=").Select(v => v.Value).ToList();
        if (ignored.Count > 0 && ignored.All(v => v is "all" or "dirty")) return false;
        if (name == "status") return true;
        if (call.Used.Overlaps(["--cached", "--staged"])) return false;
        // Not a name that is a file here: git may take it for one.
        var commits = call.Rest.Take(call.Paths ?? call.Rest.Count).Select(r => r.Text).Where(r => !Path.Exists(Path.Combine(at, r))).ToList();
        return !commits.Any(IsRange) && commits.Count(c => git.Run(at, "rev-parse", "--verify", "--quiet", c + "^{commit}") is not null) < 2;

        static bool IsRange(string text) => text.Contains("..", StringComparison.Ordinal) && !text.StartsWith("..", StringComparison.Ordinal) && !text.Contains("/..", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether none of the files a git command prints is one that always asks. git says which these are: the same command, with
    /// the names in place of the contents. So its patterns, a folder, a rename or no path at all are read as git reads them.
    /// </summary>
    private static bool PrintsNoSecret(string name, Call call, From origin, ReadingPlaces places, IGitCommands git)
    {
        var at = origin.Path;
        if (name is not ("log" or "show" or "diff" or "grep")) return true;
        var contents = name == "grep" || call.Used.Overlaps(Contents) || call.Used.Any(u => u.StartsWith("-U", StringComparison.Ordinal))
                       || (name != "log" && !call.Used.Overlaps(NoContents));
        if (!contents && name != "show") return true; // show prints an object given by its number, whatever the options say

        var rest = call.Rest;
        var paths = call.Paths ?? rest.Count;
        if (name == "grep" && AfterPattern(call) is { } where)
        {
            paths = Math.Max(0, paths - (rest.Count - where.Count));
            rest = where;
        }

        if (rest.Take(paths).Any(r => NamesAnObject(r.Text, at, git))) return false;
        if (!contents) return true;
        if (!origin.Known)
        {
            // git answers below for this folder only. A path means another one when the shell stands elsewhere.
            if (call.Used.Contains("--follow")) return false;
            List<ShellWord> below = [.. (call.Paths is null ? rest : rest.Skip(paths)).Where(r => !IsWhole(r))];
            if (name == "grep" && (call.Paths is null || rest.Count == paths) && origin.Before is not [""]) below.Add(new ShellWord("."));
            if (below.Any(b => places.MayMeetSecret(origin.Start, origin.Before, b, tree: true, git: true))) return false;
        }

        List<string> ask;
        if (name == "grep")
        {
            ask = ["grep", "-l", "-z", "--full-name", "-e", "", .. call.Used.Where(u => u is "--cached" or "--recurse-submodules")];
        }
        else
        {
            if (name == "show" && rest.Take(paths).Any(r => r.Text.Contains(':', StringComparison.Ordinal)))
            {
                // <revision>:<path> is printed as it is, and its name is judged already.
                var others = rest.Take(paths).Where(r => !r.Text.Contains(':', StringComparison.Ordinal)).ToList();
                if (others.Count == 0) return true;
                rest = [.. others, .. rest.Skip(paths)];
                paths = others.Count;
            }

            bool Kept(string option) => !Contents.Contains(option) && !NoContents.Contains(option) && !Looks.Contains(option) && !option.StartsWith("-U", StringComparison.Ordinal);
            ask = [name, .. call.Used.Where(u => Kept(u) && !u.EndsWith('=')).Select(u => u.StartsWith('-') ? u : "-" + u),
                .. call.Values.Where(v => Kept(v.Name)).Select(v => (v.Name.StartsWith('-') ? v.Name : "-" + v.Name) + v.Value), "--name-status", "-z"];
            // This one runs before anybody was asked, so it must not look into a repository inside. Of a submodule a diff prints
            // the number of its commit only.
            ask.Add(name == "diff" ? "--ignore-submodules=all" : "--format=");
        }

        ask.AddRange(rest.Take(paths).Select(r => r.Text));
        if (call.Paths is not null) ask.Add("--");
        ask.AddRange(rest.Skip(paths).Select(r => r.Text));
        // A name of grep begins with its revision. No answer: not known, so it asks.
        return git.Run(at, [.. ask]) is { } names && !names.Split('\0', '\n').Any(n => n.Split(':').Any(places.IsSecret));
    }

    /// <summary>Whether a revision is, or begins with, a file or folder given by its number: its name is then not known.</summary>
    private static bool NamesAnObject(string text, string at, IGitCommands git) =>
        text.Split(':')[0].Split("..").Select(r => r.TrimStart('.', '^')).Where(r => r.Length > 0)
            .Any(r => git.Run(at, "cat-file", "-t", r + "^{}")?.Trim() is "blob" or "tree");

    /// <summary>
    /// A revision or a path given to git, which reads only what the repository holds. It must not lead out of the folder (git
    /// then compares any two files) nor name a file that always asks, also not inside a revision (<c>HEAD:.env</c>).
    /// </summary>
    private static bool InRepository(ShellWord word, string at, ReadingPlaces places)
    {
        if (word.Raw.Length == 0 || word.Raw[0] == ':') return false; // the index, or a path with git's own signs
        if (word.IsOpen && places.Expand(at, word) is null) return false;
        var text = word.Text;
        if (Path.Exists(Path.Combine(at, text)) && (places.Find(at, text) is null || !places.InWorkCopy(Path.Combine(at, text)))) return false;
        if (Path.IsPathFullyQualified(text)) return places.Find(at, text, mustExist: false) is not null;
        if (text.Split(':').Any(places.IsSecret)) return false;
        return text.Contains(':', StringComparison.Ordinal) || places.Find(at, text, mustExist: false) is not null;
    }

    /// <summary>The words after the pattern of a search; null when it has none.</summary>
    private static List<ShellWord>? AfterPattern(Call call) =>
        call.Values.Any(v => v.Name is "e" or "--regexp=") ? call.Rest
        : call.Rest.Count > 0 && !call.Rest[0].IsOpen ? call.Rest[1..] : null;

    private static bool NoneOpen(IEnumerable<ShellWord> words) => words.All(w => !w.IsOpen);

    /// <summary>Every file may be read. An open word must stand for at least one.</summary>
    private static bool Files(IEnumerable<ShellWord> words, string at, ReadingPlaces places) =>
        words.All(w => w.IsOpen ? places.Expand(at, w) is { Count: > 0 } : w.Raw == "-" || places.Find(at, w.Text) is not null);

    /// <summary>The same for a program that prints what is in the files: an open word may stand for others in another folder.</summary>
    private static bool Prints(IReadOnlyList<ShellWord> words, From origin, ReadingPlaces places) =>
        Files(words, origin.Path, places) && (origin.Known || !words.Any(w => w.IsOpen && !IsWhole(w) && places.MayMeetSecret(origin.Start, origin.Before, w, tree: false)));

    /// <summary>The options and the other words of a call; null when an option is not one of <paramref name="known"/>.</summary>
    private static Call? Take(IReadOnlyList<ShellWord> args, Options known)
    {
        var call = new Call([], new(StringComparer.Ordinal), []);
        int? paths = null;
        for (var i = 0; i < args.Count; i++)
        {
            var text = args[i].Text;
            if (paths is not null || text == "-" || !text.StartsWith('-'))
            {
                call.Rest.Add(args[i]);
                continue;
            }

            if (text == "--")
            {
                paths = call.Rest.Count;
                continue;
            }

            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = text.IndexOf('=', StringComparison.Ordinal);
                var name = equals < 0 ? text : text[..(equals + 1)];
                if (known.Long is null) return null;
                if (equals >= 0 && known.Long.Contains(name, StringComparer.Ordinal)) call.Values.Add((name, text[(equals + 1)..]));
                else if (args[i].IsOpen || !known.Long.Contains(text, StringComparer.Ordinal)) return null;
                call.Used.Add(name);
                continue;
            }

            if (args[i].IsOpen) return null;
            if (known.Attached?.IsMatch(text) == true)
            {
                call.Used.Add(text);
                continue;
            }

            for (var k = 1; k < text.Length; k++)
            {
                var letter = text[k];
                if (known.Flags.Contains(letter, StringComparison.Ordinal))
                {
                    call.Used.Add(letter.ToString());
                    continue;
                }

                if (!known.Valued.Contains(letter, StringComparison.Ordinal)) return null;
                if (k + 1 < text.Length) call.Values.Add((letter.ToString(), text[(k + 1)..]));
                else if (++i < args.Count && !args[i].IsOpen) call.Values.Add((letter.ToString(), args[i].Text));
                else return null;
                break;
            }
        }

        return call with { Paths = paths };
    }
}
