using System.Globalization;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;

namespace Coordboard.Client.Setup;

/// <summary>The terminal the wizard reads answers from and writes prompts to; tests script it with StringReader/StringWriter.</summary>
public interface ISetupConsole
{
    TextReader Reader { get; }

    TextWriter Writer { get; }
}

public sealed class ConsoleSetupConsole : ISetupConsole
{
    public TextReader Reader => Console.In;

    public TextWriter Writer => Console.Out;
}

public sealed record SetupWizardOptions(
    int? Port = null,
    string? Server = null,
    string? Project = null,
    string? App = null,
    string? Folder = null,
    string? Handle = null,
    bool Yes = false);

/// <summary>One agent CLI as the wizard shows it (all six apps: Claude Code, Kilo Code, Antigravity, Codex, OpenCode, Goose).</summary>
public sealed record SetupCli(string Cli, string Name, bool Available, string? Version, string? Path, string? SignIn);

public sealed record SetupDoctorResult(bool Healthy, IReadOnlyList<string> Lines);

/// <summary>
/// What the wizard can do on this machine; <see cref="ClientSetupBackend"/> is the real implementation (config, sign-in,
/// CLIs, agent setup, launchers, doctor) and tests replace it with a recording fake.
/// </summary>
public interface ISetupBackend
{
    string ConfigPath { get; }

    int Port { get; }

    string? Server { get; }

    string? Project { get; }

    string DefaultFolder { get; }

    /// <summary>The local page link (with its sign-in token) the summary ends on.</summary>
    string LocalPageUrl { get; }

    Task<bool> IsSignedInAsync(CancellationToken ct = default);

    Task<IReadOnlyList<SetupCli>> DetectClisAsync(CancellationToken ct = default);

    Task<IReadOnlyList<DetectedApp>> DetectAppsAsync(CancellationToken ct = default);

    Task SavePortAsync(int port, CancellationToken ct = default);

    Task ConfigureAsync(string server, string project, CancellationToken ct = default);

    /// <summary>Opens the browser and waits for the sign-in (and enrolment) to finish; true when signed in.</summary>
    Task<bool> SignInAsync(CancellationToken ct = default);

    Task<CliInstallResult> InstallCliAsync(string cli, CancellationToken ct = default);

    Task<AgentSetupResult> SetupAgentAsync(AgentSetupRequest request, CancellationToken ct = default);

    /// <summary>Writes the coordboard and cb launchers; returns their lines and throws when a file conflicts.</summary>
    Task<IReadOnlyList<string>> WriteAliasesAsync(bool force, CancellationToken ct = default);

    Task<SetupDoctorResult> RunDoctorAsync(CancellationToken ct = default);
}

