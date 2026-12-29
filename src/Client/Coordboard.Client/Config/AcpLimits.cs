using System.Globalization;
using System.Text.Json;

namespace Coordboard.Client.Config;

/// <summary>
/// CB-1974: how much the agents' console sessions may use on this computer (<c>acp</c> in client.json, for all projects).
/// Every value has a default; a wrong one is refused by its name and the default counts.
/// </summary>
/// <param name="MaxSessions"><c>maxSessions</c>: console sessions at a time on this computer.</param>
/// <param name="MaxTreeMb"><c>maxTreeRssMb</c>: memory of one agent and everything it started.</param>
/// <param name="MaxTotalMb"><c>maxTotalRssMb</c>: memory of all console sessions together.</param>
/// <param name="IdleUnwatched"><c>idleClose.unwatchedMinutes</c>: a session nobody watches closes after this long without a turn.</param>
/// <param name="IdleWatched"><c>idleClose.watchedMinutes</c>: the same while somebody has the console open.</param>
public sealed record AcpLimits(int MaxSessions, int MaxTreeMb, int MaxTotalMb, TimeSpan IdleUnwatched, TimeSpan IdleWatched)
{
    public static readonly AcpLimits Default = new(3, 1_500, 4_000, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30));

    /// <summary>The limits <paramref name="acp"/> sets, and a line for each value (or name) that does not count.</summary>
    public static (AcpLimits Limits, IReadOnlyList<string> Problems) Read(JsonElement? acp)
    {
        var problems = new List<string>();
        if (Section(acp, "acp", ["maxSessions", "maxTreeRssMb", "maxTotalRssMb", "idleClose"], problems) is not { } root) return (Default, problems);

        var idle = Section(root.TryGetProperty("idleClose", out var i) ? i : null, "acp.idleClose", ["unwatchedMinutes", "watchedMinutes"], problems);
        return (new AcpLimits(
            Number(root, "acp.", "maxSessions", 1, 100, Default.MaxSessions, problems),
            Number(root, "acp.", "maxTreeRssMb", 100, 1_000_000, Default.MaxTreeMb, problems),
            Number(root, "acp.", "maxTotalRssMb", 100, 1_000_000, Default.MaxTotalMb, problems),
            TimeSpan.FromMinutes(Number(idle, "acp.idleClose.", "unwatchedMinutes", 1, 1_440, (int)Default.IdleUnwatched.TotalMinutes, problems)),
            TimeSpan.FromMinutes(Number(idle, "acp.idleClose.", "watchedMinutes", 1, 1_440, (int)Default.IdleWatched.TotalMinutes, problems))), problems);
    }

    private static JsonElement? Section(JsonElement? value, string name, string[] known, List<string> problems)
    {
        if (value is not { } section || section.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (section.ValueKind != JsonValueKind.Object)
        {
            problems.Add($"{name} in client.json must be a group of settings in {{ }}: the defaults count");
            return null;
        }

        problems.AddRange(section.EnumerateObject().Where(p => !known.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"{name}.{p.Name} in client.json is not a setting; there are {string.Join(", ", known)}"));
        return section;
    }

    private static int Number(JsonElement? section, string path, string name, int min, int max, int fallback, List<string> problems)
    {
        if (section is not { } s || !s.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= min && n <= max) return n;
        problems.Add(string.Create(CultureInfo.InvariantCulture,
            $"{path}{name} in client.json is {value.GetRawText()}, but must be a whole number from {min} to {max}: {fallback} counts"));
        return fallback;
    }
}
