namespace Coordboard.Client.Agents;

using Coordboard.Client.Config;

/// <summary>
/// CB-655: the machine setting for one agent CLI's path (<c>agentClis.&lt;cli&gt;.path</c>). A path is saved only after it
/// runs <c>--version</c>; a wrong one is refused with that error and never saved. Clearing it falls back to PATH.
/// </summary>
public sealed class CliPathService(ConfigStore config, AgentCliRegistry clis)
{
    public string? Get(string cli) =>
        config.Current.AgentClis.TryGetValue(DefaultAdapters.NormalizeApp(cli), out var p) ? p.Path : null;

    public async Task<CliStatus> SetAsync(string cli, string path, CancellationToken ct = default)
    {
        var name = DefaultAdapters.NormalizeApp(cli);
        path = (path ?? "").Trim();
        if (path.Length == 0) throw new InvalidOperationException("the path is empty");
        if (!File.Exists(path)) throw new InvalidOperationException($"no file at {path}");
        var status = await clis.CheckAsync(name, path, ct).ConfigureAwait(false);
        if (!status.Available) throw new InvalidOperationException(status.Reason ?? "the path did not run --version");
        config.Update(c => c.AgentClis[name] = new AgentCliPath { Path = status.Path });
        // CB-655 MUST: runs and lookups resolve through CommandResolver; keep it on the saved path.
        if (clis.Get(name)?.Command is { } command) CommandResolver.SetConfigured(command, status.Path);
        clis.Invalidate();
        return status;
    }

    public void Clear(string cli)
    {
        var name = DefaultAdapters.NormalizeApp(cli);
        config.Update(c => c.AgentClis.Remove(name));
        if (clis.Get(name)?.Command is { } command) CommandResolver.SetConfigured(command, null);
        clis.Invalidate();
    }
}