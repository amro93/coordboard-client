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
/// official script is used only when the CLI has no package (Claude Code), never a third-party one. The version is the
/// one pinned in <c>docs/dev/cli-versions.md</c>.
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
    IReadOnlyList<string> SignIn);

/// <summary>
/// CB-656: the install recipes and where each installer puts the binary. One entry per CLI (data, not scattered code), so
/// a new adapter's CLI is installed by adding its recipe. Only the CLIs the client has an adapter for (CB-501) are here:
/// the Antigravity and Codex adapters are backlog (CB-504, CB-502), and installing a CLI the client cannot run would be
/// meaningless.
/// </summary>
public static class CliInstallCatalog
{
    public const string ClaudeInstallerUrl = "https://claude.ai/install.ps1";
    public const string ClaudeInstallerUrlUnix = "https://claude.ai/install.sh";

    private static readonly IReadOnlyList<CliInstallRecipe> Recipes =
    [
        // docs/dev/cli-versions.md: Claude Code 2.1.332, the native installer (no npm package for the CLI).
        new("claude-code", "anthropic", "claude", "Claude Code", CliInstallKind.Script, null, "2.1.332", null,
            "the official installer https://claude.ai/install.ps1 (or install.sh)", ["claude"]),
        // docs/dev/cli-versions.md: Kilo Code 7.8.40, npm @kilocode/cli (needs Node.js 18+).
        new("kilo-code", "kilo", "kilo", "Kilo Code", CliInstallKind.Npm, "@kilocode/cli", "7.8.40", "npm",
            "npm install -g @kilocode/cli@7.8.40", ["kilo"]),
    ];

    private static readonly Dictionary<string, CliInstallRecipe> ByCli =
        Recipes.ToDictionary(r => r.Cli, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<CliInstallRecipe> All => Recipes;

    /// <summary>The recipe for a CLI name ("kilo", "kilo-code", "claude", "claude-code"), or null.</summary>
    public static CliInstallRecipe? TryGet(string cli) =>
        ByCli.GetValueOrDefault(DefaultAdapters.NormalizeApp(cli));

    /// <summary>The command that installs the CLI, as a process spec.</summary>
    public static ProcessSpec InstallSpec(CliInstallRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        return recipe.Kind switch
        {
            CliInstallKind.Npm => new("npm", InstallArgs(recipe), null, env, null),
            CliInstallKind.Winget => new("winget", InstallArgs(recipe), null, env, null),
            CliInstallKind.Homebrew => new("brew", InstallArgs(recipe), null, env, null),
            CliInstallKind.Script when OperatingSystem.IsWindows() => new("powershell",
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", $"irm {ClaudeInstallerUrl} | iex"], null, env, null),
            CliInstallKind.Script => new("bash", ["-lc", $"curl -fsSL {ClaudeInstallerUrlUnix} | bash"], null, env, null),
            _ => throw new InvalidOperationException($"no installer for {recipe.Cli}"),
        };
    }

    /// <summary>The package manager the install needs, checked before anything is asked or run.</summary>
    public static ProcessSpec? PrerequisiteSpec(CliInstallRecipe recipe) => recipe.Prerequisite switch
    {
        "npm" => new("npm", ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null),
        "winget" => new("winget", ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null),
        "brew" => new("brew", ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null),
        _ => null,
    };

    private static IReadOnlyList<string> InstallArgs(CliInstallRecipe recipe) => recipe.Kind switch
    {
        CliInstallKind.Npm => recipe.Version is { Length: > 0 }
            ? ["install", "-g", $"{recipe.Package}@{recipe.Version}"]
            : ["install", "-g", recipe.Package!],
        CliInstallKind.Winget => Pinned(recipe, ["install", "--id", recipe.Package!, "--exact", "--accept-package-agreements", "--accept-source-agreements"]),
        CliInstallKind.Homebrew => recipe.Version is { Length: > 0 } ? ["install", $"{recipe.Package}@{recipe.Version}"] : ["install", recipe.Package!],
        _ => [],
    };

    private static IReadOnlyList<string> Pinned(CliInstallRecipe recipe, IReadOnlyList<string> args) =>
        recipe.Version is { Length: > 0 } ? [.. args, "--version", recipe.Version] : args;

    /// <summary>
    /// Where the installer puts the binary, most likely first, plus whatever PATH/detection already finds. A script and a
    /// winget install have known folders; npm's global folder is read from <c>npm prefix -g</c> (on Windows the commands
    /// sit in the prefix itself, elsewhere in <c>prefix/bin</c>).
    /// </summary>
    public static async Task<IReadOnlyList<string>> LocationsAsync(CliInstallRecipe recipe, IProcessRunner runner,
        CancellationToken ct = default, string? userProfile = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(runner);
        var paths = new List<string>();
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
                        paths.Add(Path.Combine(prefix, recipe.Command + ".cmd"));
                        paths.Add(Path.Combine(prefix, recipe.Command + ".exe"));
                    }
                    else
                    {
                        paths.Add(Path.Combine(prefix, "bin", recipe.Command));
                    }
                }

                break;
            case CliInstallKind.Script:
                paths.Add(Path.Combine(profile, ".local", "bin", recipe.Command + exe));
                break;
            case CliInstallKind.Winget:
                paths.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "WinGet", "Links", recipe.Command + ".exe"));
                break;
            case CliInstallKind.Homebrew:
                paths.Add(Path.Combine("/opt/homebrew/bin", recipe.Command));
                paths.Add(Path.Combine("/usr/local/bin", recipe.Command));
                break;
        }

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
            }
            catch
            {
                // already gone
            }

            return (-1, lines);
        }
        finally
        {
            proc?.Dispose();
        }
    }
}