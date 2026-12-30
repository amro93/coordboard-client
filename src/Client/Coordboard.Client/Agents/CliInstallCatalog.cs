using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>How a CLI is installed: a package manager's global package, or the vendor's own installer script.</summary>
public enum CliInstallKind
{
    Npm,
    Winget,
    Homebrew,
    Script,
}

/// <summary>
/// CB-656: one agent CLI the client can install. A package manager with a pinned version is preferred; the vendor's
/// official script is used only when the CLI has no package on this OS, never a third-party one. The version is the one
/// pinned in <c>docs/dev/cli-versions.md</c>; a script takes the version as its argument so the pin holds too.
/// </summary>
public sealed record CliInstallRecipe(
    string Cli,
    string Provider,
    string Command,
    string DisplayName,
    CliInstallKind Kind,
    string? Package,
    string? Version,
    string? Prerequisite,
    string Source,
    IReadOnlyList<string> SignIn,
    string? WindowsScript = null,
    string? UnixScript = null,
    string? InstallNote = null,
    IReadOnlyDictionary<string, string>? ScriptEnv = null,
    int? MinNodeMajor = null,
    bool InstallableOnUnix = true);

/// <summary>
/// CB-656: the install recipes and where each installer puts the binary. One entry per CLI (data, not scattered code), so
/// a CLI is installed by adding its recipe. A recipe may come before its CLI's run adapter (Antigravity did, until
/// CB-504): the client installs it and saves its path, and the run adapter follows.
/// </summary>
public static class CliInstallCatalog
{
    public const string ClaudeInstallerUrl = "https://claude.ai/install.ps1";
    public const string ClaudeInstallerUrlUnix = "https://claude.ai/install.sh";
    public const string AntigravityInstallerUrl = "https://antigravity.google/cli/install.ps1";
    public const string AntigravityInstallerUrlUnix = "https://antigravity.google/cli/install.sh";
    public const string GooseInstallerUrl = "https://github.com/aaif-goose/goose/releases/download/v1.64.0/download_cli.sh";
    public const string GooseInstallerUrlPs1 = "https://raw.githubusercontent.com/aaif-goose/goose/main/download_cli.ps1";

