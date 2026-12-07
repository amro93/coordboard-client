using System.Collections.Concurrent;
using Coordboard.Client.Auth;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>What a wait ended with (CB-428).</summary>
public static class WaitStatus
{
    /// <summary>New work: <see cref="WaitResult.Text"/> is the board's [board] line.</summary>
    public const string Work = "work";

    /// <summary>The asked seconds passed with nothing new.</summary>
    public const string Timeout = "timeout";

    /// <summary>The board said stop (PAUSED, STOP, a usage limit, not a participant): the text says what.</summary>
    public const string Stopped = "stopped";

    public const string NotAttached = "not-attached";

    /// <summary>The board can't be reached, or the agent's token was refused.</summary>
    public const string Lost = "lost";

    /// <summary>A newer wait for the same agent took over.</summary>
    public const string Replaced = "replaced";
}

public sealed record WaitResult(string Status, string Text);

/// <summary>CB-826: whether an agent is attached on this device and has a live waiter, read without starting a wait.</summary>
public sealed record WaiterState(bool Attached, bool Waiting);

/// <summary>
/// CB-428: <c>coordboard-client wait &lt;agent&gt;</c>. An interactive session attached by hand (run, or board-connect over
/// MCP) can't be woken by the board between turns; it starts this as a background command before it ends a turn, and its
/// app re-invokes it when the command exits. The daemon waits through the agent's own attach (its current session and
/// token: it never attaches or takes over), calling <c>board_wait</c> until there is new work, the board says stop, or the
/// asked time passes. One waiter per agent: a new wait ends the earlier one with <see cref="WaitStatus.Replaced"/>.
/// </summary>
public sealed class AgentWaiter(AgentHost host, IServerApi api, IAgentTokenSource tokens, ActivityLog log, TimeProvider clock)
{
    /// <summary>Longest single board_wait asked of the board (the board caps it per app too).</summary>
    public const int CallSeconds = 50;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _waiters = new(StringComparer.Ordinal);

    /// <summary>
    /// CB-826: is a waiter running for the agent right now? A check must never start a wait of its own: one wait per
    /// agent, so a probing wait would cancel the real one (<see cref="WaitStatus.Replaced"/>) and leave none behind.
    /// </summary>
    public WaiterState State(string handle) =>
        new(host.AttachedBinding(handle) is not null, _waiters.ContainsKey(handle));

    public Task<WaitResult> WaitAsync(string handle, int? seconds, CancellationToken ct = default) =>
        WaitAsync(handle, seconds, fresh: false, ct);

    /// <summary>
    /// CB-861: <paramref name="fresh"/> asks the board only for work since the agent's last wake, so a follow waiter
    /// (<c>wait --follow</c>) that waits again right after a wake is not answered again by mail its session hasn't settled.
    /// </summary>
    public async Task<WaitResult> WaitAsync(string handle, int? seconds, bool fresh, CancellationToken ct = default)
    {
        using var mine = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _waiters.AddOrUpdate(handle, mine, (_, earlier) =>
        {
            try
            {
                earlier.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The earlier wait ended and disposed its source between the lookup and this cancel: nothing to stop.
            }

            return mine;
        });
        try
        {
            return await LoopAsync(handle, seconds, fresh, mine.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WaitResult(WaitStatus.Replaced, $"{handle}: a newer wait for this agent took over.");
        }
        finally
        {
            _waiters.TryRemove(new KeyValuePair<string, CancellationTokenSource>(handle, mine));
        }
    }

    /// <summary>The board_wait arguments: <c>fresh</c> only when asked, so an older board never sees an unknown argument.</summary>
    internal static object BoardWaitArgs(int seconds, bool fresh) =>
        fresh ? new { seconds, fresh = true } : new { seconds };

    private async Task<WaitResult> LoopAsync(string handle, int? seconds, bool fresh, CancellationToken ct)
    {
        var deadline = seconds is > 0 ? clock.GetUtcNow().AddSeconds(seconds.Value) : (DateTimeOffset?)null;
        log.Write(LogKinds.Proxy, handle, deadline is null ? "wait: started" : $"wait: started for {seconds} s");
        var refused = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested(); // replaced by a newer wait, or the caller went away
            var left = deadline is { } d ? (int)Math.Ceiling((d - clock.GetUtcNow()).TotalSeconds) : CallSeconds;
            if (left <= 0)
            {
                return new WaitResult(WaitStatus.Timeout, $"No new work in {seconds} s.");
            }

            if (host.AttachedBinding(handle) is not { } binding)
            {
                return new WaitResult(WaitStatus.NotAttached,
                    $"{handle} is not attached on this device: start the app session (board-connect or coordboard-client run) first.");
            }

            string text;
            try
            {
                var jwt = await tokens.GetAsync(handle, binding.SessionId, ct).ConfigureAwait(false);
                text = await api.CallToolAsync(jwt, binding.Project, "board_wait", BoardWaitArgs(Math.Min(left, CallSeconds), fresh), ct).ConfigureAwait(false);
            }
            catch (ServerApiException e) when (e.Status == 401 && !refused)
            {
                refused = true; // an expired token: fetch a fresh one once
                tokens.Invalidate(handle, binding.SessionId);
                continue;
            }
            catch (Exception e) when (e is ServerApiException or HttpRequestException)
            {
                log.Write(LogKinds.Error, handle, $"wait: {e.Message}");
                return new WaitResult(WaitStatus.Lost, $"The board can't be reached for {handle}: {e.Message}");
            }

            refused = false;
            text = text.Trim();
            if (text.StartsWith("[board]", StringComparison.Ordinal))
            {
                log.Write(LogKinds.Proxy, handle, $"wait: {text}");
                return new WaitResult(WaitStatus.Work, text);
            }

            if (!text.StartsWith("No new work", StringComparison.Ordinal))
            {
                return new WaitResult(WaitStatus.Stopped, text);
            }
        }
    }
}
