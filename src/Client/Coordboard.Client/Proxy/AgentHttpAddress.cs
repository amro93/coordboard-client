using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Proxy;

/// <summary>
/// CB-3350: the old per-agent HTTP address (<c>/agents/{handle}/mcp</c>), which is being retired in favour of
/// <c>coordboard-client link</c>. Counts who still calls it (kept across restarts) and says whether it is on here:
/// the workspace's switch comes first, then this computer's (<see cref="ClientConfig.HttpAgentAddress"/>); with neither set
/// it works only for an agent that already has its secret. It never works without that secret, whatever is set.
/// </summary>
public sealed class AgentHttpAddress(ConfigStore config, AgentStateStore store, ICredentialVault credentials, TimeProvider clock) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HttpAddressUse> _uses = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unsaved = new(StringComparer.OrdinalIgnoreCase);
    private string? _loadedFor;

    /// <summary>The workspace's switch as the board last answered it. An older board says nothing: allowed.</summary>
    public bool Allowed { get; private set; } = true;

    /// <summary>Takes the workspace's switch from the answer to a sign of life (every ten seconds).</summary>
    public void Take(SupervisorStateDto answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        Allowed = answer.HttpAgentAddressAllowed ?? true;
    }

    public static string Supported(string handle) => $"connect the agent with `coordboard-client link {handle}` (or start `coordboard-client mcp {handle}`) instead";

    /// <summary>Why a call is refused before its secret is looked at, in one sentence; null when the address is on.</summary>
    public string? Refusal(string handle, bool hasSecret)
    {
        if (!Allowed) return $"The HTTP address of {handle} is switched off for this workspace: {Supported(handle)}.";
        return config.Current.HttpAgentAddress ?? hasSecret ? null : $"The HTTP address of {handle} is switched off on this computer: {Supported(handle)}.";
    }

    /// <summary>One call to the address, answered or refused: a refused one still shows an app that was not moved.</summary>
    public void Count(string handle)
    {
        var first = false;
        lock (_gate)
        {
            LoadOnce();
            var now = clock.GetUtcNow();
            first = !_uses.TryGetValue(handle, out var use);
            _uses[handle] = first ? new HttpAddressUse(now, now, 1) : use! with { LastSeen = now, Calls = use.Calls + 1 };
            _unsaved.Add(handle);
        }

        if (first) Save();
    }

    public HttpAddressUse? Use(string handle)
    {
        lock (_gate)
        {
            LoadOnce();
            return _uses.GetValueOrDefault(handle);
        }
    }

    /// <summary>Adds the address to a report: the computer's switch as it works now, and each agent's calls.</summary>
    public async Task<ClientReport> AddToAsync(ClientReport report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        Save();
        return report with
        {
            HttpAddress = await StateAsync(report.Agents.Select(a => a.Handle), ct).ConfigureAwait(false),
            Agents = [.. report.Agents.Select(a => a with { HttpAddress = Use(a.Handle) })],
        };
    }

    /// <summary>On: as set, or as the default works out: some agent here still has its secret.</summary>
    public async Task<HttpAddressState> StateAsync(IEnumerable<string> handles, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(handles);
        if (config.Current.HttpAgentAddress is { } set) return new HttpAddressState(set, true);
        foreach (var handle in handles)
        {
            if (!string.IsNullOrEmpty(await credentials.GetStringAsync(CredentialKeys.AgentMcpSecret(handle, config.Current.EnrolmentKey), ct).ConfigureAwait(false)))
            {
                return new HttpAddressState(true, false);
            }
        }

        return new HttpAddressState(false, false);
    }

    public void Dispose() => Save();

    private void LoadOnce()
    {
        var project = config.Current.Project;
        if (_loadedFor == project) return;
        _uses.Clear();
        _unsaved.Clear();
        foreach (var (handle, use) in store.LoadHttpAddressUses(project)) _uses[handle] = use;
        _loadedFor = project;
    }

    private void Save()
    {
        lock (_gate)
        {
            if (_unsaved.Count == 0 || _loadedFor is not { } project) return;
            store.SaveHttpAddressUses(project, _unsaved.ToDictionary(h => h, h => _uses[h]));
            _unsaved.Clear();
        }
    }
}
