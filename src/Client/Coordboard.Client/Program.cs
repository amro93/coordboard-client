using Coordboard.Client;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Server;
using Coordboard.Client.Security;

// CB-2086: the update helper starts the new build with its output going to client-serve.log and asks for timestamps,
// so a failed start and the rolled-back restart can be told apart; the variable is cleared so children never inherit it.
if (Environment.GetEnvironmentVariable(Coordboard.Client.Update.SystemUpdateProcesses.ServeLogTimestampVariable) is { Length: > 0 })
{
    Environment.SetEnvironmentVariable(Coordboard.Client.Update.SystemUpdateProcesses.ServeLogTimestampVariable, null);
    Console.SetOut(new Coordboard.Client.Update.TimestampedWriter(Console.Out));
    Console.SetError(new Coordboard.Client.Update.TimestampedWriter(Console.Error));
}

const string StopRunning = "stop the running client (Ctrl+C in its window), then run setup again";
var (command, rest) = args.Length > 0 && !args[0].StartsWith('-') ? (args[0], args[1..]) : ("serve", args);
var explicitConfig = Option(rest, "--config");
var configPath = explicitConfig ?? ConfigStore.DefaultPath();

// CB-728: the trampoline. When the build pointer next to client.json names another build folder, run that build's exe with
// the same arguments and console, so start scripts, MCP settings and terminal tabs that name an older exe need no edit.
// The variable is cleared at once, so the processes this client starts (agents, their MCP servers) trampoline again.
var noTrampoline = Environment.GetEnvironmentVariable(Coordboard.Client.Update.ClientBuilds.NoTrampolineVariable) is { Length: > 0 };
Environment.SetEnvironmentVariable(Coordboard.Client.Update.ClientBuilds.NoTrampolineVariable, null);
if (Coordboard.Client.Update.ClientBuilds.TrampolineTarget(
        Coordboard.Client.Update.ClientBuilds.Read(Coordboard.Client.Update.ClientBuilds.PathFor(configPath)),
        AppContext.BaseDirectory,
        noTrampoline || command is Coordboard.Client.Agents.GracefulStop.HelperCommand or Coordboard.Client.Update.UpdateApplier.HelperCommand
            or Coordboard.Client.Update.ClientRestarter.HelperCommand or AgentWindowCommand.HelperCommand
            || !IsClientExe(Environment.ProcessPath),
        File.Exists) is { } activeExe)
{
    return Coordboard.Client.Update.ClientBuilds.Run(activeExe, args);
}

if (VersionCommand.IsVersionRequest(args))
{
    return VersionCommand.Execute(Console.Out);
}

Coordboard.Client.Update.ClientUpdateContext.StartDirectory = Environment.CurrentDirectory;
if (explicitConfig is not null && command is "run" or "link" or "doctor" or "wait" or "status" && !File.Exists(configPath))
{
    Console.Error.WriteLine($"client.json not found at {Path.GetFullPath(configPath)}");
    return 2;
}

// CB-2611: a broken client.json or a settings folder that can't be used ends with one plain line and exit 2, in every
// command that reads the settings (help, the helpers and the skill/alias writers do not read them).
if (command is not ("help" or "--help" or "-h" or "skills" or "aliases" or "board-ack" or "board-context"
        or Coordboard.Client.Agents.GracefulStop.HelperCommand or Coordboard.Client.Update.UpdateApplier.HelperCommand
        or Coordboard.Client.Update.ClientRestarter.HelperCommand or AgentWindowCommand.HelperCommand)
    && SettingsProblem.Find(configPath, command) is { } settingsProblem)
{
    Console.Error.WriteLine(settingsProblem);
    return 2;
}

