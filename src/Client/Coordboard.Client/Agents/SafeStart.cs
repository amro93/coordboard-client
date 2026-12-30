using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Coordboard.Client.Agents;

/// <summary>CB-3066: a program is not started because an argument could not reach it unchanged. The message never holds the argument.</summary>
public sealed class StartRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// CB-3066: how to start an agent app with its arguments. Windows runs a batch file, such as the <c>.cmd</c> npm installs for an
/// app, only through cmd.exe, which reads the line itself before the app does. This is the one place that builds such a line;
/// an argument that can't go through it unchanged is refused. Every other program gets its arguments as they are.
/// </summary>
public static class SafeStart
{
    /// <summary>cmd.exe takes 8191 characters, and npm's batch file writes its own line around the arguments.</summary>
    internal const int LongestLine = 7500;

    /// <summary>A batch file by its name. Windows leaves out dots and spaces at the end of a name.</summary>
    public static bool IsBatchFile(string file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return Path.GetExtension(file.TrimEnd('.', ' ')).ToUpperInvariant() is ".CMD" or ".BAT";
    }

    /// <summary>
    /// The start of <paramref name="file"/> (a resolved path) with <paramref name="args"/>; the caller adds folder, streams and
    /// environment. <paramref name="leader"/>: a program that starts it as the leader of its own process group (not Windows).
    /// <paramref name="windows"/>: null for the system this runs on.
    /// </summary>
    public static ProcessStartInfo For(string file, IReadOnlyList<string> args, string? leader = null, bool? windows = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(args);
        if ((windows ?? OperatingSystem.IsWindows()) && IsBatchFile(file)) return Batch(file, args);

        var psi = new ProcessStartInfo(leader ?? file) { UseShellExecute = false, InheritedHandles = [] };
        if (leader is not null) psi.ArgumentList.Add(file);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        return psi;
    }

    private static ProcessStartInfo Batch(string file, IReadOnlyList<string> args)
    {
        // cmd.exe itself always starts: say here what a program that is not there says.
        if (!File.Exists(file)) throw new Win32Exception(2, $"{file} was not found");

        var name = Path.GetFileName(file);
        var line = string.Join(' ', args.Prepend(file).Select(a => Quoted(a, name)));
        if (line.Length > LongestLine)
        {
            throw new StartRefusedException($"{name} is a batch file, and its arguments are too long for one. {WayOut}");
        }

        return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /e:ON /v:OFF /s /c \"{line}\"")
        {
            UseShellExecute = false,
            InheritedHandles = [],
        };
    }

    private const string WayOut = "Install the app as a program (.exe) and choose that file as its path in the client.";

    /// <summary>
    /// One argument for <c>cmd /c</c> and for the program the batch file hands it to: always in quotes (so &amp; | &lt; &gt; ^ ( )
    /// are text), a quote doubled, backslashes before a quote doubled, and after each % an empty substring of %cd%, so cmd
    /// finds no variable name. A line break ends the command for cmd and can't be passed.
    /// </summary>
    private static string Quoted(string argument, string name)
    {
        if (argument.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new StartRefusedException($"{name} is a batch file, which can't take a text of several lines as an argument. {WayOut}");
        }

        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '"') sb.Append('\\', slashes).Append('"');
            else if (c == '%') sb.Append("%%cd:~,");
            slashes = c == '\\' ? slashes + 1 : 0;
            sb.Append(c);
        }

        return sb.Append('\\', slashes).Append('"').ToString();
    }
}
