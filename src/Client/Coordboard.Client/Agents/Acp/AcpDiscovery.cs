using System.Collections.Concurrent;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1202: which ACP server command each agent app has (the spikes CB-1206 and CB-1661 checked these). An app with no entry
/// is MCP-only. A per-agent <c>acp</c> command in client.json (CB-1204, with its <c>acpEnv</c>) replaces the entry ("none" makes
/// the agent MCP-only).
/// </summary>
public static class AcpRegistry
{
    /// <summary>The override value that turns ACP off for an agent.</summary>
    public const string None = "none";
    /// <summary>CB-1745: the claude-agent-acp adapter launches the Claude Code CLI named in this environment variable.</summary>
    public const string ClaudeExecutableVariable = "CLAUDE_CODE_EXECUTABLE";

    /// <summary>CB-2205: the npm package's executable that gives Claude Code an ACP server.</summary>
    public const string ClaudeAdapter = "claude-agent-acp";

    private static readonly Dictionary<string, AcpAgentCommand> Known = new(StringComparer.Ordinal)
    {
        ["kilo-code"] = new("kilo", ["acp"]),
        ["antigravity"] = new("agy", ["acp"]),
        ["claude-code"] = new(ClaudeAdapter, []),
    };

    /// <summary>The ACP command for the agent, or null with the reason it is MCP-only.</summary>
    public static (AcpAgentCommand? Command, string? Reason) For(string? app, string? overrideCommand,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideCommand))
        {
            var parts = overrideCommand.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts[0].Equals(None, StringComparison.OrdinalIgnoreCase)) return (null, "ACP turned off for this agent (acp none)");
            return (WithClaudeExecutable(new AcpAgentCommand(parts[0], parts[1..], environment)), null);
        }

        var key = DefaultAdapters.NormalizeApp(app ?? "");
        return Known.TryGetValue(key, out var cmd)
            ? (WithClaudeExecutable(environment is null ? cmd : cmd with { Environment = environment }), null)
            : (null, $"no ACP command known for {(key.Length == 0 ? "this app" : key)}");
    }

    /// <summary>CB-2205: whether an executable is the Claude Code ACP adapter (a bare name or a path, with or without a .cmd/.exe suffix).</summary>
    public static bool IsClaudeAdapter(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return false;
        var name = Path.GetFileNameWithoutExtension(executable.Trim().Replace('\\', '/'));
        return name.Equals(ClaudeAdapter, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>CB-1745: the client environment's CLAUDE_CODE_EXECUTABLE when it points at an existing Claude Code CLI; else the
    /// installed CLI when the adapter was repaired to use it (CB-2286, found again each time, so a CLI update is followed).</summary>
    public static string? ClaudeExecutable()
    {
        var path = Environment.GetEnvironmentVariable(ClaudeExecutableVariable)?.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return path;
        return CommandResolver.UsesInstalledClaude ? CommandResolver.TryFind("claude") : null;
    }

    /// <summary>CB-1745: claude-agent-acp launches the CLI named in CLAUDE_CODE_EXECUTABLE; pass it when the CLI is installed
    /// outside PATH. An explicit acpEnv value (the agent's client.json) wins.</summary>
    internal static AcpAgentCommand WithClaudeExecutable(AcpAgentCommand command)
    {
        if (!Path.GetFileNameWithoutExtension(command.Executable.Replace('\\', '/')).Equals("claude-agent-acp", StringComparison.OrdinalIgnoreCase))
            return command;
        if (command.Environment?.Keys.Any(k => k.Equals(ClaudeExecutableVariable, StringComparison.OrdinalIgnoreCase)) == true) return command;
        if (ClaudeExecutable() is not { } path) return command;
        var env = command.Environment is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(command.Environment, StringComparer.Ordinal);
        env[ClaudeExecutableVariable] = path;
        return command with { Environment = env };
    }
}

/// <summary>CB-1202: what one discovery found for an agent.</summary>
public sealed record AcpCheck(bool Supported, int? Protocol, string? Agent, IReadOnlyList<string> AuthMethods, string? Reason,
    bool TakesImages = false, bool TakesFiles = false)
{
    public static AcpCheck McpOnly(string reason, string? agent = null) => new(false, null, agent, [], reason);

    /// <summary>"ACP v1 (kilo/7.8.40)" or "MCP-only (reason)", the board's wording.</summary>
    public override string ToString() =>
        Supported ? $"ACP v{Protocol ?? 1}{(Agent is null ? "" : $" ({Agent})")}" : $"MCP-only ({Reason})";
}

/// <summary>
/// CB-1202: finds per agent whether it speaks ACP v1 and tells the board. The registry names the agent's ACP command; a live
/// initialize + session/new handshake (no prompt, so no model tokens) confirms it. A failed, refused or timed-out handshake
/// records the agent as MCP-only with the reason; it never throws and never holds up enrolment or the MCP path.
/// Runs when an agent is homed or the client starts, once a day after that, and at once when the agent's app, command or
/// folder changes; <see cref="ReportAsync"/> with force runs it now (<c>coordboard-client acp-check</c>).
/// </summary>
public sealed class AcpDiscovery(IAcpSessionClient acp, IServerApi api, IDeviceTokenSource deviceTokens, ConfigStore config, TimeProvider clock,
    ActivityLog log)
{
    public static readonly TimeSpan Refresh = TimeSpan.FromHours(24);

    private sealed record State(string Key, AcpCheck Result, DateTimeOffset? SentAt, DateTimeOffset? FailedAt, int Failures);

    // CB-1875: after a failed report, retry the cached result after 5, then 15, then 60 minutes instead of running the
    // ACP handshake on every 30-second client loop.
    private static readonly TimeSpan[] FailureBackoff = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)];

    private readonly ConcurrentDictionary<string, State> _state = new(StringComparer.Ordinal);
    private int _running;

    /// <summary>Runs the check for one agent (no report).</summary>
    public async Task<AcpCheck> CheckAsync(string handle, string? app, CancellationToken ct = default)
    {
        var local = config.Current.Agents.GetValueOrDefault(handle);
        var (command, why) = AcpRegistry.For(local?.App ?? app, local?.Acp, local?.AcpEnv);
        return command is null ? AcpCheck.McpOnly(why!) : await CheckCommandAsync(command, local?.WorkDir, ct).ConfigureAwait(false);
    }

    /// <summary>CB-2286: the last result for the agent, or null when none is known.</summary>
    internal AcpCheck? Last(string handle) => _state.GetValueOrDefault(handle)?.Result;

    /// <summary>CB-2286: the agent's adapter changed: the next loop checks it again.</summary>
    internal void Forget(string handle) => _state.TryRemove(handle, out _);

    /// <summary>The live handshake (initialize and session/new, no prompt) with one ACP command.</summary>
    internal async Task<AcpCheck> CheckCommandAsync(AcpAgentCommand command, string? workDir, CancellationToken ct)
    {
        var folder = !string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir) ? workDir : Path.GetTempPath();
        AcpOpenResult opened;
        try
        {
            opened = await acp.OpenAsync(command with { OnlyChecked = true }, folder, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The session client reports agent problems as failures; anything else still only means "use MCP".
            return AcpCheck.McpOnly($"{command}: {e.Message}");
        }

        if (opened.Session is not { } session) return AcpCheck.McpOnly(Reason(command, opened.Failure!), opened.Failure?.Agent);
        await using (session.ConfigureAwait(false))
        {
            return new AcpCheck(true, 1, session.Agent, session.AuthMethods, null, session.TakesImages, session.TakesFiles);
        }
    }

    /// <summary>
    /// Checks the agents whose result is due (or all with <paramref name="force"/>) and reports each to the board. One run at
    /// a time: a call while one runs returns at once (the worker calls it every loop). Returns what was checked.
    /// </summary>
    public async Task<IReadOnlyList<(string Handle, AcpCheck Result)>> ReportAsync(IEnumerable<(string Handle, string? App)> agents, bool force,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(agents);
        var done = new List<(string, AcpCheck)>();
        if (Interlocked.Exchange(ref _running, 1) == 1) return done;
        try
        {
            var cfg = config.Current;
            if (cfg.Project is null) return done;
            string? token = null;
            foreach (var (handle, app) in agents)
            {
                var local = cfg.Agents.GetValueOrDefault(handle);
                var key = $"{local?.App ?? app}|{local?.Acp}|{local?.WorkDir}|{AcpRegistry.ClaudeExecutable()}|{ResolvedCommand(local?.App ?? app, local?.Acp)}";
                var now = clock.GetUtcNow();
                _state.TryGetValue(handle, out var prior);
                var sameKey = prior is not null && string.Equals(prior.Key, key, StringComparison.Ordinal);
                if (!force && sameKey)
                {
                    if (prior!.SentAt is { } sentAt && now - sentAt < Refresh) continue;
                    if (prior.FailedAt is { } failedAt && now - failedAt < Backoff(prior.Failures)) continue;
                }

                AcpCheck result;
                if (!force && sameKey && prior!.FailedAt is not null)
                {
                    // CB-1875: the last check is remembered even when its report failed, so a retry only resends it.
                    result = prior.Result;
                }
                else
                {
                    result = await CheckAsync(handle, app, ct).ConfigureAwait(false);
                }

                done.Add((handle, result));
                try
                {
                    token ??= await deviceTokens.GetAsync(ct).ConfigureAwait(false);
                    await api.ReportAcpAsync(token, cfg.Project, handle,
                        new AcpReport(result.Supported, result.Protocol, result.Agent, [.. result.AuthMethods], result.Reason,
                            result.Supported ? result.TakesImages : null, result.Supported ? result.TakesFiles : null), ct).ConfigureAwait(false);
                    var changed = prior is null || prior.Result.ToString() != result.ToString();
                    _state[handle] = new State(key, result, now, null, 0);
                    if (changed) log.Write(LogKinds.Info, handle, $"ACP discovery: {result}");
                }
                catch (Exception e) when (e is ServerApiException or HttpRequestException)
                {
                    log.Write(LogKinds.Error, handle, $"ACP discovery report failed: {e.Message}");
                    var failures = (sameKey && prior?.FailedAt is not null ? prior.Failures : 0) + 1;
                    _state[handle] = new State(key, result, sameKey ? prior?.SentAt : null, now, failures);
                }
            }

            return done;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private static TimeSpan Backoff(int failures) =>
        FailureBackoff[Math.Clamp(failures - 1, 0, FailureBackoff.Length - 1)];

    /// <summary>CB-2205: the resolved ACP executable is part of the check's key, so installing or updating an adapter rechecks the agent.</summary>
    private static string ResolvedCommand(string? app, string? acp) =>
        AcpRegistry.For(app, acp).Command is { } command
            ? StdioAcpTransport.ResolveExecutable(command.Executable) ?? command.Executable
            : "";

    private static string Reason(AcpAgentCommand command, AcpDelivery failure) => failure.Failure switch
    {
        AcpFailure.NotInstalled when AcpRegistry.IsClaudeAdapter(command.Executable) => "Claude ACP adapter not installed",
        AcpFailure.NotInstalled => $"{command.Executable} is not installed",
        AcpFailure.Timeout => $"{command}: no answer in time ({failure.Detail})",
        AcpFailure.ProtocolVersion => failure.Detail ?? "another ACP protocol than 1",
        _ => $"{command}: {failure.Failure?.ToString().ToLowerInvariant() ?? "failed"} ({failure.Detail})",
    };
}
