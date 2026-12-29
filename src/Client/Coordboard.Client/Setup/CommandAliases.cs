namespace Coordboard.Client.Setup;

/// <summary>
/// The short launchers <c>coordboard</c> and <c>cb</c>: shell scripts on Unix and <c>.cmd</c> files on Windows that run
/// the real <c>coordboard-client</c> executable with the arguments they were given. <c>aliases</c> writes them next to
/// the executable (or into <c>--dir</c>), never replaces a different existing file without <c>--force</c>, and says
/// whether the folder is on PATH.
/// </summary>
public static class CommandAliases
{
    public static readonly IReadOnlyList<string> Names = ["coordboard", "cb"];

    /// <summary>The second line of a Unix launcher. The release zips carry the same text (deploy/launchers, CB-2609).</summary>
    private const string Comment = "# coordboard / cb launcher for coordboard-client";

    /// <summary>The alias file name for a platform (no extension on Unix, <c>.cmd</c> on Windows).</summary>
    public static string FileName(string alias, bool windows) => windows ? alias + ".cmd" : alias;

    /// <summary>The script a Unix alias runs: relative when the alias sits beside the executable, else its absolute path.</summary>
    public static string UnixScript(string clientExe, string aliasDir)
    {
        var exe = Path.GetFullPath(clientExe);
        var dir = Path.GetFullPath(aliasDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exeDir = Path.GetDirectoryName(exe)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exeName = Path.GetFileName(exe);
        var target = string.Equals(dir, exeDir, StringComparison.Ordinal)
            ? $"\"$DIR/{exeName}\""
            : "'" + exe.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var lines = string.Equals(dir, exeDir, StringComparison.Ordinal)
            ? new[]
            {
                "#!/bin/sh",
                Comment,
                "DIR=$(CDPATH= cd -- \"$(dirname -- \"$0\")\" && pwd)",
                $"exec {target} \"$@\"",
            }
            : new[]
            {
                "#!/bin/sh",
                Comment,
                $"exec {target} \"$@\"",
            };
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>The script a Windows <c>.cmd</c> alias runs: <c>%~dp0</c> beside the exe, else its absolute path.</summary>
    public static string WindowsScript(string clientExe, string aliasDir)
    {
        var exe = Path.GetFullPath(clientExe);
        var dir = Path.GetFullPath(aliasDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exeDir = Path.GetDirectoryName(exe)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = string.Equals(dir, exeDir, StringComparison.OrdinalIgnoreCase)
            ? $"\"%~dp0{Path.GetFileName(exe)}\""
            : $"\"{exe}\"";
        return "@echo off\r\n" + target + " %*\r\n";
    }

    /// <summary>
    /// What a launcher in <paramref name="directory"/> runs: the client's executable, but the <c>coordboard-client</c>
    /// wrapper when the folder holds the macOS app the executable is in. The release zip's launchers run that wrapper too.
    /// </summary>
    private static string Target(string clientExe, string directory)
    {
        var wrapper = Path.Combine(directory, "coordboard-client");
        return InAppBundleOf(clientExe, directory) && File.Exists(wrapper) ? wrapper : clientExe;
    }

    private static bool InAppBundleOf(string clientExe, string directory) =>
        AppBundle(clientExe)?.Parent is { } holder
        && string.Equals(
            holder.FullName.TrimEnd(Path.DirectorySeparatorChar), directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);

    /// <summary>The launcher without what may differ between versions: line ends and the comment that says who wrote it (CB-2609).</summary>
    private static string WhatItRuns(string script) =>
        string.Join('\n', script.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(line => !line.StartsWith(Comment, StringComparison.Ordinal)));

    /// <summary>Writes both aliases into <paramref name="directory"/> and reports whether it is on PATH; 0 on success.</summary>
    public static int Install(string directory, string clientExe, bool force, TextWriter output, TextWriter error, string? pathEnv = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientExe);
        var windows = OperatingSystem.IsWindows();
        var dir = Path.GetFullPath(directory);
        string Script(string exe) => windows ? WindowsScript(exe, dir) : UnixScript(exe, dir);
        var content = Script(Target(clientExe, dir));
        // This client's launchers: what it writes now, and what it wrote beside a macOS app before CB-2609.
        string[] own = [WhatItRuns(content), WhatItRuns(Script(clientExe))];
        var planned = Names.Select(alias => Path.Combine(dir, FileName(alias, windows))).ToList();

        // Check every target first: without --force a single different existing file stops the whole install.
        var conflicts = new List<string>();
        foreach (var path in planned)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            string existing;
            try
            {
                existing = File.ReadAllText(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                conflicts.Add($"{path} exists and cannot be read ({e.Message})");
                continue;
            }

            if (!own.Contains(WhatItRuns(existing), StringComparer.Ordinal))
            {
                conflicts.Add($"{path} exists and is not this client's launcher");
            }
        }

        if (conflicts.Count > 0 && !force)
        {
            foreach (var conflict in conflicts)
            {
                error.WriteLine($"{conflict} (use --force to replace it)");
            }

            error.WriteLine("No launchers were changed.");
            return 2;
        }

        Directory.CreateDirectory(dir);
        foreach (var path in planned)
        {
            File.WriteAllText(path, content);
            if (!windows)
            {
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            output.WriteLine($"wrote {path}");
        }

        var onPath = IsOnPath(dir, pathEnv ?? Environment.GetEnvironmentVariable("PATH"));
        output.WriteLine(onPath
            ? $"{dir} is on PATH: you can run coordboard or cb from any terminal."
            : $"{dir} is not on PATH: add it to PATH to run coordboard or cb from any terminal.");
        return 0;
    }

    /// <summary>Whether <paramref name="directory"/> is one of the folders in the given PATH value.</summary>
    public static bool IsOnPath(string directory, string? pathEnv)
    {
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        var wanted = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var raw in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = raw.Trim().Trim('"');
            if (entry.Length == 0)
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(entry).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, wanted, comparison))
                {
                    return true;
                }
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // a PATH entry that is not a path cannot be this folder
            }
        }

