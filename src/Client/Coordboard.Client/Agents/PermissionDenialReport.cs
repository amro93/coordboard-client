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
                    // NAME=value words before the program (API_TOKEN=... curl) can hold a secret: they are skipped.
                    word = command.GetString()?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(w => !EnvAssignment.IsMatch(w));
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

    /// <summary>
    /// One line for the run's board report: "refused: Bash git; Edit". Empty when nothing was refused. It names the tool and
    /// the first word only, so a token in a command never reaches the board.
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