/// <summary>
/// The terminal setup wizard: current state, port, server and project with browser sign-in, CLI detection for all six
/// apps with an optional install through CliInstallService, agent app/folder/handle through AgentSetupService, launchers,
/// doctor check, and a summary ending with the local page link. Every write is a question with a default answer; the
/// flags (<c>--port --server --project --app --folder --handle</c>) set defaults and <c>--yes</c> takes them without reading.
/// </summary>
public sealed class SetupWizard(ISetupConsole console, ISetupBackend backend)
{
    public async Task<int> RunAsync(SetupWizardOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var w = console.Writer;
        _yes = options.Yes;
        var ok = true;

        w.WriteLine("coordboard-client setup");
        w.WriteLine($"  Config:  {backend.ConfigPath}");
        w.WriteLine($"  Port:    {backend.Port}");
        w.WriteLine($"  Server:  {backend.Server ?? "(not set)"}");
        w.WriteLine($"  Project: {backend.Project ?? "(not set)"}");
        var clis = await backend.DetectClisAsync(ct).ConfigureAwait(false);
        w.WriteLine("  CLIs:    " + string.Join(", ", clis.Select(c => c.Available ? $"{c.Name} {c.Version}".Trim() : $"{c.Name} (not found)")));
        w.WriteLine();

        // 1. Local port.
        var port = AskPort(options.Port ?? backend.Port);
        if (port != backend.Port)
        {
            try
            {
                await backend.SavePortAsync(port, ct).ConfigureAwait(false);
                w.WriteLine($"  Port saved: {port} (applies when the client restarts; this run keeps its current port).");
            }
            catch (InvalidOperationException e)
            {
                w.WriteLine($"  Port not changed: {e.Message}");
            }
        }

        // 2. Server and project, with browser sign-in.
        var server = AskServer(options.Server ?? backend.Server ?? "");
        if (server.Length == 0)
        {
            w.WriteLine("A board server URL is required: pass --server or answer the question.");
            return 2;
        }

        var project = AskProject(options.Project ?? backend.Project ?? "");
        if (project.Length == 0)
        {
            w.WriteLine("A project key is required: pass --project or answer the question.");
            return 2;
        }

        var changed = !string.Equals(server, backend.Server, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(project, backend.Project, StringComparison.OrdinalIgnoreCase);
        await backend.ConfigureAsync(server, project, ct).ConfigureAwait(false);
        w.WriteLine($"  Board: {server} project {project}");
        var signedIn = await backend.IsSignedInAsync(ct).ConfigureAwait(false);
        if (AskYesNo("Sign in in the browser now", defaultYes: !signedIn || changed))
        {
            w.WriteLine("  Opening the browser; waiting for the sign-in to finish...");
            try
            {
                if (await backend.SignInAsync(ct).ConfigureAwait(false))
                {
                    w.WriteLine("  Signed in and enrolled.");
                }
                else
                {
                    w.WriteLine("  Sign-in did not finish. Sign in later on the local page.");
                    ok = false;
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.Net.Http.HttpRequestException or TimeoutException)
            {
                w.WriteLine($"  Sign-in failed: {e.Message}");
                ok = false;
            }
        }

        w.WriteLine();

        // 3. CLI detection for all six apps, with an optional install for the missing ones.
        w.WriteLine("Agent CLIs:");
        foreach (var cli in clis)
        {
            w.WriteLine(cli.Available
                ? $"  {cli.Name} ({cli.Cli}): {cli.Version ?? "found"}{(cli.Path is { Length: > 0 } p ? $" at {p}" : "")}"
                : $"  {cli.Name} ({cli.Cli}): not found");
            if (cli.Available)
            {
                continue;
            }

            if (!AskYesNo($"Install {cli.Name} now", defaultYes: false))
            {
                continue;
            }

            try
            {
                var result = await backend.InstallCliAsync(cli.Cli, ct).ConfigureAwait(false);
                w.WriteLine($"  {cli.Name}: {result.Outcome}: {result.Detail}");
                if (!result.Ok)
                {
                    ok = false;
                }

                if (result.SignIn is { Length: > 0 } instruction && result.Ok)
                {
                    w.WriteLine($"  Sign in: {instruction}");
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.Net.Http.HttpRequestException)
            {
                w.WriteLine($"  {cli.Name}: install failed: {e.Message}");
                ok = false;
            }
        }

        clis = await backend.DetectClisAsync(ct).ConfigureAwait(false);
        w.WriteLine("  After: " + string.Join(", ", clis.Select(c => c.Available ? $"{c.Name} {c.Version}".Trim() : $"{c.Name} (not found)")));
        w.WriteLine();

        // 4. Agent app, folder and handle through AgentSetupService.
        var apps = await backend.DetectAppsAsync(ct).ConfigureAwait(false);
        var appKeys = apps.Count > 0 ? apps.Select(a => a.Key).ToList() : AgentApps.Known.Select(a => a.Key).ToList();
        var defaultApp = options.App is { Length: > 0 } wanted
            ? AgentApps.Find(wanted)?.Key ?? wanted
            : apps.FirstOrDefault(a => a.Found && McpConfigWriter.SetupRefusal(AgentApps.Find(a.Key)!) is null)?.Key
              ?? apps.FirstOrDefault(a => a.Found)?.Key ?? appKeys.FirstOrDefault() ?? "claude-code";
        var app = AskApp(appKeys, defaultApp);
        var folder = AskFolder(options.Folder ?? backend.DefaultFolder);
        var handle = Ask("Agent handle (empty: the next free)", options.Handle ?? "");
        if (AskYesNo("Set up this agent now", defaultYes: true))
        {
            try
            {
                var installed = clis.FirstOrDefault(c => string.Equals(c.Cli, app, StringComparison.OrdinalIgnoreCase) || string.Equals(DefaultAdapters.NormalizeApp(c.Name), app, StringComparison.OrdinalIgnoreCase));
                if (installed is { Available: false })
                {
                    w.WriteLine($"  Note: {installed.Name} was not found on PATH; the agent is set up and its CLI can be installed or its path set later.");
                }

                var result = await backend.SetupAgentAsync(new AgentSetupRequest(app, folder, string.IsNullOrWhiteSpace(handle) ? null : handle), ct).ConfigureAwait(false);
                w.WriteLine($"  Agent {result.Handle} ({result.App}) in {result.Folder}");
                w.WriteLine($"  MCP setting: {result.ConfigFile}");
                w.WriteLine($"  Connection test: {(result.Test.Ok ? "ok" : "failed")}: {result.Test.Detail}");
                if (!result.Test.Ok)
                {
                    ok = false;
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or Coordboard.Client.Server.ServerApiException)
            {
                w.WriteLine($"  Agent setup failed: {e.Message}");
                ok = false;
            }
        }

        w.WriteLine();

        // 5. Launchers next to the client.
        if (AskYesNo("Write the coordboard and cb launchers", defaultYes: true))
        {
            try
            {
                var lines = await backend.WriteAliasesAsync(force: false, ct).ConfigureAwait(false);
                foreach (var line in lines)
                {
                    w.WriteLine("  " + line);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                w.WriteLine($"  Launchers not written: {e.Message}");
                ok = false;
            }
        }

        w.WriteLine();

        // 6. Doctor check.
        try
        {
            var doctor = await backend.RunDoctorAsync(ct).ConfigureAwait(false);
            if (doctor.Healthy)
            {
                w.WriteLine("Doctor: healthy.");
            }
            else
            {
                w.WriteLine($"Doctor: {doctor.Lines.Count} finding(s); run `coordboard doctor` for details and fixes.");
                foreach (var line in doctor.Lines)
                {
                    w.WriteLine("  " + line);
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            w.WriteLine($"Doctor check failed: {e.Message}");
            ok = false;
        }

        w.WriteLine();
        w.WriteLine("Summary:");
        w.WriteLine($"  Config:  {backend.ConfigPath}");
        w.WriteLine($"  Port:    {port}");
        w.WriteLine($"  Server:  {server}");
        w.WriteLine($"  Project: {project}");
        w.WriteLine($"  Local page: {backend.LocalPageUrl}");
        return ok ? 0 : 1;
    }

    private string Ask(string prompt, string defaultValue)
    {
        if (_yes)
        {
            console.Writer.WriteLine($"{prompt}: {defaultValue}");
            return defaultValue;
        }

        console.Writer.Write($"{prompt} [{defaultValue}]: ");
        var line = console.Reader.ReadLine();
        if (line is null)
        {
            return defaultValue;
        }

        line = line.Trim();
        return line.Length == 0 ? defaultValue : line;
    }

    private bool AskYesNo(string prompt, bool defaultYes)
    {
        if (_yes)
        {
            console.Writer.WriteLine($"{prompt}: {(defaultYes ? "yes" : "no")}");
            return defaultYes;
        }

        while (true)
        {
            console.Writer.Write($"{prompt} [{(defaultYes ? "Y/n" : "y/N")}]: ");
            var line = console.Reader.ReadLine();
            if (line is null)
            {
                return defaultYes;
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                return defaultYes;
            }

            if (line.Equals("y", StringComparison.OrdinalIgnoreCase) || line.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (line.Equals("n", StringComparison.OrdinalIgnoreCase) || line.Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            console.Writer.WriteLine("  Answer y or n.");
        }
    }

    private bool _yes;

    private int AskPort(int defaultPort)
    {
        while (true)
        {
            var raw = Ask("Local port (1024-65535)", defaultPort.ToString(CultureInfo.InvariantCulture));
            if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= PortOption.Min and <= PortOption.Max)
            {
                return port;
            }

            console.Writer.WriteLine("  Port must be a number from 1024 to 65535.");
            if (_yes)
            {
                return defaultPort;
            }
        }
    }

    private string AskServer(string defaultServer)
    {
        while (true)
        {
            var raw = Ask("Board server URL", defaultServer).TrimEnd('/');
            if (raw.Length == 0)
            {
                return "";
            }

            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                return raw;
            }

            console.Writer.WriteLine("  Enter the board's http(s) address, e.g. https://board.example.com.");
            if (_yes)
            {
                return "";
            }
        }
    }

    private string AskProject(string defaultProject)
    {
        while (true)
        {
            var raw = Ask("Project key", defaultProject);
            if (raw.Length == 0)
            {
                return "";
            }

            if (ProjectKey.Problem(raw) is null)
            {
                return ProjectKey.Normalize(raw);
            }

            console.Writer.WriteLine("  " + ProjectKey.Problem(raw));
            if (_yes)
            {
                return "";
            }
        }
    }

    private string AskApp(IReadOnlyList<string> appKeys, string defaultApp)
    {
        while (true)
        {
            var raw = Ask($"Agent app ({string.Join(", ", appKeys)})", defaultApp);
            var key = AgentApps.Find(raw)?.Key;
            if (key is not null && appKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                return key;
            }

            if (key is not null)
            {
                return key;
            }

            console.Writer.WriteLine($"  Choose one of: {string.Join(", ", appKeys)}.");
            if (_yes)
            {
                return defaultApp;
            }
        }
    }

    private string AskFolder(string defaultFolder)
    {
        while (true)
        {
            var raw = Ask("Repository folder", defaultFolder);
            if (Path.IsPathFullyQualified(raw))
            {
                return Path.GetFullPath(raw);
            }

            console.Writer.WriteLine("  Enter the folder as a full path (e.g. /home/me/source/app or C:\\source\\app).");
            if (_yes)
            {
                return Path.GetFullPath(defaultFolder);
            }
        }
    }
}