switch (command)
{
    case "run":
        return await RunCommand.ExecuteAsync(rest, new ConfigStore(configPath));
    case "mcp":
        // SOP 05 step 5: a stdio MCP server for an app the PO runs (stdout is the protocol; logs go to stderr).
        return await McpStdioCommand.ExecuteStdioAsync(rest, new ConfigStore(configPath), Console.Error);
    case "link":
        return await Coordboard.Client.Setup.LinkCommand.ExecuteAsync(rest, new ConfigStore(configPath), configPath, Option(rest, "--config") is not null);
    case "doctor":
        // CB-368: check this device's agents, launchers, bridges and connection (the running client does the work).
        return await Coordboard.Client.Doctor.DoctorCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "status":
        // CB-528: how each agent runs here, the run going now and its last runs.
        return await StatusCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "alerts":
        // CB-681: R1-R10 from the running client, with runbook links; exit 1 when one is firing.
        return await AlertsCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "acp-check":
        // CB-1202: check now which agents speak ACP v1 and tell the board (the running client does the work).
        return await AcpCheckCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "skills":
        return Coordboard.Client.Setup.LinkCommand.InstallSkills(rest);
    case "aliases":
        // Short launchers coordboard and cb next to the executable (or --dir), for the folders people keep on PATH.
        return Coordboard.Client.Setup.CommandAliases.ExecuteAsync(rest, Console.Out, Console.Error);
    case "remove":
        return await RemoveProjectAsync(rest, new ConfigStore(configPath));
    case "wait":
        // CB-428: an attached session's waiter: blocks until new work for the agent, prints the [board] line, exits 0.
        return await WaitCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "kilo-session":
        // CB-545: an interactive Kilo session the board wakes with a prompt (kilo serve + kilo attach in this terminal).
        return await KiloSessionCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "board-ack":
        // CB-499: supervised CLI helper for agents without MCP.
        return await BoardHelpersCommand.ExecuteAckAsync(rest, Console.Out, Console.Error);
    case "board-context":
        // CB-499: supervised CLI helper for agents without MCP.
        return await BoardHelpersCommand.ExecuteContextAsync(rest, Console.Out, Console.Error);
    case AgentWindowCommand.HelperCommand:
        // CB-2635 (hidden): an agent's window on Windows: names this console after the agent and runs the app in it.
        return AgentWindowCommand.Execute(rest);
    case Coordboard.Client.Agents.GracefulStop.HelperCommand:
        // CB-498 (hidden): Ctrl-Break to an agent's process group, from outside the client's console (Windows).
        return Coordboard.Client.Agents.GracefulStop.RunHelper(rest);
    case Coordboard.Client.Update.UpdateApplier.HelperCommand:
        // CB-728 (hidden): run from the new build: wait for the old client, switch builds, start it, roll back if it fails.
        return await Coordboard.Client.Update.UpdateApplier.RunHelperAsync(rest);
    case Coordboard.Client.Update.ClientRestarter.HelperCommand:
        // CB-725 (hidden): the board's "Restart client": wait for this client to stop, then start it again the same way.
        return await Coordboard.Client.Update.ClientRestarter.RunHelperAsync(rest);
    case "update":
        // CB-728: update the running client from the board's build feed (the console's Update button does the same).
        return await UpdateCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "cli":
        // CB-655: the per-CLI path setting (validated with --version before it is saved).
        return await CliCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "headless-rules":
        // CB-2304 (review item 1): show the command rules for headless Claude agents; approve (typed yes, in a terminal) or revoke them.
        return await HeadlessRulesCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "card-commands":
        // CB-3067: the commands from the board that may run on this computer: show them, allow a card's (typed yes, in a terminal) or take the yes back.
        return await CardCommandsCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "merge-key":
        // CB-676: the client merge worker's push credential and off-by-default switch (off unless the board names this device).
        return await MergeKeyCommand.ExecuteAsync(rest, new ConfigStore(configPath), Console.Out, Console.Error);
    case "help" or "--help" or "-h":
        Console.WriteLine("""
            coordboard (cb, coordboard-client)     run the client (MCP proxy, agent host, local UI on 127.0.0.1:7788)
            coordboard-client --version            print the client's version and exit (same as -v and version);
                                                   an unknown option prints an error and starts nothing
            coordboard-client aliases [--dir DIR] [--force]
                                                   write the coordboard and cb launchers next to the client exe (or in
                                                   DIR), never replacing a different file unless --force; says whether
                                                   the folder is on PATH
            coordboard-client serve --port N       listen on another local port (1024-65535; saved in client.json; also
                                                   accepted by connect and setup)
            coordboard-client setup [--server URL --project KEY] [--port N] [--app APP --folder DIR --handle NAME [--move]] [--yes]
                                                   terminal setup wizard: current state, port, server/project with browser
                                                   sign-in, CLI detection for all six apps with an optional install,
                                                   agent app/folder/handle, launchers, doctor check, summary with the
                                                   local page link; --yes takes the defaults without asking; --move
                                                   takes an agent another computer has. Without a terminal it ends by
                                                   itself: exit code 0 when every step worked, else not 0
            coordboard-client connect --server URL --project KEY [--tenant T] [--name "Office PC"] [--app APP]
                                                   set server/project, sign in in the browser (SSO), enrol this device
                                                   (a project admin's device is approved at once), then choose the agent
                                                   app and the repository folder in the local page that opens.
                                                   The new agent gets the app you name with --app, else the first
                                                   agent app found on this computer (it says which)
            coordboard-client connect --add --server URL --project KEY [--tenant T]
                                                   serve one more project from this client (its own device, sign-in,
                                                   agents and tokens; run slots and usage pauses are shared per machine)
            coordboard-client remove --project KEY stop serving a project added with --add: its keys and agents are
                                                   deleted on this machine, the other projects keep running
            coordboard-client enroll ...           the same as connect
            An agent of another project is named PROJECT/handle in run, mcp and link; doctor takes --project KEY.
            coordboard-client run <handle> [--takeover [--force]] -- <command> [args]
                                                   start an agent by hand with COORDBOARD_AGENT_TOKEN / COORDBOARD_MCP_URL set
            coordboard-client link <handle> --app claude|kilo|antigravity|codex|opencode|goose [--folder DIR] [--force]
                                                   connect an app you run to the board as that agent (board-connect):
                                                   writes its MCP setting to run `coordboard-client mcp <handle>`
                                                   and records the folder as the agent's work folder here when it has
                                                   none (--force replaces a different one). Run it in the
                                                   agent's own worktree: a repository's main checkout is refused
                                                   when it has worktrees (--force links it anyway). The app
                                                   also becomes the agent's app on the board
            coordboard-client mcp <handle>         the stdio MCP server those settings start (attaches through the client)
            coordboard-client wait <handle> [--project KEY] [--seconds N | --follow]
                                                   wait until the board has new work for an attached agent, print the
                                                   [board] line and exit (run it in the background before ending a turn);
                                                   --follow stays attached the whole session and prints one line per wake
                                                   (run it under a monitor: the agent never shows as gone while it works)
            coordboard-client kilo-session <handle> [--port N] [--project KEY] [--kilo PATH]
                                                   run an interactive Kilo session (kilo serve + attach here) that the
                                                   board wakes with a prompt when there is new work (no board_wait loop)
            coordboard-client board-context        read the current card context (for supervised CLIs without MCP)
            coordboard-client cli set-path <cli> <path>
                                                   set a CLI's executable path after checking it runs --version
            coordboard-client cli clear-path <cli>
                                                   drop the setting and fall back to PATH/detection
            coordboard-client cli install <cli>    install a missing CLI after the PO approves on the board (needs the client running)
            coordboard-client cli status           which path each agent CLI uses on this machine
            coordboard-client headless-rules show  the command rules for headless Claude agents, in full, and each agent's state
            coordboard-client headless-rules approve
                                                   the sponsor's yes, typed in a terminal on this device: writes the rules for
                                                   the Claude agents here and for those added later (refused without a terminal)
            coordboard-client headless-rules approve-project [--project KEY]
                                                   the same yes for one project's whole list, with the commands and the reading
                                                   its .coordboard/agent-commands.json asks for
            coordboard-client headless-rules revoke  stop further writes and list the rule files that remain
            coordboard-client headless-rules read-folder <folder> [--remove]
                                                   let Claude agents read a folder beside their own work copies without asking
            coordboard-client card-commands show [--project KEY]
                                                   the commands from the board that may run on this computer, and the cards
                                                   that wait for your yes
            coordboard-client card-commands approve <CARD> | --merge [--project KEY]
                                                   the owner's yes, typed in a terminal on this computer, to the exact text of a
                                                   card's build, test and acceptance commands, or of the project's merge commands
                                                   (refused without a terminal; needs the client running)
            coordboard-client card-commands revoke [--project KEY]
                                                   take the yes back: no command from the board runs here until you approve again
            coordboard-client merge-key generate [--project KEY] [--handle NAME]
                                                   create the merge push credential in the OS store and print the token once
            coordboard-client merge-key set-handle --handle NAME [--project KEY]
                                                   use the handle the project admin registered on the board
            coordboard-client merge-key enable|disable [--project KEY]
                                                   turn the client merge worker on or off (off by default)
            coordboard-client merge-key set-workdir --dir DIR [--project KEY]
                                                   the project checkout merges run in (default: the first agent folder)
            coordboard-client merge-key status [--project KEY]
            coordboard-client board-ack --outcome done|blocked --summary "..."
                                                   acknowledge the supervised turn (for CLIs without MCP)
            coordboard-client acp-check [<handle>] check now whether each agent here (or one) speaks ACP v1 and record it
                                                   on the board (MCP-only when not, with the reason)
            coordboard-client doctor [--json]      check this device: agents, launchers, bridges, sessions, connection
            coordboard-client doctor --fix         also fix what the client owns (its runs, loop counters, re-sync),
                                                   each verified; everything else is only reported
            coordboard-client doctor --fix --yes   also run the fixes that ask first (stray board servers in
                                                   Antigravity's global MCP config; a .bak copy is kept)
            coordboard-client doctor restart <handle> [--yes] [--pid N]
                                                   stop the agent's app and start it again on the same conversation
                                                   (claude --resume / kilo --session), then check it attached; without
                                                   --yes it only says what it would do
            coordboard-client status [<handle>]    how each agent runs here (headless or attached), its run now and its last runs
            coordboard-client alerts [--all] [--json]
                                              the supervisor alerts R1-R10 with their runbook links (exit 1 when one fires)
            coordboard-client update               update the running client from the board's build: it checks the
                                                   download, stops, starts the new build in a new window with the same
                                                   agents on their conversations, and goes back to this build if the
                                                   new one does not start (the board shows which)
            coordboard-client skills install       install the board-connect skill for Claude Code, Kilo Code, Antigravity
            Options: --config <path to client.json> (default: per-user app data folder)
            """);
        return 0;
}

