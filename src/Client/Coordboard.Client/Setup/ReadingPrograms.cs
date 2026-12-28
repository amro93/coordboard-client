using System.Text.RegularExpressions;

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

    private sealed record Call(List<ShellWord> Rest, HashSet<string> Used, List<(string Name, string Value)> Values);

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
        ["status"] = new("sbuvz", Long: ["--short", "--branch", "--porcelain", "--porcelain=", "--untracked-files", "--untracked-files=", "--ignored", "--long", "--show-stash", "--ahead-behind"],
            Attached: Untracked()),
        ["log"] = new("pswbiEFRz", "nSGL", Show, Diff()),
        ["show"] = new("pswbiEFRz", "nSG", Show, Diff()),
        ["diff"] = new("pswbRz", "SG", Show, Diff()),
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
        ["fetch"] = new("q", Long: ["--quiet"]),
    };

    [GeneratedRegex(@"^-\d+$")]
    private static partial Regex Number();

    [GeneratedRegex(@"^-(\d+|U\d+|[MC]\d*%?)$")]
    private static partial Regex Diff();

    [GeneratedRegex("^-u(no|normal|all)$")]
    private static partial Regex Untracked();

    /// <summary>sed prints lines by their numbers: no search, no other command (some write files or start programs).</summary>
    [GeneratedRegex(@"^\s*(\d+|\$)(\s*,\s*(\d+|\$|\+\d+))?\s*p\s*([;\n]\s*(\d+|\$)(\s*,\s*(\d+|\$|\+\d+))?\s*p\s*)*;?\s*$")]
    private static partial Regex PrintLines();

    /// <summary>Whether the whole command only reads, starting in <paramref name="folder"/>.</summary>
    public static bool OnlyReads(string command, string folder, ReadingPlaces places)
    {
        ArgumentNullException.ThrowIfNull(places);
        if (places.ReadsNothing || ShellLine.Read(command) is not { Count: > 0 } parts || places.Find(folder, ".") is not { } start) return false;
        IReadOnlyList<string> at = [start]; // every folder the shell may stand in
        foreach (var part in parts)
        {
            if (part.Programs is [[{ Raw: "cd" }, ..] cd])
            {
                if (cd.Count != 2 || cd[1].IsOpen || cd[1].Raw.StartsWith('-')) return false;
                var next = at.Select(a => places.Find(a, cd[1].Text)).ToList();
                if (next.Any(n => n is null || !Directory.Exists(n))) return false;
                at = [.. (part.Always ? next : at.Concat(next)).OfType<string>().Distinct(StringComparer.Ordinal)];
                if (at.Count > 8) return false;
                continue;
            }

            if (!part.Programs.All(p => at.All(a => Reads(p, a, places)))) return false;
        }

        return true;
    }

    private static bool Reads(IReadOnlyList<ShellWord> words, string at, ReadingPlaces places)
    {
        if (words[0].IsOpen) return false;
        IReadOnlyList<ShellWord> args = [.. words.Skip(1)];
        return words[0].Raw switch
        {
            "echo" => args.All(a => !a.IsOpen),
            "pwd" => args.Count == 0,
            "cat" => Take(args, Cat) is { } cat && Files(cat.Rest, at, places),
            "head" or "tail" => Take(args, HeadTail) is { } ends && Files(ends.Rest, at, places),
            "wc" => Take(args, Wc) is { } wc && Files(wc.Rest, at, places),
            "cut" => Take(args, Cut) is { } cut && Files(cut.Rest, at, places),
            "ls" => Take(args, Ls) is { } ls && Files(ls.Rest, at, places),
            "sort" => Take(args, Sort) is { } sort && NoneOpen(sort.Rest) && Files(sort.Rest, at, places),
            "uniq" => Take(args, Uniq) is { } uniq && uniq.Rest.Count <= 1 && NoneOpen(uniq.Rest) && Files(uniq.Rest, at, places), // a second file is written
            "sed" => Take(args, Sed) is { } sed && SedReads(sed, at, places),
            "grep" => Take(args, Grep) is { } grep && GrepReads(grep, at, places),
            "git" => GitReads(args, at, places),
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

    private static bool GrepReads(Call call, string at, ReadingPlaces places)
    {
        if (AfterPattern(call) is not { } files || !Files(files, at, places)) return false;
        if (!call.Used.Overlaps(["r", "--recursive"])) return true;
        var only = call.Values.Where(v => v.Name == "--include=")
            .Select(v => new Regex("^" + Regex.Escape(v.Value).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$", RegexOptions.Singleline)).ToList();
        if (call.Values.Any(v => v.Name == "--include=" && v.Value.AsSpan().IndexOfAny('[', '\\') >= 0)) only.Clear(); // not read here: every file counts
        var without = call.Values.Where(v => v.Name == "--exclude-dir=").Select(v => v.Value).ToList();
        var paths = files.Count == 0 ? [at] : files.SelectMany(f => f.IsOpen ? places.Expand(at, f) ?? [] : [f.Text]).Select(f => Path.Combine(at, f)).ToList();
        return paths.All(p => places.TreeIsPlain(Path.GetFullPath(p), only, without));
    }

    private static bool GitReads(IReadOnlyList<ShellWord> args, string at, ReadingPlaces places)
    {
        var i = 0;
        for (; i < args.Count && args[i].Raw.StartsWith('-'); i++)
        {
            if (args[i].Raw == "--no-pager") continue;
            if (args[i].Raw != "-C" || i + 1 >= args.Count || args[i + 1].IsOpen || places.Find(at, args[i + 1].Text) is not { } folder || !Directory.Exists(folder)) return false;
            at = folder;
            i++;
        }

        if (i >= args.Count || args[i].IsOpen || !Git.TryGetValue(args[i].Raw, out var options) || Take([.. args.Skip(i + 1)], options) is not { } call) return false;
        var rest = call.Rest;
        return args[i].Raw switch
        {
            "fetch" => rest.Select(r => r.Raw).ToList() is ["origin"] or ["origin", "main"], // only what the list names
            "ls-remote" => rest.Count > 0 && rest[0].Raw == "origin" && NoneOpen(rest),
            "worktree" => rest is [{ Raw: "list" }],
            "submodule" => rest.Count > 0 && rest[0].Raw == "status" && rest.Skip(1).All(r => InRepository(r, at, places)),
            // A name without one of these options makes a branch.
            "branch" => NoneOpen(rest) && (rest.Count == 0 || call.Used.Contains("--list")
                                           || (rest.Count == 1 && call.Used.Overlaps(["--contains", "--no-contains", "--merged", "--no-merged"]))),
            "grep" => AfterPattern(call) is { } where && where.All(r => InRepository(r, at, places)),
            // %G asks gpg, a program of its own.
            _ => !call.Values.Any(v => v.Name is "--format=" or "--pretty=" && v.Value.Contains("%G", StringComparison.Ordinal))
                 && rest.All(r => InRepository(r, at, places))
                 && call.Values.Where(v => v.Name == "L").All(v => !places.IsSecret(v.Value[(v.Value.LastIndexOf(':') + 1)..])),
        };
    }

    /// <summary>
    /// A revision or a path given to git, which reads only what the repository holds. It must not lead out of the folder (git
    /// then compares any two files) nor name a file that always asks, also not inside a revision (<c>HEAD:.env</c>).
    /// </summary>
    private static bool InRepository(ShellWord word, string at, ReadingPlaces places)
    {
        if (word.Raw.Length == 0) return false;
        if (word.IsOpen && places.Expand(at, word) is null) return false;
        var text = word.Text;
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

    /// <summary>The options and the other words of a call; null when an option is not one of <paramref name="known"/>.</summary>
    private static Call? Take(IReadOnlyList<ShellWord> args, Options known)
    {
        var call = new Call([], new(StringComparer.Ordinal), []);
        var done = false;
        for (var i = 0; i < args.Count; i++)
        {
            var text = args[i].Text;
            if (done || text == "-" || !text.StartsWith('-'))
            {
                call.Rest.Add(args[i]);
                continue;
            }

            if (text == "--")
            {
                done = true;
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
            if (known.Attached?.IsMatch(text) == true) continue;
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

        return call;
    }
}
