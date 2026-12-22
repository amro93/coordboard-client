using System.Text.RegularExpressions;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-2017: the one-line note a board push shows in the attached Kilo window: what came in and from whom. It is for the
/// person watching the window, so unlike <see cref="WakePrompt"/> it may name a message's title: a toast never reaches the
/// conversation, so no agent's text can steer the session through it.
/// </summary>
/// <param name="Text">The note, on one line.</param>
/// <param name="Warning">Urgent or high work, an impediment or a stopped board: shown as a warning instead of info.</param>
public sealed partial record PushToast(string Text, bool Warning)
{
    public const int TitleMax = 120;

    private const string NudgePrefix = "Scrum master: ";
    private const string Board = "board";

    /// <summary>What makes two messages the same note: the same sender saying the same thing.</summary>
    public static string KeyOf(ReceiptStateDto r) => $"{r.From}\n{r.Title}";

    /// <summary>
    /// The messages to name: open ones that <paramref name="shownLately"/> does not hold, those the agent has not been given
    /// yet first; the ones it already has count only when nothing newer is open.
    /// </summary>
    public static IReadOnlyList<ReceiptStateDto> Fresh(IEnumerable<ReceiptStateDto> open, Func<string, bool> shownLately)
    {
        var left = open.Where(r => r.DoneAt is null && !r.Blocked && !r.Held)
            .DistinctBy(KeyOf).Where(r => !shownLately(KeyOf(r))).ToList();
        var undelivered = left.Where(r => r.DeliveredAt is null).ToList();
        return undelivered.Count > 0 ? undelivered : left;
    }

    /// <summary>The note for a push that brings these messages (the most urgent first, as the board lists them).</summary>
    public static PushToast Of(WakePeek peek, IReadOnlyList<ReceiptStateDto> fresh)
    {
        if (Halted(peek) is { } halted) return halted;
        if (fresh.Count == 0) return Of(peek);

        var more = fresh.Count > 1 ? $" (+{fresh.Count - 1} more)" : "";
        return new PushToast(Describe(fresh[0]) + more, fresh.Any(r => Urgent(r.Priority) || Impediment(peek, r)));
    }

    /// <summary>The note when the messages could not be read: the board's own fields of the peek.</summary>
    public static PushToast Of(WakePeek peek)
    {
        if (Halted(peek) is { } halted) return halted;
        if (peek.Items.Count == 0) return new PushToast("New work on the board", false);

        var first = peek.Items[0];
        var kind = string.IsNullOrWhiteSpace(first.Kind) ? "message" : OneLine(first.Kind);
        var card = string.IsNullOrWhiteSpace(first.Card) ? "" : $" on {OneLine(first.Card)}";
        var from = string.IsNullOrWhiteSpace(first.From) ? "" : $" from {OneLine(first.From)}";
        var total = Math.Max(peek.Count, peek.Items.Count);
        var more = total > 1 ? $" (+{total - 1} more)" : "";
        return new PushToast($"New {kind}{card}{from}{more}", peek.Items.Any(i => Urgent(i.Priority) || IsImpediment(i.Kind)));
    }

    /// <summary>A stopped or paused board: named alone, as in the prompt.</summary>
    public static PushToast? Halted(WakePeek peek) =>
        peek.Stop ? new PushToast("STOP: the board is paused", true)
        : peek.Paused ? new PushToast("PAUSED: the board is paused", true)
        : null;

    private static string Describe(ReceiptStateDto r)
    {
        var title = OneLine(r.Title);
        var by = string.IsNullOrWhiteSpace(r.From) || r.From == Board ? "" : $" (from {OneLine(r.From)})";
        if (title.StartsWith(NudgePrefix, StringComparison.Ordinal)) return $"Nudge from scrum master: {title[NudgePrefix.Length..]}";
        if (Assigned().Match(title) is { Success: true } a) return $"{a.Groups[1].Value} assigned to you{by}";
        if (title.StartsWith("Impediment:", StringComparison.Ordinal)) return title + by;
        return by.Length == 0 ? title : $"New message #{r.Number} from {OneLine(r.From)}: {title}";
    }

    private static bool Urgent(string? priority) => priority is "high" or "urgent";

    private static bool IsImpediment(string? kind) => kind is "impediment" or "escalation";

    /// <summary>A receipt does not name its kind: the peek's item from the same sender about the same card does.</summary>
    private static bool Impediment(WakePeek peek, ReceiptStateDto r) =>
        r.Title.StartsWith("Impediment:", StringComparison.Ordinal)
        || peek.Items.Any(i => IsImpediment(i.Kind) && i.From == r.From && i.Card == r.Card);

    /// <summary>One line: control characters and runs of whitespace become one space, cut to <see cref="TitleMax"/>.</summary>
    private static string OneLine(string value)
    {
        var plain = string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c));
        var one = string.Join(' ', plain.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= TitleMax ? one : one[..TitleMax].TrimEnd() + "…";
    }

    [GeneratedRegex(@"^(?:Task )?([A-Za-z][A-Za-z0-9]*-\d+) (?:is )?assigned to you\b", RegexOptions.CultureInvariant)]
    private static partial Regex Assigned();
}