// CB-2083: an unknown option (`coordboard-client --bogus`) is refused before anything starts or is saved; it used to
// start a client on the default client.json.
if (command is "serve" && ServeOptions.FirstUnknown(rest) is { } unknownOption)
{
    Console.Error.WriteLine($"Unknown option '{unknownOption}'. Try coordboard-client help.");
    return 2;
}

// CB-2610: setup too. Its refusals say how to fix them and name the guide, for people and for AI agents.
if (command is "setup" && Coordboard.Client.Setup.SetupArguments.Problem(rest) is { } setupProblem)
{
    return Refuse(command, setupProblem, "correct it and run setup again; coordboard-client help lists the options");
}

var store = new ConfigStore(configPath);
// Every other command returned above: refuse an unknown one before --port can change the saved port.
if (command is not ("serve" or "setup" or "connect" or "enroll"))
{
    Console.Error.WriteLine($"Unknown command '{command}'. Try coordboard-client help.");
    return 2;
}

// A client already running on the configured port keeps it: --port with another port would start a second client on the
// same client.json (both driving the same agents and device), so it is refused until that client stops.
if (Coordboard.Client.Setup.PortOption.TryRead(rest, out var wantedPort, out _) && wantedPort is { } wanted && wanted != store.LocalPort
    && !Coordboard.Client.Setup.PortOption.IsFree(store.LocalPort)
    && await Coordboard.Client.Setup.PortOption.IsCoordboardClientAsync(store.LocalPort))
{
    return Refuse(command, $"coordboard-client is already running on port {store.LocalPort}: stop it before moving it to port {wanted}.", StopRunning);
}

