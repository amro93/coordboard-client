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
    /// one, the window title (CB-2008: the window is named after the agent) its own way. CB-2646: the name has to stay while
    /// the app runs; <c>AppMayRename</c> marks those where the app can replace it, so the app is asked not to
    /// (<see cref="KeepTitle"/>). wezterm has no title option here: its window keeps the title the app sets.
    /// </summary>
    private static readonly (string Name, Func<string, string?, IReadOnlyList<string>> Prefix, bool AppMayRename)[] Terminals =
    [
        // Debian/Ubuntu's choice of terminal, when it is none of the others (see <c>Behind</c>): the Debian policy guarantees
        // `-T title` and `-e command args...`.
        (SystemDefault, (_, title) => [.. Title(title, "-T"), "-e"], true),
        ("gnome-terminal", (dir, title) => [.. TitleEq(title, "--title"), $"--working-directory={dir}", "--"], true),
        // --title does not name a Konsole window; the profile's tab title does, and the app can't replace it.
        (Konsole, (dir, title) => [.. string.IsNullOrEmpty(title) ? [] : (string[])["-p", $"tabtitle={title}"], "--workdir", dir, "-e"], false),
        ("xfce4-terminal", (dir, title) => [.. TitleEq(title, "--title"), "--working-directory", dir, "-x"], false),
        ("kitty", (dir, title) => [.. Title(title, "--title"), "--directory", dir], false),
        ("alacritty", (dir, title) => [.. Title(title, "--title"), "--working-directory", dir, "-e"], false),
        ("wezterm", (dir, _) => ["start", "--cwd", dir, "--"], false),
        ("foot", (dir, title) => [.. TitleEq(title, "--title"), $"--working-directory={dir}"], true),
        // allowTitleOps off: no app replaces the name.
        ("xterm", (_, title) => [.. string.IsNullOrEmpty(title) ? [] : (string[])["-xrm", "*allowTitleOps: false", "-T", title], "-e"], false),
    ];

    private const string SystemDefault = "x-terminal-emulator";
    private const string Konsole = "konsole";

    /// <summary>
    /// CB-2646: Konsole takes the words <c>--session ID</c> for itself, also behind <c>-e</c> (it is an option of Qt), and then
    /// opens an empty shell instead of the app. As one word, <c>--session=ID</c>, they reach the app.
    /// </summary>
    private static List<string> OneWordSession(IReadOnlyList<string> args)
    {
        var result = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            result.Add(args[i] == "--session" && i + 1 < args.Count ? $"--session={args[++i]}" : args[i]);
        }

        return result;
    }

    /// <summary>The apps' own switches: with 1 they leave the terminal's title alone.</summary>
    private static readonly string[] KeepTitleVariables = ["KILO_DISABLE_TERMINAL_TITLE", AgentWindowCommand.KeepTitleVariable];

    /// <summary>
    /// CB-2646: starts the app through <c>env</c> with its own switch against renaming the window. Not through the
    /// environment of the terminal: gnome-terminal opens the window from a server that runs already. A value the person set
    /// themselves stays (0 lets the app name its windows).
    /// </summary>
    private static string[] KeepTitle(Func<string, string?> env) =>
        KeepTitleVariables.Where(v => string.IsNullOrEmpty(env(v))).Select(v => $"{v}=1").ToArray() is { Length: > 0 } set
            ? ["/usr/bin/env", .. set]
            : [];

    /// <summary>
    /// The known terminal behind the system's default (<c>x-terminal-emulator</c> is a link), or null. Debian puts wrappers
    /// in between: <c>gnome-terminal.wrapper</c> starts gnome-terminal, <c>lxterm</c> and <c>uxterm</c> start xterm.
    /// </summary>
    private static (string Name, string Path)? Behind(string link, Func<string, string?> find, Func<string, string?> target)
    {
        if (target(link) is not { Length: > 0 } path) return null;
        var name = Path.GetFileName(path);
        if (name is "lxterm" or "uxterm") return ("xterm", path); // the wrapper hands every option on
        if (name.EndsWith(".wrapper", StringComparison.Ordinal))
        {
            name = name[..^".wrapper".Length];
            path = find(name) ?? "";
        }

        return path.Length > 0 && name != SystemDefault && Array.Exists(Terminals, k => k.Name == name) ? (name, path) : null;
    }

    /// <summary>What a link on disk leads to in the end; null when it is no link or can't be read.</summary>
    private static string? LinkTarget(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The option and its value as two words, when there is a title; nothing otherwise.</summary>
    private static string[] Title(string? title, string flag) => string.IsNullOrEmpty(title) ? [] : [flag, title];

    /// <summary>The option with its value joined by <c>=</c>, when there is a title; nothing otherwise.</summary>
    private static string[] TitleEq(string? title, string flag) => string.IsNullOrEmpty(title) ? [] : [$"{flag}={title}"];

    /// <summary>
    /// How to start <paramref name="fileName"/> with <paramref name="args"/> in <paramref name="workDir"/> in a window, named
    /// <paramref name="title"/> when given. <paramref name="env"/> reads an environment variable; <paramref name="find"/>
    /// answers a command's path on PATH or null; <paramref name="target"/> says what a link leads to (null: ask the disk).
    /// </summary>
    public static ConsoleLaunch For(ConsoleHost os, string fileName, IReadOnlyList<string> args, string workDir,
        Func<string, string?> env, Func<string, string?> find, string? title = null, Func<string, string?>? target = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(find);
        return os switch
        {
            ConsoleHost.Linux => Linux(fileName, args, workDir, env, find, title, target ?? LinkTarget),
            ConsoleHost.MacOS => MacOs(fileName, args, workDir, title),
            _ => throw new ArgumentOutOfRangeException(nameof(os), os, "Windows starts the app in a console of its own (shell execute)."),
        };
    }

    public static ConsoleHost Current =>
        OperatingSystem.IsWindows() ? ConsoleHost.Windows : OperatingSystem.IsMacOS() ? ConsoleHost.MacOS : ConsoleHost.Linux;

    private static ConsoleLaunch Linux(string fileName, IReadOnlyList<string> args, string workDir, Func<string, string?> env,
        Func<string, string?> find, string? title, Func<string, string?> target)
    {
        if (string.IsNullOrEmpty(env("DISPLAY")) && string.IsNullOrEmpty(env("WAYLAND_DISPLAY")))
        {
            throw new VisibleConsoleUnavailableException(
                "no desktop session here (neither DISPLAY nor WAYLAND_DISPLAY is set), so no window can be opened");
        }

        var preferred = env("TERMINAL") is { Length: > 0 } t ? Path.GetFileName(t.Trim()) : null;
        var order = Terminals.Where(k => k.Name == preferred).Concat(Terminals.Where(k => k.Name != preferred));
        foreach (var terminal in order)
        {
            if (find(terminal.Name) is not { Length: > 0 } path) continue;
            var (name, prefix, appMayRename) = terminal;
            if (terminal.Name == SystemDefault && Behind(path, find, target) is { } behind)
            {
                path = behind.Path;
                (name, prefix, appMayRename) = Array.Find(Terminals, k => k.Name == behind.Name);
            }

            string[] keep = appMayRename && !string.IsNullOrEmpty(title) ? KeepTitle(env) : [];
            return new ConsoleLaunch(path, [.. prefix(workDir, title), .. keep, fileName, .. name == Konsole ? OneWordSession(args) : args], workDir);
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
