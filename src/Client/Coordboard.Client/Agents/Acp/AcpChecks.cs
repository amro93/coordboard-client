using System.Collections.Concurrent;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-3609: the apps that run only because <see cref="AcpDiscovery"/> looks whether they speak ACP. Started in the agent's folder,
/// such an app starts the board connection the folder names. That connection must not join the board as the agent: its end a
/// moment later was recorded as a crashed run, and it could take the agent over from a real session.
/// </summary>
internal static class AcpChecks
{
    /// <summary>An attach sent just before the app was ended may be read a moment after.</summary>
    private static readonly TimeSpan Kept = TimeSpan.FromSeconds(10);

    private static readonly ConcurrentDictionary<AgentTree, byte> Trees = new();

    /// <summary>The app of a check, until a moment after <paramref name="exited"/>.</summary>
    public static void Add(AgentTree tree, Task exited)
    {
        Trees[tree] = 0;
        _ = ForgetAsync(tree, exited);
    }

    /// <summary>Whether one of the processes was started by the app of a check, or is that app.</summary>
    public static bool Started(int? pid, int? launcherPid)
    {
        foreach (var tree in Trees.Keys)
        {
            if ((pid is { } p && tree.Knows(p)) || (launcherPid is { } l && tree.Knows(l))) return true;
        }

        return false;
    }

    private static async Task ForgetAsync(AgentTree tree, Task exited)
    {
        await exited.ConfigureAwait(false);
        await Task.Delay(Kept).ConfigureAwait(false);
        Trees.TryRemove(tree, out _);
    }
}
