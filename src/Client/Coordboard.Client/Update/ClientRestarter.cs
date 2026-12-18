using System.Globalization;

namespace Coordboard.Client.Update;

/// <summary>
/// CB-725: restarts this client on the same build with the same arguments (the board's "Restart client" command). A hidden
/// <c>restart-after</c> helper (this exe) waits for the client to stop, then starts it again in its own window; the client
/// stops the way Ctrl-C stops it, so its agents come back on their conversations.
/// </summary>
public sealed class ClientRestarter(IUpdateLauncher launcher, ClientUpdateContext context)
{
    public const string HelperCommand = "restart-after";

    /// <summary>How long the helper waits for the client to stop before it gives up (the client drains its agents first).</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Starts the helper and asks this client to stop; returns at once (the stop follows after a short delay).</summary>
    public void Restart(string? exePath = null)
    {
        var exe = exePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("the client's own exe is not known");
        launcher.StartHelper(exe, HelperArgs(context.Pid, context.WorkDir, context.Args), context.WorkDir);
        launcher.StopClient();
    }

    public static IReadOnlyList<string> HelperArgs(int pid, string workDir, IReadOnlyList<string> clientArgs)
    {
        ArgumentNullException.ThrowIfNull(clientArgs);
        return [HelperCommand, "--pid", pid.ToString(CultureInfo.InvariantCulture), "--cwd", workDir, "--", .. clientArgs];
    }

    /// <summary>The helper's arguments, or null when they are not <c>--pid N --cwd DIR -- [client args]</c>.</summary>
    public static (int Pid, string WorkDir, string[] ClientArgs)? ParseHelperArgs(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        int? pid = null;
        string? cwd = null;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--pid" when i + 1 < args.Count && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p):
                    pid = p;
                    i++;
                    break;
                case "--cwd" when i + 1 < args.Count:
                    cwd = args[++i];
                    break;
                case "--":
                    return pid is { } id && cwd is { } d ? (id, d, args.Skip(i + 1).ToArray()) : null;
                default:
                    return null;
            }
        }

        return pid is { } pid2 && cwd is { } d2 ? (pid2, d2, []) : null;
    }

    /// <summary>The hidden helper: wait for the old client, then start it again with the same arguments.</summary>
    public static async Task<int> RunHelperAsync(string[] args, IUpdateProcesses? processes = null, string? exePath = null)
    {
        if (ParseHelperArgs(args) is not { } a)
        {
            await Console.Error.WriteLineAsync("usage: coordboard-client restart-after --pid N --cwd DIR -- [client args]").ConfigureAwait(false);
            return 2;
        }

        var p = processes ?? new SystemUpdateProcesses();
        if (!await p.WaitForExitAsync(a.Pid, StopTimeout, CancellationToken.None).ConfigureAwait(false))
        {
            return 1; // the client did not stop: it keeps running, nothing is started twice
        }

        var exe = exePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("the client's own exe is not known");
        p.StartVisible(exe, a.ClientArgs, a.WorkDir);
        return 0;
    }
}
