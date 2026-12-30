using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>CB-3029: what a change does to the tests that were there before it.</summary>
public sealed record TestChangeCount(int RemovedFiles, IReadOnlyList<string> RemovedTests, int Skipped, int MovedFiles)
{
    /// <summary>The line starts with this, so the board can read it: keep it as the board's TestChangeLine has it.</summary>
    public const string Start = "Test changes, counted by the client:";

    private const int Named = 5;

    /// <summary>The line for the hand-over note, or null when no test was removed, skipped or moved.</summary>
    public string? Line()
    {
        if (RemovedFiles == 0 && RemovedTests.Count == 0 && Skipped == 0 && MovedFiles == 0) return null;
        var text = new StringBuilder(Start).Append(" this change removes ").Append(Count(RemovedTests.Count, "test"))
            .Append(" (").Append(Count(RemovedFiles, "test file")).Append(" deleted), skips ").Append(Count(Skipped, "test"))
            .Append(" and moves ").Append(Count(MovedFiles, "test file")).Append('.');
        if (RemovedTests.Count > 0)
        {
            text.Append(" Gone or renamed: ").AppendJoin(", ", RemovedTests.Take(Named).Select(Plain));
            if (RemovedTests.Count > Named) text.Append(" and ").Append(RemovedTests.Count - Named).Append(" more");
            text.Append('.');
        }
        return text.ToString();
    }

    /// <summary>
    /// A test's title in plain words without numbers, at most 60 characters. The board reads card keys, @names, message numbers and test
    /// counts out of a hand-over note; a title must not say any of these on the builder's behalf.
    /// </summary>
    private static string Plain(string title)
    {
        var words = string.Join(' ', new string([.. title.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !w.All(char.IsDigit)));
        return words.Length <= 60 ? words : words[..60].TrimEnd() + "...";
    }

    private static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";
}

/// <summary>
/// CB-3029: reads the tests of a change before and after it, from git: which test cases are gone, which are newly skipped and
/// which files only moved. It says nothing about how good a test is. A case is known by its name, so one that moves to another
/// file is not removed; one that gets a new name is (the line says "gone or renamed").
/// </summary>
public static partial class TestChanges
{
    /// <summary>What marks a test as skipped when the board sends no list. Plain text, compared without its spaces.</summary>
    public static readonly IReadOnlyList<string> DefaultSkips =
    [
        "Skip=", "test.skip(", "test.fixme(", "test.describe.skip(", "test.describe.fixme(", "it.skip(", "describe.skip(", "@pytest.mark.skip", "pytest.skip(",
    ];

    private const int MaxFiles = 400;

    private enum Kind { None, CSharp, Script, Python }

    // [Fact], [Theory], [Fact(Skip = "...")], [SkippableFact], [Trait(...), Fact]: the method's name follows, on this line or a later one.
    [GeneratedRegex(@"^\s*\[(?:[^\]]*,\s*)?\w*(?:Fact|Theory)\b")]
    private static partial Regex CSharpTest();

    [GeneratedRegex(@"\b(?:public|internal)\b[^(=;]*?\b(?<name>\w+)\s*(?:<[^>(]*>)?\s*\(")]
    private static partial Regex CSharpMethod();

    [GeneratedRegex(@"(?<![\w.])(?:test|it)(?:\.(?:skip|only|fixme|fail))?\s*\(\s*(?<q>[""'`])(?<name>(?:\\.|(?!\k<q>)[^\\\r\n])+)\k<q>")]
    private static partial Regex ScriptTest();

    [GeneratedRegex(@"^\s*(?:async\s+)?def\s+(?<name>test\w*)\s*\(", RegexOptions.Multiline)]
    private static partial Regex PythonTest();

    private static Kind KindOf(string path)
    {
        var name = Path.GetFileName(path);
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".cs" when path.Contains("Test", StringComparison.OrdinalIgnoreCase) => Kind.CSharp,
            ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs"
                when name.Contains(".spec.", StringComparison.OrdinalIgnoreCase) || name.Contains(".test.", StringComparison.OrdinalIgnoreCase) => Kind.Script,
            ".py" when name.StartsWith("test_", StringComparison.Ordinal) || name.EndsWith("_test.py", StringComparison.Ordinal) => Kind.Python,
            _ => Kind.None,
        };
    }

