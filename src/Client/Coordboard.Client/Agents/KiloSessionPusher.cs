using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>Where a live Kilo session for an agent listens (<c>coordboard-client kilo-session</c>, CB-545).</summary>
/// <param name="Handle">The agent.</param>
/// <param name="Port">The port kilo serve listens on (127.0.0.1).</param>
/// <param name="WorkDir">The agent's folder: the session the person works in is the latest one there.</param>
/// <param name="PasswordKey">The credential-store key of the session's server password (never in client.json or logs).</param>
public sealed record KiloSessionTarget(string Handle, int Port, string? WorkDir, Security.CredentialName PasswordKey);

/// <summary>
/// CB-675: what a push knows beyond the open work: the card the agent has in progress, the token budget at which a
/// conversation is replaced, and where a context restart is reported. All optional: a push with none of them behaves
/// as before.
/// </summary>
/// <param name="OpenWork">The board peek: the agent's open work, or null when nothing is open.</param>
/// <param name="CardInProgress">The card the agent holds now, or null when it has none (it just finished one).</param>
/// <param name="ContextBudgetTokens">A conversation at or past this many context tokens is replaced (0 = never).</param>
/// <param name="ReportContextRestart">Tells the board a conversation was replaced because it was full.</param>
/// <param name="ReportCompacted">CB-754: tells the board a conversation was compacted (the text says from what size).</param>
/// <param name="OpenMessages">CB-2017: the agent's open messages, named in the window's note only (never in the prompt).</param>
public sealed record KiloPushContext(
    Func<CancellationToken, Task<WakePeek?>> OpenWork,
    Func<CancellationToken, Task<string?>>? CardInProgress = null,
    long ContextBudgetTokens = 0,
    Func<string, string?, CancellationToken, Task>? ReportContextRestart = null,
    Func<string, string?, CancellationToken, Task>? ReportCompacted = null,
    Func<CancellationToken, Task<IReadOnlyList<ReceiptStateDto>>>? OpenMessages = null);

/// <summary>CB-675: the conversation the pusher prompts, with the context tokens Kilo reports for it.</summary>
/// <param name="Id">The Kilo session id.</param>
/// <param name="ContextTokens">Input + cached input + output of its last turn: what fills the model's window.</param>
/// <param name="Model">CB-705: the model the session runs ("provider/model"), as Kilo names it, or null when unknown.</param>
public sealed record KiloConversation(string Id, long ContextTokens, string? Model = null);

/// <summary>
/// CB-545: pushes the board's new work into a live interactive Kilo session (<c>kilo serve</c> with the TUI attached) as a
/// prompt, so the session starts a turn at once instead of looping <c>board_wait</c>. One loop per agent: a push while the
/// session is busy waits for its turn to end and is posted once (pushes in between are combined). Before posting it asks
/// the board whether anything is still open for the agent, so a message the session already handled starts no turn.
/// </summary>
public sealed class KiloSessionPusher(ICredentialVault credentials, ActivityLog log, TimeProvider clock, HttpMessageHandler? handler = null)
{
    /// <summary>The prompt the session gets (CB-613: the shared wake prompt, naming the open work).</summary>
    public static string Prompt(WakePeek? peek) => WakePrompt.Build(peek);

    /// <summary>How often a busy session is asked whether its turn ended.</summary>
    public TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>A turn longer than this: the push gives up (the next push tries again).</summary>
    public TimeSpan MaxBusyWait { get; init; } = TimeSpan.FromMinutes(60);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, Loop> _loops = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WatchRun> _watches = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _watchStop = new();

    /// <summary>CB-644: the pauses before resuming a turn that ended on an error; tests shorten it.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];

    private sealed class Loop
    {
        public readonly object Gate = new();
        public bool Pending;
        public bool Running;
        public string? LastPostedFingerprint;
        public string? LastCard; // CB-675: the card in progress at the last push, to reset once when it leaves
        public string? LastError;
        public DateTimeOffset? LastPushedAt;
        public bool? Busy; // CB-693: what the last status read saw (null: not read, or the session did not answer)
        public KiloPermissionPrompt? Permission; // CB-1587: the prompt a busy turn waits on (null: none, or not read)
        public string? Model; // CB-705: the model the session really runs, for the board's participant
        public (string Provider, string Model)? Requested; // CB-727: a model set on the board, named on the next prompt
        public IReadOnlyList<string>? Models; // CB-727: the models the session's configured providers offer
        public (string Session, long Tokens)? Compacted; // CB-754: what the push compacted, until the next turn grows it
        public readonly Dictionary<string, DateTimeOffset> Toasted = new(StringComparer.Ordinal); // CB-2017: notes shown lately (used by the one running loop)
        public Task Task = Task.CompletedTask;
    }

    /// <summary>CB-644: one watcher per handle, with its own stop so only that agent's stream ends.</summary>
    private sealed class WatchRun
    {
        public readonly object Gate = new();
        public CancellationTokenSource? Cts;
        public Task Task = Task.CompletedTask;
        public string? CompactedSession; // CB-754: the conversation the watch compacted after an overflow, and when
        public DateTimeOffset CompactedAt;
        public string? FullSession; // CB-2018: the full conversation last reported with auto compact off, and when
        public DateTimeOffset FullAt;
        public string? FailingCard; // CB-3166: the card and the conversation whose failed turns are being resumed
        public string? FailingSession;
        public int Resumes; // how many "continue" prompts were tried for them
        public bool Errored; // reported errored: no more prompts until a turn ends well or the card changes
    }

    /// <summary>CB-2017: the same note is shown once in this time, so repeated pushes don't fill the window.</summary>
    public TimeSpan ToastRepeatWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>CB-754: how each agent keeps its conversation; an agent the board has not named compacts (the default).</summary>
    private readonly ConcurrentDictionary<string, bool> _fresh = new(StringComparer.Ordinal);

