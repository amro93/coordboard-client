using System.Collections.Concurrent;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-894: whether a Kilo agent has open work, for the auto-start (CB-720). A failed board read (board down, 401, 403)
/// counts as no work, so no session is started blind, and says so in the activity log at most once per agent every
/// <see cref="LogGap"/>. Anything else (a bug, cancellation on shutdown) is not swallowed; a
/// request timeout is a failed read: it reaches the client loop.
/// </summary>
public sealed class OpenWorkCheck(IServerApi api, ActivityLog log, TimeProvider clock)
{
    public static readonly TimeSpan LogGap = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _loggedAt = new(StringComparer.Ordinal);

    public async Task<bool> HasOpenWorkAsync(string token, string project, string handle, CancellationToken ct = default)
    {
        try
        {
            var open = (await api.GetReceiptsAsync(token, project, handle, openOnly: true, ct).ConfigureAwait(false)).Count > 0;
            _loggedAt.TryRemove(handle, out _);
            return open;
        }
        // An HttpClient timeout (board slow, not down) is a TaskCanceledException while ct is not cancelled: a failed read
        // too. Only a cancellation of ct itself (shutdown) propagates.
        catch (Exception e) when (e is ServerApiException or HttpRequestException
                                  || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            var now = clock.GetUtcNow();
            if (!_loggedAt.TryGetValue(handle, out var at) || now - at >= LogGap)
            {
                _loggedAt[handle] = now;
                log.Write(LogKinds.Error, handle, $"kilo auto-start: could not read {handle}'s open work ({e.Message}); no session started");
            }

            return false;
        }
    }
}
