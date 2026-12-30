namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1207: how to start an agent's ACP server over stdio (e.g. <c>kilo acp</c>, <c>agy acp</c>, <c>claude-agent-acp</c>).
/// CB-1204: <paramref name="Environment"/> is added to the agent's environment (e.g. <c>CLAUDE_CODE_EXECUTABLE</c>, CB-1661).
/// </summary>
public sealed record AcpAgentCommand(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? Environment = null)
{
    /// <summary>CB-3616: the <c>_meta</c> that goes with session/new and session/load (the Claude adapter's options); never logged.</summary>
    public System.Text.Json.Nodes.JsonObject? SessionMeta { get; init; }

    /// <summary>CB-1971: for whom it runs, kept with its process number; null for a check nobody owns.</summary>
    public AcpProcessOwner? Owner { get; init; }

    /// <summary>CB-3609: started only to see whether it speaks ACP: nothing it starts may join the board (<see cref="AcpChecks"/>).</summary>
    public bool OnlyChecked { get; init; }

    /// <summary>CB-3615: the command with what a Claude Code start adds: the session's options and the git lock's environment.</summary>
    public AcpAgentCommand For(Claude.ClaudeStartArgs claude)
    {
        ArgumentNullException.ThrowIfNull(claude);
        var env = new Dictionary<string, string>(Environment ?? new Dictionary<string, string>());
        foreach (var (name, value) in claude.Env) env[name] = value;
        return this with { SessionMeta = claude.Meta, Environment = env.Count == 0 ? Environment : env };
    }

    public override string ToString() => Arguments.Count == 0 ? Executable : $"{Executable} {string.Join(' ', Arguments)}";

    /// <summary>CB-1204: a command line ("agy acp") split on spaces; null when it is empty.</summary>
    public static AcpAgentCommand? Parse(string? commandLine, IReadOnlyDictionary<string, string>? environment = null) =>
        commandLine?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [var exe, .. var rest]
            ? new AcpAgentCommand(exe, rest, environment)
            : null;
}

/// <summary>
/// CB-1204: an MCP server the agent is given in session/new (the board's tools for a wake turn). Sent only to an agent that
/// reports HTTP MCP support; the headers carry the run's token and are never logged.
/// </summary>
public sealed record AcpMcpServer(string Name, string Url, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// CB-1204: an agent's <c>session/request_permission</c> (a tool it wants to run), as the session's permission handler
/// sees it. <paramref name="InputJson"/> is the tool call as the agent sent it (JSON), for the board approval.
/// </summary>
public sealed record AcpPermissionRequest(string? ToolName, string? Title, string? InputJson);

/// <summary>
/// CB-1713: one normalized ACP session/update for the console stream. <paramref name="Kind"/> is assistant_message_chunk,
/// thought_chunk, tool_call, plan, config_options, modes, usage, commands or session_info; <paramref name="Data"/> is the JSON-shaped payload stored and shown.
/// </summary>
public sealed record AcpSessionUpdateEvent(string Kind, object Data);

/// <summary>CB-1207: why an ACP step failed. Every one means "use the MCP path instead" (CB-1203).</summary>
public enum AcpFailure
{
    /// <summary>The agent's executable is not on this computer.</summary>
    NotInstalled,

    /// <summary>The executable exists but the process did not start.</summary>
    StartFailed,

    /// <summary>initialize or session/new was refused or answered with an error.</summary>
    Handshake,

    /// <summary>The agent speaks another ACP protocol version than 1.</summary>
    ProtocolVersion,

    /// <summary>The agent answered the prompt with an error.</summary>
    Refused,

    /// <summary>The agent sent a frame that is not valid JSON-RPC.</summary>
    Malformed,

    /// <summary>A step got no answer within its timeout.</summary>
    Timeout,

    /// <summary>The agent's process exited (end of its output) during the step.</summary>
    Eof,

    /// <summary>The caller cancelled.</summary>
    Cancelled,

    /// <summary>CB-1945: the agent can't open the earlier conversation it was asked for, and no new one was opened instead.</summary>
    NotResumed,
}

/// <summary>
/// CB-1207: the outcome of an ACP step. Never an exception for an agent problem: a caller checks <see cref="Ok"/> and falls
/// back to MCP on a failure. Carries no prompt text or agent output beyond the stop reason.
/// </summary>
public sealed record AcpDelivery(bool Ok, string? StopReason, string? Agent, AcpFailure? Failure, string? Detail)
{
    public static AcpDelivery Delivered(string? stopReason, string? agent) => new(true, stopReason, agent, null, null);

    public static AcpDelivery Failed(AcpFailure failure, string detail, string? agent = null) => new(false, null, agent, failure, detail);
}

/// <summary>
/// A normalized ACP turn event: what an agent told the session during a prompt (<c>session/update</c> notifications and
/// the prompt response's usage), independent of the agent app. <see cref="AcpTurnProcess"/> writes the same neutral lines
/// a headless parser would read, so reports, metrics and limit detection treat ACP runs and headless runs the same.
/// </summary>
public abstract record AcpSessionEvent;

/// <summary>The agent's streamed message text (an <c>agent_message_chunk</c>).</summary>
public sealed record AcpTextEvent(string Text) : AcpSessionEvent;

/// <summary>
/// Usage: the standard ACP <c>usage_update</c> (context tokens used and window size, cost) and/or the prompt response's
/// usage extension (<c>inputTokens</c>/<c>outputTokens</c>/<c>totalTokens</c>, as Goose 1.64 sends). A context of 0 means
/// that the app compacted the conversation and its new size is not known yet (CB-2645).
/// </summary>
public sealed record AcpUsageEvent(
    long? ContextTokens = null,
    long? ContextLimit = null,
    decimal? CostUsd = null,
    long? InputTokens = null,
    long? OutputTokens = null) : AcpSessionEvent;

/// <summary>
/// One state of a tool call (<c>tool_call</c>/<c>tool_call_update</c>), named and normalized by kind (the raw input's
/// command or path, output text capped for signals).
/// </summary>
public sealed record AcpToolCallEvent(
    string? Id,
    string? Name,
    string? Title,
    string? Kind,
    string? Status,
    string? Command,
    IReadOnlyList<string> Files,
    bool IsError,
    string? Error,
    string? Output) : AcpSessionEvent;

/// <summary>An error the ACP client or agent reported; its text goes to limit detection like a headless error line.</summary>
public sealed record AcpErrorEvent(string Message) : AcpSessionEvent;

/// <summary>CB-1207: timeouts per ACP step (an agent may drop a frame without answering: CB-1206, so every request has one).</summary>
public sealed class AcpOptions
{
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan SessionTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan PromptTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// session/load: the agent replays the conversation before it answers, so a long one needs more than
    /// <see cref="SessionTimeout"/>. A load that runs out falls back to session/new, never fails the open.
    /// </summary>
    public TimeSpan LoadTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Lines on the agent's stdout that are not JSON-RPC (a banner, a warning) are skipped and counted; past this many
    /// the session fails as malformed. A line that starts like JSON and does not parse fails it at once.
    /// </summary>
    public int NoiseLinesTolerated { get; set; } = 50;

    /// <summary>How many of an agent's stderr lines per session reach the log; the rest are counted.</summary>
    public int StderrLinesLogged { get; set; } = 20;
}
