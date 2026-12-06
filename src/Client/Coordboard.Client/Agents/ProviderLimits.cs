using System.Globalization;
using System.Text.RegularExpressions;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-767: reads a provider's "you are out of quota" error, whatever app shows it (a headless run's error, a Kilo
/// session's <c>session.error</c>): whether it is a usage limit (not a transient rate limit), when it resets, and which
/// window it is. A usage limit is never retried: the agent waits for the reset (or the owner acts).
/// </summary>
public static partial class ProviderLimits
{
    /// <summary>Whether the text says the provider's usage limit, quota or credits ran out.</summary>
    public static bool IsUsageLimit(string? text) => !string.IsNullOrWhiteSpace(text) && UsageLimitRegex().IsMatch(text);

    /// <summary>
    /// When the limit resets, from the message: an epoch after a '|' (Claude), an ISO time, "in N days/hours/minutes",
    /// or "reset(s) at MM-dd HH:mm[:ss] [UTC]" (the Alibaba token plan: the next such date). Null when it does not say.
    /// </summary>
    public static DateTimeOffset? ResetAt(string text, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(text);
        DateTimeOffset? at = null;
        if (EpochRegex().Match(text) is { Success: true } epoch && long.TryParse(epoch.Groups[1].Value, CultureInfo.InvariantCulture, out var secs))
        {
            at = DateTimeOffset.FromUnixTimeSeconds(secs);
        }
        else if (IsoRegex().Match(text) is { Success: true } iso
                 && DateTimeOffset.TryParse(iso.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            at = parsed;
        }
        else if (MonthDayRegex().Match(text) is { Success: true } md)
        {
            at = NextMonthDay(md, now);
        }
        else if (RelativeRegex().Match(text) is { Success: true } rel && int.TryParse(rel.Groups[1].Value, CultureInfo.InvariantCulture, out var n))
        {
            var unit = rel.Groups[2].Value.ToLowerInvariant();
            at = unit.StartsWith('d') ? now.AddDays(n) : unit.StartsWith('h') ? now.AddHours(n) : now.AddMinutes(n);
        }

        return at is { } t && t > now ? t : null;
    }

    /// <summary>The limit's window for the board: <c>weekly</c>, <c>quota</c> (a plan quota, credits, a balance) or <c>5h</c>.</summary>
    public static string Window(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Contains("week", StringComparison.OrdinalIgnoreCase)) return "weekly";
        return QuotaWordRegex().IsMatch(text) ? "quota" : "5h";
    }

    private static DateTimeOffset? NextMonthDay(Match md, DateTimeOffset now)
    {
        var month = int.Parse(md.Groups[1].Value, CultureInfo.InvariantCulture);
        var day = int.Parse(md.Groups[2].Value, CultureInfo.InvariantCulture);
        var hour = int.Parse(md.Groups[3].Value, CultureInfo.InvariantCulture);
        var minute = int.Parse(md.Groups[4].Value, CultureInfo.InvariantCulture);
        var second = md.Groups[5].Success ? int.Parse(md.Groups[5].Value, CultureInfo.InvariantCulture) : 0;
        if (month is < 1 or > 12 || hour > 23 || minute > 59 || second > 59) return null;
        for (var year = now.UtcDateTime.Year; year <= now.UtcDateTime.Year + 1; year++)
        {
            if (day < 1 || day > DateTime.DaysInMonth(year, month)) continue;
            var at = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
            if (at > now) return at;
        }

        return null;
    }

    // "usage limit", "hit your limit", "monthly limit", "quota has been exhausted", "insufficient balance",
    // "credit balance is too low", "RESOURCE_EXHAUSTED", "Quota exceeded", "out of credits".
    [GeneratedRegex(@"hit your limit|reached your [\w .-]*limit|\b(usage|weekly|daily|monthly|5-hour|session|spend|credit) limit\b|out of (extra usage|credits|quota)|insufficient (credits|balance|quota)|quota (has been |is |was )?(exceeded|exhausted|used up|reached)|resource[_ ]exhausted|credit balance is too low",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageLimitRegex();

    [GeneratedRegex(@"\|(\d{9,11})\b")]
    private static partial Regex EpochRegex();

    [GeneratedRegex(@"(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2})?(\.\d+)?(Z|[+-]\d{2}:\d{2})?)")]
    private static partial Regex IsoRegex();

    [GeneratedRegex(@"resets? (?:at |on )?(\d{1,2})-(\d{1,2})[ T](\d{1,2}):(\d{2})(?::(\d{2}))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MonthDayRegex();

    [GeneratedRegex(@"\bin (\d+) ?(days?|d|hours?|h|minutes?|mins?|m)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativeRegex();

    [GeneratedRegex(@"quota|month|token.plan|credit|balance", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotaWordRegex();
}
