using System.Diagnostics;

namespace Coordboard.Client.Agents;

/// <summary>Checks that the process that attached a hand-started run is still the one running.</summary>
public static class OwnerProcess
{
    /// <summary>
    /// True while <paramref name="pid"/> runs and started before the run was attached (a reused pid of a
    /// newer process does not count). When the start time can't be read, a running pid counts as alive.
    /// </summary>
    public static bool IsAlive(int pid, DateTimeOffset attachedAt)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited)
            {
                return false;
            }

            try
            {
                return p.StartTime.ToUniversalTime() <= attachedAt.UtcDateTime.AddSeconds(5);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return true;
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}