    /// <summary>The names of the test cases in a file, in order; a name that is there twice is listed twice.</summary>
    internal static List<string> CasesOf(string path, string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        switch (KindOf(path))
        {
            case Kind.Script: return [.. ScriptTest().Matches(text).Select(m => m.Groups["name"].Value)];
            case Kind.Python: return [.. PythonTest().Matches(text).Select(m => m.Groups["name"].Value)];
            case Kind.CSharp:
                var found = new List<string>();
                var waiting = false;
                foreach (var line in text.Split('\n'))
                {
                    if (CSharpTest().IsMatch(line)) waiting = true;
                    if (!waiting || CSharpMethod().Match(line) is not { Success: true } m) continue;
                    found.Add(m.Groups["name"].Value);
                    waiting = false;
                }
                return found;
            default: return [];
        }
    }

    internal static int SkipsIn(string? text, IReadOnlyList<string> skips)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var marks = skips.Select(Dense).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        // A line counts once, whatever number of the marks it has ("test.describe.skip(" also has "describe.skip(").
        return text.Split('\n').Select(Dense).Count(line => marks.Exists(m => line.Contains(m, StringComparison.Ordinal)));
    }

    private static string Dense(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));

    /// <summary>
    /// Counts for the change from the trunk to <paramref name="commit"/>; null when git can't tell (no trunk, not this
    /// repository, a change of more than 400 test files).
    /// </summary>
    public static async Task<TestChangeCount?> CountAsync(string dir, string commit, IReadOnlyList<string> skips, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(skips);
        if (await BaseAsync(dir, commit, ct).ConfigureAwait(false) is not { } from) return null;
        // -z: a path with a space or an accent comes as it is. Each entry is its status and its path, a rename both paths.
        if (await GitAsync(dir, ct, "diff", "--name-status", "-z", "-M", from, commit).ConfigureAwait(false) is not { } names) return null;
        var parts = names.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var files = new List<(string? Old, string? New)>();
        for (var i = 0; i + 1 < parts.Length;)
        {
            var status = parts[i][0];
            if (status is 'R' or 'C')
            {
                if (i + 2 >= parts.Length) return null;
                files.Add((status == 'R' ? parts[i + 1] : null, parts[i + 2]));
                i += 3;
                continue;
            }
            files.Add((status == 'A' ? null : parts[i + 1], status == 'D' ? null : parts[i + 1]));
            i += 2;
        }
        files = files.FindAll(f => KindOf(f.Old ?? "") != Kind.None || KindOf(f.New ?? "") != Kind.None);
        if (files.Count > MaxFiles) return null;

        var gone = new List<(string? DeletedFile, string Case)>();
        var after = new Dictionary<string, int>(StringComparer.Ordinal);
        var skipped = 0;
        var moved = 0;
        foreach (var (old, now) in files)
        {
            var before = old is null ? null : await GitAsync(dir, ct, "show", $"{from}:{old}").ConfigureAwait(false);
            var text = now is null ? null : await GitAsync(dir, ct, "show", $"{commit}:{now}").ConfigureAwait(false);
            // A file git names and can't show: no count is better than a wrong one.
            if ((old is not null && before is null) || (now is not null && text is null)) return null;
            var cases = CasesOf(old ?? "", before);
            gone.AddRange(cases.Select(c => (now is null ? old : null, c)));
            foreach (var c in CasesOf(now ?? "", text)) after[c] = after.GetValueOrDefault(c) + 1;
            skipped += Math.Max(0, SkipsIn(text, skips) - SkipsIn(before, skips));
            if (cases.Count > 0 && old is not null && now is not null && old != now) moved++;
        }

        // The files that stay take their names first, so a deleted file's test counts as kept only when it stands elsewhere now.
        var removed = new List<(string? DeletedFile, string Case)>();
        foreach (var g in gone.OrderBy(g => g.DeletedFile is not null))
        {
            if (after.GetValueOrDefault(g.Case) > 0) after[g.Case]--;
            else removed.Add(g);
        }
        // A deleted file whose tests all stand in other files now moved, also when git doesn't see it as a rename.
        var deleted = gone.Where(g => g.DeletedFile is not null).Select(g => g.DeletedFile).Distinct(StringComparer.Ordinal).ToList();
        var lost = deleted.Count(f => removed.Exists(r => r.DeletedFile == f));
        return new TestChangeCount(lost, [.. removed.Select(r => r.Case)], skipped, moved + deleted.Count - lost);
    }

    private static async Task<string?> BaseAsync(string dir, string commit, CancellationToken ct)
    {
        foreach (var trunk in new[] { "origin/HEAD", "origin/main", "origin/master", "main", "master" })
        {
            if (await GitAsync(dir, ct, "merge-base", trunk, commit).ConfigureAwait(false) is { } mb && mb.Trim().Length > 0) return mb.Trim();
        }
        return null;
    }

    /// <summary>What git prints, or null when it fails.</summary>
    internal static async Task<string?> GitAsync(string dir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, InheritedHandles = [],
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi);
        if (p is null) return null;
        try
        {
            var output = p.StandardOutput.ReadToEndAsync(ct);
            var error = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            await error.ConfigureAwait(false);
            var text = await output.ConfigureAwait(false);
            return p.ExitCode == 0 ? text : null;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* it has ended */ }
            throw;
        }
    }
}

