using System.Net;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Proxy;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Coordboard.Client;

/// <summary>Replacements for tests (fake server, in-memory credential store, fake clock, fake processes).</summary>
public sealed class ClientOverrides
{
    public ConfigStore? Config { get; init; }

    public ICredentialVault? CredentialStore { get; init; }

    public IServerApi? ServerApi { get; init; }

    public HttpMessageHandler? ServerHandler { get; init; }

    public TimeProvider? Clock { get; init; }

    public IProcessRunner? ProcessRunner { get; init; }

    /// <summary>Reads agents' workspaces (CB-97); tests replace it.</summary>
    public IWorkspaceProbe? WorkspaceProbe { get; init; }

    public IBrowserLauncher? Browser { get; init; }

    public LocalAdmin? Admin { get; init; }

    /// <summary>CB-2086: the one-time update readiness token this start took from the update helper's file (normally null).</summary>
    public string? UpdateReadyToken { get; init; }

    public Setup.IAppLocator? AppLocator { get; init; }

    /// <summary>CB-1450: a test never opens this computer's own folder window.</summary>
    public Setup.IFolderPicker? FolderPicker { get; init; }

    public AgentStateStore? StateStore { get; init; }

    /// <summary>Processes and ports for the doctor (CB-368); tests replace it.</summary>
    public Doctor.ISystemProbe? SystemProbe { get; init; }

    /// <summary>CB-697: the Antigravity settings folders the doctor reads and fixes; tests point it at a temp folder.</summary>
    public Func<IReadOnlyList<string>>? AntigravityHomes { get; init; }

    /// <summary>CB-1304: the git the attach's wrong-folder check runs (main checkout or worktree); tests pass a fake.</summary>
    public IGitCommands? Git { get; init; }

    /// <summary>CB-654/CB-656: where the CLI self-check looks on PATH and its install places; tests replace both so no real CLI is probed.</summary>
    public Func<string, string?>? CliFind { get; init; }

    public Func<Agents.IAgentCli, CancellationToken, Task<IReadOnlyList<Agents.CliInstall>>>? CliInstalls { get; init; }

    /// <summary>For tests: what starts the restart and update helpers and stops this client (CB-3462).</summary>
    public Update.IUpdateLauncher? UpdateLauncher { get; init; }

    public bool RunWorker { get; init; } = true;

    /// <summary>
    /// CB-342: the server for another project's enrolment (its key, "server/tenant/PROJECT"); tests give each project its
    /// own fake. Null: a real server client.
    /// </summary>
    public Func<string, IServerApi>? EnrolmentServerApi { get; init; }

    public Action<IWebHostBuilder>? ConfigureWebHost { get; init; }
}

