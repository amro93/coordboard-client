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
    bool Yes = false,
    bool Move = false,
    bool Unattended = false,
    string? Config = null,
    bool Code = false);

// CB-2610: Move = take an agent another computer has; Unattended = no terminal, so the client ends after the wizard;
// Config = the --config the caller named, repeated in the commands the wizard prints.

/// <summary>One agent CLI as the wizard shows it (all six apps: Claude Code, Kilo Code, Antigravity, Codex, OpenCode, Goose).</summary>
public sealed record SetupCli(string Cli, string Name, bool Available, string? Version, string? Path, string? SignIn);

/// <summary>
/// How the sign-in ended: the agent this computer has now, or why it failed. Way: the page or code the person was shown; null when
/// it didn't get that far, because the board gave no answer (CB-3795).
/// </summary>
public sealed record SetupSignIn(bool Ok, string? Agent = null, string? Problem = null, string? Way = null);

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

    /// <summary>The agent of this project that works in the folder with this app already (CB-2704); null when there is none.</summary>
    string? AgentIn(string app, string folder);

    Task SavePortAsync(int port, CancellationToken ct = default);

    Task ConfigureAsync(string server, string project, CancellationToken ct = default);

    /// <summary>
    /// Signs in as <c>connect</c> does (the board's page in the browser, or a short code), tells the person through
    /// <paramref name="say"/> and waits until it ended.
    /// </summary>
    Task<SetupSignIn> SignInAsync(bool code, Action<string> say, CancellationToken ct = default);

    Task<CliInstallResult> InstallCliAsync(string cli, CancellationToken ct = default);

    Task<AgentSetupResult> SetupAgentAsync(AgentSetupRequest request, CancellationToken ct = default);

    /// <summary>CB-4345: true when <paramref name="folder"/> already has <c>AGENTS.md</c> or <c>CLAUDE.md</c>.</summary>
    bool HasInstructions(string folder) => true;

    /// <summary>CB-4345: writes starter <c>AGENTS.md</c> when the folder has none; returns the path if written, else null.</summary>
    Task<string?> WriteStarterInstructionsAsync(string folder, string app, CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>Writes the coordboard and cb launchers; returns their lines and throws when a file conflicts.</summary>
    Task<IReadOnlyList<string>> WriteAliasesAsync(bool force, CancellationToken ct = default);

    Task<SetupDoctorResult> RunDoctorAsync(CancellationToken ct = default);
}

/// <summary>
/// The terminal setup wizard: current state, port, server and project with browser sign-in, CLI detection for all six
/// apps with an optional install through CliInstallService, agent app/folder/handle through AgentSetupService, launchers,
/// doctor check, and a summary ending with the local page link. Every write is a question with a default answer; the
/// flags (<c>--port --server --project --app --folder --handle</c>) set defaults and <c>--yes</c> takes them without reading.
/// CB-2610: the steps are numbered and each ends with its result; a failure names its cause and a fix; the last lines are
/// the next command and the guide, so that an AI agent can follow the output and read the outcome.
/// </summary>
public sealed class SetupWizard(ISetupConsole console, ISetupBackend backend)
{
    private const int Steps = 6;
    private readonly List<string> _failed = [];
    private SetupWizardOptions? _again; // CB-2704: the options with the agent in them, for the command to run again
    private int _step;
    private string _stepName = "";
    private bool _stepFailed;

    public async Task<int> RunAsync(SetupWizardOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        _yes = options.Yes;
        var exit = await RunStepsAsync(options, ct).ConfigureAwait(false);
        Close(options, exit);
        return exit;
    }

    /// <summary>A time-out inside a step (a slow board or program), not a caller that gave up.</summary>
    private static bool TimedOut(Exception e, CancellationToken ct) => e is OperationCanceledException && !ct.IsCancellationRequested;

    private static string Cause(Exception e) => e is OperationCanceledException ? "no answer in time" : e.Message;

    private void Step(string name)
    {
        _step++;
        _stepName = name;
        _stepFailed = false;
        console.Writer.WriteLine($"Step {_step} of {Steps}: {name}");
    }

    private void Fail(string cause, string fix)
    {
        console.Writer.WriteLine($"  {cause}");
        console.Writer.WriteLine($"  Fix: {fix}");
        _stepFailed = true;
    }

