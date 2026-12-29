using System.Text;
using System.Text.RegularExpressions;

namespace Coordboard.Client.Agents.Claude;

/// <summary>
/// CB-3879: a command as one line for a person to paste into a shell. The shell hands the program exactly these arguments, whatever
/// signs they hold, and runs nothing of them. On Linux and macOS the line is for sh, bash and zsh; on Windows for PowerShell, the one
/// that ships with Windows and the newer one.
/// </summary>
public static partial class PastedCommand
{
    public const string Sh = "sh";
    public const string PowerShell = "powershell";

    /// <summary>The shell the line of this computer is for.</summary>
    public static string Shell => OperatingSystem.IsWindows() ? PowerShell : Sh;

    public static string Line(string program, IReadOnlyList<string> args, string shell)
    {
        ArgumentException.ThrowIfNullOrEmpty(program);
        ArgumentNullException.ThrowIfNull(args);
        return shell == PowerShell ? ForPowerShell(program, args) : ForSh(program, args);
    }

    // Between single quotes sh takes every sign as it is; only the quote itself has to stand outside of them.
    private static string ForSh(string program, IReadOnlyList<string> args)
    {
        static string Quoted(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        // An unquoted "a=b" in front of a command would set a variable.
        var line = new StringBuilder(PlainInSh().IsMatch(program) && !program.Contains('=', StringComparison.Ordinal) ? program : Quoted(program));
        foreach (var a in args) line.Append(' ').Append(PlainInSh().IsMatch(a) ? a : Quoted(a));
        return line.ToString();
    }

    private static string ForPowerShell(string program, IReadOnlyList<string> args)
    {
        // The PowerShell of Windows drops an empty argument and the quotes inside one, and lets a backslash at the end swallow its own
        // closing quote; the newer one does not. A lone --% is a sign to PowerShell, also in quotes. Start-Process hands the line on unread in both, so the quotes are put here.
        if (args.Any(a => a.Length == 0 || a == "--%" || a.EndsWith('\\') || a.Contains('"', StringComparison.Ordinal)))
            return $"Start-Process -NoNewWindow -Wait -FilePath {QuotedInPowerShell(program)} -ArgumentList {QuotedInPowerShell(Doctor.AppProcesses.JoinArgs(args))}";

        var line = new StringBuilder(PlainName().IsMatch(program) ? program : "& " + QuotedInPowerShell(program));
        foreach (var a in args) line.Append(' ').Append(PlainInPowerShell().IsMatch(a) ? a : QuotedInPowerShell(a));
        return line.ToString();
    }

    /// <summary>PowerShell takes the curly single quotes for quotes too; each is written twice.</summary>
    private static string QuotedInPowerShell(string s) => "'" + SingleQuote().Replace(s, "$0$0") + "'";

    // \z and not $: a line break at the end is no plain sign. A first "=" is looked up as a command by zsh.
    [GeneratedRegex(@"\A[A-Za-z0-9_@%+:,./-][A-Za-z0-9_@%+=:,./-]*\z")]
    private static partial Regex PlainInSh();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]+\z")]
    private static partial Regex PlainName();

    // A dot or a colon can cut "-name.value" in two there.
    [GeneratedRegex(@"\A[A-Za-z0-9_-][A-Za-z0-9_=-]*\z")]
    private static partial Regex PlainInPowerShell();

    [GeneratedRegex("['\u2018\u2019\u201A\u201B]")]
    private static partial Regex SingleQuote();
}
