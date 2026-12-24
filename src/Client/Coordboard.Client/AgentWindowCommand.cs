using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Coordboard.Client;

/// <summary>
/// CB-2635 (hidden): <c>coordboard-client agent-window &lt;handle&gt; -- &lt;program&gt; [args]</c>, what Open window and Restart
/// start on Windows: it names the console it got after the agent, runs the app in that same console and ends with the app's
/// exit code. So the process the board names lives as long as the window. It reads no settings and talks to nobody.
/// </summary>
public static class AgentWindowCommand
{
    public const string HelperCommand = "agent-window";

    /// <summary>The exit code when the app itself could not be started.</summary>
    public const int CouldNotStart = 127;

    /// <summary>Claude Code's own switch: with 1 it doesn't replace the terminal's title with the conversation's.</summary>
    internal const string KeepTitleVariable = "CLAUDE_CODE_DISABLE_TERMINAL_TITLE";

    /// <summary>
    /// The programs this command can run: an exe, or a batch file such as npm's <c>claude.cmd</c>. Windows opens other
    /// files (a script by its association) only through the shell.
    /// </summary>
    internal static bool CanRun(string file) => IsBatch(file) || Path.GetExtension(file).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsBatch(string file) => Path.GetExtension(file).ToUpperInvariant() is ".CMD" or ".BAT";

    public static int Execute(string[] args)
    {
        if (args is not [{ Length: > 0 } handle, "--", { Length: > 0 } file, .. var rest] || handle == "--")
        {
            Console.Error.WriteLine($"usage: coordboard-client {HelperCommand} <handle> -- <program> [args]");
            return 2;
        }

        KiloSessionCommand.SetWindowTitle(handle);
        Console.CancelKeyPress += (_, e) => e.Cancel = true; // Ctrl-C is the app's: it reaches both, this one only waits
        try
        {
            using var app = Process.Start(StartInfo(file, rest, Environment.GetEnvironmentVariable))
                ?? throw new InvalidOperationException("no process was started");
            using var ended = new CancellationTokenSource();
            _ = KeepTitleAsync(handle, ended.Token);
            app.WaitForExit();
            ended.Cancel();
            return app.ExitCode;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine($"could not start the app ({file}): {e.Message}");
            if (!Console.IsInputRedirected)
            {
                Console.Error.WriteLine("Press Enter to close this window.");
                Console.ReadLine(); // else the window is gone before anybody can read why
            }

            return CouldNotStart;
        }
    }

    /// <summary>npm's <c>claude.cmd</c> writes cmd.exe's path into the title when it starts: name the window again for a moment.</summary>
    private static async Task KeepTitleAsync(string handle, CancellationToken ct)
    {
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ct.IsCancellationRequested) return;
            KiloSessionCommand.SetWindowTitle(handle);
        }
    }

    /// <summary>The app in this console, with its arguments unchanged. Internal for tests.</summary>
    internal static ProcessStartInfo StartInfo(string file, IReadOnlyList<string> args, Func<string, string?> env)
    {
        ProcessStartInfo psi;
        if (IsBatch(file))
        {
            // Only cmd can run a batch file, and it reads the line itself before the app does: quote for both.
            var line = string.Join(' ', args.Prepend(file).Select(a => { BatchArgument(a); return Doctor.AppProcesses.JoinArgs([a]); }));
            psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /e:ON /v:OFF /s /c \"{line}\"");
        }
        else
        {
            psi = new ProcessStartInfo(file);
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }
        }

        psi.UseShellExecute = false;
        psi.InheritedHandles = [];
        if (env(KeepTitleVariable) is null)
        {
            psi.Environment[KeepTitleVariable] = "1";
        }

        return psi;
    }

    /// <summary>
    /// One argument for <c>cmd /c</c> and for the program the batch file hands it to: always in quotes (so &amp; | &lt; &gt; ^ ( )
    /// are text), a quote doubled, backslashes before a quote doubled, and after each % an empty substring of %cd%, so cmd
    /// finds no variable name. A line break ends the command for cmd and can't be passed.
    /// </summary>
    private static string BatchArgument(string argument)
    {
        if (argument.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new ArgumentException("a batch file can't take an argument with a line break");
        }

        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '"') sb.Append('\\', slashes).Append('"');
            else if (c == '%') sb.Append("%%cd:~,");
            slashes = c == '\\' ? slashes + 1 : 0;
            sb.Append(c);
        }

        return sb.Append('\\', slashes).Append('"').ToString();
    }
}
