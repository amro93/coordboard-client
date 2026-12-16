using System.Text.RegularExpressions;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-1568: a project key as the board defines it (2-10 letters or digits, stored in capitals). The client checks it
/// before the browser sign-in so a typo like "EXP-ENS" stops at the command line instead of after signing in.
/// </summary>
public static class ProjectKey
{
    public const string Rule = "a project key is 2-10 letters or digits (for example BIM)";

    private static readonly Regex Pattern = new("^[A-Z0-9]{2,10}$", RegexOptions.Compiled);

    /// <summary>The key as the board uses it: trimmed and upper-cased.</summary>
    public static string Normalize(string? key) => (key ?? string.Empty).Trim().ToUpperInvariant();

    /// <summary>The problem to show for a key the board would refuse, or null when the key is well-formed.</summary>
    public static string? Problem(string? key)
    {
        var raw = (key ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return $"a project key is required: {Rule}";
        }

        return Pattern.IsMatch(Normalize(raw)) ? null : $"\"{raw}\" is not a valid project key: {Rule}.";
    }
}
