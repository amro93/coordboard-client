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

    /// <summary>
    /// CB-1945: as <see cref="OpenAsync"/>, but only with the conversation <paramref name="sessionId"/>: when the agent can't open
    /// it, this fails with <see cref="AcpFailure.NotResumed"/>, and no new one takes its place.
    /// </summary>
    async Task<AcpOpenResult> ReopenAsync(AcpAgentCommand agent, string folder, string sessionId, CancellationToken ct = default, IReadOnlyList<AcpMcpServer>? mcpServers = null,
        Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null)
    {
        var opened = await OpenAsync(agent, folder, ct, mcpServers, permissions, mode, sessionId).ConfigureAwait(false);
        if (opened.Session is not { Resumed: false } other) return opened;
        var gone = await other.EndAsync(TimeSpan.Zero).ConfigureAwait(false);
        return new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.NotResumed, "the agent opened a new conversation", other.Agent)) { Left = gone ? null : other };
    }

    /// <summary>Opens a session, sends one prompt, waits for its stop reason and closes the session (the agent stops).</summary>
    Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default);
}

/// <summary>CB-1207: an open ACP session; disposing it ends the agent's process.</summary>
public interface IAcpSession : IAsyncDisposable
{
    string SessionId { get; }

    /// <summary>The agent's name and version from initialize.</summary>
    string? Agent { get; }

    /// <summary>CB-1202: the ids of the auth methods the agent offered at initialize (empty when none).</summary>
    IReadOnlyList<string> AuthMethods => [];

    /// <summary>
    /// Sends a prompt and waits for the turn's stop reason (or a failure). CB-1204: <paramref name="timeout"/> replaces
    /// <see cref="AcpOptions.PromptTimeout"/> for a whole agent turn (a wake run's time box).
    /// </summary>
    Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null);

    /// <summary>CB-1758: the agent takes pictures in a prompt (its <c>promptCapabilities.image</c>).</summary>
    bool TakesImages => false;

    /// <summary>CB-1758: the agent takes other files in a prompt (its <c>promptCapabilities.embeddedContext</c>).</summary>
    bool TakesFiles => false;

    /// <summary>CB-1758: a prompt with files. A session that can't hand them over refuses the whole prompt: text without its files would mislead the agent.</summary>
    Task<AcpDelivery> PromptAsync(string text, IReadOnlyList<AgentConsole.LocalPromptFile> files, CancellationToken ct = default, TimeSpan? timeout = null) =>
        files is { Count: > 0 }
            ? Task.FromResult(AcpDelivery.Failed(AcpFailure.Refused, "this session takes no files with a prompt", Agent))
            : PromptAsync(text, ct, timeout);

    /// <summary>CB-1713: streamed session/update events (message chunks, tool calls, plans, config options).</summary>
    event Action<AcpSessionUpdateEvent>? UpdateReceived
    {
        add { }
        remove { }
    }

    /// <summary>CB-1204: true when the board's MCP servers were passed to session/new (the agent reports HTTP MCP).</summary>
    bool McpPassed => false;

    /// <summary>True when the session was resumed with <c>session/load</c> instead of opened new.</summary>
    bool Resumed => false;

    /// <summary>CB-1945: the agent says that it can open an earlier conversation again (its <c>loadSession</c> capability).</summary>
    bool CanReopen => false;

    /// <summary>
    /// Completes when the session can take no more prompts: the agent exited or closed its output, sent a frame that is not
    /// JSON-RPC, or the session was disposed. Its result says which. A long-lived holder (the console) watches it to drop
    /// a dead session and open a new one instead of failing every later prompt.
    /// </summary>
    Task<string> Ended => AcpSessionEnd.Never;

    /// <summary>False once <see cref="Ended"/> has completed.</summary>
    bool IsAlive => !Ended.IsCompleted;

    /// <summary>Asks the agent to stop the current turn (session/cancel); the running prompt then ends with "cancelled".</summary>
    Task CancelAsync(CancellationToken ct = default);

    /// <summary>
    /// CB-1970: disposes the session, but lets the agent go by itself first: at most <paramref name="grace"/>, then its process
    /// tree is ended. True when nothing of it runs any more. May be asked again when it was false.
    /// </summary>
    async Task<bool> EndAsync(TimeSpan grace)
    {
        await DisposeAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>CB-1974: what the agent and everything it started use now; null when nobody can tell.</summary>
    TreeUse? Memory() => null;

    /// <summary>
    /// Raised for each normalized turn event while a prompt runs (agent text, usage, tool call, error). Subscribe before
    /// <see cref="PromptAsync(string, CancellationToken, TimeSpan?)"/>; handlers run on the transport's read thread and must not block it.
    /// </summary>
    event Action<AcpSessionEvent>? TurnEvent
    {
        add { }
        remove { }
    }

    /// <summary>
    /// CB-1717: the models the agent offers for this session over ACP (a config option of category "model", else the
    /// session's <c>models</c> block), as the agent last reported them; null when it offers no model choice.
    /// </summary>
    AcpModels? Models => null;

    /// <summary>CB-1941: the agent's reasoning-effort option for this session, as it last reported it; null when it offers none.</summary>
    AcpEffort? Effort => null;

    /// <summary>
    /// CB-1717: switches the session's model (session/set_config_option, else session/set_model). The result carries the
    /// model the agent reports afterwards, or the agent's reason when it refused.
    /// </summary>
    Task<AcpModelSwitch> SetModelAsync(string modelId, CancellationToken ct = default) =>
        Task.FromResult(AcpModelSwitch.Refused("this agent offers no model choice over ACP"));

    /// <summary>CB-1941: switches the reasoning-effort option (session/set_config_option); the result says what the agent runs now, or why it refused.</summary>
    Task<AcpModelSwitch> SetEffortAsync(string value, CancellationToken ct = default) =>
        Task.FromResult(AcpModelSwitch.Refused("this agent offers no reasoning-effort option over ACP"));

    /// <summary>
    /// CB-1937: the session modes the agent offers over ACP (its <c>modes</c> state at session/new and every
    /// <c>current_mode_update</c>), as it last reported them; null when it offers no mode choice.
    /// </summary>
    AcpModes? Modes => null;

    /// <summary>CB-1938: the slash commands the agent advertises, as it last reported them; null when it never did, empty when it took them back.</summary>
    IReadOnlyList<AcpCommand>? Commands => null;

    /// <summary>
    /// CB-1937: switches the session's mode with <c>session/set_mode</c>. The result carries the mode the agent now
    /// runs, or the agent's reason when it refused.
    /// </summary>
    Task<AcpModeSwitch> SetModeAsync(string modeId, CancellationToken ct = default) =>
        Task.FromResult(AcpModeSwitch.Refused("this agent offers no session modes over ACP"));
}

