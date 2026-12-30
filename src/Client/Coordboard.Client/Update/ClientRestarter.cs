using System.Globalization;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Update;

/// <summary>
/// CB-725: restarts this client on the same build with the same arguments (the board's "Restart client" command). A hidden
/// <c>restart-after</c> helper (this exe) waits for the client to stop, then starts it again in its own window; the client
/// stops the way Ctrl-C stops it, so its agents come back on their conversations.
/// </summary>
/// <param name="launcher">Starts the helper and stops this client.</param>
/// <param name="context">This client's process, folder and arguments.</param>
/// <param name="config">client.json, to tell whether a <c>--port</c> of the first start is still the saved port.</param>
public sealed class ClientRestarter(IUpdateLauncher launcher, ClientUpdateContext context, Config.ConfigStore? config = null)
{
    public const string HelperCommand = "restart-after";

    /// <summary>How long the helper waits for the client to stop before it gives up (the client drains its agents first).</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromMinutes(10);

    /// <summary>CB-4183: why a restart would leave this computer without a working client; null when it can be done.</summary>
    public string? Problem => context.CannotBeFollowed;

    /// <summary>Starts the helper and asks this client to stop; returns at once (the stop follows after a short delay).</summary>
    /// <param name="exePath">The client's exe; null: this process's.</param>
    /// <param name="withoutPortOption">CB-3462: leave a <c>--port N</c> of the first start out, so the client starts on the
    /// port client.json has now (the option would save its old number again).</param>
    public void Restart(string? exePath = null, bool withoutPortOption = false)
    {
        if (Problem is { } problem) throw new InvalidOperationException(problem);
        var exe = exePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("the client's own exe is not known");
        // CB-3462: a --port that no longer is the saved port was overruled later (settings page, setup, an edit): any
        // restart, the board's too, starts on the saved one instead of putting the old number back.
        var overruled = config is not null && PortOption.TryRead([.. context.Args], out var first, out _) && first is { } option && option != config.Current.Port;
        var args = withoutPortOption || overruled ? WithoutPortOption(context.Args) : context.Args;
        launcher.StartHelper(exe, HelperArgs(context.Pid, context.WorkDir, args), context.WorkDir);
        launcher.StopClient();
    }

    /// <summary>The arguments without <c>--port N</c>.</summary>
    public static IReadOnlyList<string> WithoutPortOption(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var kept = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--port")
            {
                i++; // its value
                continue;
            }

            kept.Add(args[i]);
        }

        return kept;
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
