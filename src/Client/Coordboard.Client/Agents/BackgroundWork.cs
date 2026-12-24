namespace Coordboard.Client.Agents;

/// <summary>
/// CB-2351: what a client-started run is doing, as its output says: whether the agent's turn has ended, and the commands it
/// left running in the background. A run whose turn has ended while such a command runs only waits: that is no work (the run
/// limit does not count it), and the board's messages are handed to it at once.
/// </summary>
public sealed record RunActivity(bool TurnEnded, IReadOnlyList<string> Background)
{
    public static readonly RunActivity None = new(false, []);

    public bool Waits => TurnEnded && Background.Count > 0;
}

/// <summary>CB-2351: background commands that ended because the client stopped their run, and why; the next prompt names them.</summary>
public sealed record LostBackground(IReadOnlyList<string> Commands, string Why)
{
    public string PromptNote() =>
        $"## Your background work was ended\nThe client stopped your last run ({Why}), and with it what you had running in the background:\n"
        + string.Concat(Commands.Select(c => $"- {c}\n"))
        + "Start it again if you still need its result.\n\n";

    public string CardNote() => $"The client stopped the run ({Why}). Background work that ended with it: {string.Join("; ", Commands)}.";
}

public static class BackgroundWork
{
    /// <summary>
    /// Claude Code's upper limit for a Bash command, in milliseconds. Above 2 hours it is also the longest a background
    /// command of an unattended run may take; unset, that is 2 hours, less than a queued test run can need.
    /// </summary>
    public const string ClaudeVariable = "BASH_MAX_TIMEOUT_MS";

    public static readonly TimeSpan Longest = TimeSpan.FromHours(4);

    /// <summary>How often the run limit looks at what the run is doing.</summary>
    public static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(15);

    /// <summary>A turn that ended with nothing in the background gets no more input after this long.</summary>
    public static readonly TimeSpan CloseAfter = TimeSpan.FromSeconds(30);

    /// <summary>The value for <see cref="ClaudeVariable"/>: the longest of <see cref="Longest"/>, the run limit and what the client's own environment has.</summary>
    public static string ClaudeLimit(string? inherited, int maxRunMinutes)
    {
        var ours = (long)Math.Max(Longest.TotalMilliseconds, TimeSpan.FromMinutes(maxRunMinutes).TotalMilliseconds);
        return (long.TryParse(inherited, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var theirs) && theirs > ours ? theirs : ours)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>One background command as it is shown on the card and in the prompt: one line, secrets masked, at most 120 characters.</summary>
    public static string Name(string? description)
    {
        var one = string.Join(' ', ReportRedactor.RedactKeepLines(description ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length == 0 ? "a background command" : one.Length <= 120 ? one : one[..119] + "…";
    }

    /// <summary>
    /// Ends (true) when the run has worked for <paramref name="limit"/>; the time in which it only waits is not counted.
    /// <paramref name="idle"/> is called when a turn has ended with nothing in the background for <see cref="CloseAfter"/>.
    /// </summary>
    public static async Task<bool> WorkedTooLongAsync(Func<RunActivity> now, TimeSpan limit, Action idle, TimeProvider clock, CancellationToken ct)
    {
        var worked = TimeSpan.Zero;
        var ended = TimeSpan.Zero;
        var last = clock.GetUtcNow();
        while (worked < limit)
        {
            var left = limit - worked;
            try
            {
                await Task.Delay(left < LookEvery ? left : LookEvery, clock, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            var at = clock.GetUtcNow();
            var passed = at - last;
            last = at;
            var activity = now();
            if (!activity.Waits) worked += passed;
            ended = activity is { TurnEnded: true, Background.Count: 0 } ? ended + passed : TimeSpan.Zero;
            if (ended >= CloseAfter) idle();
        }

        return true;
    }
}
