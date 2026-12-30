using System.Globalization;
using System.Text.Json;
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
    /// "reset(s) at MM-dd HH:mm[:ss] [UTC]" (the Alibaba token plan: the next such date), or "resets [Dec 29, ]9am (Asia/Riyadh)"
    /// (Claude Code). Null when it does not say, and (CB-3822) when the time is further away than the limit's own window: it
    /// belongs to something else in the text, and believing it stopped three agents for three weeks.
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

        else if (ClockRegex().Match(text) is { Success: true } clock)
        {
            at = NextClock(clock, now);
        }

        return at is { } t && t > now && t - now <= Longest(text) + Slack ? t : null;
    }

    /// <summary>CB-3822: how much further than its window a reset may lie: the clocks of two computers differ a little.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan FiveHours = TimeSpan.FromHours(5);

    /// <summary>The longest window the text can mean; words that name none can mean a week.</summary>
    private static TimeSpan Longest(string text) =>
        text.Contains("week", StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromDays(7)
        : ShortWindowRegex().IsMatch(text) ? FiveHours
        : TimeSpan.FromDays(QuotaWordRegex().IsMatch(text) ? 31 : 7);

    /// <summary>
    /// CB-3822: the reset Claude Code itself names for the window that refused (<c>rate_limit_info</c> of a run,
    /// <c>quotaLimits</c> of a transcript). Null when nothing was refused or the reset is over; a time further away than the
    /// window is not believed: the next try is after <see cref="RestTimes.UsageLimit"/>.
    /// </summary>
    public static (DateTimeOffset Until, string Window)? Rejected(JsonElement info, DateTimeOffset now)
    {
        if (!IsRejected(info)) return null;
        var type = Text(info, "rateLimitType") ?? "";
        long secs = 0;
        var known = info.TryGetProperty("unifiedWindows", out var windows) && windows.ValueKind == JsonValueKind.Object
                    && windows.TryGetProperty(type, out var refused) && Seconds(refused, out secs)
                    || Seconds(info, out secs);
        if (!known) return null;
        var until = DateTimeOffset.FromUnixTimeSeconds(secs);
        if (until <= now) return null;
        var isShort = type.StartsWith("five_hour", StringComparison.Ordinal);
        var window = isShort || (!type.StartsWith("seven_day", StringComparison.Ordinal) && until - now <= FiveHours + Slack) ? "5h" : "weekly";
        return (until - now <= (isShort ? FiveHours : TimeSpan.FromDays(7)) + Slack ? until : now + RestTimes.UsageLimit, window);
    }

    /// <summary>Whether Claude Code's limit block says that a window refused the call.</summary>
    public static bool IsRejected(JsonElement info) => info.ValueKind == JsonValueKind.Object && Text(info, "status") == "rejected";

    private static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Seconds(JsonElement o, out long secs)
    {
        secs = 0;
        return o.ValueKind == JsonValueKind.Object && o.TryGetProperty("resetsAt", out var v) && v.ValueKind == JsonValueKind.Number
               && v.TryGetInt64(out secs) && secs is > 0 and < 100_000_000_000;
    }

    /// <summary>The window for the board, which checks the time against it: a limit that names none and ends after more than 5 hours is no 5-hour one.</summary>
    public static string Window(string text, DateTimeOffset until, DateTimeOffset now) =>
        Window(text) is var window && window == "5h" && until - now > FiveHours + Slack ? "weekly" : window;

    /// <summary>The limit's window for the board: <c>weekly</c>, <c>quota</c> (a plan quota, credits, a balance) or <c>5h</c>.</summary>
    public static string Window(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Contains("week", StringComparison.OrdinalIgnoreCase)) return "weekly";
        // Claude adds "out of usage credits" to a session limit: that is still the 5 hours.
        return !ShortWindowRegex().IsMatch(text) && QuotaWordRegex().IsMatch(text) ? "quota" : "5h";
    }

    /// <summary>
    /// "9am (Asia/Riyadh)": the next such time. Claude Code names the zone of the computer it runs on, which is this one, so a
    /// zone this program can't look up (Windows without the culture data) is the computer's own.
    /// </summary>
    private static DateTimeOffset? NextClock(Match m, DateTimeOffset now)
    {
        var hour = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minute = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        if (hour is < 1 or > 12 || minute > 59) return null;
        hour = (hour % 12) + (m.Groups["ap"].Value.StartsWith('p') || m.Groups["ap"].Value.StartsWith('P') ? 12 : 0);
        var zone = m.Groups["zone"].Success && TimeZoneInfo.TryFindSystemTimeZoneById(m.Groups["zone"].Value, out var named) ? named : TimeZoneInfo.Local;
        var here = TimeZoneInfo.ConvertTime(now, zone);
        DateTimeOffset At(DateTime day)
        {
            var at = day.Date.AddHours(hour).AddMinutes(minute);
            return new DateTimeOffset(at, zone.GetUtcOffset(at));
        }

        if (!m.Groups["mon"].Success)
        {
            return At(here.DateTime) is var today && today > now ? today : At(here.DateTime.AddDays(1));
        }

        var month = Array.FindIndex(CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames, n => string.Equals(n, m.Groups["mon"].Value, StringComparison.OrdinalIgnoreCase)) + 1;
        var dayOf = int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture);
        for (var year = here.Year; year <= here.Year + 1; year++)
        {
            if (dayOf < 1 || dayOf > DateTime.DaysInMonth(year, month)) continue;
            if (At(new DateTime(year, month, dayOf, 0, 0, 0, DateTimeKind.Unspecified)) is var at && at > now) return at;
        }

        return null;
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

    [GeneratedRegex(@"\bresets? (?:at |on )?(?:(?<mon>jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]* (?<day>\d{1,2}),? (?:at )?)?(?<h>\d{1,2})(?::(?<m>\d{2}))? ?(?<ap>am|pm)\b(?: \((?<zone>[\w/+-]+)\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClockRegex();

    [GeneratedRegex(@"\bsession limit\b|\b(5|five)[- ]?h(ours?)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortWindowRegex();

    [GeneratedRegex(@"\bin (\d+) ?(days?|d|hours?|h|minutes?|mins?|m)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativeRegex();

    [GeneratedRegex(@"quota|month|token.plan|credit|balance", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotaWordRegex();
}
