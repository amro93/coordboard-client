using System.Text.Json;

namespace Coordboard.Client.Agents.Acp;

/// <summary>CB-1938: a slash command the agent advertises over ACP (<c>available_commands_update</c>): its name without the slash, and what to type after it.</summary>
public sealed record AcpCommand(string Name, string? Description = null, string? Hint = null);

/// <summary>
/// CB-1938: the agent's commands as the console shows them. An agent lists its skills too, some with a page of text each, and the
/// board cuts an event over 16 KB; so descriptions are one short line, and a very long list has shorter ones.
/// </summary>
internal static class AcpCommands
{
    /// <summary>Under the board's 16 KB for one event.</summary>
    internal const int MaxBytes = 15 * 1024;

    private const int MaxName = 64;
    private const int MaxHint = 80;
    private static readonly int[] DescriptionLengths = [160, 80, 40, 0];

    internal static IReadOnlyList<AcpCommand> Shown(IEnumerable<AcpCommand> offered)
    {
        var all = offered
            .Select(c => new AcpCommand(Line(c.Name).TrimStart('/'), Line(c.Description), Line(c.Hint)))
            .Where(c => c.Name.Length is > 0 and <= MaxName) // a cut name would be another command
            .DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        List<AcpCommand> shown = [];
        foreach (var length in DescriptionLengths)
        {
            shown = all.ConvertAll(c => new AcpCommand(c.Name, Cut(c.Description, length), Cut(c.Hint, MaxHint)));
            if (Size(shown) <= MaxBytes) return shown;
        }

        while (Size(shown) > MaxBytes) shown.RemoveRange(shown.Count - Math.Max(1, shown.Count / 10), Math.Max(1, shown.Count / 10));
        return shown;
    }

    internal static object Data(IReadOnlyList<AcpCommand>? commands) =>
        new { commands = (commands ?? []).Select(c => new { name = c.Name, description = c.Description ?? "", hint = c.Hint }).ToList() };

    private static int Size(List<AcpCommand> commands) => JsonSerializer.SerializeToUtf8Bytes(Data(commands)).Length;

    private static string Line(string? text) =>
        text is null ? "" : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? Cut(string? text, int length)
    {
        if (string.IsNullOrEmpty(text) || length == 0) return null;
        if (text.Length <= length) return text;
        var end = char.IsHighSurrogate(text[length - 2]) ? length - 2 : length - 1;
        return text[..end].TrimEnd() + "…";
    }
}
