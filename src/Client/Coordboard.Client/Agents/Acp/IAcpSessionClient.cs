namespace Coordboard.Client.Agents.Acp;

/// <summary>
/// CB-1207: the client's ACP v1 seam (SalmonEgg.Acp 1.2.0 underneath). Opens a stdio session with a local agent and prompts
/// it. Agent problems come back as a failed <see cref="AcpDelivery"/>, never as an exception, so the caller falls back to MCP.
/// </summary>
public interface IAcpSessionClient
{
    /// <summary>
    /// Starts the agent in <paramref name="folder"/>, initializes ACP v1 and opens a session. CB-1204: <paramref name="mcpServers"/>
    /// go to session/new only when the agent reports HTTP MCP support (else none: the agent uses its own configuration).
    /// </summary>
    /// <remarks>
    /// CB-1204: <paramref name="permissions"/> answers the agent's permission requests (true = allow once); without one,
    /// or when it fails, a request is rejected, so a turn never waits on a question nobody can answer.
    /// <paramref name="mode"/> is sent as <c>session/set_mode</c> after session/new (e.g. Goose's <c>approve</c>); null
    /// keeps the agent's default mode. A mode the agent refuses fails the open, so the caller falls back to the CLI.
    /// <paramref name="resumeSessionId"/> resumes that session with <c>session/load</c> when the agent supports it (its
    /// <c>loadSession</c> capability); when it does not, or the load fails, a new session opens instead.
    /// </remarks>
    Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default, IReadOnlyList<AcpMcpServer>? mcpServers = null,
        Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null, string? resumeSessionId = null);

    /// <summary>Opens a session, sends one prompt, waits for its stop reason and closes the session (the agent stops).</summary>
    Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default);
}

/// <summary>CB-1207: an open ACP session; disposing it ends the agent's process.</summary>
public interface IAcpSession : IAsyncDisposable
{
    string SessionId { get; }

    /// <summary>The agent's name and version from initialize.</summary>
    string? Agent { get; }

    /// <summary>
    /// Sends a prompt and waits for the turn's stop reason (or a failure). CB-1204: <paramref name="timeout"/> replaces
    /// <see cref="AcpOptions.PromptTimeout"/> for a whole agent turn (a wake run's time box).
    /// </summary>
    Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null);

    /// <summary>CB-1204: true when the board's MCP servers were passed to session/new (the agent reports HTTP MCP).</summary>
    bool McpPassed => false;

    /// <summary>True when the session was resumed with <c>session/load</c> instead of opened new.</summary>
    bool Resumed => false;

    /// <summary>Asks the agent to stop the current turn (session/cancel); the running prompt then ends with "cancelled".</summary>
    Task CancelAsync(CancellationToken ct = default);

    /// <summary>
    /// Raised for each normalized turn event while a prompt runs (agent text, usage, tool call, error). Subscribe before
    /// <see cref="PromptAsync"/>; handlers run on the transport's read thread and must not block it.
    /// </summary>
    event Action<AcpSessionEvent>? TurnEvent;
}

/// <summary>CB-1207: an opened session, or why it could not be opened.</summary>
public sealed record AcpOpenResult(IAcpSession? Session, AcpDelivery? Failure)
{
    public bool Ok => Session is not null;
}
