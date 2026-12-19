namespace Coordboard.Client;

/// <summary>
/// Path-text helpers that treat both '/' and '\' as separators, so paths read from logs, agent output or fixtures of
/// either style are parsed the same on Linux, macOS and Windows. They are for reading external path text, not for
/// building paths for the local filesystem (use System.IO.Path for that).
/// </summary>
public static class CrossPath
{
    /// <summary>The last segment of a path with either separator.</summary>
    public static string FileName(string path)
    {
        var i = path.LastIndexOfAny(['/', '\\']);
        return i >= 0 ? path[(i + 1)..] : path;
    }

    /// <summary>The last segment of a path without its extension (e.g. a Windows path to <c>kilo.exe</c> gives <c>kilo</c>).</summary>
    public static string FileNameWithoutExtension(string path)
    {
        var name = FileName(path);
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    /// <summary>The folder part of a path with either separator, or null when it has no separator.</summary>
    public static string? DirectoryName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var i = trimmed.LastIndexOfAny(['/', '\\']);
        if (i < 0)
        {
            return null;
        }

        if (i == 0)
        {
            return trimmed[..1];
        }

        var parent = trimmed[..i];
        return parent.EndsWith(':') ? parent + path[i] : parent;
    }

    /// <summary>True for a Windows drive-rooted path (<c>C:\...</c>) or UNC path (<c>\\server\...</c>).</summary>
    public static bool IsWindowsAbsolute(string path) =>
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\')
        || path.StartsWith(@"\\", StringComparison.Ordinal);
}