// The local port can be given to serve and connect (and setup): validated, refused when another program uses it, then saved.
var portBeforeStart = store.Current.Port;
var portOption = await Coordboard.Client.Setup.PortOption.ApplyAsync(store, rest);
if (!portOption.Ok)
{
    return Refuse(command, portOption.Error!, "choose a free port from 1024 to 65535: coordboard-client setup --port N");
}

var autoSignIn = false;
string? signInProject = null;
string? signInApp = null; // CB-2364: connect --app
if (command is "connect" or "enroll")
{
    var server = Option(rest, "--server");
    var project = Option(rest, "--project");
    var add = rest.Contains("--add");
    if (server is null || (project is null && (add || command is "enroll")))
    {
        Console.Error.WriteLine($"{command} needs --server URL{(command is "enroll" || add ? " and --project KEY" : "")}.");
        return 2;
    }

    if (!Uri.TryCreate(server, UriKind.Absolute, out var serverUri) || serverUri.Scheme is not ("http" or "https"))
    {
        Console.Error.WriteLine("--server must be the board's http(s) address, e.g. https://board.example.com.");
        return 2;
    }

    // CB-2364: an unknown app is refused before the sign-in too.
    signInApp = Option(rest, "--app");
    if (rest.Contains("--app") && (signInApp is null || Coordboard.Client.Setup.AgentApps.Find(signInApp) is null))
    {
        Console.Error.WriteLine($"--app must be one of: {string.Join(", ", Coordboard.Client.Agents.AgentAppCatalog.Default.All.Select(a => a.LinkArgument))}.");
        return 2;
    }

    // CB-1568: refuse a malformed project key before the sign-in, not with a 403 after it.
    if (project is not null && Coordboard.Client.Setup.ProjectKey.Problem(project) is { } keyProblem)
    {
        Console.Error.WriteLine(keyProblem);
        return 2;
    }

    if (project is not null) project = Coordboard.Client.Setup.ProjectKey.Normalize(project);
    var current = store.Current;
    var sameProject = project is not null && string.Equals(current.Project, project, StringComparison.OrdinalIgnoreCase);
    if (add && !sameProject && current.Projects.Any(p => string.Equals(p.Project, project, StringComparison.OrdinalIgnoreCase)))
    {
        Console.WriteLine($"This client already serves {project}.");
    }
    else if (add && current.IsConfigured && !sameProject)
    {
        // CB-342: one more project in the same client (its own enrolment), the others keep running.
        if (Coordboard.Client.Local.ProjectsApi.Add(store, server, project!, Option(rest, "--tenant"), Option(rest, "--name")) is { } refused)
        {
            Console.Error.WriteLine(refused);
            return 2;
        }

        Console.WriteLine($"{project} added: this client now serves {string.Join(", ", new[] { current.Project! }.Concat(store.Current.Projects.Select(p => p.Project!)))}.");
    }
    else if (current.IsConfigured && project is not null && !sameProject)
    {
        // CB-342: connecting another project never replaces the one this client serves.
        Console.Error.WriteLine($"This client already serves project {current.Project}. To serve {project} too, from the same client:");
        Console.Error.WriteLine($"  coordboard-client connect --add --server {server} --project {project}{(Option(rest, "--tenant") is { } tn ? $" --tenant {tn}" : "")}");
        return 2;
    }
    else
    {
        store.Update(c =>
        {
            c.Server = server.TrimEnd('/');
            if (project is not null) c.Project = project;
            c.Tenant = Option(rest, "--tenant") ?? c.Tenant;
            c.DeviceName = Option(rest, "--name") ?? c.DeviceName;
        });
    }

    signInProject = project ?? (store.Current.IsConfigured ? store.Current.Project : null);
    autoSignIn = true;
}
else if (command is not ("serve" or "setup"))
{
    Console.Error.WriteLine($"Unknown command '{command}'. Try coordboard-client help.");
    return 2;
}

