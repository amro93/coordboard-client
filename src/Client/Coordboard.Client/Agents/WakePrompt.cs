using System.Text;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-613: one item a wake prompt may name. Only board-made fields: message kind, priority, sender handle, card key and
/// the card's own title (cut to 60 characters). Never a message body or a message title.
/// </summary>
public sealed record WakeItem(string Kind, string Priority, string? From, string? Card, string? CardTitle);

/// <summary>
/// CB-613: what a board peek found open for the agent: the fingerprint (for dedupe), whether the board is stopped or
/// paused, the items (most urgent first) and their total.
/// </summary>
public sealed record WakePeek(string Fingerprint, bool Paused, bool Stop, IReadOnlyList<WakeItem> Items, int Count)
{
    public static WakePeek From(ClaimResponse peek) => new(peek.UnreadFingerprint ?? "", peek.Paused, peek.Stop,
        (peek.PeekItems ?? []).Select(i => new WakeItem(i.Kind, i.Priority, i.From, i.Card, i.CardTitle)).ToList(), peek.PeekCount);
}

/// <summary>
/// CB-613: the one wake prompt, shared by the Kilo session push and the headless wake. It names up to three open items
/// (STOP and PAUSED first, and with no claim hint), then the generic instruction; the board's own fields only, so no
/// agent's message text can steer the session it wakes. The list can be out of date: board_inbox stays the source of truth.
/// </summary>
public static class WakePrompt
{
    public const string Generic =
        "[coordboard] New work on the board for you. Run board_inbox and settle each message; with no card in progress, run task_claim. Then continue.";

    public const int Named = 3;
    public const int TitleMax = 60;

    public static string Build(WakePeek? peek)
    {
        if (peek is null) return Generic;
        // CB-456: a STOP/PAUSED turn says only that: no inbox or claim hint.
        if (peek.Stop) return "[coordboard] STOP: the board is paused. Stop working and end your turn.";
        if (peek.Paused) return "[coordboard] PAUSED: the board is paused. Stop working and end your turn.";
        if (peek.Items.Count == 0) return Generic;

        var total = Math.Max(peek.Count, peek.Items.Count);
        var shown = string.Join("; ", peek.Items.Take(Named).Select(Describe));
        var more = total > Named ? $"; +{total - Named} more" : "";
        return $"[coordboard] {total} item{(total == 1 ? "" : "s")}: {shown}{more}. " +
               "Run board_inbox and settle each; with no card in progress, run task_claim. " +
               "The list may be out of date: board_inbox is the source of truth.";
    }

    private static string Describe(WakeItem i)
    {
        var sb = new StringBuilder();
        if (i.Priority is "high") sb.Append("high ");
        sb.Append(string.IsNullOrWhiteSpace(i.Kind) ? "message" : i.Kind.Trim());
        if (!string.IsNullOrWhiteSpace(i.Card)) sb.Append(' ').Append(i.Card.Trim());
        if (!string.IsNullOrWhiteSpace(i.From)) sb.Append(" (").Append(i.From.Trim()).Append(')');
        if (Title(i.CardTitle) is { } title) sb.Append(": ").Append(title);
        return sb.ToString();
    }

    /// <summary>One line, whitespace collapsed, at most <see cref="TitleMax"/> characters.</summary>
    internal static string? Title(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var one = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= TitleMax ? one : one[..TitleMax].TrimEnd() + "…";
    }
}