public static class ClientApp
{
    public static WebApplication Build(string[] args, ClientOverrides? o = null)
    {
        o ??= new ClientOverrides();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var config = o.Config ?? new ConfigStore(ConfigStore.DefaultPath());
        // CB-495 (sop-v2/15 §5): a self-fence that could fire after the lease runs out is refused at startup, not run.
        if (o.RunWorker)
        {
            SupervisedDriver.EnsureHeartbeatTiming(config.Current);
        }

        var port = config.Current.Port;
        // CB-3462: the port is read once, here. Whatever client.json says later, this client is reached on this one.
        config.ListeningOn = port;
        if (o.ConfigureWebHost is not null)
        {
            o.ConfigureWebHost(builder.WebHost);
        }
        else
        {
            // Loopback only: the client is never reachable from the network.
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        }

        var s = builder.Services;
        s.AddSingleton(config);
        s.AddSingleton(o);
        s.AddSingleton(o.Clock ?? TimeProvider.System);
        // CB-710: the alert windows and supervisor meters are per-machine singletons (shared by every project below).
        s.AddSingleton<Hosting.SupervisorAlertEvents>();
        s.AddSingleton<Hosting.SupervisorMetrics>();
        var credentials = o.CredentialStore ?? CredentialVault.ForCurrentOs();
        s.AddSingleton(credentials);
        // The page secret survives restarts, so the printed link keeps working; the per-port CLI secret is new each boot (PO, CB-1958 Q3).
        // Program loads them once, asynchronously, and passes them in ClientOverrides.Admin; the fallback (tests) never
        // blocks on the credential store.
        s.AddSingleton(o.Admin ?? new LocalAdmin());
        s.AddSingleton(new Update.UpdateReadyGate(o.UpdateReadyToken, config.FilePath));
        s.AddSingleton(o.Browser ?? new SystemBrowserLauncher());
        s.AddSingleton(sp => o.ProcessRunner ?? new SystemProcessRunner(sp.GetRequiredService<Agents.Acp.AcpProcessLedger>()));
        // CB-1966: the one connection of this project: its token (AuthHandler) and tenant header (TenantHandler) on every
        // request, over the shared primary handler (CB-1101: bounded connects, TCP keepalive).
        s.AddSingleton(sp => new Connection.BoardConnection(
            () => Connection.BoardAddress.From(config.Current.Server, config.Current.Project, config.Current.Tenant),
            new Connection.DeferredTokenProvider(sp.GetRequiredService<Connection.ITokenProvider>),
            o.ServerHandler ?? Server.BoardHttp.Handler()));
        s.AddSingleton<Connection.IBoardConnection>(sp => sp.GetRequiredService<Connection.BoardConnection>());
        s.AddSingleton(sp => sp.GetRequiredService<Connection.BoardConnection>().Http);
        if (o.ServerApi is not null)
        {
            s.AddSingleton(o.ServerApi);
        }
        else
        {
            // CB-1958: the API's auth pipeline asks the project's token provider (resolved on first use: the token sources
            // call this API themselves).
            s.AddSingleton<IServerApi>(sp => new HttpServerApi(sp.GetRequiredService<HttpClient>(), config,
                tokens: new Connection.DeferredTokenProvider(sp.GetRequiredService<Connection.ITokenProvider>)));
        }

        // CB-342: the machine's run slots and provider pauses, and the local database (keyed by project), are shared by
        // every project this client serves; the rest is per project (see AddProjectServices).
        s.AddSingleton(sp => new MachineSlots(config, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<Hosting.SupervisorMetrics>()));
        // CB-1974: one budget for the console sessions of all projects on this computer.
        s.AddSingleton(sp => new Agents.AgentConsole.ConsoleBudget(config, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ActivityLog>()));
        s.AddSingleton<SupervisorState>();
        s.AddSingleton<WorktreeManager>();
        s.AddSingleton(_ => o.StateStore ?? AgentStateStore.For(config)); // a factory, so the host disposes it (after the agent host)
        s.AddSingleton(o.WorkspaceProbe ?? new GitWorkspaceProbe());
        s.AddSingleton(o.AppLocator ?? new Setup.PathAppLocator());
        if (o.FolderPicker is { } picker) s.AddSingleton(picker);
        else s.AddSingleton<Setup.IFolderPicker, Setup.SystemFolderPicker>();
        s.AddSingleton(o.SystemProbe ?? new Doctor.SystemProbe());
        s.AddSingleton(o.AntigravityHomes is { } homes ? new Doctor.AntigravityHomesSource(homes) : Doctor.AntigravityHomesSource.Real); // CB-697
        s.AddSingleton(o.Git ?? new GitCli()); // CB-1304: the attach tells a repository's main checkout from its worktrees
        // CB-557: the agent CLIs are the machine's: one registry and one self-check for every project (CB-501), each
        // enrolment's report reads the shared statuses.
        s.AddSingleton<IAgentCli, ClaudeCodeCli>();
        s.AddSingleton<IAgentCli, KiloCli>();
        s.AddSingleton<IAgentCli, AntigravityCli>(); // CB-504
        s.AddSingleton<IAgentCli, CodexCli>();
        s.AddSingleton<IAgentCli, OpenCodeCli>();
        s.AddSingleton<IAgentCli, GooseCli>();
        // CB-1493: the instance, not the class. By class the container picks the constructor with the list of profiles and
        // fills it with nothing, so the running client knew no app: Open window refused every app but Kilo.
        s.AddSingleton<IAgentAppCatalog>(AgentAppCatalog.Default);
        s.AddSingleton<IOutputParser, ClaudeStreamJsonParser>();
        s.AddSingleton<IOutputParser, CodexJsonParser>();
        s.AddSingleton<IOutputParser, KiloJsonParser>();
        s.AddSingleton<IOutputParser, OpenCodeJsonParser>();
        s.AddSingleton<IOutputParser, AntigravityStreamJsonParser>();
        s.AddSingleton<IOutputParser, GooseStreamJsonParser>();
        s.AddSingleton<IOutputParser, TextOutputParser>();
        s.AddSingleton<IOutputParserRegistry>(sp => new OutputParserRegistry(sp.GetServices<IOutputParser>()));
        // CB-1207: ACP v1 sessions with local agents (SalmonEgg.Acp); used by the nudge bridge (CB-1204), MCP stays the fallback.
        s.AddSingleton<Agents.Acp.AcpProcessLedger>(); // CB-1971
        s.AddSingleton<Agents.Acp.AcpOptions>();
        s.AddSingleton<Agents.Acp.IAcpTransportFactory, Agents.Acp.StdioAcpTransportFactory>();
        s.AddSingleton<Agents.Acp.IAcpSessionClient, Agents.Acp.AcpSessionClient>();
        s.AddSingleton<AgentCliRegistry>(sp =>
        {
            UseInstalledClaude();
            var clis = new AgentCliRegistry(sp.GetServices<IAgentCli>(), sp.GetRequiredService<IProcessRunner>(),
                find: o.CliFind, installs: o.CliInstalls,
                configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
            // CB-3177: a path changed in client.json from outside (`coordboard-client cli set-path`, by hand) counts at once.
            config.Changed += _ =>
            {
                if (clis.FollowSettings()) UseInstalledClaude();
            };
            return clis;

            void UseInstalledClaude() => // CB-2286
                CommandResolver.UsesInstalledClaude = config.Current.AgentClis.GetValueOrDefault(AcpRegistry.ClaudeAdapter)?.UseInstalledClaude == true;
        });
        s.AddSingleton(sp => ClaudeAcpInstallState.For(config, sp.GetRequiredService<TimeProvider>())); // CB-2286
        AddProjectServices(s, config);
        s.AddSingleton<Enrolments>();
        s.AddSingleton<Setup.DeviceConnect>(); // CB-3224: the sign-in of connect, also asked for from another window
        // CB-583: reports console actions to the board without blocking the console (offline drops them; the local log keeps them).
        // CB-1959: each to its own project's board and device token (the first here, the others through Enrolments).
        s.AddSingleton<ClientActionQueue>();
        s.AddHostedService(sp => sp.GetRequiredService<ClientActionQueue>());
        // CB-728: the updater (console Update button, `coordboard-client update`), over the first enrolment's connection.
        s.AddSingleton<Update.IClientBuildFeed, Update.BoardClientBuildFeed>();
        if (o.UpdateLauncher is not null)
        {
            s.AddSingleton(o.UpdateLauncher);
        }
        else
        {
            s.AddSingleton<Update.IUpdateLauncher, Update.ProcessUpdateLauncher>();
        }

        s.AddSingleton(_ => Update.ClientUpdateContext.ForThisProcess(config));
        s.AddSingleton(sp => new Update.ClientUpdater(sp.GetRequiredService<Update.IClientBuildFeed>(), sp.GetRequiredService<Update.IUpdateLauncher>(),
            sp.GetRequiredService<Update.ClientUpdateContext>(), sp.GetRequiredService<ActivityLog>()));
        s.AddSingleton<Setup.PortChangeLog>(); // CB-3462: a change of the port in client.json is logged with its source
        s.AddSingleton<Update.ClientRestarter>(); // CB-725: the board's Restart client (one per client, like the updater)
        // A stop finishes in seconds: the worker stops the agent runs, streams to the local page end at once.
        s.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(20));
        if (o.RunWorker)
        {
            s.AddHostedService<Agents.Acp.AcpLeftovers>(); // CB-1971: before the worker, so before any agent starts
            s.AddHostedService(sp => sp.GetRequiredService<ClientWorker>());
            s.AddHostedService<AttachedLimitWatch>(); // CB-794: a usage limit in an attached Claude Code / Antigravity session
            s.AddHostedService(sp => new SignInWatch(sp.GetRequiredService<MachineSlots>(), new AppSignIn(sp.GetRequiredService<IProcessRunner>()),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ActivityLog>())); // CB-2892: a new sign-in ends the app's pause
            s.AddHostedService<ClientStatusPulse>(); // CB-724: a closed agent window shows on the board's Devices page within seconds
            s.AddHostedService(sp => sp.GetRequiredService<Enrolments>()); // the other projects' workers
            s.AddHostedService<SupervisorLoop>(); // CB-494: claims for supervised agents of every project, under one machine gate
            s.AddHostedService<WorktreeJanitorLoop>(); // CB-506: hourly machine-wide worktree janitor
            s.AddHostedService(sp => sp.GetRequiredService<MergeLoop>()); // CB-676: off by default (mergeWorker.enabled)
            s.AddHostedService<Update.ClientUpdateReporter>(); // CB-728: the last update's outcome goes to the board once
        }

        s.ConfigureHttpJsonOptions(j => j.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);

        var app = builder.Build();
        Configure(app);
        _ = app.Services.GetRequiredService<Setup.PortChangeLog>(); // listens to client.json from the start
        // CB-4052: from the first moment of a stop, before the services end one after the other, no console starts an agent.
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            app.Services.GetRequiredService<IAcpSessionSupervisor>().RefuseNew();
            app.Services.GetRequiredService<Enrolments>().RefuseNewConsoles();
        });
        // CB-2086: the build the update helper started acknowledges readiness on disk once the server is listening;
        // the helper polls that file, so it needs no loopback TCP connection (some sandboxes deny one from .NET).
        var updateReady = app.Services.GetRequiredService<Update.UpdateReadyGate>();
        if (updateReady.Token is not null)
        {
            app.Lifetime.ApplicationStarted.Register(() => updateReady.Acknowledge(AgentReportBuilder.ClientVersion, Environment.ProcessId));
        }

        return app;
    }

    /// <summary>
    /// CB-342: the services of one project (an enrolment): its config view, server, device, tokens, agents, push stream
    /// and worker. The first project's live in the app itself; each other project's in its own container
    /// (<see cref="Enrolments"/>), which shares only the machine's services with the app.
    /// </summary>
    internal static void AddProjectServices(IServiceCollection s, ConfigStore config)
    {
        s.AddSingleton<ActivityLog>();
        s.AddSingleton<ClientMetrics>(); // CB-414: this project's metrics (per-minute rows in the shared state database)
        s.AddSingleton<DeviceKeys>();
        s.AddSingleton<SignInService>();
        s.AddSingleton<DeviceTokenSource>();
        s.AddSingleton<IDeviceTokenSource>(sp => sp.GetRequiredService<DeviceTokenSource>());
        s.AddSingleton<IAgentTokenSource, AgentTokenSource>();
        // CB-1965: the one store of this project's tokens. The three sources say how each kind is fetched when they are made,
        // so whoever asks for the store gets it with them.
        s.AddSingleton<Connection.TokenProvider>();
        s.AddSingleton<Connection.ITokenProvider>(sp =>
        {
            sp.GetRequiredService<IDeviceTokenSource>();
            sp.GetRequiredService<IAgentTokenSource>();
            sp.GetRequiredService<SignInService>();
            return sp.GetRequiredService<Connection.TokenProvider>();
        });
        // CB-1969: the one list of this project's runs and sessions; it ends what is left when the client stops.
        s.AddSingleton<Connection.SessionRegistry>();
        s.AddSingleton<Connection.ISessionRegistry>(sp => sp.GetRequiredService<Connection.SessionRegistry>());
        s.AddSingleton<IAcpSessionSupervisor>(sp => new AcpSessionSupervisor(sp.GetRequiredService<Connection.ISessionRegistry>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ActivityLog>())); // CB-1970
        s.AddSingleton<LocalTokenRegistry>();
        s.AddSingleton<McpSessionStore>();
        s.AddSingleton<LoopDetector>();
        s.AddSingleton<IAdapterFactory, AdapterFactory>();
        // CB-1713: a second enrolment's container is built from these services too, so the console manager can open ACP there.
        s.TryAddSingleton<AcpOptions>();
        s.TryAddSingleton<IAcpTransportFactory, StdioAcpTransportFactory>();
        s.TryAddSingleton<IAcpSessionClient, AcpSessionClient>();
        s.AddSingleton<Agents.Acp.AcpDiscovery>(); // CB-1202/CB-2205: which agents speak ACP v1, told to the board (per project)
        // CB-3067: what each run's commands were, and what was refused here; the board's audit is told of every yes and refusal.
        s.AddSingleton(sp => CardCommandReporter.Attach(CardCommandLedger.For(config), config, sp.GetRequiredService<IServerApi>(),
            sp.GetRequiredService<ActivityLog>()));
        s.AddSingleton<AgentHost>();
        // CB-2080: attaching the console to the agent's live Kilo session (kilo serve), no second agent process.
        s.TryAddSingleton<IKiloServeAttach>(sp => new KiloServeAttach(sp.GetRequiredService<AgentHost>(), sp.GetRequiredService<ICredentialVault>(),
            sp.GetRequiredService<ActivityLog>()));
        // CB-1713: the agent console session manager, attached to the host so wakes share its open ACP session.
        s.AddSingleton(sp =>
        {
            var manager = new ConsoleSessionManager(sp.GetRequiredService<IAcpSessionClient>(), sp.GetRequiredService<AgentHost>(),
                config, sp.GetRequiredService<LocalTokenRegistry>(), sp.GetRequiredService<IAgentTokenSource>(), sp.GetRequiredService<IServerApi>(),
                sp.GetRequiredService<IDeviceTokenSource>(), sp.GetRequiredService<ActivityLog>(), sp.GetRequiredService<TimeProvider>(),
                kilo: sp.GetService<IKiloServeAttach>(), reading: sp.GetRequiredService<ReadingCommands>(),
                supervisor: sp.GetRequiredService<IAcpSessionSupervisor>(), budget: sp.GetRequiredService<Agents.AgentConsole.ConsoleBudget>());
            sp.GetRequiredService<AgentHost>().AttachConsole(manager);
            sp.GetRequiredService<AgentHost>().Reading = sp.GetRequiredService<ReadingCommands>(); // CB-3949
            return manager;
        });
        s.AddHostedService(sp => sp.GetRequiredService<ConsoleSessionManager>());
        // CB-655/CB-656: the machine's path setting and installer, per project (each enrolment has its own board and agents).
        s.AddSingleton<CliPathService>();
        s.AddSingleton<IInstallApproval, BoardInstallApproval>();
        s.AddSingleton<CliInstallService>();
        // CB-2286: the Claude ACP adapter (and the Node.js it needs) without a click or an approval.
        s.AddSingleton(sp => new PrivateNodeRuntime(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<IProcessRunner>()));
        s.AddSingleton<ClaudeAcpAutoInstall>();
        s.AddSingleton<AgentWaiter>(); // CB-428
        s.AddSingleton<LiveSessions>(); // CB-417: the console's Live sessions page
        s.AddSingleton<KiloSessionPusher>(sp => new KiloSessionPusher(sp.GetRequiredService<ICredentialVault>(), sp.GetRequiredService<ActivityLog>(),
            sp.GetRequiredService<TimeProvider>())); // CB-545
        s.AddSingleton<WorkspaceReporter>();
        s.AddSingleton<MergePreflight>();
        s.AddSingleton<HandoverPreflight>(); // CB-1262
        s.AddSingleton<HandoverTestChanges>(); // CB-3029
        s.AddSingleton<TrunkVerifier>();
        // CB-676: the client takes a merge turn only when mergeWorker.enabled is on and the board names this device.
        s.AddSingleton(_ => new MergeWorker(config)); // CB-3067: with this project's settings, which hold the allowed commands
        s.AddSingleton<MergeCoordinator>();
        s.AddSingleton(sp => new MergeBoardApi(sp.GetRequiredService<IServerApi>(),
            config, sp.GetRequiredService<ICredentialVault>(), sp.GetRequiredService<CardCommandLedger>(), sp.GetRequiredService<TimeProvider>()));
        s.AddSingleton<MergeLoop>();
        s.AddSingleton(sp => new KiloPortProbe(sp.GetRequiredService<TimeProvider>())); // CB-1739/CB-1589: shared so a successful start can reset the port health probe
        // CB-357: how each agent runs here (the board's Connected client page and the local page).
        s.AddSingleton(sp => new AgentReportBuilder(sp.GetRequiredService<AgentHost>(), config, sp.GetRequiredService<IWorkspaceProbe>(), sp.GetRequiredService<TimeProvider>(),
            clis: sp.GetRequiredService<AgentCliRegistry>(), kiloBusy: sp.GetRequiredService<KiloSessionPusher>().IsBusy,
            kiloModel: sp.GetRequiredService<KiloSessionPusher>().CurrentModel,
            kiloPermission: sp.GetRequiredService<KiloSessionPusher>().PendingPermissionText, // CB-1587: a turn stuck on a prompt
            gates: new GateProbe(null, sp.GetRequiredService<TimeProvider>()), // CB-1310: a running gate is its agent's activity
            kiloPorts: sp.GetRequiredService<KiloPortProbe>(), // CB-1739: a dead Kilo port is a stopped session
            apps: sp.GetRequiredService<IAgentAppCatalog>(), rules: sp.GetRequiredService<WorkRulesService>()));
        // CB-2493: the command list, the yes to it and each agent's check.
        s.AddSingleton(sp => new WorkRulesService(sp.GetRequiredService<AgentHost>(), config, new GitCli(TimeSpan.FromMinutes(1)), sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<IAdapterFactory>(), sp.GetRequiredService<ActivityLog>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetService<AgentFolders>()));
        s.AddSingleton<ClientReporter>();
        s.AddSingleton<Setup.SignInAgentApp>(); // CB-2364
        // CB-3501: answers the requests of commands that only read, once a person said yes to a list with that switch.
        s.AddSingleton(sp => new ReadingCommands(config, new GitCli(), sp.GetRequiredService<ActivityLog>(), sp.GetRequiredService<AgentHost>().ClaudeWork.RunFolder));
        s.AddSingleton<AgentHttpAddress>(); // CB-3350
        s.AddSingleton<McpProxy>();
        s.AddSingleton<DeviceService>();
        // CB-725: a second project's services have no restarter (one per client); its Restart client is refused.
        s.AddSingleton<IBoardCommandActions>(sp => new ClientBoardCommandActions(sp.GetRequiredService<AgentHost>(), sp.GetRequiredService<ConfigStore>(),
            sp.GetRequiredService<KiloSessionManager>(), sp.GetRequiredService<KiloSessionPusher>(), sp.GetRequiredService<Doctor.AppRestarter>(),
            sp.GetRequiredService<Doctor.DoctorFixer>(), sp.GetRequiredService<Doctor.DoctorReporter>(), sp.GetService<Update.ClientRestarter>(),
            sp.GetRequiredService<AgentWindowOpener>(), sp.GetRequiredService<Agents.CliInstallService>()));
        s.AddSingleton<Agents.AgentConsole.PromptFiles>(); // CB-1758
        s.AddSingleton<BoardCommandRunner>();
        s.AddSingleton<PushListener>();
        s.AddSingleton<SupervisorAlertService>(); // CB-681: R1-R10 alerts, read by the console and the CLI
        s.AddSingleton<ClientWorker>();
        s.AddSingleton<Setup.ProjectFolder>();
        s.AddSingleton<Setup.AgentSetupService>();
        s.AddSingleton<Doctor.DoctorService>();
        // CB-369: doctor --fix, only on the client's own state (its runs, loop counters, re-sync).
        s.AddSingleton<Doctor.IDoctorFix, Doctor.LostRunFix>();
        s.AddSingleton<Doctor.IDoctorFix, Doctor.LoopStoppedFix>();
        s.AddSingleton<Doctor.IDoctorFix>(sp => new Doctor.ConnectionFix(() =>
        {
            sp.GetRequiredService<ClientWorker>().Kick();
            return true;
        }));
        // CB-697: a confirm fix (doctor --fix --yes): stray board servers in Antigravity's global MCP config.
        s.AddSingleton<Doctor.IDoctorFix>(sp => new Doctor.StrayAntigravityEntryFix(
            (sp.GetService<Doctor.AntigravityHomesSource>() ?? Doctor.AntigravityHomesSource.Real).Homes,
            () => config.Path,
            () => config.LocalPort));
        s.AddSingleton(sp => new Doctor.DoctorFixer(ct => sp.GetRequiredService<Doctor.DoctorService>().RunAsync(ct),
            sp.GetServices<Doctor.IDoctorFix>(), sp.GetRequiredService<TimeProvider>()));
        // CB-370: restart an agent's app on the same conversation (doctor restart).
        s.AddSingleton<AppConversationLocator>(sp => new AppConversationLocator(apps: sp.GetRequiredService<IAgentAppCatalog>()));
        s.AddSingleton<Doctor.IAppProcesses>(sp => new Doctor.AppProcesses(sp.GetRequiredService<Doctor.ISystemProbe>()));
        s.AddSingleton<Doctor.AppRestarter>();
        // CB-1145: Open window for Claude Code (its conversation) and Antigravity (its folder).
        s.AddSingleton(sp => new AgentWindowOpener(config, sp.GetRequiredService<AgentHost>(), sp.GetRequiredService<AgentStateStore>(),
            sp.GetRequiredService<AppConversationLocator>(), sp.GetRequiredService<Doctor.IAppProcesses>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ActivityLog>(), apps: sp.GetRequiredService<IAgentAppCatalog>()));
        // CB-1254: an agent homed here with no work folder gets one set up and recorded in client.json. A client without a
        // client.json file (an in-memory config) has nowhere to record it, so it sets up nothing.
        if (config.FilePath is { } file)
        {
            s.AddSingleton(sp => new AgentFolders(config, new GitCli(TimeSpan.FromMinutes(2)),
                configPath: !string.Equals(Path.GetFullPath(file), Path.GetFullPath(ConfigStore.DefaultPath()), StringComparison.Ordinal)
                    ? Path.GetFullPath(file)
                    : null,
                log: sp.GetRequiredService<ActivityLog>(), clock: sp.GetRequiredService<TimeProvider>(),
                apps: sp.GetRequiredService<IAgentAppCatalog>()));
        }

        s.AddSingleton<KiloSessionManager>();
        s.AddSingleton<Doctor.DoctorReporter>(); // CB-371
        s.AddSingleton<Doctor.DoctorWatchdog>();
        s.AddSingleton<HandAttachedRestarter>(); // CB-722
    }

    /// <summary>CB-559: the reads <c>coordboard-client status</c> makes: the agent list, one agent's report, the runs.</summary>
    internal static bool IsStatusRead(string? path)
    {
        if (path is null) return false;
        if (path.Equals("/api/local/state", StringComparison.OrdinalIgnoreCase) || path.Equals("/api/local/runs", StringComparison.OrdinalIgnoreCase)) return true;
        const string prefix = "/api/local/agents/";
        const string suffix = "/report";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
               && path.Length > prefix.Length + suffix.Length && path.IndexOf('/', prefix.Length) == path.Length - suffix.Length;
    }

    private static void Configure(WebApplication app)
    {
        var config = app.Services.GetRequiredService<ConfigStore>();
        var admin = app.Services.GetRequiredService<LocalAdmin>();
        var updateReady = app.Services.GetRequiredService<Update.UpdateReadyGate>();
        var enrolments = app.Services.GetRequiredService<Enrolments>();

        // CB-342: /projects/{key}/... is that project's client. The first project answers there and at the old paths;
        // another project's requests are served by its own container (its MCP proxy, agents, local API, sign-in).
        app.Use(async (ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments("/projects", out var rest) || rest.Value is not { Length: > 1 } r)
            {
                await next();
                return;
            }

            var cut = r.IndexOf('/', 1);
            var key = Uri.UnescapeDataString(cut < 0 ? r[1..] : r[1..cut]);
            var inner = cut < 0 ? "/" : r[cut..];
            if (string.Equals(key, config.Current.Project, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Request.PathBase = ctx.Request.PathBase.Add("/projects/" + Uri.EscapeDataString(key));
                ctx.Request.Path = inner;
                await next();
                return;
            }

            if (enrolments.ServicesOf(key) is not { } services)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsJsonAsync(new { status = 404, detail = $"{LocalClientMessage.NotServed} {key}." });
                return;
            }

            await using var scope = services.CreateAsyncScope();
            var outer = ctx.RequestServices;
            ctx.RequestServices = scope.ServiceProvider;
            ctx.Request.PathBase = ctx.Request.PathBase.Add("/projects/" + Uri.EscapeDataString(key));
            ctx.Request.Path = inner;
            try
            {
                await next();
            }
            finally
            {
                ctx.RequestServices = outer;
            }
        });

        // Routes are matched after the project prefix is taken off (by default they would be matched before it).
        app.UseRouting();

        app.Use(async (ctx, next) =>
        {
            if (!LocalAdmin.IsLocalRequest(ctx, config, out var reason))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync(reason ?? "forbidden");
                return;
            }

            var path = ctx.Request.Path;
            if (path.StartsWithSegments("/api/local"))
            {
                // The CLI secret opens attach (run, mcp) and the read-only doctor report (coordboard-client doctor, CB-368);
                // a live run may also end itself with its own local bearer token (CB-335).
                // CB-428: and an agent's waiter (coordboard-client wait), which only reads through the agent's own attach.
                // CB-369: and doctor --fix, which changes only the client's own state (its runs, loop counters, re-sync).
                var cliPath = path.StartsWithSegments("/api/local/attach") || (path.StartsWithSegments("/api/local/doctor") && HttpMethods.IsGet(ctx.Request.Method))
                              || (path.Equals("/api/local/doctor/fix", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(ctx.Request.Method))
                              // CB-370: doctor restart <handle> [--yes]: confirm is a guard against mistakes, not proof a person agreed: any program of this OS user holds the CLI secret (SOP 25).
                              || (HttpMethods.IsPost(ctx.Request.Method) && path.Value is { } rp && rp.StartsWith("/api/local/agents/", StringComparison.OrdinalIgnoreCase)
                                  && rp.EndsWith("/restart", StringComparison.OrdinalIgnoreCase))
                              // CB-2931: the GET is wait --check, which only reads whether a waiter runs.
                              || ((HttpMethods.IsPost(ctx.Request.Method) || HttpMethods.IsGet(ctx.Request.Method)) && path.Value is { } wp
                                  && wp.StartsWith("/api/local/agents/", StringComparison.OrdinalIgnoreCase)
                                  && wp.EndsWith("/wait", StringComparison.OrdinalIgnoreCase))
                              // CB-545: an agent's own Kilo session registration (coordboard-client kilo-session), like attach.
                              || ((HttpMethods.IsPost(ctx.Request.Method) || HttpMethods.IsDelete(ctx.Request.Method)) && path.Value is { } kp
                                  && kp.StartsWith("/api/local/agents/", StringComparison.OrdinalIgnoreCase)
                                  && (kp.EndsWith("/kilo-session", StringComparison.OrdinalIgnoreCase)
                                      || kp.EndsWith("/kilo-session/start", StringComparison.OrdinalIgnoreCase)))
                              // CB-559: coordboard-client status reads the agent list, an agent's report and its runs. Read-only,
                              // like the doctor report: none of them carries a secret (the report redacts its commands).
                              || (HttpMethods.IsGet(ctx.Request.Method) && IsStatusRead(path.Value))
                              // CB-3067: coordboard-client card-commands reads what a card asks to run here (read-only; the yes
                              // itself is typed in the terminal and never passes through here).
                              || (HttpMethods.IsGet(ctx.Request.Method) && path.StartsWithSegments("/api/local/card-commands", StringComparison.OrdinalIgnoreCase))
                              // CB-681: the alerts read for `coordboard-client alerts` (read-only).
                              || (HttpMethods.IsGet(ctx.Request.Method) && path.Equals("/api/local/alerts", StringComparison.OrdinalIgnoreCase))
                              // CB-728: coordboard-client update asks the running client to update itself from the board's build.
                              || (HttpMethods.IsPost(ctx.Request.Method) && path.Equals("/api/local/update", StringComparison.OrdinalIgnoreCase))
                              // CB-3224: connect from another window: a code for this computer, and how it ended.
                              || (HttpMethods.IsPost(ctx.Request.Method) && path.Equals(ConnectCommand.Path, StringComparison.OrdinalIgnoreCase))
                              || (HttpMethods.IsGet(ctx.Request.Method) && path.StartsWithSegments(ConnectCommand.Path, StringComparison.OrdinalIgnoreCase))
                              // CB-1202: coordboard-client acp-check runs ACP discovery now (a handshake, no prompt; it reports only
                              // whether each agent speaks ACP).
                              || (HttpMethods.IsPost(ctx.Request.Method) && path.Equals("/api/local/acp-check", StringComparison.OrdinalIgnoreCase))
                              // CB-656: coordboard-client cli install asks the running client, which still takes the PO's approval first.
                              || (HttpMethods.IsPost(ctx.Request.Method) && path.Value is { } ip
                                  && ip.StartsWith("/api/local/clis/", StringComparison.OrdinalIgnoreCase)
                                  && ip.EndsWith("/install", StringComparison.OrdinalIgnoreCase));
                // CB-2086: the update helper's one-time readiness check: only this start's nonce, only that route.
                var updateReadyOk = HttpMethods.IsGet(ctx.Request.Method)
                                    && path.Equals("/api/local/update-ready", StringComparison.OrdinalIgnoreCase)
                                    && updateReady.IsAuthorized(ctx.Request);
                var ok = admin.IsAdmin(ctx.Request) || (cliPath && admin.IsCli(ctx.Request)) || updateReadyOk;
                if (!ok && HttpMethods.IsPost(ctx.Request.Method) && path.Value is { } pv
                    && pv.StartsWith("/api/local/attach/", StringComparison.OrdinalIgnoreCase)
                    && pv.EndsWith("/end", StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(pv["/api/local/attach/".Length..^"/end".Length], out var endRunId)
                    && ctx.Request.Headers.Authorization.ToString() is { } auth
                    && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    && ctx.RequestServices.GetRequiredService<LocalTokenRegistry>().TryResolve(auth["Bearer ".Length..].Trim(), out var binding)
                    && binding.RunId == endRunId)
                {
                    ok = true;
                }
                if (!ok)
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await ctx.Response.WriteAsJsonAsync(new { status = 401, detail = "Open the sign-in link the client printed on start." });
                    return;
                }

                ctx.Response.Headers.CacheControl = "no-store";
            }

            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });

        app.MapPost("/mcp", (HttpContext ctx, McpProxy proxy) => proxy.HandleAsync(ctx));
        app.MapMethods("/mcp", ["GET", "DELETE"], () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
        app.MapPost("/agents/{handle}/mcp", (string handle, HttpContext ctx, McpProxy proxy) => proxy.HandleAgentAsync(handle, ctx));
        app.MapMethods("/agents/{handle}/mcp", ["DELETE"], (string handle, HttpContext ctx, McpProxy proxy) => proxy.HandleAgentDeleteAsync(handle, ctx));
        app.MapMethods("/agents/{handle}/mcp", ["GET"], (string handle, HttpContext ctx, McpProxy proxy) => proxy.HandleAgentStreamAsync(handle, ctx));
        LocalApi.Map(app);
        ProjectsApi.Map(app); // CB-342
        ClaudeOptionsApi.Map(app); // CB-3616

        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapFallback(async ctx =>
        {
            var index = Path.Combine(app.Environment.WebRootPath ?? "", "index.html");
            if (File.Exists(index))
            {
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.SendFileAsync(index);
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync("The local UI is not built. Run `npm run build` in clients/local.");
        });
    }
}


