using System.ComponentModel;
using System.Diagnostics;

namespace Coordboard.Client.Local;

/// <summary>Opens a page in the browser of the person at this computer.</summary>
public interface IBrowserLauncher
{
    /// <summary>False when no browser can open here: the person then gets the short code (CB-3675).</summary>
    bool Open(Uri url);
}

public sealed class SystemBrowserLauncher : IBrowserLauncher
{
    /// <summary>How long the opener may take to say that it found no browser. One that still runs then has opened it.</summary>
    private static readonly TimeSpan OpenerAnswer = TimeSpan.FromSeconds(3);

    public bool Open(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (url.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Only http(s) URLs are opened.", nameof(url));
        }

        if (!HasScreen(Environment.GetEnvironmentVariable, OperatingSystem.IsLinux()))
        {
            return false;
        }

        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }
            : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false, ArgumentList = { url.AbsoluteUri } };
        try
        {
            using var opener = Process.Start(psi);
            // Windows hands the page to a browser that runs already and gives no process.
            return opener is null || OperatingSystem.IsWindows() || !opener.WaitForExit(OpenerAnswer) || opener.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false; // no opener on this machine (a container, a cloud machine)
        }
    }

    /// <summary>
    /// Whether the person can see a browser of this computer: not when it is switched off, over SSH (it would open in front of
    /// nobody), or on a Linux without a screen.
    /// </summary>
    internal static bool HasScreen(Func<string, string?> env, bool linux)
    {
        ArgumentNullException.ThrowIfNull(env);
        bool Set(string name) => !string.IsNullOrEmpty(env(name));
        if (env("COORDBOARD_NO_BROWSER") is "1" or "true" || Set("SSH_CONNECTION") || Set("SSH_TTY"))
        {
            return false;
        }

        return !linux || Set("DISPLAY") || Set("WAYLAND_DISPLAY") || Set("WSL_DISTRO_NAME");
    }
}
