using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Connection;

namespace Coordboard.Client.Proxy;

/// <summary>
/// Counts identical <c>tools/call</c> requests (same name, same arguments) per run within a sliding time window (SOP 12).
/// <para>
/// CB-365: a hand-attached session lives for hours, and an agent that checks <c>board_inbox</c> or tries <c>task_claim</c>
/// every few minutes is working, not looping. So a loop is <see cref="Threshold"/> identical calls within
/// <see cref="Window"/> (read-only and polling tools: <see cref="ReadThreshold"/>), and the loop state clears once the
/// window is quiet again; before, five identical calls over a whole session stopped it for good.
/// </para>
/// <para><c>job_status</c> is not counted either: a long call that went on as a job is polled every 10 s or so with the same
/// job id (CB-406), and the job itself ends within its time limit.</para>
/// <para><c>board_wait</c> is never counted: it is the bounded long-poll (CB-403) an app that can't be woken calls again
/// and again, and each call sleeps on the board until new work or its timeout.</para>
/// <para>CB-3995: a call the board gave no answer to (an update restarts it) is taken back with <see cref="TakeBack"/>: an
/// agent that tries again then is working, not looping. A call the board answered counts, also with a refusal.</para>
/// </summary>
public sealed class LoopDetector(TimeProvider? clock = null, ISessionRegistry? sessions = null)
{
    public const int Threshold = 5;

    /// <summary>Read-only and polling tools: an agent's loop checks them often by design.</summary>
    public const int ReadThreshold = 12;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    /// <summary>Tools whose repeats are the protocol, not a loop (CB-403).</summary>
    public static readonly IReadOnlySet<string> NotCounted = new HashSet<string>(StringComparer.Ordinal) { "board_wait", "job_status" };

    /// <summary>Tools that read, or poll the board, without changing anything when repeated.</summary>
    public static readonly IReadOnlySet<string> ReadTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "agent_connect", "agents", "agents_connected", "board_inbox", "board_overview", "board_standup", "board_thread",
        "board_metrics", "commit_list", "decision_list", "doc_get", "doc_list", "merge_queue", "milestone_list",
        "review_status", "role_brief", "role_get", "role_list", "sprint_get", "sprint_list", "sprint_plans", "sprint_status",
        "status_get", "status_list", "task_claim", "task_get", "task_list", "task_search", "task_tree",
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, RunCounters> _runs = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastCall = new();

    /// <summary>How many runs have counters or a last call here.</summary>
    internal int RunsKept => Math.Max(_runs.Count, _lastCall.Count);

    /// <summary>CB-397: when the run last made a board call (null when it never did).</summary>
    public DateTimeOffset? LastCallAt(Guid runId) => _lastCall.TryGetValue(runId, out var at) ? at : null;

    public static int ThresholdFor(string toolName) => ReadTools.Contains(toolName) ? ReadThreshold : Threshold;

    /// <summary>CB-4207: what the agent is told, whichever way it calls the board: the number that counts for this tool.</summary>
    public static string Refusal(string toolName) =>
        $"Loop detected: {toolName} was called {ThresholdFor(toolName)} times with the same arguments within {Window.TotalMinutes:0} minutes. " +
        "Stop repeating it: change what you do, or end your turn (the board wakes you when something new arrives).";

    /// <summary>CB-4207: the same in short, for the activity log and as the reason a run was stopped.</summary>
    public static string Reason(string toolName) =>
        $"loop: {toolName} called {ThresholdFor(toolName)}× with the same arguments within {Window.TotalMinutes:0} min";

    /// <summary>Registers the run's loop handler; disposing forgets the run's counters.</summary>
    public IDisposable Register(Guid runId, Action<string> onLoop)
    {
        _runs[runId] = new RunCounters(onLoop);
        return new Registration(this, runId);
    }

    /// <summary>One counted call, to take back when the board gives no answer to it (CB-3995).</summary>
    public sealed record CountedCall(string Key, DateTimeOffset At);

    /// <summary>Records one call; true when this call makes (or continues) a loop.</summary>
    public bool Observe(Guid runId, string toolName, JsonElement? arguments) => Observe(runId, toolName, arguments, out _);

    /// <summary>Records one call; <paramref name="counted"/> is null when a call of this tool or run is not counted.</summary>
    public bool Observe(Guid runId, string toolName, JsonElement? arguments, out CountedCall? counted)
    {
        counted = null;
        if (sessions?.HasEnded(runId) == true)
        {
            return false; // CB-1969: a call that was under way when its run ended leaves no counters behind
        }

        var looping = Count(runId, toolName, arguments, out counted);
        if (sessions?.HasEnded(runId) != true)
        {
            return looping;
        }

        // It ended between the question and the count: the end found nothing to drop, so it is dropped here.
        _runs.TryRemove(runId, out _);
        _lastCall.TryRemove(runId, out _);
        counted = null;
        return false;
    }

