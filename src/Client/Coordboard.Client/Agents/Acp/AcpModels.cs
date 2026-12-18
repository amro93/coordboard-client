namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1207: how to start an agent's ACP server over stdio (e.g. <c>kilo acp</c>, <c>agy acp</c>, <c>claude-agent-acp</c>).
/// CB-1204: <paramref name="Environment"/> is added to the agent's environment (e.g. <c>CLAUDE_CODE_EXECUTABLE</c>, CB-1661).
/// </summary>
public sealed record AcpAgentCommand(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? Environment = null)
{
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

/// <summary>CB-1207: timeouts per ACP step (an agent may drop a frame without answering: CB-1206, so every request has one).</summary>
public sealed class AcpOptions
{
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan SessionTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan PromptTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>How many of an agent's stderr lines per session reach the log; the rest are counted.</summary>
    public int StderrLinesLogged { get; set; } = 20;
}
