using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;

namespace Coordboard.Client.Setup;

/// <summary>The real wizard actions over a running client's services (config, sign-in, CLIs, agent setup, launchers, doctor).</summary>
/// <param name="services">The running client's services.</param>
/// <param name="config">The client's configuration store.</param>
/// <param name="boundPort">The port the running client listens on: the local-page link uses it, because a port saved during
/// the wizard only applies after a restart.</param>
public sealed class ClientSetupBackend(IServiceProvider services, ConfigStore config, int? boundPort = null) : ISetupBackend
{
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

    public async Task<bool> SignInAsync(CancellationToken ct = default)
    {
        var signIn = services.GetRequiredService<SignInService>();
        var url = await signIn.BeginAsync(ct).ConfigureAwait(false);
        services.GetRequiredService<IBrowserLauncher>().Open(url);
        // The local API (listening while the wizard runs) handles /callback and enrols the device.
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (await signIn.IsSignedInAsync(ct).ConfigureAwait(false))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }

        return await signIn.IsSignedInAsync(ct).ConfigureAwait(false);
    }

    public Task<CliInstallResult> InstallCliAsync(string cli, CancellationToken ct = default) =>
        services.GetRequiredService<CliInstallService>().InstallAsync(cli, "setup", ct);

    public async Task<AgentSetupResult> SetupAgentAsync(AgentSetupRequest request, CancellationToken ct = default)
    {
        var result = await services.GetRequiredService<AgentSetupService>().SetupAsync(request, ct).ConfigureAwait(false);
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
        var report = await services.GetRequiredService<DoctorService>().RunAsync(ct).ConfigureAwait(false);
        IReadOnlyList<string> lines = [.. report.Findings.Select(f => $"[{f.Severity}] {f.Title}: {f.Evidence}")];
        return new SetupDoctorResult(report.Healthy, lines);
    }
}