    /// <summary>CB-3995: the board gave no answer to this call: it no longer counts. The other calls keep their count.</summary>
    public void TakeBack(Guid runId, CountedCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!_runs.TryGetValue(runId, out var counters))
        {
            return; // the run ended meanwhile
        }

        lock (counters)
        {
            // By its own time: after a long wait it may have left the window, and a later call's count must stay.
            if (counters.Calls.TryGetValue(call.Key, out var times))
            {
                times.Remove(call.At);
            }

            Prune(counters, _clock.GetUtcNow());
        }
    }

    private bool Count(Guid runId, string toolName, JsonElement? arguments, out CountedCall? counted)
    {
        counted = null;
        // CB-397: every board call counts as activity (board_wait too), so the doctor can say how long a session is idle.
        _lastCall[runId] = _clock.GetUtcNow();
        if (NotCounted.Contains(toolName))
        {
            return false;
        }

        var counters = _runs.GetOrAdd(runId, _ => new RunCounters(null));
        var key = toolName + "\u0000" + (arguments is { } a ? Canonical(a) : "");
        var now = _clock.GetUtcNow();
        var threshold = ThresholdFor(toolName);
        bool fire;
        bool looping;
        lock (counters)
        {
            Prune(counters, now);
            if (!counters.Calls.TryGetValue(key, out var times))
            {
                counters.Calls[key] = times = [];
            }

            times.Add(now);
            counted = new CountedCall(key, now);
            looping = times.Count >= threshold;
            fire = looping && !counters.Fired;
            if (fire)
            {
                counters.Fired = true;
            }
        }

        if (fire)
        {
            counters.OnLoop?.Invoke(toolName);
        }

        return looping;
    }

    /// <summary>Drops calls older than the window; the loop state clears when no key is at its threshold any more.</summary>
    private void Prune(RunCounters counters, DateTimeOffset now)
    {
        foreach (var (key, times) in counters.Calls.ToList())
        {
            times.RemoveAll(at => now - at > Window);

            if (times.Count == 0)
            {
                counters.Calls.Remove(key);
            }
        }

        if (counters.Fired && !counters.Calls.Any(kv => kv.Value.Count >= ThresholdFor(kv.Key[..kv.Key.IndexOf('\u0000', StringComparison.Ordinal)])))
        {
            counters.Fired = false;
        }
    }

    /// <summary>
    /// CB-369 (doctor --fix): forgets the run's counted calls, so a session the detector stopped can call the board again.
    /// False when the run is unknown here.
    /// </summary>
    public bool Reset(Guid runId)
    {
        if (!_runs.TryGetValue(runId, out var c))
        {
            return false;
        }

        lock (c)
        {
            c.Calls.Clear();
            c.Fired = false;
        }

        return true;
    }

    /// <summary>True while the run's last loop is within the window (it clears once the window is quiet).</summary>
    public bool IsLooping(Guid runId)
    {
        if (!_runs.TryGetValue(runId, out var c))
        {
            return false;
        }

        lock (c)
        {
            Prune(c, _clock.GetUtcNow());
            return c.Fired;
        }
    }

    /// <summary>JSON with object keys sorted, so argument order does not hide a loop.</summary>
    public static string Canonical(JsonElement e)
    {
        var sb = new StringBuilder();
        Write(e, sb);
        return sb.ToString();
    }

    private static void Write(JsonElement e, StringBuilder sb)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var first = true;
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        sb.Append(',');
                    }

                    first = false;
                    sb.Append(JsonSerializer.Serialize(p.Name)).Append(':');
                    Write(p.Value, sb);
                }

                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var i = 0;
                foreach (var item in e.EnumerateArray())
                {
                    if (i++ > 0)
                    {
                        sb.Append(',');
                    }

                    Write(item, sb);
                }

                sb.Append(']');
                break;
            default:
                sb.Append(e.GetRawText());
                break;
        }
    }

    private sealed class RunCounters(Action<string>? onLoop)
    {
        public Dictionary<string, List<DateTimeOffset>> Calls { get; } = new(StringComparer.Ordinal);

        public bool Fired { get; set; }

        public Action<string>? OnLoop { get; } = onLoop;
    }

    private sealed class Registration(LoopDetector owner, Guid runId) : IDisposable
    {
        public void Dispose()
        {
            owner._runs.TryRemove(runId, out _);
            owner._lastCall.TryRemove(runId, out _);
        }
    }
}