// CB-1255: the client keeps its keys in the OS credential store: check the store it will use first, and say what is
// missing (the helper CLI, an unlocked keyring) instead of failing with an error trace on the first key write.
var startupCredentials = CredentialVault.ForCurrentOs();
if (await startupCredentials.CheckAsync() is { } storeProblem)
{
    return Refuse(command, storeProblem, "install or unlock what is named above, then run setup again");
}

// CB-1255: one client per config. The instance lock (held until this process ends) stops two starts at once; the port
// check still catches another program on the port. A second start prints the running client's page link (the page secret
// is stable) and exits.
using var instanceLock = Coordboard.Client.Hosting.ClientInstanceLock.TryAcquire(configPath, Coordboard.Client.Hosting.ClientInstanceLock.DefaultWait);
if (instanceLock is not null)
{
    // CB-3462: this process holds the lock now, so an entry still there is one a crashed client left behind.
    Coordboard.Client.Hosting.ListeningPort.Discard(configPath);
}

if (instanceLock is null || !Coordboard.Client.Setup.PortOption.IsFree(store.LocalPort))
{
    // A client that holds the lock may still be starting: give it time to answer on its port.
    var answers = await Coordboard.Client.Setup.PortOption.IsCoordboardClientAsync(store.LocalPort);
    for (var i = 0; !answers && instanceLock is null && i < 15; i++)
    {
        await Task.Delay(TimeSpan.FromSeconds(1));
        answers = await Coordboard.Client.Setup.PortOption.IsCoordboardClientAsync(store.LocalPort);
    }

    if (!answers)
    {
        return Refuse(command, instanceLock is null
            ? $"Another coordboard-client runs with {configPath} (it holds {Coordboard.Client.Hosting.ClientInstanceLock.PathFor(configPath)}) but does not answer on port {store.LocalPort}. Stop it, then start again."
            : $"Port {store.LocalPort} on 127.0.0.1 is used by another program. Stop it, or set \"port\" in {configPath}.",
            "stop the program that is named, or choose a free port: coordboard-client setup --port N");
    }

    var running = new LocalAdmin(await LocalAdmin.LoadOrCreatePageSecretAsync(startupCredentials));
    Console.WriteLine($"coordboard-client is already running on http://127.0.0.1:{store.LocalPort}.");
    Console.WriteLine($"Open the local UI: {running.SignInLink(store.LocalPort)}");
    if (command is "connect" or "enroll")
    {
        Console.WriteLine("The project is saved in client.json; the running client picks it up. Sign in for it on the local page.");
    }
    else if (command is "setup")
    {
        // CB-2610: nothing was set up, so this is no success.
        return Refuse(command, "Setup did nothing: it needs to start the client itself, and one is running already.", StopRunning + ", or finish on the local page above");
    }

    return 0;
}

