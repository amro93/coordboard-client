using System.Text.RegularExpressions;

namespace Coordboard.Client.Agents;

/// <summary>CB-512 (sop-v2/07 §5): failure classes for supervised runs.</summary>
public enum RunErrorKind
{
    None,
    Transient,
    RateLimited,
    UsageLimit,
    Auth,
    PermissionDenied,
    Hung,
    AgentFailure,
    Unknown,
}

public sealed record ClassifiedError(RunErrorKind Kind, DateTimeOffset? RetryAt, string Reason);

/// <summary>
/// CB-512 (sop-v2/07 §5): classifies a finished supervised turn from <see cref="TurnFacts"/> and <see cref="RunUsage"/>.
/// An idle/run timeout during a recognised rate-limit wait is classified <see cref="RunErrorKind.RateLimited"/>, not <see cref="RunErrorKind.Hung"/>.
/// </summary>
public static partial class ErrorClassifier
{
    public static ClassifiedError Classify(TurnFacts facts, RunUsage usage, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(usage);

        var errText = facts.ErrorTail;

        // CB-670: the run's own config denied a tool the output said it did not have; that is its own cause.
        if (usage.PermissionDenied)
        {
            return new ClassifiedError(RunErrorKind.PermissionDenied, null, "permission_denied");
        }

        // Pack fix (sop-v2/07 §5): a timeout during a recognised rate-limit wait is RateLimited, not Hung.
        if (!string.IsNullOrWhiteSpace(errText) && RateLimitRegex().IsMatch(errText))
        {
            return new ClassifiedError(RunErrorKind.RateLimited, now.AddMinutes(2), "rate_limited");
        }

        if (usage.LimitHit || (!string.IsNullOrWhiteSpace(errText) && UsageLimitRegex().IsMatch(errText)))
        {
            return new ClassifiedError(RunErrorKind.UsageLimit, usage.LimitUntil ?? now.AddHours(1), "usage_limit");
        }

        if (!string.IsNullOrWhiteSpace(errText) && AuthRegex().IsMatch(errText))
        {
            return new ClassifiedError(RunErrorKind.Auth, now.AddHours(24), "auth");
        }

        if (facts.TimedOut)
        {
            return new ClassifiedError(RunErrorKind.Hung, null, "idle_or_timebox");
        }

        if (!string.IsNullOrWhiteSpace(errText) && TransientRegex().IsMatch(errText))
        {
            return new ClassifiedError(RunErrorKind.Transient, null, "transient");
        }

        if (facts.ExitCode is not null and not 0)
        {
            return new ClassifiedError(RunErrorKind.AgentFailure, null, $"exit_{facts.ExitCode}");
        }

        return new ClassifiedError(RunErrorKind.None, null, "ok");
    }

    [GeneratedRegex(@"\b429\b|rate.?limit|too many requests|\b529\b|overloaded", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RateLimitRegex();

    [GeneratedRegex(@"hit your limit|reached your [\w .-]*limit|\b(usage|weekly|daily|monthly|5-hour|session|spend|credit) limit\b|out of (extra usage|credits)|insufficient (credits|balance)|quota exceeded", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageLimitRegex();

    [GeneratedRegex(@"\b401\b|\b403\b|unauthori[sz]ed|authentication required|invalid api key|not logged in", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthRegex();

    [GeneratedRegex(@"connection reset|\b502\b|\b503\b|\b504\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransientRegex();
}
