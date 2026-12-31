namespace Coordboard.Client.Server;

/// <summary>
/// Everything the client asks of the coordboard server (docs/dev/CLIENT-API.md). The MCP proxy is
/// not here: it forwards raw bytes through its own HTTP client.
/// </summary>
public interface IServerApi
{
    // §1 sign-in
    Task<OidcDiscovery> DiscoverAsync(CancellationToken ct);

    Task<OidcTokenResponse> RequestTokenAsync(Uri tokenEndpoint, IReadOnlyDictionary<string, string> form, CancellationToken ct);

    /// <summary>CB-2168: starts an RFC 8628 device authorization (POST /connect/device).</summary>
    Task<DeviceAuthorizationResponse> RequestDeviceAuthorizationAsync(Uri endpoint, IReadOnlyDictionary<string, string> form, CancellationToken ct) =>
        throw new NotSupportedException("This server API implementation does not support device authorization.");

    // §2 enrolment
    Task<EnrollResponse> EnrollDeviceAsync(string userToken, string project, EnrollRequest request, CancellationToken ct);

    /// <summary>
    /// CB-1568: the projects the signed-in person can open in their organisation (GET /projects), for the enrolment
    /// failure page. Null when the connection cannot list them; never projects the person has no access to.
    /// </summary>
    Task<IReadOnlyList<AccessibleProject>?> GetAccessibleProjectsAsync(string userToken, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AccessibleProject>?>(null);

    Task<DeviceInfo> GetDeviceAsync(string bearer, string project, Guid deviceId, CancellationToken ct);

    /// <summary>CB-4428: POST /devices/{deviceId}/revoke, as the signed-in person: the board refuses it (403) to one who may not manage computers.</summary>
    Task RevokeDeviceAsync(string userToken, string project, Guid deviceId, CancellationToken ct) =>
        throw new NotSupportedException("This server API implementation can't take a computer off the board.");

    // §3 device token, §4 rotation
    Task<IssuedToken> GetDeviceTokenAsync(Guid deviceId, string assertion, CancellationToken ct);

    Task<string> RotateKeyAsync(string deviceToken, Guid deviceId, string newPublicKey, string proof, CancellationToken ct);

    // §5 agents, §6 agent token
    Task<IReadOnlyList<AgentInfo>> GetAgentsAsync(string deviceToken, string project, Guid deviceId, CancellationToken ct);

    /// <summary>CB-418: the agent's message receipts on the board (the console's Inboxes page).</summary>
    Task<IReadOnlyList<ReceiptStateDto>> GetReceiptsAsync(string deviceToken, string project, string handle, bool openOnly, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ReceiptStateDto>>([]);

    Task<AgentHomeInfo> GetAgentHomeAsync(string bearer, string project, string handle, CancellationToken ct);

    Task<RegisteredAgent> RegisterAgentAsync(string userToken, string project, RegisterAgentRequest request, CancellationToken ct);

    Task<string> CallToolAsync(string bearer, string project, string tool, object args, CancellationToken ct);

    Task<IssuedToken> GetAgentTokenAsync(string deviceToken, string project, string handle, Guid sessionId, IReadOnlyList<string> scopes, CancellationToken ct);

    /// <summary>CB-491: mints a per-task agent token for the card at turn start (409 when fenced).</summary>
    Task<TaskToken> GetTaskTokenAsync(string deviceToken, string project, string handle, string cardKey, Guid sessionId, CancellationToken ct);

    // §8 push (CB-352: lastSeq resumes from the device's last applied project sequence)
    IAsyncEnumerable<PushEvent> PushAsync(string deviceToken, string project, long? lastSeq, CancellationToken ct);

    // CB-30: the long-poll fallback on the same cursor (events after <after>, waiting up to waitSeconds for the next one)
    Task<PushPollResult> PollEventsAsync(string deviceToken, string project, long after, int waitSeconds, CancellationToken ct);

    // CB-676: the client merge worker (device token; the board names this device and never sends a secret).
    Task<MergeWorkerQueue?> GetMergeQueueAsync(string deviceToken, string project, CancellationToken ct) =>
        Task.FromResult<MergeWorkerQueue?>(null);

    Task<MergeWorkerTurn?> ClaimMergeAsync(string deviceToken, string project, string credentialHandle, CancellationToken ct) =>
        Task.FromResult<MergeWorkerTurn?>(null);

    Task ReportMergeDoneAsync(string deviceToken, string project, string card, string mergeCommit, string rebased, string? gate,
        string? migrations, CancellationToken ct) => Task.CompletedTask;

    Task ReportMergeAlreadyAsync(string deviceToken, string project, string card, string? mergeCommit, string? rebased,
        CancellationToken ct) => Task.CompletedTask;

    Task ReportMergeConflictAsync(string deviceToken, string project, string card, string detail, CancellationToken ct) =>
        Task.CompletedTask;

    Task ReportMergeVerifyFailedAsync(string deviceToken, string project, string card, string detail, CancellationToken ct) =>
        Task.CompletedTask;

    Task ReportMergeReleaseAsync(string deviceToken, string project, string card, string reason, CancellationToken ct) =>
        Task.CompletedTask;

    // §9 claim, §10 sessions/runs/limit
    Task<ClaimResponse> ClaimAsync(string deviceToken, string project, string handle, ClaimRequest request, CancellationToken ct);

    /// <summary>POST /agents/{handle}/workspace: the agent's workspace (CB-97, SOP 17 "Who can merge").</summary>
    Task ReportWorkspaceAsync(string deviceToken, string project, string handle, WorkspaceReport report, CancellationToken ct);

    /// <summary>CB-1202: POST /agents/{handle}/acp: whether the agent speaks ACP v1 (an older board ignores it: no-op here).</summary>
    Task ReportAcpAsync(string deviceToken, string project, string handle, AcpReport report, CancellationToken ct) => Task.CompletedTask;

    /// <summary>CB-2364: POST /agents/{handle}/app: the app the agent runs on this, its home device. True when it changed.</summary>
    Task<bool> SetAgentAppAsync(string deviceToken, string project, string handle, string app, CancellationToken ct) =>
        throw new NotSupportedException();

    /// <summary>CB-1713: POST /agents/{handle}/console/{sessionId}/events: uploads a numbered batch of console events.</summary>
    Task<ConsoleUploadAnswer> UploadConsoleEventsAsync(string deviceToken, string project, string handle, Guid sessionId,
        ConsoleUploadRequest request, CancellationToken ct) =>
        Task.FromResult(new ConsoleUploadAnswer(0, 0, 0));

    /// <summary>CB-1713: GET /agents/{handle}/console/watchers: how many pages currently watch this console.</summary>
    Task<ConsoleWatchersAnswer> GetConsoleWatchersAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        Task.FromResult(new ConsoleWatchersAnswer(0));

    /// <summary>GET /agents/{handle}/merge-commits: the commits a merge of the card (default: the merge turn's card) needs.</summary>
    Task<MergeCommits> GetMergeCommitsAsync(string deviceToken, string project, string handle, string? card, CancellationToken ct);

    /// <summary>CB-3029: GET /agents/{handle}/test-changes: whether a hand-over says which tests it removes or skips, and what marks a skipped one.</summary>
    Task<TestChangeSetting> GetTestChangeSettingAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        Task.FromResult(new TestChangeSetting(true, null));

    /// <summary>GET /agents/{handle}/trunk-candidates: cards to check against the trunk (CB-99).</summary>
    Task<IReadOnlyList<TrunkCandidate>> GetTrunkCandidatesAsync(string deviceToken, string project, string handle, CancellationToken ct);

    /// <summary>POST /agents/{handle}/on-trunk: every commit of the card is on the trunk; the board answers what it recorded.</summary>
    Task<string> ReportOnTrunkAsync(string deviceToken, string project, string handle, OnTrunkReport report, CancellationToken ct);

    Task StartSessionAsync(string deviceToken, string project, string handle, SessionStart request, CancellationToken ct);

    Task ReportRunAsync(string deviceToken, string project, string handle, RunReport report, CancellationToken ct);

    /// <summary>CB-516: POST /agents/{handle}/cards/{card}/feed: best-effort live feed lines of a supervised run.</summary>
    Task PostRunFeedAsync(string deviceToken, string project, string handle, string card, Guid runId, long fence,
        IReadOnlyList<RunFeedLineDto> lines, CancellationToken ct) => Task.CompletedTask;

    Task ReportLimitAsync(string deviceToken, string project, string handle, LimitReport report, CancellationToken ct);

    /// <summary>CB-363: notes a WIP commit of a stopped run's leftovers on the agent's card.</summary>
    Task ReportWipAsync(string deviceToken, string project, string handle, WipReport report, CancellationToken ct);

    /// <summary>CB-357: POST /devices/{deviceId}/report: how this client and each homed agent run (replaced on each report).</summary>
    Task ReportClientAsync(string deviceToken, string project, Guid deviceId, ClientReport report, CancellationToken ct);

    /// <summary>CB-371: POST /devices/{deviceId}/health: the doctor's findings and fixes (agent.health).</summary>
    Task ReportHealthAsync(string deviceToken, string project, Guid deviceId, HealthReport report, CancellationToken ct);

    /// <summary>CB-583: POST /devices/{deviceId}/actions: one console action, so the board's audit has it too.</summary>
    Task RecordClientActionAsync(string deviceToken, string project, Guid deviceId, ClientActionReport action, CancellationToken ct) =>
        Task.CompletedTask;

    /// <summary>
    /// CB-3067: POST /devices/{deviceId}/card-commands: this computer allowed, refused or took back commands, for the board's
    /// audit. The board is only told; it decides nothing about what runs here. An older board has no such address.
    /// </summary>
    Task ReportCardCommandsAsync(string deviceToken, string project, Guid deviceId, CardCommandsReport report, CancellationToken ct) =>
        Task.CompletedTask;

    /// <summary>CB-583: GET /devices/{deviceId}/actions: this device's actions on the board (Audit page online).</summary>
    Task<IReadOnlyList<ClientActionDto>> GetClientActionsAsync(string deviceToken, string project, Guid deviceId, string? agent,
        int max, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ClientActionDto>>([]);

    /// <summary>
    /// CB-725: POST /devices/{deviceId}/commands/{commandId}/progress: one step of a board command (received, working,
    /// done, failed, refused). The answer says whether to go on (false: the command expired or is already finished).
    /// </summary>
    Task<DeviceCommandProgressAnswer> ReportDeviceCommandAsync(string deviceToken, string project, Guid deviceId, Guid commandId,
        string status, string? detail, CancellationToken ct) =>
        Task.FromResult(new DeviceCommandProgressAnswer(true, status, null));

    /// <summary>CB-728: the client build the board offers for <paramref name="os"/> (<c>win-x64</c>, <c>linux-x64</c>); null when none (204).</summary>
    Task<ClientBuildManifest?> GetLatestClientBuildAsync(string deviceToken, string project, string os, CancellationToken ct) =>
        Task.FromResult<ClientBuildManifest?>(null);

    /// <summary>CB-1758: copies a file of a console prompt into <paramref name="destination"/>; at most <paramref name="size"/> bytes and a little.</summary>
    Task DownloadPromptFileAsync(string deviceToken, string project, Guid deviceId, Guid commandId, Guid fileId, Stream destination, long size, CancellationToken ct) =>
        Task.FromException(new NotSupportedException("this board connection has no files"));

    /// <summary>CB-728: copies the build zip <paramref name="file"/> from the board into <paramref name="destination"/>.</summary>
    Task DownloadClientBuildAsync(string deviceToken, string project, string file, Stream destination, CancellationToken ct) =>
        Task.FromException(new NotSupportedException("this board connection has no client build feed"));

    /// <summary>
    /// CB-3615: POST /devices/{deviceId}/agents/{handle}/start-mode: how this Claude Code agent starts now. <paramref name="peek"/>:
    /// only asked, nothing starts. <paramref name="noBypass"/>: why bypass can't be used here (<see cref="BypassUse"/>), so the board
    /// answers "with checks" (CB-3898); an older board doesn't read it. <paramref name="auto"/>: the same for Auto mode
    /// (<see cref="AutoUse"/>, CB-4402). Null: this board has no answer, so with permission checks.
    /// </summary>
    Task<StartModeAnswer?> AskStartModeAsync(string deviceToken, string project, Guid deviceId, string handle, string start, bool setByHand, bool peek, string? noBypass, string? auto, CancellationToken ct) =>
        Task.FromResult<StartModeAnswer?>(null);

    /// <summary>CB-3615: PUT /agents/{handle}/start-mode: "with permission checks" from the client's own page. A computer can't choose bypass.</summary>
    Task ChooseChecksAsync(string deviceToken, string project, string handle, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The agent's role brief, read through MCP (<c>tools/call role_brief</c>) with the agent token. Null when unavailable.</summary>
    Task<string?> GetRoleBriefAsync(string agentToken, string project, string handle, CancellationToken ct);

    /// <summary>CB-493: POST /devices/{deviceId}/register: registers this supervisor instance (409 if another live instance holds it).</summary>
    Task<SupervisorStateDto> RegisterSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct) =>
        Task.FromResult(new SupervisorStateDto(instance, false, null));

    /// <summary>CB-493: POST /devices/{deviceId}/heartbeat: updates supervisor last_seen and reads current drain flag.</summary>
    Task<SupervisorStateDto> HeartbeatSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct) =>
        Task.FromResult(new SupervisorStateDto(instance, false, null));

    /// <summary>
    /// CB-494: POST /agents/{handle}/cards/{card}/heartbeat: renews the lease of a card this supervisor drives and, with
    /// CB-495, stores <paramref name="checkpoint"/>. A stale fence (the card was reaped or reclaimed) throws a 409
    /// <see cref="ServerApiException"/>: the supervisor drops the card.
    /// </summary>
    Task<CardLease> RenewCardLeaseAsync(string deviceToken, string project, string handle, string cardKey, long fence,
        SupervisedCheckpoint? checkpoint, CancellationToken ct) =>
        Task.FromResult(new CardLease(fence, null, null));

    /// <summary>
    /// CB-494: POST /agents/{handle}/cards/{card}/run-step: one fenced run-step change (<paramref name="from"/> to
    /// <paramref name="to"/>), which also renews the lease. A stale fence or another step throws a 409 <see cref="ServerApiException"/>.
    /// </summary>
    Task<CardLease> AdvanceRunStepAsync(string deviceToken, string project, string handle, string cardKey, long fence, string from, string to, CancellationToken ct) =>
        Task.FromResult(new CardLease(fence, null, to));

    /// <summary>CB-512: POST /agents/{handle}/cards/{card}/release: releases a supervised card back to ready on rate limit / usage cap / auth failure without using an attempt.</summary>
    Task<string> ReleaseCardAsync(string deviceToken, string project, string handle, string cardKey, long fence, string kind, DateTimeOffset? notBefore, string reason, CancellationToken ct) =>
        Task.FromResult($"{cardKey} released ({kind})");

    /// <summary>CB-512: POST /agents/{handle}/providers/trip: trips the fleet-wide provider breaker for this tenant.</summary>
    Task<ProviderBreakerDto> TripProviderBreakerAsync(string deviceToken, string project, string handle, string provider, string kind, DateTimeOffset pausedUntil, string reason, CancellationToken ct) =>
        Task.FromResult(new ProviderBreakerDto(provider, kind, reason, pausedUntil, DateTimeOffset.UtcNow, handle));

    /// <summary>
    /// CB-2892: POST /agents/{handle}/providers/signed-in: the app is signed in again on this computer, so the pause that this
    /// computer's failed sign-in caused on the board ends. False when the board has no such pause.
    /// </summary>
    Task<bool> EndSignInPauseAsync(string deviceToken, string project, string handle, string provider, CancellationToken ct) => Task.FromResult(false);

    /// <summary>CB-512: GET /agents/{handle}/providers: lists active provider breakers for this tenant.</summary>
    [Obsolete("CB-1958: no caller; remove after the connection service lands (slice 7).")]
    Task<IReadOnlyList<ProviderBreakerDto>> GetProviderBreakersAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderBreakerDto>>([]);

    /// <summary>
    /// CB-496: GET /agents/{handle}/cards/{card}/run: the card's run (fence, run step, nudges, the agent's ack) read fresh
    /// for the supervisor's check step; null when the card is no longer this agent's.
    /// </summary>
    Task<CardRunDto?> GetCardRunAsync(string deviceToken, string project, string handle, string cardKey, CancellationToken ct) =>
        Task.FromResult<CardRunDto?>(null);

    /// <summary>
    /// CB-496: POST /agents/{handle}/cards/{card}/block: the supervisor blocks the card it drives, with the reason (fenced:
    /// a stale fence or a claim it no longer drives throws a 409 <see cref="ServerApiException"/>).
    /// </summary>
    Task<string> BlockCardAsync(string deviceToken, string project, string handle, string cardKey, long fence, string reason, CancellationToken ct) =>
        Task.FromResult($"{cardKey} blocked: {reason}");

    /// <summary>CB-493: DELETE /devices/{deviceId}/register: releases this supervisor instance on graceful shutdown.</summary>
    Task UnregisterSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct) =>
        Task.CompletedTask;
}
public sealed record RunFeedLineDto(string Kind, string Text);
