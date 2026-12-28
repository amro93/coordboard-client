using System.Text.Json;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>
/// CB-3484: what the running turn does, read from its steps (tool calls), so a person's message can be told apart from an
/// interruption: a turn whose only open steps are waiting steps does no work of its own, it waits for what it started in
/// the background. Not thread-safe: the console's gate guards it.
/// </summary>
internal sealed class ConsoleTurnSteps
{
    /// <summary>What an app calls the steps that matter here. An app without an entry is never taken for waiting.</summary>
    /// <param name="Waiting">The steps with which it only waits.</param>
    /// <param name="Helpers">The steps that start another agent. Ending the turn ends such an agent too, also one in the background.</param>
    private sealed record AppSteps(string[] Waiting, string[] Helpers);

    private static readonly Dictionary<string, AppSteps> Known = new(StringComparer.Ordinal)
    {
        // Tried with Claude Code 2.1.348: after session/cancel a background command goes on, a background agent is killed.
        ["claude-code"] = new(["Yield"], ["Agent", "Task"]),
    };

    /// <summary>What a wake in an open console session tells such an app: the session, and with it its background work, lives on.</summary>
    public const string EndTurnAdvice =
        "When you only wait for a command you started in the background, end your turn: the command goes on, your app tells you when it is done, and messages reach you meanwhile. Do not keep the turn open to wait.";

    /// <summary>True for an app that is known to keep its turn open while it waits.</summary>
    public static bool CanWait(string app) => Known.ContainsKey(DefaultAdapters.NormalizeApp(app));

    private readonly Dictionary<string, bool> _open = new(StringComparer.Ordinal);
    private readonly HashSet<string> _helpers = new(StringComparer.Ordinal);

    /// <summary>
    /// True when the turn only waits and ending the wait loses nothing: every open step is one the app waits with, and no
    /// background agent was started. When such an agent ends is not told, so one start counts until <see cref="Forget"/>.
    /// </summary>
    public bool WaitMayEnd => _open.Count > 0 && _helpers.Count == 0 && _open.Values.All(waits => waits);

    /// <summary>A turn begins or ends: its steps are over. Background agents live on.</summary>
    public void TurnOver() => _open.Clear();

    /// <summary>The app's session is a new one, or its turn was cancelled: no background agent is left.</summary>
    public void Forget()
    {
        _open.Clear();
        _helpers.Clear();
    }

    /// <summary>
    /// Takes a <c>tool_call</c> event. Only the first event of a call has to carry the step's name; a later one without it
    /// keeps what is known. A step that never had a name counts as work.
    /// </summary>
    public void Take(string app, object? data)
    {
        var call = data is JsonElement e ? e : JsonSerializer.SerializeToElement(data);
        if (call.ValueKind != JsonValueKind.Object || Text(call, "toolCallId") is not { } id) return;

        var known = Known.GetValueOrDefault(DefaultAdapters.NormalizeApp(app));
        var name = Text(call, "name");
        // An agent is in the background unless its call says otherwise; the first events of a call have no input yet.
        if (name is not null && known?.Helpers.Contains(name, StringComparer.Ordinal) == true) _helpers.Add(id);
        if (_helpers.Contains(id) && InForeground(call)) _helpers.Remove(id);

        if (Text(call, "status") is "completed" or "failed")
        {
            _open.Remove(id);
            return;
        }

        if (name is not null) _open[id] = known?.Waiting.Contains(name, StringComparer.Ordinal) == true;
        else _open.TryAdd(id, false);
    }

    private static bool InForeground(JsonElement call) =>
        call.TryGetProperty("rawInput", out var input) && input.ValueKind == JsonValueKind.Object
        && input.TryGetProperty("run_in_background", out var background) && background.ValueKind == JsonValueKind.False;

    private static string? Text(JsonElement call, string property) =>
        call.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
}