/// <summary>
/// CB-3029: puts the line about removed and skipped tests into an agent's hand-over to code review, as the call passes the
/// client. It never refuses a hand-over: whatever it can't tell (no folder, a commit of another repository, git too slow)
/// is logged and the call goes on unchanged.
/// </summary>
public sealed class HandoverTestChanges(IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, IWorkspaceProbe probe, ActivityLog log)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The call with the line at the end of its note, or <paramref name="body"/> itself when there is nothing to add. In a batch
    /// <paramref name="at"/> is the call's place (CB-2933).
    /// </summary>
    public async Task<byte[]> AddAsync(string handle, string? card, string? note, byte[] body, CancellationToken ct, int at = 0)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            if (string.IsNullOrWhiteSpace(note) || await LineAsync(handle, card, note, limit.Token).ConfigureAwait(false) is not { } line) return body;
            var root = JsonNode.Parse(body);
            if ((root is JsonArray batch ? batch[at] : root) is not JsonObject call || call["params"]?["arguments"] is not JsonObject args) return body;
            args["note"] = $"{note.TrimEnd()}\n{line}";
            log.Write(LogKinds.Info, handle, $"hand-over of {card ?? "the card"}: {line}");
            return Encoding.UTF8.GetBytes(root!.ToJsonString());
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.Write(LogKinds.Info, handle, $"hand-over of {card ?? "the card"}: its test changes were not counted ({e.Message}); let through");
            return body;
        }
    }

    private async Task<string?> LineAsync(string handle, string? card, string note, CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.Project is null || !cfg.Agents.TryGetValue(handle, out var local) || string.IsNullOrWhiteSpace(local.WorkDir)) return null;
        var dir = local.WorkDir;
        if (!probe.Probe(dir).Repo) return null;
        var setting = await SettingAsync(cfg.Project, handle, ct).ConfigureAwait(false);
        if (!setting.Enabled) return null;

        // The commit handed over: the first one of the note that is here and not on the trunk. The trunk's own (the one it was
        // rebased onto) has no change to count.
        string? commit = null;
        foreach (var hash in HandoverPreflight.Hashes(note))
        {
            if (!probe.HasCommit(dir, hash) || await OnTrunkAsync(dir, hash, ct).ConfigureAwait(false)) continue;
            commit = hash;
            break;
        }
        if (commit is null)
        {
            log.Write(LogKinds.Info, handle, $"hand-over of {card ?? "the card"}: no commit of its note is new in {dir}, so its test changes were not counted");
            return null;
        }
        var count = await TestChanges.CountAsync(dir, commit, setting.SkipPatterns ?? TestChanges.DefaultSkips, ct).ConfigureAwait(false);
        if (count is null) log.Write(LogKinds.Info, handle, $"hand-over of {card ?? "the card"}: git could not show what {commit} does to the tests");
        return count?.Line();
    }

    private static async Task<bool> OnTrunkAsync(string dir, string hash, CancellationToken ct)
    {
        foreach (var trunk in new[] { "origin/HEAD", "origin/main", "origin/master", "main", "master" })
        {
            if (await TestChanges.GitAsync(dir, ct, "rev-parse", "--verify", "--quiet", trunk).ConfigureAwait(false) is null) continue;
            return await TestChanges.GitAsync(dir, ct, "merge-base", "--is-ancestor", hash, trunk).ConfigureAwait(false) is not null;
        }
        return false;
    }

    /// <summary>The project's setting; a board that doesn't know it, or can't be asked now, leaves the check on with the usual marks.</summary>
    private async Task<TestChangeSetting> SettingAsync(string project, string handle, CancellationToken ct)
    {
        try
        {
            var s = await api.GetTestChangeSettingAsync(await deviceTokens.GetAsync(ct).ConfigureAwait(false), project, handle, ct).ConfigureAwait(false);
            return s;
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException or JsonException)
        {
            return new TestChangeSetting(true, TestChanges.DefaultSkips);
        }
    }
}