// CB-1968: secrets an older build stored get their new name too. CB-2926: the old names stay, another client may read them.
CredentialNameMove.Report(await startupCredentials.CopyOldNamesAsync(CredentialNameMove.NamesOf(store.Current)),
    "stored under its new name", "could not be stored under its new name, still read by its old one", Console.WriteLine);

// The page secret and per-port CLI secret are loaded once, asynchronously, and passed through ClientOverrides.Admin. Only
// under the instance lock: a client that is just stopping on this port has deleted its CLI secret by then.
var startupAdmin = await LocalAdmin.LoadOrCreateAsync(startupCredentials, store.Current.Port);

// CB-2086: the update helper leaves a one-time token for the build it starts; take it only after the instance lock, so
// a start that finds this client already running never consumes it.
var updateReadyToken = Coordboard.Client.Update.UpdateReady.Take(configPath);
var app = ClientApp.Build([], new ClientOverrides { Config = store, Admin = startupAdmin, CredentialStore = startupCredentials, UpdateReadyToken = updateReadyToken });
store.Watch();
// CB-3462: a --port that moved the saved port is in the client's log, like every later change of it.
app.Services.GetRequiredService<Coordboard.Client.Setup.PortChangeLog>().StartedWith(portBeforeStart);
var admin = startupAdmin;
var credentials = startupCredentials;
var port = store.ListeningOn ?? store.Current.Port;
var cliKey = CredentialKeys.CliSecret(port);

