using System.Text.Json;

namespace Coordboard.Client.Agents;

/// <summary>
/// One command or file operation a headless run was refused. <see cref="Word"/> is the first word of a Bash command (for
/// example "git"), or null for a file tool: never the whole command, which can hold tokens or paths (CB-2304).
/// </summary>
public sealed record PermissionDenial(string Tool, string? Word);

/// <summary>
/// CB-2304 part 5: what a headless Claude run was refused. The structured list (<c>permission_denials</c> on the result
/// line of <c>--output-format stream-json</c>) is the source; the wording of older Claude Code versions is a fallback.
/// </summary>
public static class PermissionDenialReport
{
    private static readonly System.Text.RegularExpressions.Regex EnvAssignment = new("^[A-Za-z_][A-Za-z0-9_]*=", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex PlainName = new("^[A-Za-z0-9._-]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static IReadOnlyList<PermissionDenial> FromResultLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("permission_denials", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var found = new List<PermissionDenial>();
            foreach (var item in list.EnumerateArray())
            {
                var tool = item.TryGetProperty("tool_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "unknown" : "unknown";
                string? word = null;
                if (item.TryGetProperty("tool_input", out var input) && input.ValueKind == JsonValueKind.Object
                    && input.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String)
                {
                    word = ProgramName(command.GetString());
                }

                found.Add(new PermissionDenial(tool, word));
            }

            return found;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The program and subcommand the board may see (claude-ba's decision, CB-2304): nothing else is named.</summary>
    private static readonly string[] NamedCommands = ["git push", "git rebase", "npm test", "dotnet test", "dotnet build"];

    /// <summary>
    /// The command the board may see for a refusal: the program and its subcommand, only for the fixed list above; any other
    /// command gives null and the board gets the tool alone. Words are split at any whitespace, a new line included; a command
    /// that starts with NAME=value (which can hold a secret) gives null, and each word must be a plain name (letters, digits,
    /// '.', '_', '-').
    /// </summary>
    public static string? ProgramName(string? command)
    {
        var words = command?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (words.Length < 2 || EnvAssignment.IsMatch(words[0]) || !PlainName.IsMatch(words[0]) || !PlainName.IsMatch(words[1]))
        {
            return null;
        }

        var named = words[0] + " " + words[1];
        return NamedCommands.Contains(named, StringComparer.Ordinal) ? named : null;
    }

    /// <summary>
    /// One line for the run's board report: "refused: Bash git; Edit". Empty when nothing was refused. It names the tool and
    /// the program only, so a token in a command never reaches the board.
    /// </summary>
    public static string Describe(IReadOnlyList<PermissionDenial> denials)
    {
        if (denials.Count == 0) return string.Empty;
        return "refused: " + string.Join("; ", denials.Select(d => d.Word is null ? d.Tool : d.Tool + " " + d.Word));
    }

    /// <summary>The refusal wording of older Claude Code versions: the tool only, since the wording carries a path.</summary>
    public static IReadOnlyList<PermissionDenial> FromText(string text)
    {
        if (text.Contains("permissions to write to", StringComparison.Ordinal)) return [new PermissionDenial("Write", null)];
        if (text.Contains("permissions to read from", StringComparison.Ordinal)) return [new PermissionDenial("Read", null)];
        if (text.Contains("requires approval", StringComparison.Ordinal) || text.Contains("Output redirection", StringComparison.Ordinal))
        {
            return [new PermissionDenial("Bash", null)];
        }

        return [];
    }
}
