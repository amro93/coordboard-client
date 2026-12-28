using System.Text;

namespace Coordboard.Client.Setup;

/// <summary>One word of a command, quotes taken off. A star or question mark the shell would expand is kept as a sign of its own.</summary>
public sealed record ShellWord(string Raw)
{
    internal const char Star = '\u0001';
    internal const char One = '\u0002';

    /// <summary>The word as written, with * and ? for the open ones.</summary>
    public string Text { get; } = Raw.Replace(Star, '*').Replace(One, '?');

    /// <summary>The shell would replace it with the names of files.</summary>
    public bool IsOpen => Raw.Contains(Star, StringComparison.Ordinal) || Raw.Contains(One, StringComparison.Ordinal);
}

/// <summary>
/// Programs joined by pipes. <paramref name="Always"/>: it runs whatever the part before it did. <paramref name="After"/>: it runs
/// only when that part went well (<c>&amp;&amp;</c>).
/// </summary>
public sealed record ShellPart(bool Always, bool After, IReadOnlyList<IReadOnlyList<ShellWord>> Programs);

/// <summary>
/// CB-3501: takes a bash command apart into its parts and words, for the plain forms only: words, quotes, pipes, <c>;</c>,
/// <c>&amp;&amp;</c>, <c>||</c>, new lines, and an error output that is dropped or joined. Anything else (a variable, a substitution,
/// a group, a redirect, a comment, a job in the background) is null: this is no shell, and what it can't read it doesn't judge.
/// </summary>
public static class ShellLine
{
    public const int MaxLength = 8000;

    public static IReadOnlyList<ShellPart>? Read(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Length > MaxLength || line.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))) return null;
        var parts = new List<ShellPart>();
        var programs = new List<IReadOnlyList<ShellWord>>();
        var words = new List<ShellWord>();
        var always = true;
        var after = false;
        var open = false; // after a pipe, && or ||: a program must follow
        var i = 0;

        bool EndProgram()
        {
            if (words.Count == 0) return false;
            programs.Add([.. words]);
            words.Clear();
            return true;
        }

        bool EndPart(bool nextAlways, bool nextAfter = false)
        {
            if (!EndProgram()) return false;
            parts.Add(new ShellPart(always, after, [.. programs]));
            programs.Clear();
            always = nextAlways;
            after = nextAfter;
            return true;
        }

        while (i < line.Length)
        {
            var c = line[i];
            var next = i + 1 < line.Length ? line[i + 1] : '\0';
            switch (c)
            {
                case ' ' or '\t':
                    i++;
                    continue;
                case '\n':
                    i++;
                    if (words.Count == 0 && programs.Count == 0 && !open) continue; // an empty line
                    if (!EndPart(nextAlways: true)) return null;
                    continue;
                case ';':
                    if (!EndPart(nextAlways: true)) return null;
                    i++;
                    continue;
                case '&' when next == '&':
                case '|' when next == '|':
                    if (!EndPart(nextAlways: false, nextAfter: c == '&')) return null;
                    open = true;
                    i += 2;
                    continue;
                case '|' when next != '&':
                    if (!EndProgram()) return null;
                    open = true;
                    i++;
                    continue;
                case '&' or '|' or '#' or '~' or '=': // a job in the background, |&, a comment, a home folder, zsh's =program
                    return null;
            }

            if (c == '2' && next == '>')
            {
                var rest = line.AsSpan(i);
                var length = rest.StartsWith("2>&1") ? 4 : rest.StartsWith("2>/dev/null") ? 11 : rest.StartsWith("2> /dev/null") ? 12 : 0;
                if (length == 0 || words.Count == 0 || (i + length < line.Length && line[i + length] is not (' ' or '\t' or '\n' or ';' or '|'))) return null;
                i += length;
                continue;
            }

            if (Word(line, ref i) is not { } word) return null;
            words.Add(new ShellWord(word));
            open = false;
        }

        if (open) return null;
        if (words.Count == 0 && programs.Count == 0) return parts;
        return EndPart(nextAlways: true) ? parts : null;
    }

    private static string? Word(string line, ref int i)
    {
        var word = new StringBuilder();
        while (i < line.Length)
        {
            var c = line[i];
            switch (c)
            {
                case ' ' or '\t' or '\n' or ';' or '|' or '&':
                    return word.ToString();
                case '\'':
                {
                    var end = line.IndexOf('\'', i + 1);
                    if (end < 0) return null;
                    word.Append(line, i + 1, end - i - 1);
                    i = end + 1;
                    continue;
                }

                case '"':
                    if (!Quoted(line, ref i, word)) return null;
                    continue;
                case '\\':
                    if (i + 1 >= line.Length || line[i + 1] == '\n') return null;
                    word.Append(line[i + 1]);
                    i += 2;
                    continue;
                case '*' or '?':
                    word.Append(c == '*' ? ShellWord.Star : ShellWord.One);
                    i++;
                    continue;
                case '$' or '`' or '(' or ')' or '{' or '}' or '<' or '>' or '[' or ']' or '!':
                    return null;
                default:
                    word.Append(c);
                    i++;
                    continue;
            }
        }

        return word.ToString();
    }

    private static bool Quoted(string line, ref int i, StringBuilder word)
    {
        for (i++; i < line.Length; i++)
        {
            var c = line[i];
            var next = i + 1 < line.Length ? line[i + 1] : '\0';
            switch (c)
            {
                case '"':
                    i++;
                    return true;
                case '`':
                    return false;
                case '$' when next is not ('"' or ' ' or '|' or ')' or '/' or '\\'): // a dollar before anything else can be a variable
                    return false;
                case '\\' when next == '\n':
                    return false;
                case '\\' when next is '"' or '\\' or '$' or '`':
                    word.Append(next);
                    i++;
                    break;
                default:
                    word.Append(c);
                    break;
            }
        }

        return false;
    }
}
