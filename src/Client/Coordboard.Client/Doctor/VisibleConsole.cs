using System.Diagnostics;
using System.Text;

namespace Coordboard.Client.Doctor;

public enum ConsoleHost
{
    Windows,
    Linux,
    MacOS,
}

/// <summary>What to start so the app runs in a window of its own: the terminal (or osascript), its arguments and folder.</summary>
public sealed record ConsoleLaunch(string FileName, IReadOnlyList<string> Args, string WorkDir);

/// <summary>No window can be opened here (no desktop session, no terminal emulator): the app must be started by hand.</summary>
public sealed class VisibleConsoleUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// CB-1256: off Windows an app started as a plain child process has no terminal and no window; Claude Code then falls back
/// to print mode and exits at once. So Open window and Restart start the app inside the system's terminal: on Linux
/// <c>$TERMINAL</c> when it names a terminal known here, else <c>x-terminal-emulator</c>, else the first installed known
/// terminal; on macOS Terminal.app through <c>osascript</c>. Each terminal takes the command and the folder its own way.
/// </summary>
public static class VisibleConsole
{
    /// <summary>
    /// The terminals the client knows how to drive, in the order it looks for them. Each takes the folder and, when there is
    /// one, the window title (CB-2008: the window is named after the agent) its own way. x-terminal-emulator and wezterm
    /// have no title option here, so their window keeps the title the app sets.
    /// </summary>
    private static readonly (string Name, Func<string, string?, IReadOnlyList<string>> Prefix)[] Terminals =
    [
        // Debian/Ubuntu's choice of terminal; the alternatives policy guarantees `-e command args...`.
        ("x-terminal-emulator", (_, _) => ["-e"]),
        ("gnome-terminal", (dir, title) => [.. TitleEq(title, "--title"), $"--working-directory={dir}", "--"]),
        ("konsole", (dir, title) => [.. Title(title, "--title"), "--workdir", dir, "-e"]),
        ("xfce4-terminal", (dir, title) => [.. TitleEq(title, "--title"), "--working-directory", dir, "-x"]),
        ("kitty", (dir, title) => [.. Title(title, "--title"), "--directory", dir]),
        ("alacritty", (dir, title) => [.. Title(title, "--title"), "--working-directory", dir, "-e"]),
        ("wezterm", (dir, _) => ["start", "--cwd", dir, "--"]),
        ("foot", (dir, title) => [.. TitleEq(title, "--title"), $"--working-directory={dir}"]),
        ("xterm", (_, title) => [.. Title(title, "-T"), "-e"]),
    ];

    /// <summary>The option and its value as two words, when there is a title; nothing otherwise.</summary>
    private static string[] Title(string? title, string flag) => string.IsNullOrEmpty(title) ? [] : [flag, title];

    /// <summary>The option with its value joined by <c>=</c>, when there is a title; nothing otherwise.</summary>
    private static string[] TitleEq(string? title, string flag) => string.IsNullOrEmpty(title) ? [] : [$"{flag}={title}"];

    /// <summary>
    /// How to start <paramref name="fileName"/> with <paramref name="args"/> in <paramref name="workDir"/> in a window, named
    /// <paramref name="title"/> when given. <paramref name="env"/> reads an environment variable; <paramref name="find"/>
    /// answers a command's path on PATH or null.
    /// </summary>
    public static ConsoleLaunch For(ConsoleHost os, string fileName, IReadOnlyList<string> args, string workDir,
        Func<string, string?> env, Func<string, string?> find, string? title = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(find);
        return os switch
        {
            ConsoleHost.Linux => Linux(fileName, args, workDir, env, find, title),
            ConsoleHost.MacOS => MacOs(fileName, args, workDir, title),
            _ => throw new ArgumentOutOfRangeException(nameof(os), os, "Windows starts the app in a console of its own (shell execute)."),
        };
    }

    public static ConsoleHost Current =>
        OperatingSystem.IsWindows() ? ConsoleHost.Windows : OperatingSystem.IsMacOS() ? ConsoleHost.MacOS : ConsoleHost.Linux;

    private static ConsoleLaunch Linux(string fileName, IReadOnlyList<string> args, string workDir, Func<string, string?> env,
        Func<string, string?> find, string? title)
    {
        if (string.IsNullOrEmpty(env("DISPLAY")) && string.IsNullOrEmpty(env("WAYLAND_DISPLAY")))
        {
            throw new VisibleConsoleUnavailableException(
                "no desktop session here (neither DISPLAY nor WAYLAND_DISPLAY is set), so no window can be opened");
        }

        var preferred = env("TERMINAL") is { Length: > 0 } t ? Path.GetFileName(t.Trim()) : null;
        var order = Terminals.Where(k => k.Name == preferred).Concat(Terminals.Where(k => k.Name != preferred));
        foreach (var (name, prefix) in order)
        {
            if (find(name) is { Length: > 0 } path)
            {
                return new ConsoleLaunch(path, [.. prefix(workDir, title), fileName, .. args], workDir);
            }
        }

        throw new VisibleConsoleUnavailableException(
            $"no terminal emulator was found (looked for {string.Join(", ", Terminals.Select(k => k.Name))}); install one, "
            + "for example xterm, or set TERMINAL to one of them");
    }

    private static ConsoleLaunch MacOs(string fileName, IReadOnlyList<string> args, string workDir, string? title)
    {
        var shell = new StringBuilder("cd ").Append(ShellQuote(workDir)).Append(" && ").Append(ShellQuote(fileName));
        foreach (var a in args)
        {
            shell.Append(' ').Append(ShellQuote(a));
        }

        var script = new List<string>
        {
            "-e", "tell application \"Terminal\"",
            "-e", "activate",
            "-e", $"do script \"{AppleScriptEscape(shell.ToString())}\"",
        };
        if (!string.IsNullOrEmpty(title))
        {
            // CB-2008: Terminal.app keeps a custom tab title; the shell or the app does not overwrite it.
            script.Add("-e");
            script.Add($"set custom title of front window to \"{AppleScriptEscape(title)}\"");
        }

        script.Add("-e");
        script.Add("end tell");
        return new ConsoleLaunch("osascript", script, workDir);
    }

    /// <summary>
    /// CB-2008: on Windows without Windows Terminal, a console window of its own named <paramref name="title"/>. Through cmd's
    /// <c>start</c>, whose first quoted word is the window title; the app inside may still set its own title later.
    /// </summary>
    public static ProcessStartInfo WindowsTitledStart(string title, string fileName, IReadOnlyList<string> args, string workDir, string comSpec)
    {
        var safeTitle = title.Replace("\"", string.Empty, StringComparison.Ordinal);
        var command = $"/d /c start \"{safeTitle}\" /D \"{workDir}\" \"{fileName}\" {AppProcesses.JoinArgs(args)}";
        return new ProcessStartInfo(comSpec) { Arguments = command, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir };
    }

    /// <summary>POSIX shell single quotes: <c>'</c> becomes <c>'\''</c>.</summary>
    private static string ShellQuote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string AppleScriptEscape(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>A command's full path on PATH, or null.</summary>
    public static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);
}
