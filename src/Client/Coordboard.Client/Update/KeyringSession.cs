using System.Globalization;

namespace Coordboard.Client.Update;

/// <summary>
/// CB-4183: on a Linux computer without a desktop the client runs in a D-Bus session of its own, which holds its keyring.
/// <c>dbus-run-session</c> ends that session as soon as the program it runs ends. When that program is this client, the build
/// that comes after it can't read the device key, and neither can the one put back. Seen before anything is stopped.
/// </summary>
internal static class KeyringSession
{
    /// <summary>Linux keeps the first 15 characters of a program's name.</summary>
    private const string SessionProgram = "dbus-run-sessio";
    private const string ClientProgram = "coordboard-clie";

    public const string EndsWithClient =
        "this client's keyring session (dbus-run-session) ends together with the client, so a new start could not read the sign-in. "
        + "If coordboard-cloud.sh set up this computer, run \"~/.local/bin/coordboard-cloud.sh update\" there. "
        + "Otherwise stop the client, start it with the command the guide has now (\"On a headless Linux machine\"), and try again";

    /// <summary>Why this client can't be followed by another one in its keyring session; null when it can.</summary>
    public static string? Problem() =>
        OperatingSystem.IsLinux() && EndsWith(Environment.ProcessId, Read) ? EndsWithClient : null;

    /// <summary>Whether the session ends with <paramref name="pid"/>. An older build that only started this one, and waits for it, is the client too.</summary>
    internal static bool EndsWith(int pid, Func<int, (string Name, int Parent)?> read)
    {
        var above = read(pid)?.Parent ?? 0;
        for (var steps = 0; above > 0 && steps < 16; steps++)
        {
            if (read(above) is not { } process) return false;
            if (process.Name == SessionProgram) return true;
            if (process.Name != ClientProgram) return false;
            above = process.Parent;
        }

        return false;
    }

    /// <summary>The name and the parent in a <c>/proc/N/status</c>.</summary>
    internal static (string Name, int Parent)? Parse(IEnumerable<string> status)
    {
        string? name = null;
        foreach (var line in status)
        {
            if (line.StartsWith("Name:", StringComparison.Ordinal)) name = line["Name:".Length..].Trim();
            else if (line.StartsWith("PPid:", StringComparison.Ordinal))
                return name is not null && int.TryParse(line.AsSpan("PPid:".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parent) ? (name, parent) : null;
        }

        return null;
    }

    private static (string Name, int Parent)? Read(int pid)
    {
        try
        {
            return Parse(File.ReadLines($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/status"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // it ended, or this user may not look
        }
    }
}
