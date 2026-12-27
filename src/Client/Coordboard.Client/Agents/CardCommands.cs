using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>CB-3067: one command a card (or the project's merge step) asks this computer to run, with the gate it belongs to.</summary>
public sealed record CardCommand(string Gate, string Text);

/// <summary>CB-3067: why a command list is not run here: one command is not allowed, or the list changed during the run.</summary>
public sealed record CommandRefusal(string Gate, string Reason, CardCommand? Command);

/// <summary>
/// CB-3067: a command from the board runs on this computer only after its owner said yes to it, in a terminal here
/// (<c>coordboard-client card-commands approve</c>). The yes is for the exact text: one changed character is another command.
/// The list is each project's own, and it is not the list of what an agent may type (CB-2304, CB-2493): a yes to one is never
/// a yes to the other. There is no setting that turns the check off.
/// </summary>
public static class CardCommands
{
    /// <summary>The longest part of a command a block reason shows; the whole text is shown in the terminal before the yes.</summary>
    public const int ShownInReason = 200;

    public const string MergeGate = "merge";

    /// <summary>What the terminal prints in the place of a name it was handed and can't show in full.</summary>
    public const string NameNotShown = "(name not shown)";

    /// <summary>
    /// The commands of a card's spec in the order they run: build, test, then each acceptance command. The name of an
    /// acceptance command is the card author's text as well: it goes to the owner's terminal, the block reason and the log,
    /// so a name the owner could not see in full (<see cref="Unshowable"/>) is replaced by the command's place, as a missing one is.
    /// </summary>
    public static IReadOnlyList<CardCommand> Of(VerifySpec? spec)
    {
        if (spec is null) return [];
        var list = new List<CardCommand>();
        if (!string.IsNullOrWhiteSpace(spec.Build)) list.Add(new("build", spec.Build));
        if (!string.IsNullOrWhiteSpace(spec.Test)) list.Add(new("test", spec.Test));
        var i = 0;
        foreach (var (name, command) in spec.Acceptance) list.Add(new(Unshowable(name) is null ? name : $"acceptance[{++i}]", command));
        return list;
    }

    /// <summary>A gate name as it may be printed: itself when every sign of it is shown, else <see cref="NameNotShown"/>.</summary>
    public static string ShownName(string? gate) => Unshowable(gate) is null ? gate! : NameNotShown;

    public static IReadOnlyList<CardCommand> OfSpec(string? specJson) => Of(VerifySpec.FromCardSpec(specJson));

    /// <summary>The project's merge commands, in the order the merge step runs them.</summary>
    public static IReadOnlyList<CardCommand> OfMerge(IEnumerable<string>? commands) =>
        [.. (commands ?? []).Select((c, i) => new CardCommand($"{MergeGate}[{i + 1}]", c))];

    /// <summary>
    /// Why a text can never be allowed, or null: with a line break, a control character or a sign that is not shown (a change
    /// of writing direction, a character of no width) the owner could not see what they agree to.
    /// </summary>
    public static string? Unshowable(string? text)
    {
        const string notShown = "it has a sign that is not shown";
        if (string.IsNullOrWhiteSpace(text)) return "it is empty";

        // A half of a pair on its own is shown as nothing, or as something else, depending on the terminal.
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(text[i])) return notShown;
        }

        // Sign by sign, not half by half: a sign above U+FFFF is two halves in a string, and a half has no category of its own.
        Rune? before = null;
        foreach (var sign in text.EnumerateRunes())
        {
            if (sign.Value is '\n' or '\r') return "it has a line break";
            if (Rune.IsControl(sign)) return "it has a control character";
            if (Ignorable(sign.Value)) return notShown;
            switch (Rune.GetUnicodeCategory(sign))
            {
                case UnicodeCategory.Format:
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                case UnicodeCategory.PrivateUse:
                case UnicodeCategory.OtherNotAssigned:
                    return notShown;
                // A space other than the space key's looks like it, or like nothing, and is another character to a shell.
                case UnicodeCategory.SpaceSeparator when sign.Value != ' ':
                    return notShown;
                // A mark that sits on the letter before it is shown with that letter; with no letter before it, it is not.
                case UnicodeCategory.NonSpacingMark:
                case UnicodeCategory.SpacingCombiningMark:
                case UnicodeCategory.EnclosingMark:
                    if (before is not { } letter || Rune.IsWhiteSpace(letter)) return notShown;
                    break;
            }

            before = sign;
        }

        return null;
    }

    /// <summary>
    /// The signs Unicode says a screen leaves out by default (Default_Ignorable_Code_Point), and the empty braille pattern.
    /// Named here because their category does not give them away: variation selectors, the grapheme joiner and two Khmer
    /// vowels count as marks on a letter, and the fillers as letters.
    /// </summary>
    private static bool Ignorable(int sign) => sign is
        0x00AD or 0x034F or 0x061C or 0x115F or 0x1160 or 0x17B4 or 0x17B5
        or (>= 0x180B and <= 0x180F) or (>= 0x200B and <= 0x200F) or (>= 0x202A and <= 0x202E) or (>= 0x2060 and <= 0x206F)
        or 0x2800 or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFEFF or 0xFFA0 or (>= 0xFFF0 and <= 0xFFF8)
        or (>= 0x1BCA0 and <= 0x1BCA3) or (>= 0x1D173 and <= 0x1D17A) or (>= 0xE0000 and <= 0xE0FFF);

    /// <summary>Whether this project's owner allowed exactly this text on this computer.</summary>
    public static bool IsAllowed(ClientConfig? config, string? text) =>
        config is not null && text is not null && Unshowable(text) is null
        && config.CardCommandsAllowed.Contains(text, StringComparer.Ordinal);

    /// <summary>The commands of <paramref name="commands"/> that are not allowed here, in their order.</summary>
    public static IReadOnlyList<CardCommand> NotAllowed(ClientConfig? config, IEnumerable<CardCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        return [.. commands.Where(c => !IsAllowed(config, c.Text))];
    }

    /// <summary>Names a command list, so a change of it during a run is seen. Gate and text both count.</summary>
    public static string Fingerprint(IEnumerable<CardCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        var sb = new StringBuilder();
        foreach (var c in commands)
        {
            sb.Append(c.Gate.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(c.Gate)
                .Append(c.Text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(c.Text).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// The check before any command of a card starts: every command is allowed here, and they are the ones the run started
    /// with (<paramref name="startFingerprint"/>; null when this client holds no start for the card, then only the list counts).
    /// Null: they may run.
    /// </summary>
    public static CommandRefusal? Check(ClientConfig? config, string card, IReadOnlyList<CardCommand> commands, string? startFingerprint)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (startFingerprint is not null && !string.Equals(startFingerprint, Fingerprint(commands), StringComparison.Ordinal))
        {
            return new CommandRefusal("commands", $"the commands of {card} were changed during the run, so none of them was started on "
                + $"{Computer(config)}. Move the card to To do to run it with the commands it has now.", null);
        }

        return NotAllowed(config, commands).FirstOrDefault() is { } missing
            ? new CommandRefusal(missing.Gate, Reason(config, missing, $"coordboard-client card-commands approve {card}") + " Then move the card to To do.", missing)
            : null;
    }

    /// <summary>The same check for the project's merge commands. Null: they may run.</summary>
    public static CommandRefusal? CheckMerge(ClientConfig? config, IEnumerable<string>? commands) =>
        NotAllowed(config, OfMerge(commands)).FirstOrDefault() is { } missing
            ? new CommandRefusal(missing.Gate, Reason(config, missing, "coordboard-client card-commands approve --merge"), missing)
            : null;

    /// <summary>The name this computer is known by in a reason.</summary>
    public static string Computer(ClientConfig? config) =>
        config?.DeviceName is { Length: > 0 } name ? name : Environment.MachineName;

    private static string Reason(ClientConfig? config, CardCommand command, string approve)
    {
        var computer = Computer(config);
        if (Unshowable(command.Text) is { } why)
        {
            return $"the command can't be allowed on {computer}: {why}, so its owner could not see what they agree to. Change it on the board.";
        }

        var shown = command.Text.Length <= ShownInReason ? command.Text : command.Text[..ShownInReason] + "…";
        return $"\"{shown}\" is not allowed on {computer}. The owner of that computer can allow it there, in a terminal: {approve}.";
    }
}
