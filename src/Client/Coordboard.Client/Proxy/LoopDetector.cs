using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Coordboard.Client.Proxy;

/// <summary>
/// Counts identical <c>tools/call</c> requests (same name, same arguments) per run. The fifth
/// identical call is a loop (SOP 12): the run's handler is told once, and the call is refused.
/// <c>board_wait</c> is never counted: it is the bounded long-poll (CB-403) an app that can't be woken calls again and
/// again, and each call sleeps on the board until new work or its timeout.
/// </summary>
public sealed class LoopDetector
{
    public const int Threshold = 5;

    /// <summary>Tools whose repeats are the protocol, not a loop.</summary>
    public static readonly IReadOnlySet<string> NotCounted = new HashSet<string>(StringComparer.Ordinal) { "board_wait" };

    private readonly ConcurrentDictionary<Guid, RunCounters> _runs = new();

    /// <summary>Registers the run's loop handler; disposing forgets the run's counters.</summary>
    public IDisposable Register(Guid runId, Action<string> onLoop)
    {
        _runs[runId] = new RunCounters(onLoop);
        return new Registration(this, runId);
    }

    /// <summary>Records one call; true when this call makes (or continues) a loop.</summary>
    public bool Observe(Guid runId, string toolName, JsonElement? arguments)
    {
        if (NotCounted.Contains(toolName)) return false;
        var counters = _runs.GetOrAdd(runId, _ => new RunCounters(null));
        var key = toolName + "\u0000" + (arguments is { } a ? Canonical(a) : "");
        bool fire;
        int count;
        lock (counters)
        {
            count = counters.Counts.TryGetValue(key, out var c) ? c + 1 : 1;
            counters.Counts[key] = count;
            fire = count >= Threshold && !counters.Fired;
            if (fire)
            {
                counters.Fired = true;
            }
        }

        if (fire)
        {
            counters.OnLoop?.Invoke(toolName);
        }

        return count >= Threshold;
    }

    public bool IsLooping(Guid runId) => _runs.TryGetValue(runId, out var c) && c.Fired;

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
        public Dictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);

        public bool Fired { get; set; }

        public Action<string>? OnLoop { get; } = onLoop;
    }

    private sealed class Registration(LoopDetector owner, Guid runId) : IDisposable
    {
        public void Dispose() => owner._runs.TryRemove(runId, out _);
    }
}
