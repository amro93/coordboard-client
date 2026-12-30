using System.Collections.Concurrent;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-342: the other projects this client serves (client.json <c>projects</c>). Each one runs in its own service container
/// with its own config view, device key, sign-in, agent tokens, agents, push stream and worker, so nothing of one project
/// reaches another's board. They share only the machine's services: the clock, the credential store, the local admin
/// page, the process runner, the HTTP connection pool, the run slots and provider pauses, and the local database (whose
/// rows are keyed by project). The first project lives in the app itself. A project added to or removed from client.json
/// starts or stops here while the others keep running; a removed one's keys and saved agents are deleted locally.
/// </summary>
public sealed class Enrolments(IServiceProvider machine, ConfigStore config, ClientOverrides overrides) : IHostedService, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Enrolment> _running = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sync = new(1, 1);
    private CancellationTokenSource? _stopping;

    /// <summary>One running project: its container and worker.</summary>
    public sealed class Enrolment(string key, string project, ConfigStore view, ServiceProvider services, ClientWorker worker,
        Agents.MergeLoop mergeLoop)
    {
        public string Key { get; } = key;
        public string Project { get; } = project;
        public ConfigStore Config { get; } = view;
        public ServiceProvider Services { get; } = services;
        public ClientWorker Worker { get; } = worker;

        /// <summary>CB-676: this project's client merge worker (does nothing unless mergeWorker.enabled is on).</summary>
        public Agents.MergeLoop MergeLoop { get; } = mergeLoop;
    }

    /// <summary>The running projects other than the first.</summary>
    public IReadOnlyCollection<Enrolment> All => [.. _running.Values.OrderBy(e => e.Project, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The container of the project with this key (another project than the first), or null.</summary>
    public IServiceProvider? ServicesOf(string project) =>
        _running.Values.FirstOrDefault(e => string.Equals(e.Project, project, StringComparison.OrdinalIgnoreCase))?.Services;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _stopping = new CancellationTokenSource();
        config.Changed += OnChanged;
        await SyncAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        config.Changed -= OnChanged;
        if (_stopping is not null) await _stopping.CancelAsync().ConfigureAwait(false);
        // CB-4052: together, so that a project whose agent doesn't react does not use up the time of the others.
        await Task.WhenAll(_running.Values.Select(e => StopOneAsync(e, cancellationToken))).ConfigureAwait(false);
        _running.Clear();
    }

    /// <summary>CB-4052: the client's stop has begun: no console of these projects starts an agent any more.</summary>
    public void RefuseNewConsoles()
    {
        foreach (var e in _running.Values) e.Services.GetRequiredService<Agents.Acp.IAcpSessionSupervisor>().RefuseNew();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var e in _running.Values) await e.Services.DisposeAsync().ConfigureAwait(false);
        _running.Clear();
        _sync.Dispose();
        _stopping?.Dispose();
    }

    private void OnChanged(ClientConfig changed) => Task.Run(async () =>
    {
        try
        {
            await SyncAsync(_stopping?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    });

    /// <summary>Starts the projects client.json added and stops (and forgets) the ones it removed.</summary>
    public async Task SyncAsync(CancellationToken ct = default)
    {
        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wanted = config.Current.Projects.Where(p => !string.IsNullOrWhiteSpace(p.Server) && !string.IsNullOrWhiteSpace(p.Project))
                .GroupBy(p => p.Key, StringComparer.Ordinal).Select(g => g.First()).ToList();
            foreach (var gone in _running.Values.Where(r => wanted.All(w => w.Key != r.Key)).ToList())
            {
                _running.TryRemove(gone.Key, out _);
                await StopOneAsync(gone, ct).ConfigureAwait(false);
                await ForgetAsync(gone, ct).ConfigureAwait(false);
            }

            foreach (var e in wanted.Where(w => !_running.ContainsKey(w.Key)))
            {
                var started = Build(e);
                _running[e.Key] = started;
                if (overrides.RunWorker)
                {
                    await started.Worker.StartAsync(ct).ConfigureAwait(false);
                    await started.MergeLoop.StartAsync(ct).ConfigureAwait(false);
                } // tests drive the projects themselves
            }
        }
        finally
        {
            _sync.Release();
        }
    }

    private Enrolment Build(EnrolmentConfig e)
    {
        var view = config.ForEnrolment(e.Key);
        var s = new ServiceCollection();
        s.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        s.AddSingleton(view);
        Share<TimeProvider>(s);
        Share<ICredentialVault>(s);
        Share<LocalAdmin>(s);
        Share<IBrowserLauncher>(s);
        Share<Setup.DeviceConnect>(s); // CB-3675: one open sign-in per computer, whichever project's page asks
        Share<IProcessRunner>(s);
        // CB-1966: this project's own connection (its token and tenant on every request), not the machine's HttpClient,
        // which belongs to the first project and carries its token.
        s.AddSingleton(sp => new Connection.BoardConnection(
            () => Connection.BoardAddress.From(view.Current.Server, view.Current.Project, view.Current.Tenant),
            new Connection.DeferredTokenProvider(sp.GetRequiredService<Connection.ITokenProvider>),
            overrides.ServerHandler ?? Coordboard.Client.Server.BoardHttp.Handler()));
        s.AddSingleton<Connection.IBoardConnection>(sp => sp.GetRequiredService<Connection.BoardConnection>());
        s.AddSingleton(sp => sp.GetRequiredService<Connection.BoardConnection>().Http);
        Share<MachineSlots>(s);
        Share<Agents.AgentConsole.ConsoleBudget>(s); // CB-1974: one budget per computer
        Share<SupervisorState>(s);
        Share<SupervisorAlertEvents>(s);
        Share<SupervisorMetrics>(s);
        Share<WorktreeManager>(s);
        Share<AgentCliRegistry>(s); // CB-557: one CLI registry and self-check per machine
        Share<ClaudeAcpInstallState>(s); // CB-2286: one automatic adapter install per machine
        Share<IOutputParserRegistry>(s);
        Share<IAgentAppCatalog>(s);
        Share<AgentStateStore>(s);
        Share<Agents.Acp.AcpProcessLedger>(s); // CB-1971: one list of agent processes per client
        Share<ClientActionQueue>(s); // CB-583: one board-reporting queue for every project; CB-1959: each action goes to its own project's board
        Share<IWorkspaceProbe>(s);
        Share<Setup.IAppLocator>(s);
        Share<Doctor.ISystemProbe>(s);
        Share<Doctor.AntigravityHomesSource>(s); // CB-697
        Share<Agents.IGitCommands>(s); // CB-1304: the attach's wrong-folder check
        Share<IHostApplicationLifetime>(s);
        Share<ClientOverrides>(s);
        s.AddSingleton<IServerApi>(sp => overrides.EnrolmentServerApi?.Invoke(e.Key) ?? new HttpServerApi(sp.GetRequiredService<HttpClient>(), view,
            tokens: new Connection.DeferredTokenProvider(sp.GetRequiredService<Connection.ITokenProvider>))); // CB-1958
        ClientApp.AddProjectServices(s, view);
        var services = s.BuildServiceProvider();
        return new Enrolment(e.Key, e.Project!, view, services, services.GetRequiredService<ClientWorker>(),
            services.GetRequiredService<Agents.MergeLoop>());
    }

    // The machine's own instance, never disposed by the project's container.
    private void Share<T>(IServiceCollection s) where T : class
    {
        if (machine.GetService<T>() is { } instance) s.AddSingleton(instance);
    }

    private async Task StopOneAsync(Enrolment e, CancellationToken ct)
    {
        try
        {
            if (overrides.RunWorker)
            {
                await e.MergeLoop.StopAsync(ct).ConfigureAwait(false);
                await e.Worker.StopAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await e.Services.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A removed project: its device key, sign-in, agents' local MCP secrets and saved agents go.</summary>
    private Task ForgetAsync(Enrolment e, CancellationToken ct)
    {
        var view = e.Config.Current;
        var entry = new EnrolmentConfig
        {
            Server = view.Server, Tenant = view.Tenant, Project = e.Project, Agents = view.Agents,
        };
        return ForgetLocallyAsync(machine.GetRequiredService<ICredentialVault>(), machine.GetRequiredService<AgentStateStore>(), entry, ct, e.Key);
    }

    /// <summary>
    /// Deletes what this machine keeps of a removed project: its device key, its sign-in, its agents' local MCP secrets
    /// and its saved agents. Used by the running client and by <c>coordboard-client remove</c> when no client runs.
    /// </summary>
    public static async Task ForgetLocallyAsync(ICredentialVault credentials, AgentStateStore store, EnrolmentConfig entry, CancellationToken ct, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(entry);
        key ??= entry.Key;
        if (Uri.TryCreate(entry.Server?.TrimEnd('/'), UriKind.Absolute, out var server) && entry.Project is { } project)
        {
            await credentials.DeleteAsync(CredentialKeys.DeviceKey(server, project), ct).ConfigureAwait(false);
            await credentials.DeleteAsync(CredentialKeys.RefreshToken(server, key), ct).ConfigureAwait(false);
        }

        foreach (var handle in entry.Agents.Keys)
        {
            await credentials.DeleteAsync(CredentialKeys.AgentMcpSecret(handle, key), ct).ConfigureAwait(false);
        }

        if (entry.Project is { } p) store.DeleteProject(p);
    }
}