app.Lifetime.ApplicationStarted.Register(() =>
{
    // CB-3462: the other commands (mcp, run, wait, doctor ...) find this client here, whatever client.json says later.
    if (Coordboard.Client.Hosting.ListeningPort.Write(configPath, port, Environment.ProcessId, DateTimeOffset.UtcNow) is { } notWritten)
    {
        Console.Error.WriteLine($"Could not write {Coordboard.Client.Hosting.ListeningPort.PathFor(configPath)} ({notWritten}): other commands look for the client on the port in client.json.");
    }

    Console.WriteLine($"coordboard-client listening on http://127.0.0.1:{port} (config: {configPath})");
    Console.WriteLine($"Open the local UI: {admin.SignInLink(port)}");
    if (autoSignIn)
    {
        _ = Task.Run(async () =>
        {
            // CB-2168 / CB-2137: device authorization like a TV app: print a URL and short code, wait for approval in
            // any browser, then enrol this device and home the agent the board just created (no manual agent creation).
            try
            {
                var services = signInProject is not null && !string.Equals(signInProject, store.Current.Project, StringComparison.OrdinalIgnoreCase)
                    ? app.Services.GetRequiredService<Coordboard.Client.Hosting.Enrolments>().ServicesOf(signInProject) ?? app.Services
                    : app.Services;
                var signIn = services.GetRequiredService<SignInService>();
                var prompt = await signIn.BeginDeviceAsync(signInProject, store.Current.DeviceName, CancellationToken.None);
                Console.WriteLine("Open this URL in any browser on any device to approve this computer:");
                Console.WriteLine($"  {prompt.VerificationUri}");
                Console.WriteLine($"Enter this code: {prompt.UserCode}");
                if (!string.IsNullOrWhiteSpace(prompt.VerificationUriComplete))
                {
                    Console.WriteLine($"Or open this link: {prompt.VerificationUriComplete}");
                }

                Console.WriteLine("Waiting for the board approval...");
                var result = await signIn.WaitDeviceAsync(prompt, m => Console.WriteLine($"  {m}"), CancellationToken.None);
                var cfg = services.GetRequiredService<ConfigStore>();
                var project = result.Project ?? signInProject ?? cfg.Current.Project
                    ?? throw new InvalidOperationException("The board approval did not link a project to this computer.");
                if (cfg.EnrolmentKey is null && !string.Equals(cfg.Current.Project, project, StringComparison.OrdinalIgnoreCase))
                {
                    cfg.Update(c => c.Project = project);
                }

                var device = services.GetRequiredService<DeviceService>();
                var log = services.GetRequiredService<ActivityLog>();
                if (cfg.Current.DeviceId is null || device.Status is DeviceStatuses.NotEnrolled or DeviceStatuses.SignedOut or DeviceStatuses.NotConfigured)
                {
                    await device.EnrollAsync(CancellationToken.None);
                }

                if (result.Agent is { Length: > 0 } agent)
                {
                    if (cfg.Current.DeviceId is not { } deviceId)
                    {
                        throw new InvalidOperationException("The board did not return a device id for this computer.");
                    }

                    var api = services.GetRequiredService<IServerApi>();
                    var access = await signIn.GetAccessTokenAsync(CancellationToken.None);
                    await api.CallToolAsync(access, project, "agent_save", new { handle = agent, home_device = deviceId.ToString() }, CancellationToken.None);
                    log.Write(LogKinds.Info, agent, "linked by device sign-in; homed on this device");
                    Console.WriteLine($"Connected: project {project}, agent {agent} created by the board and linked to this computer.");
                    foreach (var line in await services.GetRequiredService<Coordboard.Client.Setup.SignInAgentApp>().ChooseAsync(agent, signInApp, CancellationToken.None))
                    {
                        Console.WriteLine(line);
                    }
                }
                else
                {
                    Console.WriteLine($"Signed in to project {project}; no agent was linked (the approving account has no project access).");
                }

                services.GetRequiredService<ClientWorker>().Kick();
            }
            catch (Exception e) when (e is DeviceSignInException or InvalidOperationException or ServerApiException or HttpRequestException or IOException)
            {
                Console.Error.WriteLine($"Device sign-in failed: {e.Message}");
            }
        });
    }
});

