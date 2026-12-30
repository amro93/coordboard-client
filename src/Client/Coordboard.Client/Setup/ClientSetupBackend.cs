using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Server;

namespace Coordboard.Client.Setup;

/// <summary>The real wizard actions over a running client's services (config, sign-in, CLIs, agent setup, launchers, doctor).</summary>
/// <param name="services">The running client's services.</param>
/// <param name="config">The client's configuration store.</param>
/// <param name="boundPort">The port the running client listens on: the local-page link uses it, because a port saved during
/// the wizard only applies after a restart.</param>
public sealed class ClientSetupBackend(IServiceProvider services, ConfigStore config, int? boundPort = null) : ISetupBackend
{
    private string? _connected; // CB-3675: the agent the sign-in made; its app is the one the person picks in the wizard
    private string? _setUp; // CB-2703: the agent this setup made or kept

    public string ConfigPath => config.Path ?? "(in memory)";

    public int Port => config.Current.Port;

    public string? Server => config.Current.Server;

    public string? Project => config.Current.Project;

    public string DefaultFolder => services.GetRequiredService<AgentSetupService>().DefaultFolder();

    public string LocalPageUrl => services.GetRequiredService<LocalAdmin>().SignInLink(boundPort ?? config.LocalPort);

    public Task<bool> IsSignedInAsync(CancellationToken ct = default) =>
        services.GetRequiredService<SignInService>().IsSignedInAsync(ct);

    public async Task<IReadOnlyList<SetupCli>> DetectClisAsync(CancellationToken ct = default)
    {
        var registry = services.GetRequiredService<AgentCliRegistry>();
        await registry.EnsureCheckedAsync(ct).ConfigureAwait(false);
        var statuses = await registry.EnsureRecipesCheckedAsync(ct).ConfigureAwait(false);
        statuses = [.. statuses, .. registry.Statuses];
        var list = new List<SetupCli>();
        foreach (var recipe in CliInstallCatalog.All)
        {
            var status = statuses.FirstOrDefault(s =>
                string.Equals(DefaultAdapters.NormalizeApp(s.Name), recipe.Cli, StringComparison.OrdinalIgnoreCase));
            list.Add(new SetupCli(recipe.Cli, recipe.DisplayName, status?.Available ?? false, status?.Version, status?.Path, recipe.SignIn.FirstOrDefault()));
        }

        return list;
    }

    public Task<IReadOnlyList<DetectedApp>> DetectAppsAsync(CancellationToken ct = default) =>
        Task.FromResult(services.GetRequiredService<AgentSetupService>().Apps());

    public string? AgentIn(string app, string folder) => AgentSetupService.AgentIn(config.Current, app, folder);

    public Task SavePortAsync(int port, CancellationToken ct = default)
    {
        // The same check `--port` gets: a port another program holds would stop the client from starting next time.
        if (port != boundPort && !PortOption.IsFree(port))
        {
            throw new InvalidOperationException($"Port {port} on 127.0.0.1 is in use by another program: keep {config.Current.Port} or choose another.");
        }

        if (port != config.Current.Port)
        {
            services.GetService<PortChangeLog>()?.By(PortChangeLog.Setup); // CB-3462
        }

        config.Update(c => c.Port = port);
        return Task.CompletedTask;
    }

    public Task ConfigureAsync(string server, string project, CancellationToken ct = default)
    {
        config.Update(c =>
        {
            c.Server = server.TrimEnd('/');
            c.Project = project;
        });
        return Task.CompletedTask;
    }

    public async Task<SetupSignIn> SignInAsync(bool code, Action<string> say, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(say);
        // The local API (listening while the wizard runs) takes the browser's answer.
        var connect = services.GetRequiredService<DeviceConnect>();
        var progress = await connect.AskAsync(new ConnectRequest(config.Current.Server, config.Current.Project, null, code ? ConnectWays.Code : null), ct).ConfigureAwait(false);
        var shown = 0;
        while (true)
        {
            foreach (var line in progress.Lines.Where(l => !l.Error)) say(line.Text);
            shown += progress.Lines.Count;
            if (progress.State != DeviceConnect.Waiting) break;
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
            if (connect.Read(progress.Id, shown) is not { } next) return new SetupSignIn(false, Problem: "Another sign-in took this one's place.");
            progress = next;
        }

        if (progress.State != DeviceConnect.Connected)
        {
            return new SetupSignIn(false, Problem: progress.Lines.LastOrDefault(l => l.Error)?.Text, Way: progress.Way);
        }

        _connected = progress.Agent;
        return new SetupSignIn(true, progress.Agent);
    }

    public Task<CliInstallResult> InstallCliAsync(string cli, CancellationToken ct = default) =>
        services.GetRequiredService<CliInstallService>().InstallAsync(cli, "setup", ct);

    public async Task<AgentSetupResult> SetupAgentAsync(AgentSetupRequest request, CancellationToken ct = default)
    {
        var result = await services.GetRequiredService<AgentSetupService>().SetupAsync(request, ct).ConfigureAwait(false);
        _setUp = result.Handle;
        if (string.Equals(result.Handle, _connected, StringComparison.OrdinalIgnoreCase) && config.Current.Project is { } project)
        {
            var (_, problem) = await LinkCommand.SetAppAsync(services.GetRequiredService<IServerApi>(), BoardBearer.Device, project, config, result.Handle, result.App, ct).ConfigureAwait(false);
            if (problem is not null) services.GetRequiredService<ActivityLog>().Write(LogKinds.Error, result.Handle, problem);
        }

        try
        {
            services.GetRequiredService<ClientWorker>().Kick();
        }
        catch (InvalidOperationException)
        {
            // The worker is not running (tests): the agent is still registered and homed.
        }

        return result;
    }

    public bool HasInstructions(string folder) => WorkGuidance.ExistingInstructionsFile(folder) is not null;

    public Task<string?> WriteStarterInstructionsAsync(string folder, string app, CancellationToken ct = default)
    {
        _ = ct;
        return Task.FromResult(WorkGuidance.TryWriteStarter(folder, app, out var path, out _) ? path : null);
    }

    public Task<IReadOnlyList<string>> WriteAliasesAsync(bool force, CancellationToken ct = default)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exe = CommandAliases.ResolveClientExe();
        var dir = CommandAliases.DefaultDirectory(exe);
        var code = CommandAliases.Install(dir, exe, force, output, error);
        if (code != 0)
        {
            throw new InvalidOperationException(error.ToString().Trim());
        }

        IReadOnlyList<string> lines = [.. output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        return Task.FromResult(lines);
    }

    public async Task<SetupDoctorResult> RunDoctorAsync(CancellationToken ct = default)
    {
        var report = await SetupCheck.RunAsync(services.GetRequiredService<DoctorService>().RunAsync, _setUp,
            services.GetRequiredService<TimeProvider>(), ct).ConfigureAwait(false);
        IReadOnlyList<string> lines = [.. report.Findings.Select(f => $"[{f.Severity}] {f.Title}: {f.Evidence}")];
        return new SetupDoctorResult(report.Healthy, lines);
    }
}
