namespace Coordboard.Client.Doctor;

/// <summary>
/// CB-1624: file and folder names of a path read from a process command line, a process image or a saved setting, split on
/// both <c>\</c> and <c>/</c> whatever this machine's separator is. <see cref="Path"/> splits on '/' only on Linux and macOS,
/// so a Windows-shaped path (a recorded snapshot, a client.json written on Windows) lost its folders there. Native paths of
/// this machine parse exactly as with <see cref="Path"/>.
/// </summary>
public static class PortablePath
{
    private static readonly char[] Separators = ['\\', '/'];

    /// <summary>The last name of the path (no trailing separator); the whole string when it has no separator.</summary>
    public static string FileName(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        var i = path.LastIndexOfAny(Separators);
        return i < 0 ? path : path[(i + 1)..];
    }

    /// <summary>The last name without its extension ("kilo.exe" -> "kilo").</summary>
    public static string FileNameWithoutExtension(string? path)
    {
        var name = FileName(path);
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? name : name[..dot];
    }

    /// <summary>
    /// The folder the path sits in, without a trailing separator except for a root ("C:\", "/"); null for a root or a bare
    /// name, as <see cref="Path.GetDirectoryName(string)"/>.
    /// </summary>
    public static string? DirectoryName(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var i = path.LastIndexOfAny(Separators);
        if (i < 0)
        {
            return null;
        }

        var dir = path[..i];
        if (dir.Length == 0)
        {
            return i == path.Length - 1 ? null : path[..1]; // "/x" -> "/"
        }

        if (dir.Length == 2 && dir[1] == ':')
        {
            return i == path.Length - 1 ? null : path[..3]; // "C:\x" -> "C:\"
        }

        return dir;
    }

    /// <summary>
    /// A Windows-rooted path ("C:\x", "C:/x", "\\server\share") read on a machine whose <see cref="Path"/> does not know
    /// that form (Linux, macOS), where <see cref="Path.GetFullPath(string)"/> would wrongly put it under the current folder.
    /// </summary>
    public static bool IsForeignRooted(string? path) =>
        !OperatingSystem.IsWindows() && !string.IsNullOrEmpty(path)
        && ((path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/') || path.StartsWith(@"\\", StringComparison.Ordinal));

    /// <summary><see cref="Path.GetFullPath(string)"/>, except a path of the other OS's root form is returned as it is.</summary>
    public static string FullPath(string path) => IsForeignRooted(path) ? path : Path.GetFullPath(path);
}