    /// <summary>CB-754: an overflow this soon after the watch compacted the same conversation starts a fresh one instead.</summary>
    public TimeSpan CompactGrace { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>CB-754: how long a compaction (the summary turn) may take before it counts as failed.</summary>
    public TimeSpan CompactTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// CB-754: the board's conversation setting for the agent: "fresh" starts a fresh conversation for each card and when
    /// one is full (CB-675); anything else (compact, or not given) keeps one conversation and compacts it when it is long.
    /// </summary>
    public void SetConversation(string handle, string? mode)
    {
        var fresh = string.Equals(mode, "fresh", StringComparison.OrdinalIgnoreCase);
        if (_fresh.TryGetValue(handle, out var was) && was == fresh) return;
        _fresh[handle] = fresh;
        log.Write(LogKinds.Info, handle, fresh
            ? "kilo session: a fresh conversation for each card (set on the board)"
            : "kilo session: one conversation, compacted when it gets long (set on the board)");
    }

    /// <summary>CB-754: whether the agent keeps one conversation and compacts it (the default).</summary>
    public bool Compacts(string handle) => !_fresh.TryGetValue(handle, out var fresh) || !fresh;

    /// <summary>CB-2018: the agents whose conversation is never compacted or replaced because of its size.</summary>
    private readonly ConcurrentDictionary<string, bool> _autoCompactOff = new(StringComparer.Ordinal);

    /// <summary>
    /// CB-2018: the board's auto compact setting for the agent. Off: no budget and no compaction or fresh conversation on an
    /// overflow, which is only reported; the agent app compacts by itself. A fresh conversation per card (the "fresh"
    /// setting) still starts, because a finished card asks for it, not the size.
    /// </summary>
    public void SetAutoCompact(string handle, bool on)
    {
        if (AutoCompacts(handle) == on) return;
        if (on)
        {
            _autoCompactOff.TryRemove(handle, out _);
        }
        else
        {
            _autoCompactOff[handle] = true;
        }

        log.Write(LogKinds.Info, handle, on
            ? "kilo session: auto compact on (set on the board)"
            : "kilo session: auto compact off: a long conversation is left to Kilo, a full one is reported (set on the board)");
    }

    /// <summary>CB-2018: whether the client acts on the size of the agent's conversation (the default).</summary>
    public bool AutoCompacts(string handle) => !_autoCompactOff.ContainsKey(handle);

    /// <summary>The last push error for an agent (null after a push that worked), shown on the Connected client page.</summary>
    public string? LastError(string handle) => _loops.TryGetValue(handle, out var l) ? l.LastError : null;

    /// <summary>CB-1589: a successful start/restart makes the previous push failure stale; clear it before the fresh read.</summary>
    public void ClearError(string handle)
    {
        if (_loops.TryGetValue(handle, out var loop))
        {
            lock (loop.Gate)
            {
                loop.LastError = null;
            }
        }
    }

    public DateTimeOffset? LastPushedAt(string handle) => _loops.TryGetValue(handle, out var l) ? l.LastPushedAt : null;

    /// <summary>
    /// CB-693: whether a turn is running in the agent's live Kilo conversation, as last read by <see cref="RefreshAsync"/>;
    /// null when it has not been read or the session did not answer. Kept for the client report, not for delivery.
    /// </summary>
    public bool? IsBusy(string handle) => _loops.TryGetValue(handle, out var l) ? l.Busy : null;

    /// <summary>
    /// CB-1587: the permission prompt the agent's running turn waits on, as last read by <see cref="RefreshAsync"/>; null
    /// when none is pending, the session is not busy or it was not read. A session served with no TUI on its conversation
    /// never answers such a prompt by itself, so the report shows it and a restart may replace the session.
    /// </summary>
    public KiloPermissionPrompt? PendingPermission(string handle) => _loops.TryGetValue(handle, out var l) ? l.Permission : null;

    /// <summary>CB-1587: the pending permission prompt as text for the report ("bash: git push"); null when none.</summary>
    public string? PendingPermissionText(string handle) => PendingPermission(handle)?.Text;

    /// <summary>
    /// CB-705: the model the agent's session really runs ("provider/model"), as the last read saw it; null when it has
    /// not been read or the session did not answer. The board shows this instead of the model given at agent_connect,
    /// so a model the person picks in the Kilo window is what the team sees.
    /// </summary>
    public string? CurrentModel(string handle) =>
        _loops.TryGetValue(handle, out var l) ? l.Requested is { } r ? $"{r.Provider}/{r.Model}" : l.Model : null;

    /// <summary>
    /// CB-727: a model chosen on the board. The next prompt names it (once), so the agent's next turn runs it; after
    /// that a model picked in the Kilo window wins again (CB-705). Until then the board is told this model.
    /// </summary>
    public void RequestModel(string handle, string provider, string model)
    {
        var loop = _loops.GetOrAdd(handle, _ => new Loop());
        lock (loop.Gate)
        {
            loop.Requested = (provider, model);
        }

        log.Write(LogKinds.Wake, handle, $"kilo session: the next prompt runs {provider}/{model} (set on the board)");
    }

    /// <summary>CB-727: the models the agent's Kilo session can run ("provider/model"), as the last read saw them.</summary>
    public IReadOnlyList<string>? ModelChoices(string handle) => _loops.TryGetValue(handle, out var l) ? l.Models : null;

    /// <summary>
    /// CB-693: reads each registered session's real state for the client report. A session the read cannot reach (closed,
    /// wrong password, no conversation yet) leaves the state unknown, which the report shows as listening; it is never
    /// recorded as a push failure, because only an actual push knows the session could not be reached.
    /// </summary>
    public async Task RefreshAsync(IEnumerable<KiloSessionTarget> targets, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        foreach (var t in targets)
        {
            var loop = _loops.GetOrAdd(t.Handle, _ => new Loop());
            string? password;
            try
            {
                password = await credentials.GetStringAsync(t.PasswordKey, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                loop.Busy = null;
                loop.Permission = null;
                continue; // the credential store failed: no state, nothing to report
            }

            if (string.IsNullOrEmpty(password))
            {
                loop.Busy = null;
                loop.Permission = null;
                continue;
            }

            try
            {
                using var http = Client(t, password);
                var latest = await LatestConversationAsync(http, t, ct).ConfigureAwait(false);
                loop.Busy = latest is not null && await BusyAsync(http, latest.Id, ct).ConfigureAwait(false);
                // CB-1587: a busy turn may be waiting on a permission prompt nobody sees (no TUI on the conversation).
                loop.Permission = loop.Busy == true ? await PendingPermissionAsync(http, latest!.Id, ct).ConfigureAwait(false) : null;
                // CB-705: the model the session really runs, so the board can show it (the window's pick included).
                loop.Model = latest is null ? null : await SessionModelAsync(http, latest, ct).ConfigureAwait(false);
                // CB-727: what the session's providers offer, for the board's model list (kept when the read fails).
                loop.Models = await ProviderModelsAsync(http, ct).ConfigureAwait(false) ?? loop.Models;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException or JsonException)
            {
                loop.Busy = null;
                loop.Permission = null;
            }
        }
    }

    /// <summary>
    /// CB-644: watch the session's events for a turn that ended on a provider/network error while the agent has a card
    /// in progress, and resume it after 1/2/5 min; when three resumes did not help, report the agent as errored.
    /// One watcher per handle, with its own stop: pausing, retiring or removing the agent ends only that stream.
    /// </summary>
    public void StopWatches()
    {
        _watchStop.Cancel();
        foreach (var handle in _watches.Keys)
        {
            StopWatch(handle);
        }
    }

    /// <summary>
    /// CB-644: stop one agent's watcher (paused, retired, no longer homed here, or its Kilo session ended), so its SSE
    /// stream ends and its entry is dropped instead of accumulating. A later wake starts a fresh watcher.
    /// </summary>
    public void StopWatch(string handle)
    {
        if (_watches.TryGetValue(handle, out var run))
        {
            lock (run.Gate)
            {
                run.Cts?.Cancel();
            }
        }
    }

    /// <summary>CB-644: whether a watcher is running for the agent (a stopped watcher leaves no entry).</summary>
    public bool IsWatching(string handle) => _watches.ContainsKey(handle);

    public void Watch(KiloSessionTarget target, Func<CancellationToken, Task<string?>> cardInProgress,
        Func<string, string, CancellationToken, Task> reportError,
        Func<string, string?, CancellationToken, Task>? reportContextRestart = null,
        Func<CancellationToken, Task<bool>>? isActive = null,
        Func<string?, string, DateTimeOffset, CancellationToken, Task>? reportLimit = null,
        Func<string, string?, CancellationToken, Task>? reportCompacted = null,
        Func<string, string?, CancellationToken, Task>? reportContextFull = null,
        Func<string, string?, CancellationToken, Task>? reportNotReplaced = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var run = _watches.GetOrAdd(target.Handle, _ => new WatchRun());
        lock (run.Gate)
        {
            if (!run.Task.IsCompleted)
            {
                return; // one watcher per handle
            }

            run.Cts?.Dispose();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_watchStop.Token);
            run.Cts = cts;
            run.Task = Task.Run(() => WatchLoopAsync(target, cardInProgress, reportError, reportContextRestart, isActive, reportLimit, reportCompacted, reportContextFull, reportNotReplaced, run, cts), CancellationToken.None);
            // The previous loop removes its entry when it ends; a watcher restarted from that run puts it back.
            _watches[target.Handle] = run;
        }
    }

    private async Task WatchLoopAsync(KiloSessionTarget t, Func<CancellationToken, Task<string?>> cardInProgress,
        Func<string, string, CancellationToken, Task> reportError,
        Func<string, string?, CancellationToken, Task>? reportContextRestart, Func<CancellationToken, Task<bool>>? isActive,
        Func<string?, string, DateTimeOffset, CancellationToken, Task>? reportLimit, Func<string, string?, CancellationToken, Task>? reportCompacted,
        Func<string, string?, CancellationToken, Task>? reportContextFull, Func<string, string?, CancellationToken, Task>? reportNotReplaced,
        WatchRun run, CancellationTokenSource cts)
    {
        var stop = cts.Token;
        string? lastFailure = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    // CB-644: a paused or retired agent is not resumed, and a watcher whose agent went away has nothing
                    // to watch.
                    if (!await ActiveAsync(isActive, stop).ConfigureAwait(false))
                    {
                        log.Write(LogKinds.Wake, t.Handle, "kilo session watch: the agent is paused, retired or gone; stopping");
                        return;
                    }

                    var password = await credentials.GetStringAsync(t.PasswordKey, stop).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(password))
                    {
                        // The session was ended (its password is gone): no stream to watch, and retrying would spin.
                        log.Write(LogKinds.Wake, t.Handle, "kilo session watch: the session is not running; stopping");
                        return;
                    }
                    using var http = Client(t, password);
                    using var res = await http.GetAsync("/event", HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                    res.EnsureSuccessStatusCode();
                    using var stream = await res.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
                    using var reader = new StreamReader(stream);
                    while (await reader.ReadLineAsync(stop).ConfigureAwait(false) is { } line)
                    {
                        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                        var data = line[5..].Trim();
                        if (EndedWell(data) is { } good)
                        {
                            // CB-3166: the resumed turn worked: the next failure starts again at the first pause.
                            if (good == run.FailingSession) run.FailingCard = run.FailingSession = null;
                            continue;
                        }

                        // MUST 1: only the session-level end of a turn, never a tool/message part that carries an error.
                        if (!TrySessionError(data, out var sessionId, out var error, out var eventId)) continue;
                        // MUST 3: one resume per failure. CB-3166: only the event id says that it is the same one: a
                        // provider that is down gives every turn the same text.
                        if (eventId is not null && eventId == lastFailure) continue;
                        lastFailure = eventId;
                        var session = await LatestConversationAsync(http, t, stop).ConfigureAwait(false);
                        if (session is null || (sessionId is not null && sessionId != session.Id)) continue;
                        var card = await cardInProgress(stop).ConfigureAwait(false);

                        // CB-644: the pause may arrive while the stream is open; never resume a paused/retired agent.
                        if (!await ActiveAsync(isActive, stop).ConfigureAwait(false))
                        {
                            log.Write(LogKinds.Wake, t.Handle, "kilo session watch: the agent was paused or retired; no resume");
                            return;
                        }

                        // CB-767: a used-up provider quota (the Alibaba token plan on 2026-12-04) can never succeed until it
                        // resets: no "continue" prompts, no fresh conversation. The host limits the agent until the reset,
                        // hands its card back with a WIP note and trips the provider breaker.
                        if (ProviderLimits.IsUsageLimit(error))
                        {
                            var until = ProviderLimits.ResetAt(error, clock.GetUtcNow()) ?? clock.GetUtcNow() + RestTimes.UsageLimit;
                            log.Write(LogKinds.Limit, t.Handle, $"kilo session: provider usage limit until {until:u} ({Short(error)}); no resume, no fresh conversation");
                            if (reportLimit is { } limited)
                            {
                                await limited(card, error, until, stop).ConfigureAwait(false);
                            }

                            continue;
                        }

                        // CB-675: a context-overflow turn can never succeed in the same conversation; retrying it is what
                        // filled the client's log and kept the agent stuck. Start a fresh conversation and prompt the card.
                        if (IsContextOverflow(error))
                        {
                            var reason = $"the conversation reached the model's input limit ({Short(error)})";
                            // CB-2018: auto compact off: the conversation stays as it is and nothing is prompted. The board is
                            // told, once per grace period: every push into a full conversation fails the same way.
                            if (!AutoCompacts(t.Handle))
                            {
                                if (run.FullSession == session.Id && clock.GetUtcNow() - run.FullAt < CompactGrace) continue;
                                run.FullSession = session.Id;
                                run.FullAt = clock.GetUtcNow();
                                log.Write(LogKinds.Error, t.Handle, $"kilo session: {reason}; auto compact is off, so conversation {session.Id} was not compacted or replaced");
                                await ToastAsync(http, t, "This conversation is full and auto compact is off: compact it here or start a fresh one", stop).ConfigureAwait(false);
                                if (reportContextFull is { } full)
                                {
                                    await full(reason, card, stop).ConfigureAwait(false);
                                }

                                continue;
                            }

                            // CB-754: compact mode compacts the same conversation and resumes it, once: an overflow again
                            // soon after that compaction (or a compaction that fails) starts a fresh conversation as before.
                            var again = run.CompactedSession == session.Id && clock.GetUtcNow() - run.CompactedAt < CompactGrace;
                            if (Compacts(t.Handle) && !again)
                            {
                                if (await CompactAsync(t, session, stop).ConfigureAwait(false) is { } done)
                                {
                                    run.CompactedSession = session.Id;
                                    run.CompactedAt = clock.GetUtcNow();
                                    await ToastAsync(http, t, $"Compacted this conversation ({done}); {(card is null ? "the agent goes on" : $"going on with {card}")}", stop).ConfigureAwait(false);
                                    await TryPromptToAsync(http, t, session.Id, CompactedPrompt(card), stop).ConfigureAwait(false);
                                    log.Write(LogKinds.Wake, t.Handle, $"kilo session: {reason}; conversation {session.Id} compacted ({done}) and resumed");
                                    if (reportCompacted is { } compacted)
                                    {
                                        await compacted(done, card, stop).ConfigureAwait(false);
                                    }

                                    continue;
                                }

                                reason = $"could not compact {t.Handle}'s conversation ({reason})";
                            }
                            else if (again)
                            {
                                reason = $"the conversation overflowed again right after it was compacted ({Short(error)})";
                            }

                            if (await NewConversationAsync(http, t, stop).ConfigureAwait(false) is { } fresh)
                            {
                                await FollowAsync(http, t, fresh, FreshBanner(card, "the previous one was full"), stop).ConfigureAwait(false);
                                await TryPromptToAsync(http, t, fresh, ContextResetPrompt(card, t.WorkDir), stop, startConversation: true).ConfigureAwait(false);
                                log.Write(LogKinds.Wake, t.Handle, $"kilo session: {reason}; fresh conversation {fresh} started");
                                if (reportContextRestart is { } report)
                                {
                                    await report(reason, card, stop).ConfigureAwait(false);
                                }

                                continue;
                            }

                            // CB-3166: Kilo refused a new conversation: the board hears that, not that one was started; once
                            // per grace period, as every push into the full conversation fails the same way.
                            log.Write(LogKinds.Error, t.Handle, $"kilo session: {reason}; could not start a fresh conversation");
                            if (reportNotReplaced is { } stuck
                                && (run.FullSession != session.Id || clock.GetUtcNow() - run.FullAt >= CompactGrace))
                            {
                                run.FullSession = session.Id;
                                run.FullAt = clock.GetUtcNow();
                                await stuck(reason, card, stop).ConfigureAwait(false);
                            }

                            continue;
                        }

                        if (card is null) continue;
                        if (!await ResumeAsync(http, t, run, new FailedTurn(card, session.Id, sessionId, error), reportError, isActive, stop).ConfigureAwait(false))
                        {
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    log.Write(LogKinds.Wake, t.Handle, $"kilo session watch: {e.Message}");
                }
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // stopped
        }
        finally
        {
            lock (run.Gate)
            {
                if (ReferenceEquals(run.Cts, cts))
                {
                    run.Cts = null;
                    run.Task = Task.CompletedTask;
                    _watches.TryRemove(t.Handle, out _);
                }
            }

            cts.Dispose();
        }
    }

    /// <summary>CB-3166: a turn that ended on an error: the card, the conversation, the one the event named (may be null) and the error.</summary>
    private sealed record FailedTurn(string Card, string Session, string? Named, string Error);

    /// <summary>
    /// CB-644/CB-3166: resumes a failed turn after the next pause. Kilo accepts a prompt also when the model provider is
    /// down, and the new turn then fails the same way: so the resumes are counted over the failures of one card in one
    /// conversation, and once they are used up the agent is reported errored, once, and prompted no more. A turn that ends
    /// well, another card or another conversation starts the count again. False when the agent was paused or retired.
    /// </summary>
    private async Task<bool> ResumeAsync(HttpClient http, KiloSessionTarget t, WatchRun run, FailedTurn failed,
        Func<string, string, CancellationToken, Task> reportError, Func<CancellationToken, Task<bool>>? isActive, CancellationToken stop)
    {
        if (run.FailingCard != failed.Card || run.FailingSession != failed.Session)
        {
            run.FailingCard = failed.Card;
            run.FailingSession = failed.Session;
            run.Resumes = 0;
            run.Errored = false;
        }

        while (run.Resumes < RetryDelays.Count)
        {
            await Task.Delay(RetryDelays[run.Resumes], clock, stop).ConfigureAwait(false);
            // CB-644: a pause during the retry wait must not post the continue prompt.
            if (!await ActiveAsync(isActive, stop).ConfigureAwait(false))
            {
                log.Write(LogKinds.Wake, t.Handle, "kilo session watch: the agent was paused or retired during a retry; no resume");
                return false;
            }

            var latest = await LatestConversationAsync(http, t, stop).ConfigureAwait(false);
            if (latest is null || (failed.Named is not null && failed.Named != latest.Id)) return true;
            // MUST 2: the person/Kilo may have continued it; only an idle session gets a prompt.
            if (await BusyAsync(http, latest.Id, stop).ConfigureAwait(false)) return true;
            run.Resumes++;
            if (await TryPromptAsync(http, t, $"continue {failed.Card}: your last turn failed with {Short(failed.Error)}", stop).ConfigureAwait(false))
            {
                return true; // whether the turn it starts goes well shows in the next events
            }
        }

        if (run.Errored)
        {
            log.Write(LogKinds.Wake, t.Handle, $"kilo session: the turn on {failed.Card} failed again with {Short(failed.Error)}; already reported errored, no resume");
            return true;
        }

        run.Errored = true;
        log.Write(LogKinds.Error, t.Handle, $"kilo session: the turn on {failed.Card} failed with {Short(failed.Error)} and {run.Resumes} resumes did not help; reporting errored");
        await reportError(failed.Card, failed.Error, stop).ConfigureAwait(false);
        return true;
    }

    /// <summary>CB-644: the caller's pause/retire check, or true when it gave none (tests and older callers).</summary>
    private static async Task<bool> ActiveAsync(Func<CancellationToken, Task<bool>>? isActive, CancellationToken ct) =>
        isActive is null || await isActive(ct).ConfigureAwait(false);
    private HttpClient Client(KiloSessionTarget t, string password) =>
        KiloHttp.Client(t.Port, password, TimeSpan.FromSeconds(15), handler);

    private async Task<bool> TryPromptAsync(HttpClient http, KiloSessionTarget t, string text, CancellationToken ct)
    {
        var session = await LatestConversationAsync(http, t, ct).ConfigureAwait(false);
        return session is not null && await TryPromptToAsync(http, t, session.Id, text, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Posts one prompt to a conversation. A prompt that starts a conversation (<paramref name="startConversation"/>) also
    /// names the model pinned in kilo.json; a later prompt names none, so Kilo keeps the session's current model
    /// (CB-705: a model the person picked in the Kilo window).
    /// </summary>
    private async Task<bool> TryPromptToAsync(HttpClient http, KiloSessionTarget t, string session, string text, CancellationToken ct, bool startConversation = false)
    {
        try
        {
            var pinned = startConversation ? PinnedModel(t.WorkDir) : null;
            object body = pinned is { } m
                ? new { parts = new[] { new { type = "text", text } }, model = new { providerID = m.Provider, modelID = m.Model } }
                : new { parts = new[] { new { type = "text", text } } };
            using var res = await http.PostAsJsonAsync($"/session/{Uri.EscapeDataString(session)}/prompt_async", body, Json, ct).ConfigureAwait(false);
            Ensure(res, t);
            log.Write(LogKinds.Wake, t.Handle, $"kilo session: prompt posted to {session}");
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Write(LogKinds.Wake, t.Handle, $"kilo session: prompt to {session} failed: {e.Message}");
            return false;
        }
    }

    /// <summary>CB-3166: the conversation whose turn ended without an error (session.turn.close, completed), or null.</summary>
    internal static string? EndedWell(string data)
    {
        if (!data.Contains("session.turn.close", StringComparison.Ordinal)) return null; // most events are message parts
        try
        {
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement is { ValueKind: JsonValueKind.Object } root
                && Text(root, "type") == "session.turn.close"
                && root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object
                && Text(props, "reason") == "completed"
                    ? Text(props, "sessionID")
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }

        static string? Text(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>CB-644: a session.error event (not a tool/message part error), with its session and its event id, if it has one.</summary>
    internal static bool TrySessionError(string data, out string? sessionId, out string error, out string? eventId)
    {
        sessionId = null; error = ""; eventId = null;
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String
                || !string.Equals(t.GetString(), "session.error", StringComparison.OrdinalIgnoreCase)) return false;
            var props = root.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            if (props.ValueKind == JsonValueKind.Object)
            {
                sessionId = props.TryGetProperty("sessionID", out var sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
                error = props.TryGetProperty("error", out var pe) ? Message(pe) ?? "session error" : "session error";
            }
            else
            {
                error = "session error";
            }
            eventId = root.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.String ? rid.GetString() : null;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
    private static string? Message(JsonElement error) => error.ValueKind switch
    {
        JsonValueKind.String => error.GetString(),
        JsonValueKind.Object when error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String => m.GetString(),
        JsonValueKind.Object when error.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
            && d.TryGetProperty("message", out var dm) && dm.ValueKind == JsonValueKind.String => dm.GetString(),
        _ => null,
    };

    private static string Short(string s) => s.Length <= 200 ? s : s[..200];

    /// <summary>
    /// A push for the agent: posts one prompt once the session is idle. <paramref name="openWork"/> peeks the board and returns
    /// the agent's open-messages fingerprint, or null when nothing is open.
    /// </summary>
    public Task NotifyAsync(KiloSessionTarget target, Func<CancellationToken, Task<WakePeek?>> openWork, CancellationToken ct = default) =>
        NotifyAsync(target, new KiloPushContext(openWork), ct);

    /// <summary>CB-675: a push that may also replace a full conversation and report the restart.</summary>
    public Task NotifyAsync(KiloSessionTarget target, KiloPushContext push, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(push);
        var loop = _loops.GetOrAdd(target.Handle, _ => new Loop());
        lock (loop.Gate)
        {
            loop.Pending = true;
            if (loop.Running)
            {
                return loop.Task; // the running loop posts it after the current turn (combined)
            }

            loop.Running = true;
            loop.Task = Task.Run(() => RunAsync(loop, target, push, ct), CancellationToken.None);
            return loop.Task;
        }
    }

    private async Task RunAsync(Loop loop, KiloSessionTarget target, KiloPushContext push, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                lock (loop.Gate)
                {
                    if (!loop.Pending)
                    {
                        loop.Running = false;
                        return;
                    }

                    loop.Pending = false;
                }

                try
                {
                    await DeliverAsync(loop, target, push, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    loop.LastError = e is HttpRequestException ? $"the Kilo session on port {target.Port} can't be reached: {e.Message}" : e.Message;
                    log.Write(LogKinds.Error, target.Handle, $"kilo session push: {loop.LastError}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (loop.Gate)
            {
                loop.Running = false;
            }
        }
    }

    private async Task DeliverAsync(Loop loop, KiloSessionTarget t, KiloPushContext push, CancellationToken ct)
    {
        var password = await credentials.GetStringAsync(t.PasswordKey, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(password))
        {
            loop.LastError = $"no password for the Kilo session: start it with `coordboard-client kilo-session {t.Handle}`";
            log.Write(LogKinds.Error, t.Handle, $"kilo session push: {loop.LastError}");
            return;
        }

        using var http = Client(t, password);

        var latest = await LatestConversationAsync(http, t, ct).ConfigureAwait(false);

        // CB-613: the early peek is a no-op guard: with nothing new there is no reason to wait for a turn. It is made again
        // after the wait, because the turn may settle work or raise more.
        var peek = await push.OpenWork(ct).ConfigureAwait(false);
        if (peek is null || peek.Fingerprint == loop.LastPostedFingerprint)
        {
            loop.LastError = null;
            log.Write(LogKinds.Wake, t.Handle, "kilo session push: nothing new open for the agent, no prompt");
            return;
        }

        // CB-1584: a session with no conversation (started by hand, its conversation deleted, or the start could not create
        // one) gets its first conversation from the client, so the push starts a turn instead of waiting for someone to type
        // in a window that may not exist.
        if (latest is null)
        {
            if (await NewConversationAsync(http, t, ct).ConfigureAwait(false) is not { } first)
            {
                loop.LastError = "the Kilo session has no conversation and the client could not start one: open it with "
                                 + $"`coordboard-client kilo-session {t.Handle} --attach` and type in it once";
                log.Write(LogKinds.Wake, t.Handle, $"kilo session push: {loop.LastError}");
                return;
            }

            latest = new KiloConversation(first, 0);
            log.Write(LogKinds.Wake, t.Handle, $"kilo session push: the session had no conversation; started conversation {first}");
        }

        // Wait for the turn going on to end: a prompt is posted only to an idle session. The reset is decided after this
        // (review r2): replacing the conversation while its turn still runs would prompt a fresh one alongside it, two
        // turns in the same worktree. The turn also adds tokens, so the latest conversation is read again after it.
        var waitedFrom = clock.GetUtcNow();
        while (await BusyAsync(http, latest.Id, ct).ConfigureAwait(false))
        {
            if (clock.GetUtcNow() - waitedFrom > MaxBusyWait)
            {
                loop.LastError = $"the Kilo session stayed busy for {MaxBusyWait.TotalMinutes:0} min: no prompt posted";
                log.Write(LogKinds.Wake, t.Handle, $"kilo session push: {loop.LastError}");
                return;
            }

            await Task.Delay(PollEvery, clock, ct).ConfigureAwait(false);
        }

        var current = await LatestConversationAsync(http, t, ct).ConfigureAwait(false) ?? latest;

        // Peek again: a long turn may have settled the work it was given, or raised more of it.
        peek = await push.OpenWork(ct).ConfigureAwait(false);
        if (peek is null || peek.Fingerprint == loop.LastPostedFingerprint)
        {
            loop.LastError = null;
            log.Write(LogKinds.Wake, t.Handle, "kilo session push: nothing new open for the agent after its turn, no prompt");
            return;
        }

        // CB-675: the conversation that filled up (or belongs to a card the agent finished) is replaced before the push,
        // so the turn starts in a fresh context instead of hitting the model's input limit later.
        var session = current.Id;
        var startedFresh = false;
        string? windowNote = null; // CB-2017: the window shows one note at a time: the push's note repeats this one
        var cardKnown = push.CardInProgress is not null;
        var card = cardKnown ? await push.CardInProgress!(ct).ConfigureAwait(false) : null;
        // CB-675 (review r1): "the card is finished" is a transition, not "no card right now". An agent that never had
        // a card (a PM, a reviewer answering a question) keeps its conversation; it only resets once, after a card that
        // was in progress at the last push is gone.
        var finishedCard = cardKnown && loop.LastCard is { } previous && card is null ? previous : null;
        if (cardKnown)
        {
            loop.LastCard = card;
        }

        // CB-754: compact mode keeps the conversation when a card is finished, and compacts it past the budget instead of
        // replacing it. A conversation the push compacted is not compacted again until a turn has grown it (no loop); a
        // compaction that fails falls back to a fresh conversation, as fresh mode does.
        var compact = Compacts(t.Handle);
        // CB-2018: with auto compact off the size is no reason; only a finished card in fresh mode is.
        var justCompacted = loop.Compacted is { } c && c.Session == current.Id && current.ContextTokens <= c.Tokens;
        if (ResetReason(current, compact ? null : finishedCard, justCompacted || !AutoCompacts(t.Handle) ? 0 : push.ContextBudgetTokens) is { } reason)
        {
            string? done = null;
            if (compact && await CompactAsync(t, current, ct).ConfigureAwait(false) is { } compacted)
            {
                done = compacted;
                var after = await LatestConversationAsync(http, t, ct).ConfigureAwait(false);
                loop.Compacted = (current.Id, after is not null && after.Id == current.Id ? after.ContextTokens : current.ContextTokens);
                log.Write(LogKinds.Wake, t.Handle, $"kilo session: {reason}; conversation {current.Id} compacted ({compacted})");
                windowNote = $"Compacted this conversation ({compacted})";
                await ToastAsync(http, t, windowNote, ct).ConfigureAwait(false);
                if (push.ReportCompacted is { } report)
                {
                    await report(compacted, card ?? finishedCard, ct).ConfigureAwait(false);
                }
            }

            if (done is null && await NewConversationAsync(http, t, ct).ConfigureAwait(false) is { } fresh)
            {
                var why = compact ? $"could not compact {t.Handle}'s conversation ({reason})" : reason;
                session = fresh;
                startedFresh = true;
                var banner = FreshBanner(card ?? finishedCard,
                    compact ? "the previous one could not be compacted" : finishedCard is not null && card is null ? "the previous one finished its card" : "the previous one was full");
                if (await FollowAsync(http, t, fresh, banner, ct).ConfigureAwait(false))
                {
                    windowNote = banner;
                }

                log.Write(LogKinds.Wake, t.Handle, $"kilo session: {why}; fresh conversation {fresh} started");
                if (push.ReportContextRestart is { } report)
                {
                    await report(why, card ?? finishedCard, ct).ConfigureAwait(false);
                }
            }
        }

        var text = WakePrompt.Build(peek);
        var fingerprint = peek.Fingerprint;

        // CB-705: the kilo.json pin is only the starting model. The first prompt of a new conversation names it; a later
        // prompt names none, so a model the person picked in the Kilo window survives the board's next push (CB-589 had
        // every push name the pin, which kept changing the window's choice back).
        // CB-727: a model set on the board since the last prompt wins over both: this turn runs it.
        (string Provider, string Model)? requested;
        lock (loop.Gate)
        {
            requested = loop.Requested;
        }

        var pinned = requested ?? (startedFresh ? PinnedModel(t.WorkDir) : await StartModelAsync(http, t, session, current, ct).ConfigureAwait(false));
        object body = pinned is { } m
            ? new { parts = new[] { new { type = "text", text } }, model = new { providerID = m.Provider, modelID = m.Model } }
            : new { parts = new[] { new { type = "text", text } } };
        // CB-2017: read before the prompt: the turn it starts settles messages, and the note names what came in.
        var toast = await PushToastAsync(loop, t, push, peek, ct).ConfigureAwait(false);
        using var res = await http.PostAsJsonAsync($"/session/{Uri.EscapeDataString(session)}/prompt_async", body, Json, ct).ConfigureAwait(false);
        Ensure(res, t);
        loop.Model = pinned is { } started
            ? $"{started.Provider}/{started.Model}"
            : (startedFresh ? null : current.Model) ?? await CurrentModelAsync(http, session, ct).ConfigureAwait(false);
        if (requested is not null)
        {
            lock (loop.Gate)
            {
                if (loop.Requested == requested)
                {
                    loop.Requested = null; // named once; the window's choice wins from here on
                }
            }
        }

        loop.LastPostedFingerprint = fingerprint;
        loop.LastError = null;
        loop.LastPushedAt = clock.GetUtcNow();
        log.Write(LogKinds.Wake, t.Handle, $"kilo session push: prompt posted to {session}");
        if (toast is { } note)
        {
            foreach (var key in note.Keys)
            {
                loop.Toasted[key] = clock.GetUtcNow();
            }

            await ToastAsync(http, t, windowNote is null ? note.Toast.Text : $"{windowNote}. {note.Toast.Text}", ct, note.Toast.Warning).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// CB-2017: the window's note for a push, with the keys that mark it as shown; null when the window showed all of it
    /// within <see cref="ToastRepeatWindow"/>. Messages that can't be read only make the note plainer: the prompt is the
    /// delivery.
    /// </summary>
    private async Task<(PushToast Toast, IReadOnlyList<string> Keys)?> PushToastAsync(Loop loop, KiloSessionTarget t, KiloPushContext push, WakePeek peek, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var old in loop.Toasted.Where(e => now - e.Value >= ToastRepeatWindow).Select(e => e.Key).ToList())
        {
            loop.Toasted.Remove(old);
        }

        IReadOnlyList<ReceiptStateDto> open = [];
        if (push.OpenMessages is { } read && PushToast.Halted(peek) is null)
        {
            try
            {
                open = await read(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.Write(LogKinds.Wake, t.Handle, $"kilo session: the window note names no message: {e.Message}");
            }
        }

        if (open.Count > 0)
        {
            var fresh = PushToast.Fresh(open, loop.Toasted.ContainsKey);
            return fresh.Count == 0 ? null : (PushToast.Of(peek, fresh), fresh.Select(PushToast.KeyOf).ToList());
        }

        var plain = PushToast.Of(peek);
        return loop.Toasted.ContainsKey(plain.Text) ? null : (plain, [plain.Text]);
    }

    /// <summary>
    /// CB-727: the models of the session's configured providers ("provider/model", sorted), from <c>GET /config/providers</c>
    /// (<c>{ providers: [{ id, models: { id: {...} } }] }</c>); null when the session does not answer that.
    /// </summary>
    internal static async Task<IReadOnlyList<string>?> ProviderModelsAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var res = await http.GetAsync("/config/providers", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return ProviderModels(doc.RootElement);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static IReadOnlyList<string>? ProviderModels(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("providers", out var providers) || providers.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var p in providers.EnumerateArray())
        {
            if (Text(p, "id") is not { } provider || !p.TryGetProperty("models", out var models))
            {
                continue;
            }

            var ids = models.ValueKind switch
            {
                JsonValueKind.Object => models.EnumerateObject().Select(m => Text(m.Value, "id") ?? m.Name),
                JsonValueKind.Array => models.EnumerateArray().Select(m => Text(m, "id")).OfType<string>(),
                _ => [],
            };
            foreach (var id in ids)
            {
                list.Add($"{provider}/{id}");
            }
        }

        return list.ToList();
    }

    /// <summary>CB-589: the <c>model</c> ("provider/model") in the agent folder's kilo.json, or null when none is pinned.</summary>
    internal static (string Provider, string Model)? PinnedModel(string? workDir)
    {
        if (workDir is null)
        {
            return null;
        }

        try
        {
            var path = Path.Combine(workDir, "kilo.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            // A kilo.json that is not an object, or a model that is not a string, pins nothing (GetString would throw).
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("model", out var m)
                || m.ValueKind != JsonValueKind.String || m.GetString() is not { } value)
            {
                return null;
            }

            var slash = value.IndexOf('/', StringComparison.Ordinal);
            return slash > 0 && slash < value.Length - 1 ? (value[..slash], value[(slash + 1)..]) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The conversation the person works in: the most recently updated top-level session in the agent's folder, with its
    /// context size (CB-675).
    /// </summary>
    private static async Task<KiloConversation?> LatestConversationAsync(HttpClient http, KiloSessionTarget t, CancellationToken ct)
    {
        var query = t.WorkDir is null ? "?roots=true&limit=1" : $"?roots=true&limit=1&directory={Uri.EscapeDataString(t.WorkDir)}";
        using var res = await http.GetAsync("/session" + query, ct).ConfigureAwait(false);
        Ensure(res, t);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var session in doc.RootElement.EnumerateArray())
        {
            if (session.ValueKind == JsonValueKind.Object
                && session.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { } sid)
            {
                return new KiloConversation(sid, ContextTokensOf(session), SessionModel(session));
            }
        }

        return null;
    }

    /// <summary>CB-675: Kilo's per-session <c>tokens</c> as the context size (input + cached input + output).</summary>
    internal static long ContextTokensOf(JsonElement session)
    {
        if (!session.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var input = Number(tokens, "input");
        var output = Number(tokens, "output");
        var cacheRead = tokens.TryGetProperty("cache", out var cache) && cache.ValueKind == JsonValueKind.Object ? Number(cache, "read") : 0;
        return input + cacheRead + output;
    }

    private static long Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    /// <summary>
    /// CB-705: the model the conversation runs. Kilo's session info names it (<c>model.id</c> + <c>model.providerID</c>);
    /// when the session does not, the last assistant message's <c>providerID</c>/<c>modelID</c> does.
    /// </summary>
    internal static async Task<string?> SessionModelAsync(HttpClient http, KiloConversation conversation, CancellationToken ct) =>
        conversation.Model ?? await CurrentModelAsync(http, conversation.Id, ct).ConfigureAwait(false);

    internal static async Task<string?> CurrentModelAsync(HttpClient http, string session, CancellationToken ct)
    {
        try
        {
            using var res = await http.GetAsync($"/session/{Uri.EscapeDataString(session)}/message", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var item in doc.RootElement.EnumerateArray().Reverse())
            {
                var info = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("info", out var i) && i.ValueKind == JsonValueKind.Object ? i : item;
                if (!string.Equals(Text(info, "role"), "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (ModelPair(info) is { } model)
                {
                    return model;
                }
            }

            return null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>CB-705: whether this conversation has had no turn yet (so the next prompt starts it on the pin).</summary>
    private static async Task<bool> IsFirstPromptAsync(HttpClient http, string session, CancellationToken ct)
    {
        try
        {
            using var res = await http.GetAsync($"/session/{Uri.EscapeDataString(session)}/message", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return false; // cannot tell: never override a model the window may have picked
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() == 0;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// CB-705: the model to name on this push, or null for a prompt that names none. Only the first prompt of a new
    /// conversation starts on the kilo.json pin; when the session already names another model, the person picked it in
    /// the Kilo window and that choice wins.
    /// </summary>
    private static async Task<(string Provider, string Model)?> StartModelAsync(
        HttpClient http, KiloSessionTarget t, string session, KiloConversation current, CancellationToken ct)
    {
        if (PinnedModel(t.WorkDir) is not { } pinned)
        {
            return null;
        }

        if (current.Model is { } chosen && !SameModel(chosen, pinned))
        {
            return null;
        }

        return await IsFirstPromptAsync(http, session, ct).ConfigureAwait(false) ? pinned : null;
    }

    private static bool SameModel(string chosen, (string Provider, string Model) pinned) =>
        string.Equals(chosen, $"{pinned.Provider}/{pinned.Model}", StringComparison.OrdinalIgnoreCase);

    /// <summary>CB-705: Kilo names a session's model as <c>model: { id, providerID, variant }</c> (or <c>modelID</c>).</summary>
    internal static string? SessionModel(JsonElement session)
    {
        if (session.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return session.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.Object && ModelPair(model) is { } fromModel
            ? fromModel
            : ModelPair(session);
    }

    private static string? ModelPair(JsonElement e)
    {
        var provider = Text(e, "providerID") ?? Text(e, "providerId");
        var model = Text(e, "modelID") ?? Text(e, "modelId") ?? Text(e, "id");
        return provider is null || model is null ? null : $"{provider}/{model}";
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// CB-754: compacts the conversation through the Kilo server (<c>POST /session/{id}/summarize</c> with the session's
    /// model, else the kilo.json pin) and waits for the summary turn to end. Returns what to tell the board ("compacted at
    /// 610k tokens"), or null when it could not (no model, refused, timed out): the caller then starts a fresh one.
    /// </summary>
    internal async Task<string?> CompactAsync(KiloSessionTarget t, KiloConversation conversation, CancellationToken ct)
    {
        if ((RunSettingsApplier.SplitModel(conversation.Model) ?? PinnedModel(t.WorkDir)) is not { } model)
        {
            log.Write(LogKinds.Error, t.Handle, $"kilo session: cannot compact {conversation.Id}: its model is not known");
            return null;
        }

        var password = await credentials.GetStringAsync(t.PasswordKey, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(password)) return null;
        using var http = Client(t, password);
        http.Timeout = CompactTimeout;
        try
        {
            using var res = await http.PostAsJsonAsync($"/session/{Uri.EscapeDataString(conversation.Id)}/summarize",
                new { providerID = model.Provider, modelID = model.Model }, Json, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                log.Write(LogKinds.Error, t.Handle, $"kilo session: compacting {conversation.Id} was refused ({(int)res.StatusCode})");
                return null;
            }

            var from = clock.GetUtcNow();
            while (await BusyAsync(http, conversation.Id, ct).ConfigureAwait(false))
            {
                if (clock.GetUtcNow() - from > CompactTimeout)
                {
                    log.Write(LogKinds.Error, t.Handle, $"kilo session: compacting {conversation.Id} took over {CompactTimeout.TotalMinutes:0} min");
                    return null;
                }

                await Task.Delay(PollEvery, clock, ct).ConfigureAwait(false);
            }

            return $"compacted at {Thousands(conversation.ContextTokens)} tokens with {model.Provider}/{model.Model}";
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            log.Write(LogKinds.Error, t.Handle, $"kilo session: compacting {conversation.Id} failed: {e.Message}");
            return null;
        }
    }

    private static string Thousands(long tokens) => tokens >= 1000 ? $"{tokens / 1000}k" : tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>CB-754: what a conversation is told after it was compacted to fit the model's input limit.</summary>
    internal static string CompactedPrompt(string? card)
    {
        var on = card is null ? "the work you were doing" : $"card {card}";
        return $"[coordboard] the conversation was compacted to fit the model's input limit. Continue {on} where you left off: " +
               "run `git status` in your folder if you are unsure what is done, then go on; with no card in progress, run board_inbox and task_claim.";
    }

    /// <summary>CB-753: the one line the Kilo window shows when the client moves it to a fresh conversation.</summary>
    internal static string FreshBanner(string? card, string why) =>
        $"Started a fresh conversation{(card is null ? "" : $" for {card}")} ({why})";

    /// <summary>
    /// CB-753: the attached Kilo window follows the conversation the client switched the agent to
    /// (<c>POST /tui/select-session</c>), with a one-line banner (<c>/tui/show-toast</c>), so the owner never watches a
    /// conversation the agent left. False when the window cannot follow (no TUI attached, an older Kilo): logged, the push
    /// goes on.
    /// </summary>
    internal async Task<bool> FollowAsync(HttpClient http, KiloSessionTarget t, string session, string banner, CancellationToken ct)
    {
        try
        {
            using var res = await http.PostAsJsonAsync("/tui/select-session", new { sessionID = session }, Json, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                log.Write(LogKinds.Wake, t.Handle, $"kilo session: the window could not open conversation {session} ({(int)res.StatusCode}); open it from Kilo's conversation list");
                return false;
            }
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            log.Write(LogKinds.Wake, t.Handle, $"kilo session: the window could not open conversation {session}: {e.Message}");
            return false;
        }

        await ToastAsync(http, t, banner, ct).ConfigureAwait(false);
        log.Write(LogKinds.Wake, t.Handle, $"kilo session: the window follows conversation {session}");
        return true;
    }

    /// <summary>CB-753: a one-line note in the attached Kilo window; best effort (a window that is not there is fine).</summary>
    private async Task ToastAsync(HttpClient http, KiloSessionTarget t, string message, CancellationToken ct, bool warning = false)
    {
        try
        {
            using var res = await http.PostAsJsonAsync("/tui/show-toast",
                new { title = "coordboard", message, variant = warning ? "warning" : "info", duration = 10_000 }, Json, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            log.Write(LogKinds.Wake, t.Handle, $"kilo session: the window note was not shown: {e.Message}");
        }
    }

    /// <summary>CB-675: start an empty top-level conversation in the agent's folder, or null when Kilo refuses.</summary>
    private static async Task<string?> NewConversationAsync(HttpClient http, KiloSessionTarget t, CancellationToken ct)
    {
        try
        {
            var query = t.WorkDir is null ? "" : $"?directory={Uri.EscapeDataString(t.WorkDir)}";
            using var body = new StringContent("{}", Encoding.UTF8, "application/json");
            using var res = await http.PostAsync("/session" + query, body, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// CB-675: why the conversation should be replaced before the push: it passed the budget, or the card that was in
    /// progress at the last push has left it (the agent finished the card). Null keeps it.
    /// </summary>
    internal static string? ResetReason(KiloConversation conversation, string? finishedCard, long budgetTokens)
    {
        if (budgetTokens > 0 && conversation.ContextTokens >= budgetTokens)
        {
            return $"the conversation reached {conversation.ContextTokens} context tokens (budget {budgetTokens})";
        }

        // A conversation with no turns yet (tokens 0) is already fresh: replacing it would only churn.
        if (finishedCard is not null && conversation.ContextTokens > 0)
        {
            return $"card {finishedCard} is finished and no card is in progress (context {conversation.ContextTokens} tokens)";
        }

        return null;
    }

    /// <summary>CB-675: the model's input window will not take this conversation, whatever is retried.</summary>
    internal static bool IsContextOverflow(string error)
    {
        string[] phrases =
        [
            "input length", "context length", "context window", "maximum context", "context size",
            "too many tokens", "token limit", "prompt is too long", "reduce the length", "exceeds the maximum",
        ];
        return phrases.Any(p => error.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>CB-675: what a fresh conversation is told: the card, the worktree to inspect, and where to start.</summary>
    internal static string ContextResetPrompt(string? card, string? workDir)
    {
        var on = card is null ? "the work you were doing" : $"card {card}";
        var where = string.IsNullOrWhiteSpace(workDir) ? "its work folder" : workDir;
        return $"[coordboard] context reset: the previous conversation reached the model's input limit, so this is a fresh conversation. " +
               $"You were working on {on} in {where}. Its worktree state is still on disk: run `git status` and `git log --oneline -5` in that folder " +
               "before you continue (uncommitted work stays there; nothing is lost). Then run board_inbox and settle each item; " +
               "with no card in progress, run task_claim.";
    }

    /// <summary>
    /// CB-1587: the first pending permission prompt of a conversation (<c>GET /permission</c>, Kilo 7.x); null when none is
    /// pending, or the server does not offer the list (an older Kilo) or answers something else. Never throws for that.
    /// A null <paramref name="session"/> takes the first prompt of any conversation.
    /// </summary>
    internal static async Task<KiloPermissionPrompt?> PendingPermissionAsync(HttpClient http, string? session, CancellationToken ct)
    {
        try
        {
            using var res = await http.GetAsync("/permission", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return KiloPermissionPrompt.First(doc.RootElement, session);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<bool> BusyAsync(HttpClient http, string session, CancellationToken ct)
    {
        using var res = await http.GetAsync("/session/status", ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        // A session missing from the map is idle; "busy" and "retry" mean a turn is going on.
        return doc.RootElement.TryGetProperty(session, out var s) && s.TryGetProperty("type", out var type)
            && type.GetString() is "busy" or "retry";
    }

    private static void Ensure(HttpResponseMessage res, KiloSessionTarget t)
    {
        if (res.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException(
                $"the Kilo session on port {t.Port} refused the password: start it again with `coordboard-client kilo-session {t.Handle}`");
        }

        res.EnsureSuccessStatusCode();
    }
}

/// <summary>
/// CB-1587: a permission prompt a Kilo turn waits on (<c>GET /permission</c>): its id, conversation, the permission
/// ("bash", "external_directory", ...) and the patterns it asks for ("git push", "D:/other/**").
/// </summary>
public sealed record KiloPermissionPrompt(string Id, string SessionId, string Permission, IReadOnlyList<string> Patterns)
{
    /// <summary>How the report and the restart message name it: "bash: git push" (or the permission alone).</summary>
    public string Text => Patterns.Count == 0 ? Permission : $"{Permission}: {string.Join(", ", Patterns)}";

    /// <summary>The first well-formed prompt of <paramref name="session"/> (any conversation when null) in a list.</summary>
    internal static KiloPermissionPrompt? First(JsonElement list, string? session)
    {
        if (list.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = Str(item, "id");
            var sid = Str(item, "sessionID");
            var permission = Str(item, "permission");
            if (id is null || sid is null || permission is null) continue;
            if (session is not null && !string.Equals(sid, session, StringComparison.Ordinal)) continue;
            var patterns = item.TryGetProperty("patterns", out var p) && p.ValueKind == JsonValueKind.Array
                ? p.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                : [];
            return new(id, sid, permission, patterns);
        }

        return null;
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } t ? t : null;
}
