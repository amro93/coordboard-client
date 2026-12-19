using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Coordboard.Client.Agents;

/// <summary>The optional per-card verification spec, from the card's Fields JSON under "spec".</summary>
public sealed record VerifySpec(
    List<string> AllowedPaths,
    List<string> ForbiddenPaths,
    string? Build,
    string? Test,
    List<(string Name, string Command)> Acceptance,
    int MaxDiffLines)
{
    /// <summary>CB-509 shape, exactly as task_update stores it in cards.spec (camelCase).</summary>
    public static VerifySpec? FromCardSpec(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() is "{}" or "null") return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            List<string> list(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                : [];
            
            var verify = r.TryGetProperty("verify", out var vv) && vv.ValueKind == JsonValueKind.Object ? vv : default;
            var acceptance = r.TryGetProperty("acceptance", out var av) && av.ValueKind == JsonValueKind.Array
                ? av.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
                    .Select(x => (
                        Name: x.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "",
                        Command: x.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : ""))
                    .Where(x => x.Command.Length > 0).ToList()
                : [];
            var max = r.TryGetProperty("maxDiffLines", out var mv) && mv.TryGetInt32(out var m) ? m : 1500;
            return new VerifySpec(list("allowedPaths"), list("forbiddenPaths"),
                verify.ValueKind == JsonValueKind.Object && verify.TryGetProperty("build", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null,
                verify.ValueKind == JsonValueKind.Object && verify.TryGetProperty("test", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
                acceptance, max > 0 ? max : 1500);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
public sealed record GateFailure(string Gate, string Output, bool Fatal);

/// <summary>
/// CB-510 (sop-v2/08 §1): the supervisor runs the verification gates in the agent's worktree, fail fast, before a done
/// ack becomes verifying. The spec is optional; without one the safe structural gates still run.
/// </summary>
public static partial class VerifyGates
{
    private static readonly TimeSpan CommandLimit = TimeSpan.FromMinutes(10);

    public static async Task<GateFailure?> RunAsync(string? specJson, string? workDir, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir)) return null;
        var spec = VerifySpec.FromCardSpec(specJson);
        if (spec is null) return new GateFailure("spec", "No executable spec on the card; a supervised card needs allowed paths and verify commands.", false);
        // CB-510: the range is the one the merge worker takes: the merge base with the target branch.
        var baseRef = await MergeBaseAsync(workDir, ct);
        if (baseRef is null) return new GateFailure("has_work", "No target branch (origin/main or main) and no base commit.", false);

        var count = await GitAsync(workDir, ct, "rev-list", "--count", $"{baseRef}..HEAD");
        if (count.Code != 0 || count.Out.Trim() == "0") return new GateFailure("has_work", "No commits since the base.", false);

        var status = await GitAsync(workDir, ct, "status", "--porcelain");
        if (status.Code != 0 || status.Out.Trim().Length > 0) return new GateFailure("clean_tree", "Uncommitted changes. Commit or discard them.", false);

        var diff = await GitAsync(workDir, ct, "diff", "--name-only", $"{baseRef}..HEAD");
        var changed = diff.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var outOfScope = changed.Where(f =>
            (spec.AllowedPaths.Count > 0 && !spec.AllowedPaths.Any(a => GlobMatch(a, f)))
            || spec.ForbiddenPaths.Any(x => GlobMatch(x, f))).ToArray();
        if (outOfScope.Length > 0) return new GateFailure("scope", string.Join('\n', outOfScope), false);

        var patch = await GitAsync(workDir, ct, "diff", $"{baseRef}..HEAD");
        if (ContainsSecret(patch.Out)) return new GateFailure("secrets", "A possible secret was found in the diff; the card is blocked.", true);

        var numstat = await GitAsync(workDir, ct, "diff", "--numstat", $"{baseRef}..HEAD");
        var lines = numstat.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Sum(line => line.Split('\t').Take(2).Sum(part => int.TryParse(part, out var n) ? n : 0));
        if (lines > spec.MaxDiffLines) return new GateFailure("size", $"The diff is {lines} lines (limit {spec.MaxDiffLines}); split the task.", true);

        foreach (var (gate, command) in Gates(spec))
        {
            var run = await ShellAsync(workDir, command, ct);
            if (run.Code != 0) return new GateFailure(gate, Tail(run.Out + "\n" + run.Err), false);
        }
        return null;
    }

    private static async Task<string?> MergeBaseAsync(string workDir, CancellationToken ct)
    {
        foreach (var target in new[] { "origin/main", "main" })
        {
            var mb = await GitAsync(workDir, ct, "merge-base", target, "HEAD");
            if (mb.Code == 0 && mb.Out.Trim().Length > 0) return mb.Out.Trim();
        }
        var parent = await GitAsync(workDir, ct, "rev-parse", "--verify", "HEAD^");
        return parent.Code == 0 ? parent.Out.Trim() : null;
    }

    private static IEnumerable<(string Gate, string Command)> Gates(VerifySpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.Build)) yield return ("build", spec.Build);
        if (!string.IsNullOrWhiteSpace(spec.Test)) yield return ("test", spec.Test);
        var i = 0;
        foreach (var (name, command) in spec.Acceptance) yield return (name.Length == 0 ? $"acceptance[{++i}]" : name, command);
    }
private static bool ContainsSecret(string patch) =>
        patch.Split('\n').Any(line => line.StartsWith('+') && !line.StartsWith("+++") && SecretPattern().IsMatch(line));

    [GeneratedRegex(@"(?i)(api[_-]?key|secret|password|token)\s*[:=]\s*['""]?[A-Za-z0-9_\-./+]{8,}|sk-[A-Za-z0-9]{16,}|AKIA[0-9A-Z]{16}")]
    private static partial Regex SecretPattern();

    private static bool GlobMatch(string pattern, string path)
    {
        var p = pattern.Replace('\\', '/').Trim();
        var f = path.Replace('\\', '/');
        if (p.EndsWith("/**", StringComparison.Ordinal)) return f.StartsWith(p[..^3], StringComparison.Ordinal);
        if (p.EndsWith("/*", StringComparison.Ordinal)) return f.StartsWith(p[..^2], StringComparison.Ordinal) && !f[p[..^2].Length..].Contains('/');
        if (!p.Contains('*')) return f.Equals(p, StringComparison.Ordinal) || f.StartsWith(p.TrimEnd('/') + "/", StringComparison.Ordinal);
        var regex = "^" + Regex.Escape(p).Replace("\\*\\*", "\u0001").Replace("\\*", "[^/]*").Replace("\u0001", ".*") + "$";
        return Regex.IsMatch(f, regex);
    }

    private static string Tail(string text) => text.Length <= 4000 ? text.Trim() : text[^4000..].Trim();

    private static async Task<(int Code, string Out, string Err)> GitAsync(string workDir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = workDir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, InheritedHandles = [] };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return await RunAsync(psi, ct);
    }

    private static Task<(int Code, string Out, string Err)> ShellAsync(string workDir, string command, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh") { WorkingDirectory = workDir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, InheritedHandles = [] };
        psi.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-c");
        psi.ArgumentList.Add(command);
        return RunAsync(psi, ct);
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var p = Process.Start(psi)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandLimit);
        var output = p.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = p.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            var status = await p.WaitForExitStatusAsync(timeout.Token).ConfigureAwait(false);
            return (status.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try
            {
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // already exited
            }

            return (-1, "", "verification timed out");
        }
    }
}