using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-2286: a Claude Code agent on this device gets its ACP adapter without a click or an approval (the PO's request is the
/// standing approval, for this one pinned recipe and the Node.js it needs). The worker calls <see cref="EnsureAsync"/> in the
/// background on every loop: it does nothing while the adapter works, installs the missing adapter, and repairs one whose
/// session can't start because the Claude native binary is missing. The copy it installed itself follows the client's pin; an
/// adapter the person installed is never up- or downgraded. Success means an ACP session really opened. A failure is
/// retried with backoff (<see cref="ClaudeAcpInstallState"/>); until then the agent works MCP-only.
/// </summary>
public sealed class ClaudeAcpAutoInstall(
    AgentHost host,
    ConfigStore config,
    AgentCliRegistry clis,
    CliInstallService installs,
    PrivateNodeRuntime nodes,
    AcpDiscovery discovery,
    ClaudeAcpInstallState state,
    ActivityLog log)
{
    /// <summary>The adapter's error when npm left out its platform package (seen on win32-x64, 2026-12-22).</summary>
    private const string NativeBinaryMissing = "native binary not found";

    private sealed record ClaudeAgent(string Handle, string? App, AgentLocalConfig? Local);

    public async Task EnsureAsync(CancellationToken ct = default)
    {
        if (state.Folder is not { } folder || !config.Current.AutoInstallClaudeAcp) return;
        var agents = ClaudeAgents();
        if (agents.Count == 0 || !state.IsDue) return;

        await clis.EnsureRecipesCheckedAsync(ct).ConfigureAwait(false);
        var missing = NeedsInstall(Status());
        var broken = missing ? null : agents.FirstOrDefault(a => LacksNativeBinary(discovery.Last(a.Handle)));
        if (!missing && broken is null) return;
        if (!await state.Gate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (missing)
            {
                // The status is cached: look again, so an adapter the person installed meanwhile is never replaced.
                await clis.CheckRecipesAsync(ct).ConfigureAwait(false);
                var now = Status();
                if (!NeedsInstall(now)) return;
                if (now?.Reason?.Contains("timed out", StringComparison.OrdinalIgnoreCase) == true)
                {
                    state.Failed("the installed adapter did not answer --version in time"); // a busy computer, not a missing adapter
                    return;
                }
            }

            log.Write(LogKinds.Info, null, missing
                ? "Claude ACP adapter missing or older than the pin: installing it automatically"
                : "Claude ACP adapter can't start a session: repairing it automatically");
            var (ok, detail) = missing
                ? await InstallAsync(agents[0], folder, ct).ConfigureAwait(false)
                : await RepairAsync(broken!, folder, reinstall: true, ct).ConfigureAwait(false);
            if (ok) state.Succeeded();
            else state.Failed(detail);
            installs.RecordAutomatic(missing ? "install" : "repair", detail, ok);
            log.Write(ok ? LogKinds.Info : LogKinds.Error, null, $"Claude ACP adapter: {detail}");

            // The console goes live now, with no client restart; if a check is running, the next loop checks again.
            foreach (var agent in agents) discovery.Forget(agent.Handle);
            await discovery.ReportAsync(agents.Select(a => (a.Handle, a.App)), force: true, ct).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<(bool Ok, string Detail)> InstallAsync(ClaudeAgent agent, string folder, CancellationToken ct)
    {
        var installed = await installs.InstallAdapterCopyAsync(folder, nodes, ct).ConfigureAwait(false);
        if (!installed.Ok) return (false, installed.Detail);
        var check = await CheckAsync(agent, ct).ConfigureAwait(false);
        if (check.Supported) return (true, installed.Detail);
        if (!LacksNativeBinary(check)) return (false, $"{installed.Detail} Its ACP session does not start yet: {check.Reason}");
        var (ok, detail) = await RepairAsync(agent, folder, reinstall: false, ct).ConfigureAwait(false);
        return (ok, $"{installed.Detail} {detail}");
    }

    /// <summary>
    /// The adapter runs but has no Claude binary to start: first point it at the Claude Code CLI installed here, else install
    /// the client's own copy with its optional (platform) packages.
    /// </summary>
    private async Task<(bool Ok, string Detail)> RepairAsync(ClaudeAgent agent, string folder, bool reinstall, CancellationToken ct)
    {
        string? tried = null;
        if (CommandResolver.TryFind("claude") is { } claude && !CommandResolver.UsesInstalledClaude)
        {
            CommandResolver.UsesInstalledClaude = true;
            var opened = false;
            try
            {
                var check = await CheckAsync(agent, ct).ConfigureAwait(false);
                opened = check.Supported;
                if (opened)
                {
                    config.Update(c =>
                    {
                        if (!c.AgentClis.TryGetValue(AcpRegistry.ClaudeAdapter, out var entry)) c.AgentClis[AcpRegistry.ClaudeAdapter] = entry = new AgentCliPath();
                        entry.UseInstalledClaude = true;
                    });
                    return (true, $"The adapter had no Claude binary of its own; it now starts the installed Claude Code CLI ({claude}).");
                }

                tried = $"With the installed Claude Code CLI ({claude}) its session did not start: {check.Reason}.";
            }
            finally
            {
                if (!opened) CommandResolver.UsesInstalledClaude = false;
            }
        }

        if (!reinstall) return (false, tried ?? "It has no Claude binary and no Claude Code CLI was found on this computer.");
        var installed = await installs.InstallAdapterCopyAsync(folder, nodes, ct).ConfigureAwait(false);
        if (!installed.Ok) return (false, Join(tried, installed.Detail));
        var after = await CheckAsync(agent, ct).ConfigureAwait(false);
        return after.Supported
            ? (true, "Reinstalled with its platform package. " + installed.Detail)
            : (false, Join(tried, $"{installed.Detail} Its ACP session still does not start: {after.Reason}"));

        static string Join(string? first, string second) => first is null ? second : first + " " + second;
    }

    private Task<AcpCheck> CheckAsync(ClaudeAgent agent, CancellationToken ct) =>
        discovery.CheckCommandAsync(AcpRegistry.For("claude-code", agent.Local?.Acp, agent.Local?.AcpEnv).Command!, agent.Local?.WorkDir, ct);

    private bool NeedsInstall(CliStatus? status) =>
        status is not { Available: true } || (status.UpgradeAvailable && installs.IsOwnCopy(status.Path));

    private CliStatus? Status() => clis.RecipeStatuses.FirstOrDefault(s => s.Name == AcpRegistry.ClaudeAdapter);

    private static bool LacksNativeBinary(AcpCheck? check) =>
        check is { Supported: false } && check.Reason?.Contains(NativeBinaryMissing, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The Claude Code agents here that use the adapter by its name (an agent with its own path or <c>acp none</c> keeps its choice).</summary>
    private List<ClaudeAgent> ClaudeAgents()
    {
        var cfg = config.Current;
        var found = new List<ClaudeAgent>();
        foreach (var a in host.Agents.Where(a => !a.Retired))
        {
            var local = cfg.Agents.GetValueOrDefault(a.Handle);
            var app = local?.App is { Length: > 0 } own && own != AgentLocalConfig.AttachedSessionApp ? own : a.App;
            if (DefaultAdapters.NormalizeApp(app ?? "") != "claude-code") continue;
            if (AcpRegistry.For(app, local?.Acp).Command?.Executable != AcpRegistry.ClaudeAdapter) continue;
            found.Add(new(a.Handle, a.App, local));
        }

        return found;
    }
}