    private void EndStep(string result)
    {
        console.Writer.WriteLine($"  Result: {(_stepFailed ? "failed" : result)}");
        console.Writer.WriteLine();
        if (_stepFailed)
        {
            _failed.Add($"step {_step} ({_stepName})");
        }
    }

    /// <summary>The last lines: how it went, the next command and the guide.</summary>
    private void Close(SetupWizardOptions options, int exit)
    {
        var w = console.Writer;
        if (exit != 0)
        {
            w.WriteLine($"Setup did not finish: {string.Join(", ", _failed)} failed. The fix is under each step.");
            w.WriteLine("Next: run setup again:");
            w.WriteLine($"  {SetupCommand(_again ?? options)}");
        }
        else if (options.Unattended)
        {
            w.WriteLine("Setup finished. Without a terminal the client does not stay running.");
            w.WriteLine("Next: start the client and leave it running:");
            w.WriteLine($"  {Command("", options)}");
        }
        else
        {
            w.WriteLine("Setup finished.");
            w.WriteLine($"Next: open the local page: {backend.LocalPageUrl}");
        }

        w.WriteLine($"Guide: {SetupArguments.Docs}");
    }

    private static string Command(string rest, SetupWizardOptions options) =>
        "coordboard-client" + (rest.Length > 0 ? " " + rest : "") + (options.Config is { } config ? $" --config {Quoted(config)}" : "");

    private string SetupCommand(SetupWizardOptions options) =>
        Command($"setup {(options.Code ? "--code " : "")}--server {backend.Server ?? "https://board.example.com"} --project {backend.Project ?? "KEY"}"
                + (options.App is { } app ? $" --app {app}" : "")
                + (options.Folder is { } folder ? $" --folder {Quoted(folder)}" : "")
                + (options.Handle is { } handle ? $" --handle {handle}" : "")
                + (options.Move ? $" {SetupArguments.Move}" : "")
                + (options.Yes ? " --yes" : ""), options);

    private static string Quoted(string path) => path.Contains(' ', StringComparison.Ordinal) ? $"\"{path}\"" : path;

