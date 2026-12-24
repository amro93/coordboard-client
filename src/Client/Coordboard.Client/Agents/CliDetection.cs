using System.Diagnostics;

namespace Coordboard.Client.Agents;

/// <summary>CB-654: one place a CLI was found; the path and the place it came from (PATH, npm global, a desktop bundle).</summary>
public sealed record CliInstall(string Path, string Source);

/// <summary>
/// CB-654 (sop-v2/05): one table of the places each agent CLI is installed, beyond PATH. Adding a CLI or a place is one
/// entry here. The registry runs --version on every candidate and keeps the ones that run.
/// </summary>
public static class CliDetection
{
    public static async Task<IReadOnlyList<CliInstall>> FindAsync(IAgentCli cli, IProcessRunner runner, CancellationToken ct)
    {
        var found = new List<CliInstall>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var command = cli.Command;
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";

        // Native installers (Claude Code, Antigravity) put their launcher here.
        Add(found, Path.Combine(home, ".local", "bin", command + exe), $"{Path.Combine("~", ".local", "bin")}");
        Add(found, Path.Combine(home, ".local", "bin", command + ".exe"), Path.Combine("~", ".local", "bin"));

        // npm global: ask npm, never assume %APPDATA%\npm (a Node install folder is common on Windows).
        var prefix = await NpmPrefixAsync(runner, ct).ConfigureAwait(false);
        if (prefix is not null)
        {
            var bin = OperatingSystem.IsWindows() ? prefix : Path.Combine(prefix, "bin");
            Add(found, Path.Combine(bin, command + ".cmd"), "npm global");
            Add(found, Path.Combine(bin, command + ".exe"), "npm global");
            Add(found, Path.Combine(bin, command), "npm global");
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            Add(found, Path.Combine("/opt/homebrew/bin", command), "Homebrew");
            Add(found, Path.Combine("/usr/local/bin", command), "Homebrew");
        }

        switch (command)
        {
            case "kilo":
                // Kilo Desktop bundles its own CLI, versioned per app folder and platform folder.
                Add(found, Path.Combine(home, ".kilo", "bin", "kilo.exe"), "~/.kilo/bin");
                Add(found, Path.Combine(home, ".kilo", "bin", "kilo"), "~/.kilo/bin");
                if (local.Length > 0)
                {
                    var desktop = Path.Combine(local, "KiloDesktop");
                    if (Directory.Exists(desktop))
                        foreach (var app in Directory.GetDirectories(desktop, "app-*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                        {
                            var resources = Path.Combine(app, "resources", "kilo");
                            if (!Directory.Exists(resources)) continue;
                            foreach (var platform in Directory.GetDirectories(resources))
                                foreach (var name in new[] { "kilo.exe", "kilo" })
                                    Add(found, Path.Combine(platform, "bin", name), "Kilo Desktop");
                        }
                }
                break;
            case "agy":
                if (local.Length > 0) Add(found, Path.Combine(local, "Microsoft", "WinGet", "Links", "agy.exe"), "winget links");
                break;
            case "opencode":
                // The curl installer's default (~/.opencode/bin); npm global is checked above.
                Add(found, Path.Combine(home, ".opencode", "bin", "opencode" + exe), "~/.opencode/bin");
                Add(found, Path.Combine(home, ".opencode", "bin", "opencode.exe"), "~/.opencode/bin");
                break;
            case "goose":
                // Windows Git Bash / MSYS2 install default (download_cli.sh): %USERPROFILE%\goose\goose.exe.
                Add(found, Path.Combine(home, "goose", "goose.exe"), "Git Bash goose");
                Add(found, Path.Combine(home, "goose", "goose"), "Git Bash goose");
                break;
        }
        return found;
    }

    /// <summary>The places a CLI is looked for, for a not-found status; one table entry per place.</summary>
    public static IReadOnlyList<string> KnownPlaces(IAgentCli cli)
    {
        var places = new List<string> { "setting", "PATH", "~/.local/bin", "npm global", "Homebrew" };
        if (cli.Command == "kilo") places.AddRange(["~/.kilo/bin", "Kilo Desktop"]);
        if (cli.Command == "agy") places.Add("winget links");
        if (cli.Command == "opencode") places.Add("~/.opencode/bin");
        if (cli.Command == "goose") places.Add("Git Bash goose");
        return places;
    }

    private static void Add(List<CliInstall> list, string path, string source)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && !list.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)))
            list.Add(new CliInstall(path, source));
    }

    private static async Task<string?> NpmPrefixAsync(IProcessRunner runner, CancellationToken ct)
    {
        IAgentProcess? proc = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            proc = runner.Start(new ProcessSpec(OperatingSystem.IsWindows() ? "npm.cmd" : "npm", ["prefix", "-g"], null,
                new Dictionary<string, string>(StringComparer.Ordinal), null));
            string? line = null;
            await foreach (var l in proc.Output.ReadAllAsync(timeout.Token).ConfigureAwait(false))
                if (!string.IsNullOrWhiteSpace(l)) { line = l.Trim(); break; }
            var code = await proc.Exit.WaitAsync(timeout.Token).ConfigureAwait(false);
            return code == 0 && line is { Length: > 0 } ? line : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            proc?.Kill(); // CB-2610: a slow npm only means that its folder is not known; the caller goes on without it
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            proc?.Dispose();
        }
    }
}