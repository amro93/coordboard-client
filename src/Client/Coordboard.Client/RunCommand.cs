using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// <c>coordboard-client run &lt;handle&gt; -- &lt;command&gt;</c>: asks the running client for a local token
/// (authenticated with the per-boot CLI secret from the OS credential store) and starts the command
/// with <c>COORDBOARD_AGENT_TOKEN</c> / <c>COORDBOARD_MCP_URL</c> in its environment — never a file.
/// </summary>
public static class RunCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config)
    {
        var sep = Array.IndexOf(args, "--");
        var handle = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (handle is null || sep < 0 || sep == args.Length - 1 || Array.IndexOf(args, handle) > sep)
        {
            Console.Error.WriteLine("usage: coordboard-client run <handle> [--takeover [--force]] -- <command> [args]");
            return 2;
        }

        // CB-342: "PROJECT/handle" runs an agent of another project this client serves.
        var address = AgentAddress.Parse(handle);
        var port = config.LocalPort;
        var store = CredentialVault.ForCurrentOs();
        var cliSecret = await store.GetStringAsync(CredentialKeys.CliSecret(port));
        if (cliSecret is null)
        {
            Console.Error.WriteLine(await LocalClientMessage.NoKeyAsync(port).ConfigureAwait(false));
            return LocalClientMessage.ExitCode;
        }

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, cliSecret);
        var takeover = Array.IndexOf(args, "--takeover") is >= 0 and var t && t < sep;
        var force = Array.IndexOf(args, "--force") is >= 0 and var f && f < sep;
        var fileName = args[sep + 1];
        var childArgs = args[(sep + 2)..];
        var command = ReportRedactor.CommandLine(fileName, childArgs);
        var workDir = Environment.CurrentDirectory;
        // CB-86: a client that is not listening must not crash the wrapper with an HttpRequestException: say it clearly.
        HttpResponseMessage attach;
        try
        {
            attach = await http.PostAsJsonAsync(address.Prefix + "/api/local/attach", new AttachRequest(address.Handle, Environment.ProcessId, takeover, AttachVia.Run, command, force, FileName: fileName, Args: childArgs, WorkDir: workDir));
        }
        catch (HttpRequestException e)
        {
            Console.Error.WriteLine($"coordboard-client is not reachable on port {port}: {e.Message}. Start it and run this again.");
            return 3;
        }

        if (!attach.IsSuccessStatusCode)
        {
            var refusal = await attach.Content.ReadAsStringAsync();
            // CB-528: a takeover of a headless run asks before it stops that run (non-interactive: --force).
            if (takeover && !force && refusal.Contains("run headless by this client", StringComparison.Ordinal) && !Console.IsInputRedirected)
            {
                Console.Error.WriteLine($"attach refused: {refusal}");
                Console.Error.Write("Stop that headless run and take the agent over here? [y/N] ");
                if (Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes")
                {
                    attach.Dispose();
                    try
                    {
                        attach = await http.PostAsJsonAsync(address.Prefix + "/api/local/attach", new AttachRequest(address.Handle, Environment.ProcessId, true, AttachVia.Run, command, Force: true, FileName: fileName, Args: childArgs, WorkDir: workDir));
                    }
                    catch (HttpRequestException e)
                    {
                        Console.Error.WriteLine($"coordboard-client is not reachable on port {port}: {e.Message}. Start it and run this again.");
                        return 3;
                    }

                    refusal = await attach.Content.ReadAsStringAsync();
                }
                else
                {
                    attach.Dispose();
                    return 4;
                }
            }

            if (!attach.IsSuccessStatusCode)
            {
                // CB-665: print the reason read before the dispose; never touch Content after it.
                Console.Error.WriteLine($"attach refused: {refusal}");
                attach.Dispose();
                return 4;
            }
        }

        using var attached = attach;
        var info = await attached.Content.ReadFromJsonAsync<JsonElement>();
        if (info.TryGetProperty("notice", out var notice) && notice.ValueKind == JsonValueKind.String)
        {
            Console.Error.WriteLine(notice.GetString());
        }

        var runId = info.GetProperty("runId").GetGuid();
        var psi = new ProcessStartInfo(CommandResolver.Resolve(args[sep + 1])) { UseShellExecute = false, InheritedHandles = [] };
        foreach (var a in args[(sep + 2)..])
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["COORDBOARD_AGENT_TOKEN"] = info.GetProperty("token").GetString();
        psi.Environment["COORDBOARD_MCP_URL"] = info.GetProperty("mcpUrl").GetString();
        psi.Environment["COORDBOARD_PROJECT"] = address.Project ?? config.Current.Project;
        psi.Environment["COORDBOARD_AGENT"] = address.Handle;
        psi.Environment["COORDBOARD_SESSION_ID"] = info.GetProperty("sessionId").GetString();

        var exit = 1;
        var stoppedByUser = false;
        var endPosted = 0;
        ConsoleCancelEventHandler? cancelHandler = null;
        Process? child = null;
        // CB-4208: a stop signal is held back until the end is posted, so a client that hangs must not keep the wrapper alive.
        // Not disposed: a handler may still run when they are taken off at the end.
#pragma warning disable CA2000
        var stopLimit = new CancellationTokenSource();
#pragma warning restore CA2000

        async Task PostEndAsync(int code, bool userStopped)
        {
            if (Interlocked.Exchange(ref endPosted, 1) != 0) return;
            try
            {
                using var _ = await http.PostAsJsonAsync($"{address.Prefix}/api/local/attach/{runId}/end", new DetachRequest(code, StoppedByUser: userStopped || code == 0), stopLimit.Token);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                Console.Error.WriteLine($"coordboard-client was not reachable to end the run (exit {code}): {e.Message}");
            }
        }

        void PostEndSync(int code, bool userStopped)
        {
            if (Interlocked.Exchange(ref endPosted, 1) != 0) return;
            try
            {
                // The Windows close handler runs synchronously inside the OS window: use the synchronous HttpClient API,
                // never block an async call with .Result/.GetAwaiter().GetResult().
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{address.Prefix}/api/local/attach/{runId}/end")
                {
                    Content = JsonContent.Create(new DetachRequest(code, StoppedByUser: userStopped || code == 0)),
                };
                using var _ = http.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
            {
                Console.Error.WriteLine($"coordboard-client was not reachable to end the run (exit {code}): {e.Message}");
            }
        }

        // CB-4208: from before the child starts until the end is posted: a signal in between ended the wrapper without a word.
        using var signals = RegisterSignalHandlers(
            OperatingSystem.IsWindows(),
            byUser =>
            {
                if (byUser) stoppedByUser = true;
                stopLimit.CancelAfter(TimeSpan.FromSeconds(10));
            },
            () => Volatile.Read(ref child) is { } started && KillTree(started),
            userStopped => PostEndSync(Volatile.Read(ref child) is { } started ? ReadExitCode(started, exit) : exit, userStopped));
        try
        {
            using var process = Process.Start(psi)!;
            Volatile.Write(ref child, process);
            // CB-366: the child must never outlive this wrapper (an orphaned bridge kept its port with a revoked token).
            // Windows: a kill-on-close job, so the child ends even when this wrapper is killed. Elsewhere: Ctrl-C, SIGTERM
            // and SIGHUP end the child's tree, and the client's lost-run sweep ends it after a kill -9.
            ChildProcessJob.Add(process);
            cancelHandler = (_, e) =>
            {
                stoppedByUser = true;
                e.Cancel = true;
                KillTree(process);
            };
            Console.CancelKeyPress += cancelHandler;
            var status = await process.WaitForExitStatusAsync(CancellationToken.None);
            exit = status.ExitCode;
        }
        finally
        {
            if (cancelHandler is not null)
            {
                Console.CancelKeyPress -= cancelHandler;
            }

            // CB-86: the child's exit code is the wrapper's answer. A client that is gone (stopped, crashed) must not
            // replace it with its own exception: say the end could not be reported and still exit with the child's code.
            await PostEndAsync(exit, stoppedByUser);
        }

        return exit;
    }

    /// <summary>
    /// Ends the child's process tree on stop signals. On Windows, <see cref="PosixSignal.SIGHUP"/> (CTRL_CLOSE_EVENT)
    /// means the user closed the terminal window, so we mark user-stopped, kill the child, and post /end synchronously
    /// within the ~5 s OS window; SIGTERM (logoff/shutdown) is left as a restart case. Elsewhere the signal's own action, the
    /// end of this wrapper, is held back (CB-4208): it came before the end of the run was posted. SIGTERM is no user's stop there
    /// either: a shutdown sends it, and the run comes back with the computer.
    /// </summary>
    internal static IDisposable? RegisterSignalHandlers(bool isWindows, Action<bool> onStop, Func<bool> killChild, Action<bool> postEndSync)
    {
        var signals = isWindows
            ? new[] { PosixSignal.SIGHUP }
            : [PosixSignal.SIGTERM, PosixSignal.SIGHUP, PosixSignal.SIGINT];
        var regs = signals.Select(sig => PosixSignalRegistration.Create(sig, context =>
        {
            if (HandleSignal(sig, isWindows, onStop, killChild, postEndSync)) context.Cancel = true;
        })).ToList();
        return new Disposables(regs);
    }

    /// <summary>
    /// True: the wrapper goes on, because the child is gone (what <paramref name="killChild"/> answers) and it now posts the
    /// end and exits by itself. <paramref name="onStop"/> and <paramref name="postEndSync"/> hear whether a person stopped it.
    /// </summary>
    internal static bool HandleSignal(PosixSignal signal, bool isWindows, Action<bool> onStop, Func<bool> killChild, Action<bool> postEndSync)
    {
        if (isWindows)
        {
            if (signal != PosixSignal.SIGHUP) return false;
            onStop(true);
            killChild();
            postEndSync(true);
            return false;
        }

        var byUser = signal != PosixSignal.SIGTERM;
        onStop(byUser);
        if (killChild()) return true;
        postEndSync(byUser); // the child does not go: nobody would wait for it to the end
        return false;
    }

    private static int ReadExitCode(Process child, int fallback)
    {
        try
        {
            return child.TryWaitForExitStatus(TimeSpan.FromSeconds(1), out var status) ? status.ExitCode : fallback;
        }
        catch (InvalidOperationException)
        {
            return fallback;
        }
    }

    /// <summary>Ends the child and what it started; whether the child is gone (at most 5 s later).</summary>
    internal static bool KillTree(Process child)
    {
        try
        {
            child.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
        {
            // It is gone already, or something under it ended at this moment (CB-4208: that one comes as an AggregateException).
        }

        try
        {
            return child.TryWaitForExitStatus(TimeSpan.FromSeconds(5), out _);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private sealed class Disposables(IEnumerable<IDisposable> items) : IDisposable
    {
        public void Dispose()
        {
            foreach (var d in items) d.Dispose();
        }
    }
}
