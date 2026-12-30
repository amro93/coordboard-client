namespace Coordboard.Client.Agents;

/// <summary>CB-2893: how long an app rests after its provider refused it, when the provider names no time itself.</summary>
public static class RestTimes
{
    /// <summary>The plan's quota or credits are used up.</summary>
    public static readonly TimeSpan UsageLimit = TimeSpan.FromHours(1);

    /// <summary>Too many requests, or the provider is overloaded.</summary>
    public static readonly TimeSpan RateLimit = TimeSpan.FromMinutes(2);

    /// <summary>The app is not signed in: a person has to do something, and a sign-in ends the rest earlier.</summary>
    public static readonly TimeSpan SignIn = TimeSpan.FromHours(24);
}
