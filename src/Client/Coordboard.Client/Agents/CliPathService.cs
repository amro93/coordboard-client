namespace Coordboard.Client.Agents;

using Coordboard.Client.Config;

/// <summary>
/// CB-655: the machine setting for one agent CLI's path (<c>agentClis.&lt;cli&gt;.path</c>). A path is saved only after it
/// runs <c>--version</c>; a wrong one is refused with that error and never saved. Clearing it falls back to PATH.
/// CB-656: a CLI the client has no run adapter for yet is still installed and its path saved
/// and validated here, so its install works before its adapter lands.
/// </summary>
public sealed class CliPathService(ConfigStore config, AgentCliRegistry clis, IProcessRunner? runner = null)
{
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);

    public string? Get(string cli) =>
        config.Current.AgentClis.TryGetValue(DefaultAdapters.NormalizeApp(cli), out var p) ? p.Path : null;

    /// <summary>Validates <paramref name="path"/> with <c>--version</c>; a registry CLI through its adapter, any other recipe directly.</summary>
    public async Task<CliStatus> CheckAsync(string cli, string path, CancellationToken ct = default)
    {
        var name = DefaultAdapters.NormalizeApp(cli);
        path = (path ?? "").Trim();
        if (path.Length == 0) throw new InvalidOperationException("the path is empty");
        if (!File.Exists(path)) throw new InvalidOperationException($"no file at {path}");
        if (clis.Get(name) is not null) return await clis.CheckAsync(name, path, ct).ConfigureAwait(false);
        if (runner is null) throw new InvalidOperationException($"unknown agent CLI {name}");
        var spec = new ProcessSpec(path, ["--version"], null, new Dictionary<string, string>(StringComparer.Ordinal), null);
        var (exit, lines) = await CliInstallCatalog.RunAsync(runner, spec, VersionTimeout, ct).ConfigureAwait(false);
        var version = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
        if (exit != 0) throw new InvalidOperationException($"--version exited {exit}");
        var provider = CliInstallCatalog.TryGet(name)?.Provider ?? name;
        return new CliStatus(name, provider, Available: true, Path: path, Version: version, Reason: null, Source: "setting");
    }

    public async Task<CliStatus> SetAsync(string cli, string path, CancellationToken ct = default)
    {
        var name = DefaultAdapters.NormalizeApp(cli);
        var status = await CheckAsync(name, path, ct).ConfigureAwait(false);
        if (!status.Available) throw new InvalidOperationException(status.Reason ?? "the path did not run --version");
        clis.Expect(name, status.Path);
        config.Update(c => c.AgentClis[name] = new AgentCliPath { Path = status.Path });
        if (name == Acp.AcpRegistry.ClaudeAdapter) CommandResolver.UsesInstalledClaude = false; // CB-2286: another adapter is tried as it is
        // CB-655 MUST: runs and lookups resolve through CommandResolver; keep it on the saved path.
        if (CommandOf(name) is { } command) CommandResolver.SetConfigured(command, status.Path);
        clis.Remember(status);
        clis.Invalidate();
        return status;
    }

    public void Clear(string cli)
    {
        var name = DefaultAdapters.NormalizeApp(cli);
        clis.Expect(name, null);
        config.Update(c => c.AgentClis.Remove(name));
        if (name == Acp.AcpRegistry.ClaudeAdapter) CommandResolver.UsesInstalledClaude = false;
        // CB-3177: the check that follows gives the runs their new path. Until then they keep the old one: an app that is only
        // in a detected folder, not on PATH, would not be found at all.
        if (!clis.Invalidate() && CommandOf(name) is { } command) CommandResolver.SetConfigured(command, null);
    }

    /// <summary>The binary name for the resolver: the adapter's, else the install recipe's (an adapterless CLI).</summary>
    private string? CommandOf(string name) =>
        clis.Get(name)?.Command ?? CliInstallCatalog.TryGet(name)?.Command;
}