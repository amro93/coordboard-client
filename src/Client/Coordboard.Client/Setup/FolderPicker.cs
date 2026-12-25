using Coordboard.Client.Agents;

namespace Coordboard.Client.Setup;

/// <summary>The answer of the folder window: a folder, nothing (the person closed it), or why there is no window here.</summary>
public sealed record FolderPick(string? Folder, string? Unavailable = null);

/// <summary>Opens this computer's own window to choose a folder.</summary>
public interface IFolderPicker
{
    Task<FolderPick> PickAsync(string? start, CancellationToken ct);
}

/// <summary>
/// CB-1450: the system's folder window, opened by the client because a web page cannot learn a folder's full path: Windows'
/// own dialog, macOS' <c>choose folder</c>, and zenity or kdialog on Linux. One window at a time; it closes with the request.
/// Where there is no desktop (a server, a service) the answer says to type the folder instead.
/// </summary>
public sealed class SystemFolderPicker(IProcessRunner processes, IAppLocator locator) : IFolderPicker
{
    private const string Title = "Choose the folder your agent works in";
    private const string TypeIt = "Type the folder's full path instead.";

    private readonly SemaphoreSlim _one = new(1, 1);

    public async Task<FolderPick> PickAsync(string? start, CancellationToken ct)
    {
        if (!await _one.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return new FolderPick(null, "The folder window is already open. Look for it behind your other windows.");
        }

        try
        {
            start = Nearest(start);
            if (OperatingSystem.IsWindows())
            {
                return Environment.UserInteractive
                    ? new FolderPick(await WindowsFolderDialog.ShowAsync(Title, start, ct).ConfigureAwait(false))
                    : new FolderPick(null, "The client runs in the background without a desktop. " + TypeIt);
            }

            var command = Command(OperatingSystem.IsMacOS(), start, locator.Find,
                HasDesktop(Environment.GetEnvironmentVariable("DISPLAY"), Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")));
            return command is null
                ? new FolderPick(null, "There is no folder window on this computer. " + TypeIt)
                : await RunAsync(command, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or FileNotFoundException)
        {
            return new FolderPick(null, $"The folder window could not be opened ({e.Message}). {TypeIt}");
        }
        finally
        {
            _one.Release();
        }
    }

    private static bool HasDesktop(string? x11, string? wayland) => !string.IsNullOrEmpty(x11) || !string.IsNullOrEmpty(wayland);

    /// <summary>The folder itself, or the nearest one above it that is there: the suggested folder is not made yet.</summary>
    internal static string? Nearest(string? folder)
    {
        for (var f = folder?.Trim(); !string.IsNullOrEmpty(f) && Path.IsPathFullyQualified(f); f = Path.GetDirectoryName(f))
        {
            if (Directory.Exists(f)) return f;
        }

        return null;
    }

    /// <summary>The program and its arguments on macOS and Linux; the start folder is an argument, never part of a script.</summary>
    internal static ProcessSpec? Command(bool mac, string? start, Func<string, string?> find, bool desktop)
    {
        var env = new Dictionary<string, string>();
        if (mac)
        {
            string[] script = start is null
                ? ["-e", "activate", "-e", $"POSIX path of (choose folder with prompt \"{Title}\")"]
                : ["-e", "on run argv", "-e", "activate", "-e", $"POSIX path of (choose folder with prompt \"{Title}\" default location (POSIX file (item 1 of argv)))", "-e", "end run", start];
            return new ProcessSpec("osascript", script, "", env, null);
        }

        if (!desktop) return null;
        if (find("zenity") is not null)
        {
            string[] args = ["--file-selection", "--directory", "--title=" + Title];
            return new ProcessSpec("zenity", start is null ? args : [.. args, "--filename=" + start.TrimEnd('/') + "/"], "", env, null);
        }

        return find("kdialog") is not null ? new ProcessSpec("kdialog", ["--title", Title, "--getexistingdirectory", start ?? "/"], "", env, null) : null;
    }

    private async Task<FolderPick> RunAsync(ProcessSpec command, CancellationToken ct)
    {
        using var p = processes.Start(command);
        using var stop = ct.Register(p.Kill);
        string? folder = null;
        await foreach (var line in p.Output.ReadAllAsync(ct).ConfigureAwait(false))
        {
            // The toolkits print warnings too: the folder is the line that is a full path to one.
            if (Path.IsPathFullyQualified(line.Trim()) && Directory.Exists(line.Trim())) folder = line.Trim();
        }

        var code = await p.Exit.WaitAsync(ct).ConfigureAwait(false);
        return new FolderPick(code == 0 ? folder : null); // closed without a choice
    }
}
