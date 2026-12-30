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
public sealed record GateFailure(string Gate, string Output, bool Fatal)
{
    /// <summary>CB-3067: set when the owner's yes is missing (or the commands changed): no command of the card was started.</summary>
    public CommandRefusal? Refusal { get; init; }
}

/// <summary>
/// CB-3067: what the gates need to decide whether a card's commands may start here: this project's settings, read at the
/// moment of the check (they hold the allowed list), the card, and the commands its run started with (null: none is held).
/// </summary>
public sealed record CommandCheck(Coordboard.Client.Config.ClientConfig? Config, string Card, string? StartFingerprint);

/// <summary>
/// CB-510 (sop-v2/08 §1): the supervisor runs the verification gates in the agent's worktree, fail fast, before a done
/// ack becomes verifying. The spec is optional; without one the safe structural gates still run.
/// </summary>
public static partial class VerifyGates
{
    private static readonly TimeSpan CommandLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// CB-3067: <paramref name="check"/> is not optional. Before anything else, every command of the spec is compared with
    /// the list the owner of this computer allowed; one that is missing, or a list that changed since the run started,
    /// blocks the card and no command is started, the allowed ones before it included.
    /// CB-3129: the commands together may take <see cref="Coordboard.Client.Config.ClientConfig.VerifyMaxMinutes"/>, measured on
    /// <paramref name="clock"/>; each of them has <see cref="CommandLimit"/>.
    /// </summary>
    public static async Task<GateFailure?> RunAsync(string? specJson, string? workDir, CommandCheck check, CancellationToken ct, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(check);
        var spec = VerifySpec.FromCardSpec(specJson);
        var commands = CardCommands.Of(spec);
        if (CardCommands.Check(check.Config, check.Card, commands, check.StartFingerprint) is { } refusal)
            return new GateFailure(refusal.Gate, refusal.Reason, true) { Refusal = refusal };
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
        {
            // CB-3178: nothing could be looked at, so nothing passed. Fatal: the agent can't bring the folder back, a person can.
            return spec is null ? null : new GateFailure("work_folder",
                string.IsNullOrWhiteSpace(workDir) ? "The agent has no work folder on this computer, so its work was not checked."
                    : $"The work folder {workDir} is not there, so the work was not checked.", true);
        }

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

        var minutes = check.Config is { VerifyMaxMinutes: > 0 and var set } ? Math.Min(set, 24 * 60) : Coordboard.Client.Config.ClientConfig.DefaultVerifyMaxMinutes;
        using var total = new CancellationTokenSource(TimeSpan.FromMinutes(minutes), clock ?? TimeProvider.System);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, total.Token);
        var tooLong = $"The card's commands took longer than {minutes} minutes together (verifyMaxMinutes on this computer).";
        foreach (var (gate, command) in commands)
        {
            if (total.IsCancellationRequested) return new GateFailure(gate, tooLong, false);
            // The list checked above is the list that runs: nothing reads the spec again in between.
            var run = await ShellAsync(workDir, command, either.Token);
            if (run.Code != 0)
                return new GateFailure(gate, total.IsCancellationRequested ? tooLong : Tail(run.Out + "\n" + run.Err), false);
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