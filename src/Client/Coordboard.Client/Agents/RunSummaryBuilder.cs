using System.Globalization;
using System.Text.RegularExpressions;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-364: builds a compact, single-line run summary from streamed tool/usage events (no file contents or secrets)
/// for the card history note and <c>agent_runs</c> record.
/// </summary>
public static partial class RunSummaryBuilder
{
    private const decimal DefaultInputCostPerMillion = 3.00m;
    private const decimal DefaultOutputCostPerMillion = 15.00m;

    public static decimal? EstimateCost(long? tokensIn, long? tokensOut)
    {
        if (tokensIn is null && tokensOut is null) return null;
        var inCost = (tokensIn ?? 0) * DefaultInputCostPerMillion / 1_000_000m;
        var outCost = (tokensOut ?? 0) * DefaultOutputCostPerMillion / 1_000_000m;
        return decimal.Round(inCost + outCost, 6, MidpointRounding.AwayFromZero);
    }

    public static string Build(Guid runId, string? result, Guid sessionId, RunUsage usage, string? transcriptPath = null)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var parts = new List<string>
        {
            $"run {runId.ToString("N", CultureInfo.InvariantCulture)[..8]}: {result ?? "ok"}",
        };
        if (usage.ToolsUsed.Count > 0)
            parts.Add($"tools: {string.Join(", ", usage.ToolsUsed.Order(StringComparer.Ordinal).Take(8))}");
        if (usage.FilesWritten.Count > 0)
            parts.Add($"files: {string.Join(", ", usage.FilesWritten.Order(StringComparer.Ordinal).Take(6))}");
        if (usage.CommandsRun.Count > 0 && usage.Commits.Count == 0 && usage.Tests.Count == 0)
            parts.Add($"cmds: {string.Join("; ", usage.CommandsRun.Take(4))}");
        if (usage.Commits.Count > 0)
            parts.Add($"commits: {string.Join(", ", usage.Commits.Take(4))}");
        if (usage.Tests.Count > 0)
            parts.Add($"tests: {string.Join("; ", usage.Tests.Take(3))}");
        if (usage.TokensIn is not null || usage.TokensOut is not null)
            parts.Add($"tokens: {(usage.TokensIn ?? 0).ToString(CultureInfo.InvariantCulture)} in / {(usage.TokensOut ?? 0).ToString(CultureInfo.InvariantCulture)} out");
        var cost = usage.CostUsd ?? EstimateCost(usage.TokensIn, usage.TokensOut);
        if (cost is not null)
            parts.Add($"cost: ${cost.Value.ToString("0.0000", CultureInfo.InvariantCulture)}");
        parts.Add($"session: {sessionId}");
        if (!string.IsNullOrWhiteSpace(transcriptPath))
            parts.Add($"transcript: {transcriptPath}");

        var line = string.Join(" | ", parts);
        return line.Length > 950 ? line[..947] + "..." : line;
    }

    public static string SanitizeCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        var firstLine = command.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        var redacted = SecretPattern().Replace(firstLine, "$1[REDACTED]");
        return redacted.Length > 60 ? redacted[..57] + "..." : redacted;
    }

    public static void ExtractBashSignals(string output, RunUsage usage)
    {
        if (string.IsNullOrWhiteSpace(output)) return;
        foreach (Match m in CommitPattern().Matches(output))
        {
            var entry = m.Groups[1].Value;
            if (!usage.Commits.Contains(entry, StringComparer.Ordinal)) usage.Commits.Add(entry);
        }

        if (DotnetResultPattern().Match(output) is { Success: true } dn)
        {
            var summary = $"{dn.Groups[1].Value}: {dn.Groups[3].Value} passed, {dn.Groups[2].Value} failed";
            if (!usage.Tests.Contains(summary, StringComparer.Ordinal)) usage.Tests.Add(summary);
        }
        else if (PlaywrightPassedPattern().Match(output) is { Success: true } pw)
        {
            var summary = $"{pw.Groups[1].Value} passed";
            if (!usage.Tests.Contains(summary, StringComparer.Ordinal)) usage.Tests.Add(summary);
        }
    }

    [GeneratedRegex(@"((?:Bearer\s+|token[=:\s]+|password[=:\s]+|--secret[=:\s]+|sk-|ghp_|pat_))\S+", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPattern();

    [GeneratedRegex(@"\[[\w/.-]+\s+([0-9a-f]{7,40})\]", RegexOptions.IgnoreCase)]
    private static partial Regex CommitPattern();

    [GeneratedRegex(@"\b(Passed|Failed)!\s+-\s+Failed:\s*(\d+),\s*Passed:\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex DotnetResultPattern();

    [GeneratedRegex(@"\b(\d+)\s+passed\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlaywrightPassedPattern();
}