        return false;
    }

    /// <summary>The executable the aliases should run: this client's exe (not the dotnet host or test runner).</summary>
    public static string ResolveClientExe()
    {
        var process = Environment.ProcessPath;
        if (process is not null && Path.GetFileNameWithoutExtension(process).Equals("coordboard-client", StringComparison.OrdinalIgnoreCase))
        {
            return process;
        }

        var local = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "coordboard-client.exe" : "coordboard-client");
        if (File.Exists(local))
        {
            return local;
        }

        return process ?? Environment.GetCommandLineArgs()[0];
    }

    /// <summary>
    /// Where the launchers go by default: next to the client's executable, except inside a macOS app bundle
    /// (<c>X.app/Contents/MacOS</c>), where a new file would break the bundle's code signature: there, the folder that
    /// holds the <c>.app</c> (where the release zip already puts its launchers).
    /// </summary>
    public static string DefaultDirectory(string exe)
    {
        ArgumentNullException.ThrowIfNull(exe);
        var dir = Path.GetDirectoryName(exe) ?? Directory.GetCurrentDirectory();
        return AppBundle(exe)?.Parent?.FullName ?? dir;
    }

    /// <summary>The macOS app bundle the executable is in (<c>X.app/Contents/MacOS/exe</c>), else null.</summary>
    private static DirectoryInfo? AppBundle(string exe) =>
        Path.GetDirectoryName(exe) is { Length: > 0 } dir && new DirectoryInfo(dir) is { Name: "MacOS", Parent: { Name: "Contents", Parent: { } bundle } }
        && bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            ? bundle
            : null;

    /// <summary><c>coordboard-client aliases [--dir DIR] [--force]</c>.</summary>
    public static int ExecuteAsync(string[] args, TextWriter output, TextWriter error)
    {
        string? dir = null;
        var force = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dir":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        error.WriteLine("--dir needs a folder.");
                        return 2;
                    }

                    dir = args[++i];
                    break;
                case "--force":
                    force = true;
                    break;
                default:
                    error.WriteLine($"aliases: unknown option '{args[i]}'. Usage: coordboard-client aliases [--dir DIR] [--force]");
                    return 2;
            }
        }

        var exe = ResolveClientExe();
        var target = dir ?? DefaultDirectory(exe);
        try
        {
            return Install(target, exe, force, output, error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // CB-2687: the folder can't be made or written.
            error.WriteLine($"The launchers can't be written: {e.Message.TrimEnd('.')}. Give this user write access to {Path.GetFullPath(target)}, or pass --dir with another folder.");
            return 2;
        }
    }
}
