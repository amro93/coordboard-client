using System.Collections.Concurrent;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-3636: one job at a time for each agent, and none waits for another agent's. A window that waits for a person (Claude
/// Code asks whether to trust the folder) then holds up only its own agent. One small lock for each agent of this client stays.
/// </summary>
internal sealed class AgentLanes
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _lanes = new(StringComparer.OrdinalIgnoreCase);

    public async Task<T> RunAsync<T>(string handle, Func<Task<T>> job, CancellationToken ct)
    {
        var lane = _lanes.GetOrAdd(handle, _ => new SemaphoreSlim(1, 1));
        await lane.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await job().ConfigureAwait(false);
        }
        finally
        {
            lane.Release();
        }
    }
}
