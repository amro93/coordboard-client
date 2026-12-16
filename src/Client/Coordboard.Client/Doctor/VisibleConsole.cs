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
    /// <summary>The terminals the client knows how to drive, in the order it looks for them.</summary>
    private static readonly (string Name, Func<string, IReadOnlyList<string>> Prefix)[] Terminals =
    [
        // Debian/Ubuntu's choice of terminal; the alternatives policy guarantees `-e command args...`.
        ("x-terminal-emulator", _ => ["-e"]),
        ("gnome-terminal", dir => [$"--working-directory={dir}", "--"]),
        ("konsole", dir => ["--workdir", dir, "-e"]),
        ("xfce4-terminal", dir => ["--working-directory", dir, "-x"]),
        ("kitty", dir => ["--directory", dir]),
        ("alacritty", dir => ["--working-directory", dir, "-e"]),
        ("wezterm", dir => ["start", "--cwd", dir, "--"]),
        ("foot", dir => [$"--working-directory={dir}"]),
        ("xterm", _ => ["-e"]),
    ];

    /// <summary>
    /// How to start <paramref name="fileName"/> with <paramref name="args"/> in <paramref name="workDir"/> in a window.
    /// <paramref name="env"/> reads an environment variable; <paramref name="find"/> answers a command's path on PATH or null.
    /// </summary>
    public static ConsoleLaunch For(ConsoleHost os, string fileName, IReadOnlyList<string> args, string workDir,
        Func<string, string?> env, Func<string, string?> find)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(find);
        return os switch
        {
            ConsoleHost.Linux => Linux(fileName, args, workDir, env, find),
            ConsoleHost.MacOS => MacOs(fileName, args, workDir),
            _ => throw new ArgumentOutOfRangeException(nameof(os), os, "Windows starts the app in a console of its own (shell execute)."),
        };
    }

    public static ConsoleHost Current =>
        OperatingSystem.IsWindows() ? ConsoleHost.Windows : OperatingSystem.IsMacOS() ? ConsoleHost.MacOS : ConsoleHost.Linux;

    private static ConsoleLaunch Linux(string fileName, IReadOnlyList<string> args, string workDir, Func<string, string?> env,
        Func<string, string?> find)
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
                return new ConsoleLaunch(path, [.. prefix(workDir), fileName, .. args], workDir);
            }
        }

        throw new VisibleConsoleUnavailableException(
            $"no terminal emulator was found (looked for {string.Join(", ", Terminals.Select(k => k.Name))}); install one, "
            + "for example xterm, or set TERMINAL to one of them");
    }

    private static ConsoleLaunch MacOs(string fileName, IReadOnlyList<string> args, string workDir)
    {
        var shell = new StringBuilder("cd ").Append(ShellQuote(workDir)).Append(" && ").Append(ShellQuote(fileName));
        foreach (var a in args)
        {
            shell.Append(' ').Append(ShellQuote(a));
        }

        return new ConsoleLaunch("osascript",
            ["-e", "tell application \"Terminal\"", "-e", "activate", "-e", $"do script \"{AppleScriptEscape(shell.ToString())}\"", "-e", "end tell"],
            workDir);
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