/// <summary>CB-1717: one model the agent offers. CB-1941: its description, when the agent gives one.</summary>
public sealed record AcpModelChoice(string Id, string Name, string? Description = null);

/// <summary>
/// CB-1941: the agent's reasoning-effort (thought level) option: a config option of category "thought_level", with the
/// value it runs now and the values it offers. Reported to the page as a field of its own.
/// </summary>
public sealed record AcpEffort(string ConfigId, string? Current, IReadOnlyList<AcpModelChoice> Available);

/// <summary>CB-1937: one session mode the agent offers (ACP SessionMode: id, name, description).</summary>
public sealed record AcpModeChoice(string Id, string Name, string? Description = null);

/// <summary>CB-1937: the agent's session mode choice: the mode it runs now and the modes it offers.</summary>
public sealed record AcpModes(string? Current, IReadOnlyList<AcpModeChoice> Available);

/// <summary>CB-1937: the outcome of a mode switch: the mode the agent now runs, or why it refused.</summary>
public sealed record AcpModeSwitch(bool Ok, string? Current, string? Error)
{
    public static AcpModeSwitch Switched(string? current) => new(true, current, null);

    public static AcpModeSwitch Refused(string error) => new(false, null, error);
}

/// <summary>
/// CB-1717: the agent's model choice for a session. <see cref="Via"/> is "config" (a config option, <see cref="ConfigId"/>)
/// or "set_model" (the session's models block).
/// </summary>
public sealed record AcpModels(string? Current, IReadOnlyList<AcpModelChoice> Available, string Via, string? ConfigId = null);

/// <summary>CB-1717: the outcome of a model switch: the model the agent now reports, or why it refused.</summary>
public sealed record AcpModelSwitch(bool Ok, string? Current, string? Error)
{
    public static AcpModelSwitch Switched(string? current) => new(true, current, null);

    public static AcpModelSwitch Refused(string error) => new(false, null, error);
}

/// <summary>The <see cref="IAcpSession.Ended"/> of a session that never reports its end (test fakes).</summary>
public static class AcpSessionEnd
{
    public static Task<string> Never { get; } = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
}

/// <summary>CB-1207: an opened session, or why it could not be opened.</summary>
public sealed record AcpOpenResult(IAcpSession? Session, AcpDelivery? Failure)
{
    public bool Ok => Session is not null;

    /// <summary>CB-1970: the session of a failed open whose process could not be ended; null when nothing runs.</summary>
    public IAcpSession? Left { get; init; }
}
