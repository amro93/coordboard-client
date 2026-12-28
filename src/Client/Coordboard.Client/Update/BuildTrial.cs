using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Coordboard.Client.Update;

/// <summary>
/// CB-2684: runs a new build once (<c>--version</c>, from its own folder) while the running client still runs. The update's
/// helper is the new build too, so a build that can't start at all could not bring the old one back.
/// </summary>
public static class BuildTrial
{
    /// <summary>Generous: a virus scanner may read the whole new build at its first start.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const int TextFileBusy = 26;
    private const int MaxSaid = 300;

    /// <summary>Null when <paramref name="exe"/> starts and answers <paramref name="version"/>; otherwise why not, in plain words.</summary>
    public static async Task<string?> RunAsync(string exe, string version, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(exe);
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exe)) ?? ".",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            InheritedHandles = [],
        };
        psi.ArgumentList.Add("--version");
        psi.Environment[ClientBuilds.NoTrampolineVariable] = "1"; // this build answers, not the active one

        Process process;
        try
        {
            process = await StartAsync(psi, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return CouldNotStart(e, psi.WorkingDirectory);
        }

        using (process)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                var error = process.StandardError.ReadToEndAsync(limit.Token);
                await Task.WhenAll(output, error).ConfigureAwait(false);
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                var said = await output.ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    var why = OneLine(await error.ConfigureAwait(false), psi.WorkingDirectory);
                    if (why.Length == 0) why = OneLine(said, psi.WorkingDirectory);
                    return $"it ended with exit code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}{(why.Length == 0 ? "" : $" ({why})")}";
                }

                if (said.Split('\n').Any(line => ClientUpdater.SameVersion(line, version))) return null;
                var answer = OneLine(said, psi.WorkingDirectory);
                return answer.Length == 0 ? "it did not say its version" : $"it answered with version {answer}, not {version}";
            }
            catch (OperationCanceledException)
            {
                await EndAsync(process).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return $"it did not answer within {timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds";
            }
        }
    }

    /// <summary>Why a build did not start. .NET puts the whole path in front of the system's own words; those are enough.</summary>
    internal static string CouldNotStart(Exception e, string? folder = null) =>
        $"it could not be started ({OneLine(e is Win32Exception w ? new Win32Exception(w.NativeErrorCode).Message : e.Message, folder)})";

    private static async Task<Process> StartAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return Process.Start(psi) ?? throw new InvalidOperationException("no process was started");
            }
            catch (Win32Exception e) when (!OperatingSystem.IsWindows() && e.NativeErrorCode == TextFileBusy && attempt < 10)
            {
                // A process this client started while the build was being unpacked still holds the file, for a moment.
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Ends the build and waits until it is gone: Windows keeps its files locked that long, and its folder is removed next.</summary>
    private static async Task EndAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // it does not go away: removing its folder may fail, and that is logged
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
        {
            // it ended by itself
        }
    }

    /// <summary>One short line, without the build's folder and the home folder: the reason goes to the board, and a home folder names its owner.</summary>
    private static string OneLine(string text, string? folder)
    {
        if (folder is not null) text = text.Replace(folder, "<new build>", StringComparison.OrdinalIgnoreCase);
        var line = string.Join(' ', WithoutHome(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxSaid ? line : line[..MaxSaid] + "...";
    }

    /// <summary>The text with <c>~</c> for the home folder.</summary>
    internal static string WithoutHome(string text)
    {
        var home = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return home.Length > 3 ? text.Replace(home, "~", StringComparison.OrdinalIgnoreCase) : text; // not "/" or "C:\"
    }
}
