using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1971: what tells a process from every other one that has or had its number, also after a restart of the computer: its start
/// in the system's own count (Linux: with the id of this boot, for the count begins again) and the program it runs.
/// </summary>
internal sealed record ProcessIdentity(int Pid, string Started, string Program)
{
    /// <summary>The number and the start as one text.</summary>
    public string Key => $"{Pid.ToString(CultureInfo.InvariantCulture)}@{Started}";

    /// <summary>What Linux puts behind the name of a program whose file was removed or replaced while it runs.</summary>
    private const string Deleted = " (deleted)";

    private static readonly Lazy<string> Boot = new(() =>
    {
        try
        {
            return File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    });

    /// <summary>Null when it doesn't run or this user may not look at it. An unknown program is empty and matches nothing.</summary>
    public static ProcessIdentity? Of(int pid)
    {
        if (AgentTree.Started(pid) is not { } started) return null;
        var count = started.ToString(CultureInfo.InvariantCulture);
        if (Directory.Exists("/proc"))
        {
            return Boot.Value.Length == 0 ? null : new ProcessIdentity(pid, $"{Boot.Value}/{count}", ProgramOf(pid));
        }

        return new ProcessIdentity(pid, count, ProgramOf(pid));
    }

    /// <summary>
    /// CB-4053: whether it is the process that was written down: the same number, start and program. A program whose file was replaced
    /// meanwhile, as an update of the agent app does, is still the same one. An unknown program is never the same.
    /// </summary>
    public bool Is(int pid, string started, string program)
    {
        var known = Named(program);
        return Pid == pid && Started == started && known.Length > 0 && Named(Program) == known;
    }

    private static string Named(string program) =>
        Directory.Exists("/proc") && program.EndsWith(Deleted, StringComparison.Ordinal) ? program[..^Deleted.Length] : program;

    /// <summary>CB-4053, Linux: the count in a <see cref="Started"/> of this boot; null for one of an earlier boot, of which nothing runs any more.</summary>
    internal static long? CountOfThisBoot(string started) =>
        Boot.Value.Length > 0 && started.StartsWith($"{Boot.Value}/", StringComparison.Ordinal)
        && long.TryParse(started.AsSpan(Boot.Value.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;

    private static string ProgramOf(int pid)
    {
        try
        {
            if (Directory.Exists("/proc")) return new FileInfo($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/exe").LinkTarget ?? "";
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName ?? "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception)
        {
            return "";
        }
    }
}
