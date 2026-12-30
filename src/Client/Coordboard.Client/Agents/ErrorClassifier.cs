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

        // CB-767: a used-up quota first (a 429 that says "quota exhausted" is a usage limit, not a 2-minute rate limit),
        // with the reset the message gives.
        if (usage.LimitHit || ProviderLimits.IsUsageLimit(errText))
        {
            return new ClassifiedError(RunErrorKind.UsageLimit,
                usage.LimitUntil ?? (errText is null ? null : ProviderLimits.ResetAt(errText, now)) ?? now + RestTimes.UsageLimit, "usage_limit");
        }

        // Pack fix (sop-v2/07 §5): a timeout during a recognised rate-limit wait is RateLimited, not Hung.
        if (!string.IsNullOrWhiteSpace(errText) && RateLimitRegex().IsMatch(errText))
        {
            return new ClassifiedError(RunErrorKind.RateLimited, now + RestTimes.RateLimit, "rate_limited");
        }

        if (!string.IsNullOrWhiteSpace(errText) && AuthRegex().IsMatch(errText))
        {
            return new ClassifiedError(RunErrorKind.Auth, now + RestTimes.SignIn, "auth");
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


    [GeneratedRegex(@"\b401\b|\b403\b|unauthori[sz]ed|authentication required|invalid api key|not logged in", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthRegex();

    [GeneratedRegex(@"connection reset|\b502\b|\b503\b|\b504\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransientRegex();
}