    private static readonly IReadOnlyDictionary<string, string> GooseScriptEnv = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GOOSE_VERSION"] = "{version}",
        ["CONFIGURE"] = "false",
    };

    private static readonly IReadOnlyList<CliInstallRecipe> Recipes =
    [
        // docs/dev/cli-versions.md: Claude Code 2.1.332; the native installer takes the version, so the pin holds.
        new("claude-code", "anthropic", "claude", "Claude Code", CliInstallKind.Script, null, "2.1.332", null,
            "the official installer (Windows https://claude.ai/install.ps1, macOS/Linux https://claude.ai/install.sh), pinned to 2.1.332",
            ["claude"], WindowsScript: ClaudeInstallerUrl, UnixScript: ClaudeInstallerUrlUnix),
        // docs/dev/cli-versions.md: the Claude ACP adapter 0.118.1, npm @agentclientprotocol/claude-agent-acp (needs npm and Node.js 22+).
        new(AcpRegistry.ClaudeAdapter, "anthropic", AcpRegistry.ClaudeAdapter, "Claude ACP adapter", CliInstallKind.Npm,
            "@agentclientprotocol/claude-agent-acp", "0.118.1", "npm",
            "npm install -g @agentclientprotocol/claude-agent-acp@0.118.1", ["claude"], MinNodeMajor: 22),
        // docs/dev/cli-versions.md: Kilo Code 7.8.40, npm @kilocode/cli (needs Node.js 18+).
        new("kilo-code", "kilo", "kilo", "Kilo Code", CliInstallKind.Npm, "@kilocode/cli", "7.8.40", "npm",
            "npm install -g @kilocode/cli@7.8.40", ["kilo"]),
        // docs/dev/cli-versions.md: Antigravity (agy) 1.5.22, winget on Windows (the pin is --version), the official installer elsewhere.
        new("antigravity", "google", "agy", "Antigravity", CliInstallKind.Winget, "Google.AntigravityCLI", "1.5.22", "winget",
            "winget Google.AntigravityCLI --exact --version 1.5.22 (or the official installer on macOS/Linux)", ["agy"],
            WindowsScript: AntigravityInstallerUrl, UnixScript: AntigravityInstallerUrlUnix, InstallableOnUnix: false,
            InstallNote: "Approving this install accepts the package agreements (the license) and the winget source agreements for you (the client passes --accept-package-agreements and --accept-source-agreements: winget runs without a console, so it cannot ask)."),
        // Codex CLI 0.179.0: npm @openai/codex (verified: `codex-cli 0.179.0`), sign in with `codex login`.
        new("codex", "openai", "codex", "Codex CLI", CliInstallKind.Npm, "@openai/codex", "0.179.0", "npm",
            "npm @openai/codex@0.179.0", ["codex login"]),
        // OpenCode 2.6.4: npm @opencode/cli (verified: installs `opencode`/`opencode2` 2.6.4; @opencode/cli is the v2 CLI).
        new("opencode", "opencode", "opencode", "OpenCode", CliInstallKind.Npm, "@opencode/cli", "2.6.4", "npm",
            "npm @opencode/cli@2.6.4", ["opencode auth login"]),
        // docs/getting-started/installation: the official download script, pinned through GOOSE_VERSION and run non-interactively.
        new("goose", "goose", "goose", "Goose", CliInstallKind.Script, null, "1.64.0", null,
            "the official installer (macOS/Linux https://github.com/aaif-goose/goose/releases/download/v1.64.0/download_cli.sh, Windows download_cli.ps1), pinned to 1.64.0 with GOOSE_VERSION and CONFIGURE=false",
            ["goose configure"], WindowsScript: GooseInstallerUrlPs1, UnixScript: GooseInstallerUrl, ScriptEnv: GooseScriptEnv),
    ];

    private static readonly Dictionary<string, CliInstallRecipe> ByCli =
        Recipes.ToDictionary(r => r.Cli, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<CliInstallRecipe> All => Recipes;

    /// <summary>The recipe for a CLI name ("kilo", "kilo-code", "claude", "claude-code", "claude-agent-acp", "agy", "antigravity"), or null.</summary>
    public static CliInstallRecipe? TryGet(string cli) =>
        ByCli.GetValueOrDefault(DefaultAdapters.NormalizeApp(cli));

    /// <summary>
    /// CB-2205: whether the recipe's pinned version is newer than the installed one ("kilo 7.8.40", "0.118.0" or a full
    /// path's --version line). An unknown installed version is never treated as outdated.
    /// </summary>
    public static bool IsNewerPinned(string? installed, string? pinned) =>
        ParseVersion(installed) is { } current && ParseVersion(pinned) is { } target && target > current;

    /// <summary>CB-2205: adds the recipe's pinned version and whether the installed one is older (the Install button becomes Upgrade).</summary>
    public static CliStatus WithPin(CliStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (TryGet(status.Name) is not { Version: { Length: > 0 } pinned }) return status;
        return status with { PinnedVersion = pinned, UpgradeAvailable = status.Available && IsNewerPinned(status.Version, pinned) };
    }

    internal static Version? ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsDigit(text[i])) continue;
            var j = i;
            while (j < text.Length && (char.IsDigit(text[j]) || text[j] == '.')) j++;
            var token = text[i..j].TrimEnd('.');
            if (token.Contains('.', StringComparison.Ordinal) && Version.TryParse(token, out var parsed)) return parsed;
            i = j - 1;
        }

        return null;
    }

    /// <summary>The command that installs the CLI, as a process spec.</summary>
    public static ProcessSpec InstallSpec(CliInstallRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        return recipe.Kind switch
        {
            CliInstallKind.Npm => new("npm", InstallArgs(recipe), null, env, null),
            CliInstallKind.Winget when OperatingSystem.IsWindows() => new("winget", InstallArgs(recipe), null, env, null),
            // Winget has no macOS/Linux build here: the vendor's official script installs the same CLI.
            CliInstallKind.Winget => ScriptSpec(recipe),
            CliInstallKind.Homebrew => new("brew", InstallArgs(recipe), null, env, null),
            CliInstallKind.Script => ScriptSpec(recipe),
            _ => throw new InvalidOperationException($"no installer for {recipe.Cli}"),
        };
    }

    /// <summary>
    /// CB-2286: npm installing the recipe under <paramref name="prefix"/> instead of the person's global folder. Its platform
    /// packages are always included (an <c>omit=optional</c> in the person's npmrc leaves the adapter without its Claude
    /// binary). With <paramref name="node"/> that private Node.js runs its own npm.
    /// </summary>
    internal static ProcessSpec PrivateInstallSpec(CliInstallRecipe recipe, string prefix, PrivateNode? node)
    {
        List<string> args = [.. InstallArgs(recipe), "--prefix", prefix, "--include=optional", "--no-audit", "--no-fund"];
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is null) return new("npm", args, prefix, env, null);
        // Only this npm process sees the private Node.js first (a package's install script calls "node").
        env["PATH"] = Path.GetDirectoryName(node.NodePath) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        return new(node.NodePath, [node.NpmCliPath, .. args], prefix, env, null);
    }

    /// <summary>CB-2286: the command of a recipe installed under <paramref name="prefix"/>: npm's own shim, or the launcher that uses the private Node.js.</summary>
    internal static string PrivateCommandPath(CliInstallRecipe recipe, string prefix, PrivateNode? node)
    {
        var file = recipe.Command + (OperatingSystem.IsWindows() ? ".cmd" : "");
        return node is not null ? Path.Combine(prefix, "launch", file)
            : OperatingSystem.IsWindows() ? Path.Combine(prefix, file)
            : Path.Combine(prefix, "bin", file);
    }

    /// <summary>
    /// CB-2286: npm's shim starts whatever "node" is on PATH, so with a private Node.js a launcher names that copy. It is
    /// written in <paramref name="staging"/> for its final place <paramref name="target"/>.
    /// </summary>
    internal static void WriteLauncher(CliInstallRecipe recipe, string staging, string target, PrivateNode? node)
    {
        if (node is null) return;
        var launcher = PrivateCommandPath(recipe, staging, node);
        var modules = OperatingSystem.IsWindows() ? "node_modules" : Path.Combine("lib", "node_modules");
        var script = Path.Combine([modules, .. recipe.Package!.Split('/'), "dist", "index.js"]);
        if (!File.Exists(Path.Combine(staging, script))) throw new IOException($"the package has no {script}");
        Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
        if (OperatingSystem.IsWindows())
        {
            // Relative to the launcher: cmd reads the file in the OEM code page, so a user name in it could break.
            var home = Path.GetDirectoryName(PrivateCommandPath(recipe, target, node))!;
            string FromHere(string path) => "\"%~dp0" + Path.GetRelativePath(home, path) + "\"";
            File.WriteAllText(launcher, $"@echo off\r\n{FromHere(node.NodePath)} {FromHere(Path.Combine(target, script))} %*\r\n");
            return;
        }

        static string Quoted(string path) => "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        File.WriteAllText(launcher, $"#!/bin/sh\nexec {Quoted(node.NodePath)} {Quoted(Path.Combine(target, script))} \"$@\"\n");
        File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    /// <summary>The package manager the install needs, checked before anything is asked or run (winget only on Windows).</summary>
    public static ProcessSpec? PrerequisiteSpec(CliInstallRecipe recipe)
    {
        if (recipe.Kind == CliInstallKind.Winget && !OperatingSystem.IsWindows()) return null;
        return recipe.Prerequisite switch
        {
            "npm" => new("npm", ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null),
            "winget" => new("winget", ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null),
            "brew" => new("brew", ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null),
            _ => null,
        };
    }

    /// <summary>CB-2205: an npm recipe that needs a newer Node than the default npm prerequisite requires.</summary>
    public static ProcessSpec? NodeVersionSpec(CliInstallRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        return recipe.MinNodeMajor is null
            ? null
            : new("node", ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null);
    }

    /// <summary>CB-2205: the major version from <c>node --version</c> ("v22.12.0" → 22), or null when unreadable.</summary>
    public static int? NodeMajor(string? versionLine)
    {
        if (string.IsNullOrWhiteSpace(versionLine)) return null;
        var text = versionLine.Trim().TrimStart('v', 'V');
        var digits = 0;
        while (digits < text.Length && char.IsDigit(text[digits])) digits++;
        return digits > 0 && int.TryParse(text.AsSpan(0, digits), out var major) ? major : null;
    }

    /// <summary>
    /// CB-1448: whether the client may install the recipe on this computer. Antigravity's Linux/macOS installer takes no
    /// version argument (only --dir and --help), so the pinned version cannot be guaranteed there: the client does not
    /// install it, and the setup page shows the vendor's command instead.
    /// </summary>
    public static bool InstallableHere(CliInstallRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        return recipe.InstallableOnUnix || OperatingSystem.IsWindows();
    }

    private static ProcessSpec ScriptSpec(CliInstallRecipe recipe)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var versionFromEnv = false;
        if (recipe.ScriptEnv is { Count: > 0 })
        {
            foreach (var (key, value) in recipe.ScriptEnv)
            {
                env[key] = value.Replace("{version}", recipe.Version ?? "", StringComparison.Ordinal);
                if (value.Contains("{version}", StringComparison.Ordinal))
                {
                    versionFromEnv = true;
                }
            }
        }

        var windows = OperatingSystem.IsWindows();
        var url = windows ? recipe.WindowsScript : recipe.UnixScript;
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new InvalidOperationException($"{recipe.DisplayName} has no official installer script for this OS");
        }

        var version = string.IsNullOrWhiteSpace(recipe.Version) || versionFromEnv ? "" : " " + recipe.Version;
        if (windows)
        {
            // The pinned version is the script's argument (or GOOSE_VERSION when the script reads it); Windows PowerShell
            // needs -ExecutionPolicy Bypass to run an irm script (named in the approval request).
            var command = string.IsNullOrWhiteSpace(recipe.Version) || versionFromEnv
                ? $"irm {url} | iex"
                : $"& ([scriptblock]::Create((irm {url}))){version}";
            return new("powershell", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", command], null, env, null);
        }

        // pipefail: without it the exit code is bash's, which is 0 for an empty script, so a failed download (dropped
        // connection, blocked host) would count as a successful install.
        var unix = string.IsNullOrWhiteSpace(recipe.Version) || versionFromEnv
            ? $"set -o pipefail; curl -fsSL {url} | bash"
            : $"set -o pipefail; curl -fsSL {url} | bash -s {recipe.Version}";
        return new("bash", ["-lc", unix], null, env, null);
    }

    private static IReadOnlyList<string> InstallArgs(CliInstallRecipe recipe) => recipe.Kind switch
    {
        CliInstallKind.Npm => recipe.Version is { Length: > 0 }
            ? ["install", "-g", $"{recipe.Package}@{recipe.Version}"]
            : ["install", "-g", recipe.Package!],
        // Review fix: winget runs without a console, so it cannot ask; the PO's approval (whose text names the agreements) is the acceptance.
        CliInstallKind.Winget => Pinned(recipe, ["install", "--id", recipe.Package!, "--exact", "--accept-source-agreements", "--accept-package-agreements"]),
        CliInstallKind.Homebrew => recipe.Version is { Length: > 0 } ? ["install", $"{recipe.Package}@{recipe.Version}"] : ["install", recipe.Package!],
        _ => [],
    };

    private static IReadOnlyList<string> Pinned(CliInstallRecipe recipe, IReadOnlyList<string> args) =>
        recipe.Version is { Length: > 0 } ? [.. args, "--version", recipe.Version] : args;

    /// <summary>
    /// The exact installer the PO is asked to approve, one line: the program and its arguments (so a Windows script shows
    /// its <c>-ExecutionPolicy Bypass</c>), the source and any note about agreements. The version is in the arguments.
    /// </summary>
    public static string InstallerText(CliInstallRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var spec = InstallSpec(recipe);
        var command = string.Join(' ', new[] { spec.FileName }.Concat(spec.Args.Select(Quote)));
        // The winget note only applies where winget is used; elsewhere the official script runs.
        var installNote = recipe.Kind == CliInstallKind.Winget && !OperatingSystem.IsWindows() ? null : recipe.InstallNote;
        return command + (installNote is { Length: > 0 } note ? " — " + note : "");
    }

    private static string Quote(string arg) =>
        arg.Contains(' ') || arg.Contains('|') ? "\"" + arg.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"" : arg;

    /// <summary>
    /// CB-2205: where the installer puts the binary, most likely first, with the place it came from (no PATH lookup). A
    /// script and a winget install have known folders; npm's global folder is read from <c>npm prefix -g</c> (on Windows
    /// the commands sit in the prefix itself, elsewhere in <c>prefix/bin</c>).
    /// </summary>
    public static async Task<IReadOnlyList<CliInstall>> RecipeLocationsAsync(CliInstallRecipe recipe, IProcessRunner runner,
        CancellationToken ct = default, string? userProfile = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(runner);
        var found = new List<CliInstall>();
        void Add(string path, string source)
        {
            if (!string.IsNullOrWhiteSpace(path) && !found.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)))
                found.Add(new CliInstall(path, source));
        }

        var exe = OperatingSystem.IsWindows() ? ".exe" : "";
        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        switch (recipe.Kind)
        {
            case CliInstallKind.Npm:
                var prefix = await NpmPrefixAsync(runner, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(prefix))
                {
                    if (OperatingSystem.IsWindows())
                    {
                        Add(Path.Combine(prefix, recipe.Command + ".cmd"), "npm global");
                        Add(Path.Combine(prefix, recipe.Command + ".exe"), "npm global");
                    }
                    else
                    {
                        Add(Path.Combine(prefix, "bin", recipe.Command), "npm global");
                    }
                }

                break;
            case CliInstallKind.Script:
                Add(Path.Combine(profile, ".local", "bin", recipe.Command + exe), "~/.local/bin");
                if (recipe.Cli == "goose")
                {
                    // The Git Bash/MSYS2 install on Windows defaults to %USERPROFILE%\goose.
                    Add(Path.Combine(profile, "goose", recipe.Command + exe), "Git Bash goose");
                }

                break;
            case CliInstallKind.Winget when OperatingSystem.IsWindows():
                Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "WinGet", "Links", recipe.Command + ".exe"), "winget links");
                break;
            case CliInstallKind.Winget:
                // macOS/Linux: the official installer's folder.
                Add(Path.Combine(profile, ".local", "bin", recipe.Command), "~/.local/bin");
                break;
            case CliInstallKind.Homebrew:
                Add(Path.Combine("/opt/homebrew/bin", recipe.Command), "Homebrew");
                Add(Path.Combine("/usr/local/bin", recipe.Command), "Homebrew");
                break;
        }

        return found;
    }

    /// <summary>
    /// Where the installer puts the binary, most likely first, plus whatever PATH already finds. Used after an install
    /// to locate and save the binary; the self-check reads <see cref="RecipeLocationsAsync"/> and PATH itself.
    /// </summary>
    public static async Task<IReadOnlyList<string>> LocationsAsync(CliInstallRecipe recipe, IProcessRunner runner,
        CancellationToken ct = default, string? userProfile = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(runner);
        var paths = (await RecipeLocationsAsync(recipe, runner, ct, userProfile).ConfigureAwait(false)).Select(i => i.Path).ToList();
        if (CommandResolver.TryFind(recipe.Command) is { } found) paths.Add(found);
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<string?> NpmPrefixAsync(IProcessRunner runner, CancellationToken ct)
    {
        var spec = new ProcessSpec("npm", ["prefix", "-g"], null, new Dictionary<string, string>(StringComparer.Ordinal), null);
        var (exit, lines) = await RunAsync(runner, spec, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        return exit == 0 ? lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() : null;
    }

    /// <summary>Runs a spec and keeps its output lines; a timeout kills it and answers exit -1.</summary>
    internal static async Task<(int Exit, List<string> Lines)> RunAsync(IProcessRunner runner, ProcessSpec spec,
        TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        IAgentProcess? proc = null;
        var lines = new List<string>();
        try
        {
            proc = runner.Start(spec);
            await foreach (var line in proc.Output.ReadAllAsync(cts.Token).ConfigureAwait(false)) lines.Add(line);
            var exit = await proc.Exit.WaitAsync(cts.Token).ConfigureAwait(false);
            return (exit, lines);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                proc?.Kill();
                if (proc is not null)
                {
                    await proc.Exit.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or TimeoutException or ObjectDisposedException)
            {
                // already gone
            }

            return (-1, lines);
        }
        catch (OperationCanceledException)
        {
            proc?.Kill(); // CB-2286: the client is stopping: an installer never goes on without it
            throw;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // The program is not installed (a missing npm or Node): the caller reports the prerequisite.
            return (-1, lines);
        }
        finally
        {
            proc?.Dispose();
        }
    }
}