    private async Task<int> RunStepsAsync(SetupWizardOptions options, CancellationToken ct)
    {
        var w = console.Writer;

        w.WriteLine("coordboard-client setup");
        w.WriteLine($"  Config:  {backend.ConfigPath}");
        w.WriteLine($"  Port:    {backend.Port}");
        w.WriteLine($"  Server:  {backend.Server ?? "(not set)"}");
        w.WriteLine($"  Project: {backend.Project ?? "(not set)"}");
        var clis = await backend.DetectClisAsync(ct).ConfigureAwait(false);
        w.WriteLine("  CLIs:    " + string.Join(", ", clis.Select(c => c.Available ? $"{c.Name} {c.Version}".Trim() : $"{c.Name} (not found)")));
        w.WriteLine();

        Step("Local port");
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
                Fail($"Port not changed: {e.Message}", $"choose a free port: {Command("setup --port N", options)}");
            }
        }

        EndStep("ok");

        Step("Board and sign-in");
        var server = AskServer(options.Server ?? backend.Server ?? "");
        if (server.Length == 0)
        {
            Fail("A board server URL is required: pass --server or answer the question.",
                $"name the board: {Command("setup --server https://board.example.com --project KEY", options)}");
            EndStep("failed");
            return 2;
        }

        var project = AskProject(options.Project ?? backend.Project ?? "");
        if (project.Length == 0)
        {
            Fail("A project key is required: pass --project or answer the question.",
                $"name the project (the letters before a card's number): {Command($"setup --server {server} --project KEY", options)}");
            EndStep("failed");
            return 2;
        }

        var changed = !string.Equals(server, backend.Server, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(project, backend.Project, StringComparison.OrdinalIgnoreCase);
        await backend.ConfigureAsync(server, project, ct).ConfigureAwait(false);
        w.WriteLine($"  Board: {server} project {project}");
        var signedIn = await backend.IsSignedInAsync(ct).ConfigureAwait(false);
        var signInFix = $"check that {server} opens from this computer, then run setup again. Without a browser here, sign in with a code: "
                        + SetupCommand(options with { Code = true });
        var signInNow = AskYesNo("Sign in to coordboard now", defaultYes: !signedIn || changed);
        string? connectedAgent = null;
        if (signInNow)
        {
            try
            {
                var end = await backend.SignInAsync(options.Code, line => w.WriteLine("  " + line), ct).ConfigureAwait(false);
                connectedAgent = end.Agent;
                if (end.Ok)
                {
                    w.WriteLine("  Signed in and enrolled.");
                }
                else
                {
                    // CB-3795: the board answered, so its address is not what to look at.
                    var code = end.Way == ConnectWays.Code;
                    Fail(end.Problem ?? "Sign-in did not finish.", end.Way is null ? signInFix
                        : $"run setup again for a new {(code ? "code" : "page")}: " + SetupCommand(options with { Code = code }));
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.Net.Http.HttpRequestException or TimeoutException
                                          or Coordboard.Client.Server.ServerApiException || TimedOut(e, ct))
            {
                Fail($"Sign-in failed: {Cause(e)}", signInFix);
            }
        }

        EndStep(signInNow ? "ok" : signedIn ? "ok, signed in already" : "skipped, not signed in");

        // Detection for all six apps, with an optional install for the missing ones.
        Step("Agent CLIs");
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
                if (result.Ok)
                {
                    w.WriteLine($"  {cli.Name}: {result.Outcome}: {result.Detail}");
                }
                else
                {
                    Fail($"{cli.Name}: {result.Outcome}: {result.Detail}", InstallFix(cli));
                }

                if (result.SignIn is { Length: > 0 } instruction && result.Ok)
                {
                    w.WriteLine($"  Sign in: {instruction}");
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.Net.Http.HttpRequestException || TimedOut(e, ct))
            {
                Fail($"{cli.Name}: install failed: {Cause(e)}", InstallFix(cli));
            }
        }

        clis = await backend.DetectClisAsync(ct).ConfigureAwait(false);
        w.WriteLine("  After: " + string.Join(", ", clis.Select(c => c.Available ? $"{c.Name} {c.Version}".Trim() : $"{c.Name} (not found)")));
        EndStep(clis.Any(c => c.Available) ? "ok" : "none found: install one before an agent can work");

        // App, folder and handle through AgentSetupService.
        Step("Agent");
        var apps = await backend.DetectAppsAsync(ct).ConfigureAwait(false);
        var appKeys = apps.Count > 0 ? apps.Select(a => a.Key).ToList() : AgentApps.Known.Select(a => a.Key).ToList();
        var defaultApp = options.App is { Length: > 0 } wanted
            ? AgentApps.Find(wanted)?.Key ?? wanted
            : apps.FirstOrDefault(a => a.Found && McpConfigWriter.SetupRefusal(AgentApps.Find(a.Key)!) is null)?.Key
              ?? apps.FirstOrDefault(a => a.Found)?.Key ?? appKeys.FirstOrDefault() ?? "claude-code";
        var app = AskApp(appKeys, defaultApp);
        var folder = AskFolder(options.Folder ?? backend.DefaultFolder);
        // CB-2704: the folder's agent is set up again. A second one could not work there: the folder has one MCP setting for the app.
        var known = backend.AgentIn(app, folder);
        var offered = options.Handle ?? connectedAgent ?? known; // CB-3675: the sign-in made it
        var handle = Ask(offered is null ? "Agent handle (empty: the next free)" : "Agent handle", offered ?? "").Trim();
        NameInCommand(handle);
        var setUp = AskYesNo("Set up this agent now", defaultYes: true);
        if (setUp)
        {
            try
            {
                var installed = clis.FirstOrDefault(c => string.Equals(c.Cli, app, StringComparison.OrdinalIgnoreCase) || string.Equals(DefaultAdapters.NormalizeApp(c.Name), app, StringComparison.OrdinalIgnoreCase));
                if (installed is { Available: false })
                {
                    w.WriteLine($"  Note: {installed.Name} was not found on PATH; the agent is set up and its CLI can be installed or its path set later.");
                }

                var result = await backend.SetupAgentAsync(new AgentSetupRequest(app, folder, string.IsNullOrWhiteSpace(handle) ? null : handle, options.Move), ct).ConfigureAwait(false);
                NameInCommand(result.Handle);
                w.WriteLine(string.Equals(result.Handle, known, StringComparison.OrdinalIgnoreCase)
                    ? $"  {result.Handle} ({result.App}) works in this folder already: kept. Folder: {result.Folder}"
                    : $"  Agent {result.Handle} ({result.App}) in {result.Folder}");
                w.WriteLine($"  MCP setting: {result.ConfigFile}");
                if (!backend.HasInstructions(result.Folder)
                    && AskYesNo($"Create starter {WorkGuidance.FileName} with work rules for fewer permission questions", defaultYes: true))
                {
                    if (await backend.WriteStarterInstructionsAsync(result.Folder, result.App, ct).ConfigureAwait(false) is { } created)
                    {
                        w.WriteLine($"  Instructions: {created}");
                    }
                }

                if (result.Test.Ok)
                {
                    w.WriteLine($"  Connection test: ok: {result.Test.Detail}");
                }
                else
                {
                    Fail($"Connection test: failed: {result.Test.Detail}",
                        $"start the client ({Command("", options)}), then check it in a second terminal: {Command("doctor", options)}");
                }
            }
            catch (AgentHomedElsewhereException e)
            {
                Fail(e.Home is { } home
                        ? $"Agent setup failed: {e.Handle} belongs to the computer {home}{(e.Attached ? " and is working there now" : "")}."
                        : $"Agent setup failed: {e.Handle} exists already and has no computer yet.",
                    $"use another --handle, or take it over: {SetupCommand(options with { Handle = e.Handle, Move = true })}");
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or Coordboard.Client.Server.ServerApiException
                                          || TimedOut(e, ct))
            {
                if (handle.Length == 0) NameInCommand(backend.AgentIn(app, folder)); // made on the board before the step failed
                Fail($"Agent setup failed: {Cause(e)}", _failed.Count > 0
                    ? $"first fix {_failed[^1]}, then run setup again"
                    : "correct what the message names, then run setup again");
            }
        }

        EndStep(setUp ? "ok" : "skipped");

        // Launchers next to the client.
        Step("Launchers");
        var writeLaunchers = AskYesNo("Write the coordboard and cb launchers", defaultYes: true);
        if (writeLaunchers)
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
                Fail($"Launchers not written: {e.Message}",
                    "move the named file away, or let the client replace it: coordboard-client aliases --force. coordboard-client itself works without them");
            }
        }

        EndStep(writeLaunchers ? "ok" : "skipped");

        Step("Check");
        var checkResult = "ok";
        try
        {
            var doctor = await backend.RunDoctorAsync(ct).ConfigureAwait(false);
            if (doctor.Healthy)
            {
                w.WriteLine("Doctor: healthy.");
            }
            else
            {
                checkResult = $"done, {doctor.Lines.Count} finding(s) to look at";
                w.WriteLine($"Doctor: {doctor.Lines.Count} finding(s); run `{Command("doctor", options)}` while the client runs for details and fixes.");
                foreach (var line in doctor.Lines)
                {
                    w.WriteLine("  " + line);
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException || TimedOut(e, ct))
        {
            Fail($"Doctor check failed: {Cause(e)}", $"start the client ({Command("", options)}), then run {Command("doctor", options)} in a second terminal");
        }

        EndStep(checkResult);
        w.WriteLine("Summary:");
        w.WriteLine($"  Config:  {backend.ConfigPath}");
        w.WriteLine($"  Port:    {port}");
        w.WriteLine($"  Server:  {server}");
        w.WriteLine($"  Project: {project}");
        if (!options.Unattended)
        {
            w.WriteLine($"  Local page: {backend.LocalPageUrl}");
        }

        w.WriteLine();
        return _failed.Count == 0 ? 0 : 1;

        // The command to run again names the agent, with its app and folder: these can come from an answer or a default.
        void NameInCommand(string? agent)
        {
            if (!string.IsNullOrEmpty(agent) && agent != options.Handle) _again = options with { App = app, Folder = folder, Handle = agent };
        }

        string InstallFix(SetupCli cli) =>
            $"install {cli.Name} yourself, then run setup again; if it is installed already, name it: {Command($"cli set-path {cli.Cli} <path>", options)}";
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
            _inputEnded = true;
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
                _inputEnded = true;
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
    private bool _inputEnded;

    /// <summary>CB-2610: nobody answers (--yes, or the input ended): a question asked again would be asked for ever.</summary>
    private bool NobodyAnswers => _yes || _inputEnded;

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
            if (NobodyAnswers)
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
            if (NobodyAnswers)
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
            if (NobodyAnswers)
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
            if (NobodyAnswers)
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
            if (NobodyAnswers)
            {
                return Path.GetFullPath(defaultFolder);
            }
        }
    }
}