if (command is "setup")
{
    // The terminal wizard (sop-v2/15): the local API listens while it runs so browser sign-in can finish its callback.
    var setupConsole = new Coordboard.Client.Setup.ConsoleSetupConsole();
    // CB-2610: with nobody at a terminal (an AI agent, a script) nothing would ever stop the client: it ends with the
    // wizard's exit code. With --yes a redirected output is enough, because then no answer is read either.
    var unattended = Console.IsInputRedirected || (rest.Contains("--yes") && Console.IsOutputRedirected);
    try
    {
        await app.StartAsync();
        var backend = new Coordboard.Client.Setup.ClientSetupBackend(app.Services, store, port);
        var options = new Coordboard.Client.Setup.SetupWizardOptions(
            Server: Option(rest, "--server"),
            Project: Option(rest, "--project"),
            App: Option(rest, "--app"),
            Folder: Option(rest, "--folder"),
            Handle: Option(rest, "--handle"),
            Yes: rest.Contains("--yes"),
            Move: rest.Contains(Coordboard.Client.Setup.SetupArguments.Move),
            Unattended: unattended,
            Config: explicitConfig);
        var exit = await new Coordboard.Client.Setup.SetupWizard(setupConsole, backend).RunAsync(options);
        if (exit >= 2 || unattended)
        {
            // A hard failure (no server or project): nothing to finish on the local page. Without a terminal: always.
            await app.StopAsync();
            return exit;
        }

        // A soft failure (sign-in not finished, a CLI or the agent test failed) is finished on the local page the summary
        // just linked, so the client keeps running for it.
        Console.WriteLine(exit == 0
            ? "coordboard-client is running. Press Ctrl+C to stop."
            : "The client keeps running, so you can also finish on the local page. Press Ctrl+C to stop.");
        await app.WaitForShutdownAsync();
        return exit;
    }
    finally
    {
        await credentials.DeleteAsync(cliKey);
        Coordboard.Client.Hosting.ListeningPort.Clear(configPath, Environment.ProcessId);
    }
}

try
{
    await app.RunAsync();
}
finally
{
    await credentials.DeleteAsync(cliKey);
    Coordboard.Client.Hosting.ListeningPort.Clear(configPath, Environment.ProcessId);
}

return 0;

// CB-2610: a refusal before anything started. For setup it also says how to fix it and names the guide.
static int Refuse(string command, string cause, string fix)
{
    Console.Error.WriteLine(cause);
    if (command is "setup")
    {
        Console.Error.WriteLine($"Fix: {fix}");
        Console.Error.WriteLine($"Guide: {Coordboard.Client.Setup.SetupArguments.Docs}");
    }

    return 2;
}

// CB-342: remove --project KEY: stop serving a project added with connect --add. A running client stops it and deletes its
// keys and agents when it sees client.json change; when no client runs, they are deleted here.
static async Task<int> RemoveProjectAsync(string[] rest, ConfigStore store)
{
    var project = Option(rest, "--project");
    if (project is null)
    {
        Console.Error.WriteLine("remove needs --project KEY.");
        return 2;
    }

    var entry = store.Current.Projects.FirstOrDefault(p => string.Equals(p.Project, project, StringComparison.OrdinalIgnoreCase));
    if (Coordboard.Client.Local.ProjectsApi.Remove(store, project) is { } refused)
    {
        Console.Error.WriteLine(refused);
        return 2;
    }

    if (Coordboard.Client.Setup.PortOption.IsFree(store.LocalPort) && entry is not null)
    {
        await Coordboard.Client.Hosting.Enrolments.ForgetLocallyAsync(CredentialVault.ForCurrentOs(),
            Coordboard.Client.Agents.AgentStateStore.For(store), entry, CancellationToken.None);
    }

    Console.WriteLine($"{project} removed: its device key, sign-in and agents are gone from this machine.");
    return 0;
}

// CB-728: only the client's exe trampolines (never `dotnet coordboard-client.dll`, as the tests run it).
static bool IsClientExe(string? processPath) =>
    processPath is not null && Path.GetFileNameWithoutExtension(processPath).Equals("coordboard-client", StringComparison.OrdinalIgnoreCase);

static string? Option(string[] a, string name)
{
    var i = Array.IndexOf(a, name);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}

