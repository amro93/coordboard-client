using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>A fake coordboard server (CLIENT-API) that records every call.</summary>
public sealed class FakeServerApi : IServerApi
{
    private int _claimNo;

    public ConcurrentQueue<ClaimResponse> Claims { get; } = new();

    public Func<ClaimRequest, ClaimResponse>? ClaimFactory { get; set; }

    /// <summary>CB-359: a claim that waits without blocking a thread (a gate, a slow server).</summary>
    public Func<ClaimRequest, Task<ClaimResponse>>? AsyncClaimFactory { get; set; }

    public List<(string Handle, ClaimRequest Request)> ClaimCalls { get; } = [];

    /// <summary>CB-725: the steps reported for board commands, and what the board answers to "received".</summary>
    public ConcurrentQueue<(Guid Command, string Status, string? Detail)> CommandSteps { get; } = new();

    /// <summary>CB-1758: the files of console prompts, by id; another id is not there.</summary>
    public Dictionary<Guid, byte[]> PromptFiles { get; } = [];

    /// <summary>CB-1758: how a file comes instead of at once (a slow line, one that stands still).</summary>
    public Func<Stream, CancellationToken, Task>? PromptFileComes { get; set; }

    public async Task DownloadPromptFileAsync(string deviceToken, string project, Guid deviceId, Guid commandId, Guid fileId, Stream destination, long size, CancellationToken ct)
    {
        if (!PromptFiles.TryGetValue(fileId, out var data)) throw new HttpRequestException("no such file for this command");
        if (PromptFileComes is { } comes)
        {
            await comes(destination, ct);
            return;
        }

        await destination.WriteAsync(data, ct);
    }

    public DeviceCommandProgressAnswer ReceivedAnswer { get; set; } = new(true, "received", null);

    public Task<DeviceCommandProgressAnswer> ReportDeviceCommandAsync(string deviceToken, string project, Guid deviceId, Guid commandId,
        string status, string? detail, CancellationToken ct)
    {
        CommandSteps.Enqueue((commandId, status, detail));
        return Task.FromResult(status == "received" ? ReceivedAnswer : new DeviceCommandProgressAnswer(status is "working", status, null));
    }

    /// <summary>CB-3615: what the board answers before a start (null: with checks), and every question it got.</summary>
    public Func<string, StartModeAnswer?>? StartMode { get; set; }

    /// <summary>CB-4520: the board doesn't answer that question; who asks waits until they give up.</summary>
    public bool StartModeHangs { get; set; }

    public ConcurrentQueue<(string Handle, string Start, bool ByHand, bool Peek)> StartAsks { get; } = new();

    /// <summary>CB-3898: why bypass can't be used, as each question said it.</summary>
    public ConcurrentQueue<string?> NoBypass { get; } = new();

    /// <summary>CB-4402: whether Auto mode can be used, as each question said it.</summary>
    public ConcurrentQueue<string?> Auto { get; } = new();

    /// <summary>CB-3898: a board that reads the reason answers "with checks" for it; false: an older one, which doesn't.</summary>
    public bool ReadsNoBypass { get; set; } = true;

    public ConcurrentQueue<string> ChecksChosen { get; } = new();

    public async Task<StartModeAnswer?> AskStartModeAsync(string deviceToken, string project, Guid deviceId, string handle, string start, bool setByHand, bool peek, string? noBypass, string? auto, CancellationToken ct)
    {
        StartAsks.Enqueue((handle, start, setByHand, peek));
        NoBypass.Enqueue(noBypass);
        Auto.Enqueue(auto);
        if (StartModeHangs) await Task.Delay(Timeout.Infinite, ct);
        var answer = StartMode?.Invoke(handle);
        return ReadsNoBypass && noBypass is not null && answer?.Mode == StartModeAnswer.Bypass
            ? answer with { Mode = StartModeAnswer.Checks, Reason = noBypass } : answer;
    }

    public Task ChooseChecksAsync(string deviceToken, string project, string handle, CancellationToken ct)
    {
        ChecksChosen.Enqueue(handle);
        return Task.CompletedTask;
    }

    public List<(string Handle, RunReport Report)> Runs { get; } = [];

    /// <summary>CB-85: the nth run report fails with this exception (1-based); null when it goes through.</summary>
    public Func<RunReport, int, Exception?>? RunReportFailure { get; set; }

    /// <summary>CB-1927: awaited by every run report before it is stored (a slow board).</summary>
    public Func<RunReport, Task>? OnRunReport { get; set; }

    private int _runReportCalls;

    public List<(string Handle, SessionStart Session)> Sessions { get; } = [];

    public List<(string Handle, LimitReport Limit)> Limits { get; } = [];

    /// <summary>CB-85: the nth limit report fails with this exception (1-based); null when it goes through.</summary>
    public Func<LimitReport, int, Exception?>? LimitReportFailure { get; set; }

    private int _limitReportCalls;

    public List<(string Handle, WipReport Wip)> Wips { get; } = [];

    /// <summary>CB-357: the client reports, by device.</summary>
    public List<(Guid DeviceId, ClientReport Report)> ClientReports { get; } = [];

    /// <summary>CB-3762: awaited by every client report before it is stored (a slow line).</summary>
    public Func<ClientReport, Task>? OnClientReport { get; set; }

    public async Task ReportClientAsync(string deviceToken, string project, Guid deviceId, ClientReport report, CancellationToken ct)
    {
        if (OnClientReport is { } wait) await wait(report);
        lock (ClientReports)
        {
            ClientReports.Add((deviceId, report));
        }
    }

    /// <summary>CB-371: the doctor's health reports, in order.</summary>
    public List<HealthReport> HealthReports { get; } = [];

    /// <summary>CB-371: when set, health reports fail with it.</summary>
    public Exception? HealthFailure { get; set; }

    public Task ReportHealthAsync(string deviceToken, string project, Guid deviceId, HealthReport report, CancellationToken ct)
    {
        if (HealthFailure is { } e)
        {
            return Task.FromException(e);
        }

        lock (HealthReports)
        {
            HealthReports.Add(report);
        }

        return Task.CompletedTask;
    }

    /// <summary>CB-583: the console actions the client reported to the board.</summary>
    public List<(string Project, Guid Device, ClientActionReport Action)> ClientActions { get; } = [];

    /// <summary>CB-583: what the board returns for this device's audit (empty when offline).</summary>
    public List<ClientActionDto> BoardActions { get; } = [];

    /// <summary>CB-583: when set, the board audit read fails (offline).</summary>
    public Exception? BoardAuditFailure { get; set; }

    /// <summary>CB-1959: every console-action call with the device token it carried (failed calls included).</summary>
    public List<(string Token, string Project, Guid Device, ClientActionReport Action)> ClientActionCalls { get; } = [];

    /// <summary>CB-1959: the nth console-action call (1-based) fails with this exception, or waits on the task; null goes through.</summary>
    public Func<int, Exception?>? ClientActionFailure { get; set; }

    /// <summary>CB-1959: when set, each console-action call waits for this before it answers (a slow board).</summary>
    public Func<int, Task>? ClientActionGate { get; set; }

    public async Task RecordClientActionAsync(string deviceToken, string project, Guid deviceId, ClientActionReport action, CancellationToken ct)
    {
        int n;
        lock (ClientActionCalls)
        {
            ClientActionCalls.Add((deviceToken, project, deviceId, action));
            n = ClientActionCalls.Count;
        }

        if (ClientActionGate is { } gate) await gate(n).WaitAsync(ct);
        if (ClientActionFailure?.Invoke(n) is { } e) throw e;
        lock (ClientActions) ClientActions.Add((project, deviceId, action));
    }

    public Task<IReadOnlyList<ClientActionDto>> GetClientActionsAsync(string deviceToken, string project, Guid deviceId,
        string? agent, int max, CancellationToken ct) =>
        BoardAuditFailure is { } e
            ? Task.FromException<IReadOnlyList<ClientActionDto>>(e)
            : Task.FromResult<IReadOnlyList<ClientActionDto>>(
                BoardActions.Where(a => a.DeviceId == deviceId && (agent is null || a.Handle == agent)).Take(max).ToList());

    public Task ReportWipAsync(string deviceToken, string project, string handle, WipReport report, CancellationToken ct)
    {
        lock (Wips)
        {
            Wips.Add((handle, report));
        }

        return Task.CompletedTask;
    }

    public List<(string Handle, Guid Session)> AgentTokenCalls { get; } = [];

    public List<string> DeviceAssertions { get; } = [];

    /// <summary>CB-1959: the device tokens this fake board issues start with this (two boards issue different tokens).</summary>
    public string DeviceTokenPrefix { get; set; } = "device";

    public List<(Uri Endpoint, IReadOnlyDictionary<string, string> Form)> TokenRequests { get; } = [];

    public Func<IReadOnlyDictionary<string, string>, OidcTokenResponse>? TokenResponder { get; set; }

    public string? RoleBrief { get; set; } = "ROLE BRIEF: you build the web app.";

    public int AgentTokenLifetime { get; set; } = 600;

    public Func<string, Exception?>? AgentTokenFailure { get; set; }

    public Func<SessionStart, Exception?>? StartSessionFailure { get; set; }

    /// <summary>How many connects were made; <see cref="PushFactory"/> has answered each of them by then.</summary>
    public int PushConnects;

    /// <summary>CB-352: the lastSeq each push connection asked to resume from (null = a new client).</summary>
    public List<long?> PushLastSeq { get; } = [];

    public Func<int, Channel<PushEvent>?>? PushFactory { get; set; }

    public List<(string Tool, object Args)> ToolCalls { get; } = [];

    public List<(string Bearer, string Tool, object Args)> ToolCallsWithAuth { get; } = [];

    /// <summary>CB-4169: the tools called with a computer's own token.</summary>
    public ConcurrentQueue<string> RefusedToolCalls { get; } = new();

    public AgentHomeInfo? AgentHome { get; set; }

    public Task<AgentHomeInfo> GetAgentHomeAsync(string bearer, string project, string handle, CancellationToken ct) =>
        Task.FromResult(AgentHome ?? new AgentHomeInfo(handle, true, "agent", null, null));

    /// <summary>CB-4169: like the board, it gives a computer's own token no board tool: such a call fails and is kept in <see cref="RefusedToolCalls"/>.</summary>
    public Task<string> CallToolAsync(string bearer, string project, string tool, object args, CancellationToken ct)
    {
        if (bearer == FakeDeviceTokens.Token || bearer.StartsWith(DeviceTokenPrefix + "-", StringComparison.Ordinal))
        {
            RefusedToolCalls.Enqueue(tool);
            return Task.FromException<string>(new ServerApiException(400, $"POST /api/v1/coord/projects/{project}/tools/{tool} → 400: permission_denied"));
        }

        lock (ToolCalls)
        {
            ToolCalls.Add((tool, args));
            ToolCallsWithAuth.Add((bearer, tool, args));
        }

        return Task.FromResult(ToolAnswer?.Invoke(tool, args) ?? $"{tool}: ok");
    }

    /// <summary>The board's answer to a tool call (default "&lt;tool&gt;: ok"); may throw, like the board.</summary>
    public Func<string, object, string>? ToolAnswer { get; set; }

    public List<AgentInfo> AgentList { get; } = [];

    public static ClaimResponse Batch(string fingerprint, string? card = "BIM-1", params long[] numbers) => new(
        numbers.Select(n => new ClaimedMessage(n, Guid.NewGuid(), "normal", "po", $"Message {n}", $"Body {n}", card, false)).ToList(),
        null,
        fingerprint,
        card is null ? null : new CurrentCard(card, $"Card {card}", "In progress", $"Status prompt for {card}"),
        false);

    public Uri? DiscoveryDeviceEndpoint { get; set; } = new("https://board.test/connect/device");

    public Task<OidcDiscovery> DiscoverAsync(CancellationToken ct) => Task.FromResult(new OidcDiscovery(
        new Uri("https://board.test/connect/authorize"), new Uri("https://board.test/connect/token"), null, DiscoveryDeviceEndpoint));

    /// <summary>CB-2168: what POST /connect/device answers.</summary>
    public Func<DeviceAuthorizationResponse>? DeviceAuthorizationResponder { get; set; }

    public List<(Uri Endpoint, IReadOnlyDictionary<string, string> Form)> DeviceAuthorizationRequests { get; } = [];

    public Task<DeviceAuthorizationResponse> RequestDeviceAuthorizationAsync(Uri endpoint, IReadOnlyDictionary<string, string> form, CancellationToken ct)
    {
        DeviceAuthorizationRequests.Add((endpoint, new Dictionary<string, string>(form)));
        return Task.FromResult(DeviceAuthorizationResponder?.Invoke() ?? new DeviceAuthorizationResponse(
            "dev-code-1", "123456789012", "https://board.test/connect/verify", "https://board.test/connect/verify?user_code=123456789012", 600, 5));
    }

    public Task<OidcTokenResponse> RequestTokenAsync(Uri tokenEndpoint, IReadOnlyDictionary<string, string> form, CancellationToken ct)
    {
        lock (TokenRequests)
        {
            TokenRequests.Add((tokenEndpoint, form));
        }

        return Task.FromResult(TokenResponder?.Invoke(form) ?? new OidcTokenResponse("user-at", 300, "refresh-1", null));
    }

    /// <summary>CB-1568: what enrolling the device answers (a refusal, e.g. a 403 for a typo, wrong tenant or no access).</summary>
    public Exception? EnrollFailure { get; set; }

    public Task<EnrollResponse> EnrollDeviceAsync(string userToken, string project, EnrollRequest request, CancellationToken ct) =>
        EnrollFailure is { } failure
            ? Task.FromException<EnrollResponse>(failure)
            : Task.FromResult(new EnrollResponse(Guid.NewGuid(), "approved", "fp"));

    /// <summary>CB-1568: the projects this sign-in can open (null = the lookup is unavailable).</summary>
    public List<AccessibleProject>? AccessibleProjects { get; set; }

    public int AccessibleProjectsCalls { get; private set; }

    public Task<IReadOnlyList<AccessibleProject>?> GetAccessibleProjectsAsync(string userToken, CancellationToken ct)
    {
        AccessibleProjectsCalls++;
        return Task.FromResult<IReadOnlyList<AccessibleProject>?>(AccessibleProjects);
    }

    /// <summary>CB-336: how the device read answers (bearer: the device or the person's token).</summary>
    public Func<string, DeviceInfo>? DeviceResponder { get; set; }

    /// <summary>CB-336: what the device read refuses (bearer: the device or the person's token).</summary>
    public Func<string, Exception?>? DeviceFailure { get; set; }

    /// <summary>CB-336: what issuing a device token answers (a pending device is refused with 401).</summary>
    public Exception? DeviceTokenFailure { get; set; }

    /// <summary>CB-336: how many device tokens were asked for (a refused one throws, so no assertion is kept).</summary>
    public int DeviceTokenAttempts { get; private set; }

    public List<string> DeviceReads { get; } = [];

    public Task<DeviceInfo> GetDeviceAsync(string bearer, string project, Guid deviceId, CancellationToken ct)
    {
        lock (DeviceReads)
        {
            DeviceReads.Add(bearer);
        }

        if (DeviceFailure?.Invoke(bearer) is { } ex)
        {
            throw ex;
        }

        return Task.FromResult(DeviceResponder?.Invoke(bearer) ?? new DeviceInfo("approved", "PC", "fp", null));
    }

    /// <summary>CB-4428: the computers taken off the board, and with which token; or what the board answers instead.</summary>
    public List<(string Bearer, string Project, Guid Device)> Revoked { get; } = [];

    public Exception? RevokeFailure { get; set; }

    public Task RevokeDeviceAsync(string userToken, string project, Guid deviceId, CancellationToken ct)
    {
        if (RevokeFailure is { } failure) return Task.FromException(failure);
        Revoked.Add((userToken, project, deviceId));
        return Task.CompletedTask;
    }

    public Task<IssuedToken> GetDeviceTokenAsync(Guid deviceId, string assertion, CancellationToken ct)
    {
        DeviceTokenAttempts++;
        if (DeviceTokenFailure is { } ex)
        {
            throw ex;
        }

        lock (DeviceAssertions)
        {
            DeviceAssertions.Add(assertion);
        }

        return Task.FromResult(new IssuedToken($"{DeviceTokenPrefix}-{DeviceAssertions.Count}", 900));
    }

    public Task<string> RotateKeyAsync(string deviceToken, Guid deviceId, string newPublicKey, string proof, CancellationToken ct) =>
        Task.FromResult("fp2");

    public int AgentListCalls { get; private set; }

    public Task<IReadOnlyList<AgentInfo>> GetAgentsAsync(string deviceToken, string project, Guid deviceId, CancellationToken ct)
    {
        AgentListCalls++;
        return Task.FromResult<IReadOnlyList<AgentInfo>>(AgentList);
    }

    /// <summary>CB-631: a configurable supervisor registration (null: succeeds with the instance).</summary>
    public Func<string, Guid, Guid, CancellationToken, Task<SupervisorStateDto>>? SupervisorRegister { get; set; }
    public int SupervisorRegisters { get; private set; }
    public List<Guid> SupervisorUnregisters { get; } = [];

    /// <summary>CB-1294: the supervisor calls in the order they were made ("register", "heartbeat", "unregister").</summary>
    public List<string> SupervisorCalls { get; } = [];

    private void SupervisorCall(string kind)
    {
        lock (SupervisorCalls) SupervisorCalls.Add(kind);
    }

    public Task<SupervisorStateDto> RegisterSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct)
    {
        SupervisorRegisters++;
        SupervisorCall("register");
        return SupervisorRegister is { } f
            ? f(deviceToken, deviceId, instance, ct)
            : Task.FromResult(new SupervisorStateDto(instance, false, null));
    }

    public Func<string, Guid, Guid, CancellationToken, Task<SupervisorStateDto>>? SupervisorHeartbeat { get; set; }
    public int SupervisorHeartbeats { get; private set; }

    public Task<SupervisorStateDto> HeartbeatSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct)
    {
        SupervisorHeartbeats++;
        SupervisorCall("heartbeat");
        return SupervisorHeartbeat is { } f
            ? f(deviceToken, deviceId, instance, ct)
            : Task.FromResult(new SupervisorStateDto(instance, false, null));
    }

    public Task UnregisterSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct)
    {
        lock (SupervisorUnregisters) SupervisorUnregisters.Add(instance);
        SupervisorCall("unregister");
        return Task.CompletedTask;
    }

    /// <summary>CB-418: the receipts the board answers for a handle (the Inboxes page's read).</summary>
    public Dictionary<string, IReadOnlyList<Coordboard.Client.Server.ReceiptStateDto>> Receipts { get; } = new(StringComparer.Ordinal);

    /// <summary>CB-894: when set, GetReceiptsAsync throws it (board down, 401).</summary>
    public Exception? ReceiptsFailure { get; set; }

    public Task<IReadOnlyList<Coordboard.Client.Server.ReceiptStateDto>> GetReceiptsAsync(string deviceToken, string project, string handle, bool openOnly, CancellationToken ct) =>
        ReceiptsFailure is { } e
            ? Task.FromException<IReadOnlyList<Coordboard.Client.Server.ReceiptStateDto>>(e)
            : Task.FromResult(Receipts.TryGetValue(handle, out var r) ? r : (IReadOnlyList<Coordboard.Client.Server.ReceiptStateDto>)[]);

    public List<(string UserToken, RegisterAgentRequest Request)> Registrations { get; } = [];

    /// <summary>Handles that already exist on the board (registration is refused like the server does).</summary>
    public HashSet<string> TakenHandles { get; } = [];

    public Task<RegisteredAgent> RegisterAgentAsync(string userToken, string project, RegisterAgentRequest request, CancellationToken ct)
    {
        lock (Registrations)
        {
            Registrations.Add((userToken, request));
        }

        if (TakenHandles.Contains(request.Handle))
        {
            throw new ServerApiException(400, $"POST /api/v1/coord/projects/{project}/agents → 400: participant {request.Handle} exists (restore it if it was retired)");
        }

        TakenHandles.Add(request.Handle);
        return Task.FromResult(new RegisteredAgent(Guid.NewGuid(), request.Handle, request.Name, request.App, request.Model, request.HomeDeviceId));
    }

    public List<(string Handle, string CardKey, Guid SessionId)> TaskTokenCalls { get; } = [];

    public Func<string, ServerApiException?>? TaskTokenFailure { get; set; }

    /// <summary>CB-1823: refuses an agent token for a given session (e.g. one the board has ended).</summary>
    public Func<Guid, ServerApiException?>? AgentTokenSessionFailure { get; set; }

    public Task<IssuedToken> GetAgentTokenAsync(string deviceToken, string project, string handle, Guid sessionId, IReadOnlyList<string> scopes, CancellationToken ct)
    {
        if (AgentTokenFailure?.Invoke(deviceToken) is { } ex)
        {
            throw ex;
        }

        if (AgentTokenSessionFailure?.Invoke(sessionId) is { } ended)
        {
            throw ended;
        }

        int n;
        lock (AgentTokenCalls)
        {
            AgentTokenCalls.Add((handle, sessionId));
            n = AgentTokenCalls.Count;
        }

        return Task.FromResult(new IssuedToken($"agent-jwt-{handle}-{n}", AgentTokenLifetime));
    }

    public Task<TaskToken> GetTaskTokenAsync(string deviceToken, string project, string handle, string cardKey, Guid sessionId, CancellationToken ct)
    {
        if (TaskTokenFailure?.Invoke(deviceToken) is { } ex)
        {
            throw ex;
        }

        int n;
        lock (TaskTokenCalls)
        {
            TaskTokenCalls.Add((handle, cardKey, sessionId));
            n = TaskTokenCalls.Count;
        }

        return Task.FromResult(new TaskToken($"task-jwt-{project}-{handle}-{cardKey}-{n}", AgentTokenLifetime, cardKey, n));
    }

    public async IAsyncEnumerable<PushEvent> PushAsync(string deviceToken, string project, long? lastSeq,
        [EnumeratorCancellation] CancellationToken ct)
    {
        int n;
        lock (PushLastSeq)
        {
            PushLastSeq.Add(lastSeq);
            n = PushLastSeq.Count;
        }

        Channel<PushEvent> channel;
        try
        {
            channel = PushFactory?.Invoke(n) ?? throw new HttpRequestException("push refused");
        }
        finally
        {
            // Last, also for a refused connect: the tests wait for this count and then read the position and the stream
            // (CB-1354, CB-1219).
            Interlocked.Increment(ref PushConnects);
        }

        await foreach (var e in channel.Reader.ReadAllAsync(ct))
        {
            yield return e;
        }
    }

    // CB-30: the long-poll answers, in order (an empty answer once they run out).
    public Queue<PushPollResult> PollAnswers { get; } = new();

    public List<long> PollAfter { get; } = [];

    public Task<PushPollResult> PollEventsAsync(string deviceToken, string project, long after, int waitSeconds, CancellationToken ct)
    {
        lock (PollAfter) PollAfter.Add(after);
        lock (PollAnswers)
        {
            return Task.FromResult(PollAnswers.Count > 0 ? PollAnswers.Dequeue() : new PushPollResult(after, false, null, []));
        }
    }

    // CB-676: the device-token merge worker calls the client makes.
    public MergeWorkerQueue? MergeQueue { get; set; }

    public MergeWorkerTurn? MergeTurn { get; set; }

    public List<string> MergeClaims { get; } = [];

    public List<(string Card, string? Commit, string? Rebased, string? Gate, string? Migrations)> MergeDone { get; } = [];

    public List<(string Card, string? Commit)> MergeAlready { get; } = [];

    public List<(string Card, string Detail)> MergeConflicts { get; } = [];

    public List<(string Card, string Detail)> MergeVerifyFailed { get; } = [];

    public List<(string Card, string Reason)> MergeReleases { get; } = [];

    public Task<MergeWorkerQueue?> GetMergeQueueAsync(string deviceToken, string project, CancellationToken ct) =>
        Task.FromResult(MergeQueue);

    public Task<MergeWorkerTurn?> ClaimMergeAsync(string deviceToken, string project, string credentialHandle, CancellationToken ct)
    {
        lock (MergeClaims) MergeClaims.Add(credentialHandle);
        return Task.FromResult(MergeTurn);
    }

    public Task ReportMergeDoneAsync(string deviceToken, string project, string card, string mergeCommit, string rebased, string? gate,
        string? migrations, CancellationToken ct)
    {
        lock (MergeDone) MergeDone.Add((card, mergeCommit, rebased, gate, migrations));
        return Task.CompletedTask;
    }

    public Task ReportMergeAlreadyAsync(string deviceToken, string project, string card, string? mergeCommit, string? rebased,
        CancellationToken ct)
    {
        lock (MergeAlready) MergeAlready.Add((card, mergeCommit));
        return Task.CompletedTask;
    }

    public Task ReportMergeConflictAsync(string deviceToken, string project, string card, string detail, CancellationToken ct)
    {
        lock (MergeConflicts) MergeConflicts.Add((card, detail));
        return Task.CompletedTask;
    }

    public Task ReportMergeVerifyFailedAsync(string deviceToken, string project, string card, string detail, CancellationToken ct)
    {
        lock (MergeVerifyFailed) MergeVerifyFailed.Add((card, detail));
        return Task.CompletedTask;
    }

    public Task ReportMergeReleaseAsync(string deviceToken, string project, string card, string reason, CancellationToken ct)
    {
        lock (MergeReleases) MergeReleases.Add((card, reason));
        return Task.CompletedTask;
    }

    /// <summary>CB-494: the supervisor's fenced run-step changes (handle, card, fence, from, to).</summary>
    /// <summary>CB-496: the card runs GET .../cards/{card}/run answers (null: not this agent's card).</summary>
    public Func<string, CardRunDto?>? CardRuns { get; set; }

    /// <summary>CB-496: the cards the supervisor blocked, with the fence and the reason.</summary>
    public List<(string Handle, string Card, long Fence, string Reason)> Blocks { get; } = [];

    /// <summary>CB-512: the cards the supervisor released on rate limit / usage cap / auth failure.</summary>
    public List<(string Handle, string Card, long Fence, string Kind, DateTimeOffset? NotBefore, string Reason)> Releases { get; } = [];

    /// <summary>CB-512: the provider breakers tripped on this board.</summary>
    public List<(string Provider, string Kind, DateTimeOffset PausedUntil, string Reason)> BreakerTrips { get; } = [];

    public List<ProviderBreakerDto> ActiveBreakers { get; } = [];

    public Func<Exception?>? BlockFailure { get; set; }

    /// <summary>CB-3067: what this computer told the board's audit about commands.</summary>
    public List<CardCommandsReport> CardCommandReports { get; } = [];

    public Task ReportCardCommandsAsync(string deviceToken, string project, Guid deviceId, CardCommandsReport report, CancellationToken ct)
    {
        lock (CardCommandReports) CardCommandReports.Add(report);
        return Task.CompletedTask;
    }

    public Task<CardRunDto?> GetCardRunAsync(string deviceToken, string project, string handle, string cardKey, CancellationToken ct) =>
        Task.FromResult(CardRuns?.Invoke(cardKey));

    public Task<string> BlockCardAsync(string deviceToken, string project, string handle, string cardKey, long fence, string reason, CancellationToken ct)
    {
        if (BlockFailure?.Invoke() is { } ex) throw ex;
        lock (Blocks)
        {
            Blocks.Add((handle, cardKey, fence, reason));
        }

        return Task.FromResult($"{cardKey} blocked: {reason}");
    }

    public Task<string> ReleaseCardAsync(string deviceToken, string project, string handle, string cardKey, long fence, string kind, DateTimeOffset? notBefore, string reason, CancellationToken ct)
    {
        lock (Releases) Releases.Add((handle, cardKey, fence, kind, notBefore, reason));
        return Task.FromResult($"{cardKey} released ({kind})");
    }

    /// <summary>CB-2892: the pauses of a failed sign-in this computer asked the board to end.</summary>
    public ConcurrentQueue<(string Handle, string Provider)> EndedSignInPauses { get; } = new();

    public Task<bool> EndSignInPauseAsync(string deviceToken, string project, string handle, string provider, CancellationToken ct)
    {
        EndedSignInPauses.Enqueue((handle, provider));
        lock (ActiveBreakers) return Task.FromResult(ActiveBreakers.RemoveAll(b => b.Provider == provider && b.Kind == "auth") > 0);
    }

    public Task<ProviderBreakerDto> TripProviderBreakerAsync(string deviceToken, string project, string handle, string provider, string kind, DateTimeOffset pausedUntil, string reason, CancellationToken ct)
    {
        lock (BreakerTrips) BreakerTrips.Add((provider, kind, pausedUntil, reason));
        var dto = new ProviderBreakerDto(provider, kind, reason, pausedUntil, DateTimeOffset.UtcNow, handle);
        lock (ActiveBreakers)
        {
            ActiveBreakers.RemoveAll(b => b.Provider == provider);
            ActiveBreakers.Add(dto);
        }
        return Task.FromResult(dto);
    }

    public Task<IReadOnlyList<ProviderBreakerDto>> GetProviderBreakersAsync(string deviceToken, string project, string handle, CancellationToken ct)
    {
        lock (ActiveBreakers) return Task.FromResult<IReadOnlyList<ProviderBreakerDto>>([.. ActiveBreakers]);
    }

    public List<(string Handle, string Card, long Fence, string From, string To)> RunStepCalls { get; } = [];

    /// <summary>CB-494: the supervisor's lease renewals (handle, card, fence).</summary>
    public List<(string Handle, string Card, long Fence)> LeaseRenewals { get; } = [];

    /// <summary>CB-495: the checkpoint each renewal carried (null when the run gave none).</summary>
    public List<SupervisedCheckpoint?> LeaseCheckpoints { get; } = [];

    /// <summary>CB-494: makes a run-step change fail (for example a 409 fenced), by the step it goes to.</summary>
    public Func<string, Exception?>? RunStepFailure { get; set; }

    /// <summary>CB-494: makes a lease renewal fail (for example a 409 fenced).</summary>
    public Func<Exception?>? LeaseFailure { get; set; }
    /// <summary>CB-515: the board says an urgent message waits for the card (stop the turn gracefully).</summary>
    public bool LeaseUrgent { get; set; }

    public Task<CardLease> AdvanceRunStepAsync(string deviceToken, string project, string handle, string cardKey, long fence, string from, string to, CancellationToken ct)
    {
        if (RunStepFailure?.Invoke(to) is { } ex) throw ex;
        lock (RunStepCalls)
        {
            RunStepCalls.Add((handle, cardKey, fence, from, to));
        }

        return Task.FromResult(new CardLease(fence, null, to));
    }

    public Task<CardLease> RenewCardLeaseAsync(string deviceToken, string project, string handle, string cardKey, long fence,
        SupervisedCheckpoint? checkpoint, CancellationToken ct)
    {
        if (LeaseFailure?.Invoke() is { } ex) throw ex;
        lock (LeaseRenewals)
        {
            LeaseRenewals.Add((handle, cardKey, fence));
            LeaseCheckpoints.Add(checkpoint);
        }

        return Task.FromResult(new CardLease(fence, null, null, LeaseUrgent));
    }

    public Task<ClaimResponse> ClaimAsync(string deviceToken, string project, string handle, ClaimRequest request, CancellationToken ct)
    {
        lock (ClaimCalls)
        {
            ClaimCalls.Add((handle, request));
        }

        if (Claims.TryDequeue(out var queued))
        {
            return Task.FromResult(queued);
        }

        if (AsyncClaimFactory is not null)
        {
            return AsyncClaimFactory(request);
        }

        if (ClaimFactory is not null)
        {
            return Task.FromResult(ClaimFactory(request));
        }

        var n = Interlocked.Increment(ref _claimNo);
        return Task.FromResult(Batch($"fp-{n}", "BIM-1", 100 + n));
    }

    public Task StartSessionAsync(string deviceToken, string project, string handle, SessionStart request, CancellationToken ct)
    {
        if (StartSessionFailure?.Invoke(request) is { } ex)
        {
            throw ex;
        }

        lock (Sessions)
        {
            Sessions.Add((handle, request));
        }

        return Task.CompletedTask;
    }

    public async Task ReportRunAsync(string deviceToken, string project, string handle, RunReport report, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref _runReportCalls);
        if (RunReportFailure?.Invoke(report, n) is { } failure)
        {
            throw failure;
        }

        if (OnRunReport is { } wait)
        {
            await wait(report);
        }

        lock (Runs)
        {
            Runs.Add((handle, report));
        }
    }

    public List<(string Handle, WorkspaceReport Report)> Workspaces { get; } = [];

    /// <summary>CB-1202: the ACP discovery reports.</summary>
    public List<(string Handle, AcpReport Report)> Acps { get; } = [];

    /// <summary>CB-1875: the nth (1-based) ACP report fails with this exception; null when it goes through.</summary>
    public Func<string, int, Exception?>? AcpReportFailure { get; set; }

    private int _acpReportCalls;

    /// <summary>CB-2364: the apps told to the board, in order; a non-null <see cref="SetAppFailure"/> is thrown instead.</summary>
    public List<(string Handle, string App)> AppsSet { get; } = [];

    public Exception? SetAppFailure { get; set; }

    public Task<bool> SetAgentAppAsync(string deviceToken, string project, string handle, string app, CancellationToken ct)
    {
        if (SetAppFailure is { } failure) return Task.FromException<bool>(failure);
        AppsSet.Add((handle, app));
        return Task.FromResult(true);
    }

    public Task ReportAcpAsync(string deviceToken, string project, string handle, AcpReport report, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref _acpReportCalls);
        if (AcpReportFailure?.Invoke(handle, n) is { } failure)
        {
            return Task.FromException(failure);
        }

        lock (Acps)
        {
            Acps.Add((handle, report));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// CB-1713: console event uploads, as the board has received them by now. A copy: the client goes on uploading while a test walks
    /// the list, which ended it with "Collection was modified" (CB-4246).
    /// </summary>
    public IReadOnlyList<(string Project, string Handle, Guid Session, ConsoleUploadRequest Request)> ConsoleUploads
    {
        get
        {
            lock (_consoleUploads) return [.. _consoleUploads];
        }
    }

    private readonly List<(string Project, string Handle, Guid Session, ConsoleUploadRequest Request)> _consoleUploads = [];

    public int ConsoleWatchers { get; set; }

    /// <summary>CB-2525: when set, every console upload fails with it (the board is away, or refuses).</summary>
    public Exception? ConsoleUploadFault { get; set; }

    /// <summary>CB-2525: when set, only the uploads it picks fail with <see cref="ConsoleUploadFault"/>.</summary>
    public Func<ConsoleUploadRequest, bool>? ConsoleUploadFaultWhen { get; set; }

    /// <summary>CB-2525: uploads that failed with <see cref="ConsoleUploadFault"/>.</summary>
    public int FailedConsoleUploads => Volatile.Read(ref _failedConsoleUploads);

    private int _failedConsoleUploads;

    public Task<ConsoleUploadAnswer> UploadConsoleEventsAsync(string deviceToken, string project, string handle, Guid sessionId,
        ConsoleUploadRequest request, CancellationToken ct)
    {
        if (ConsoleUploadFault is { } fault && ConsoleUploadFaultWhen?.Invoke(request) != false)
        {
            Interlocked.Increment(ref _failedConsoleUploads);
            return Task.FromException<ConsoleUploadAnswer>(fault);
        }

        lock (_consoleUploads)
        {
            _consoleUploads.Add((project, handle, sessionId, request));
        }

        return Task.FromResult(new ConsoleUploadAnswer(request.Events.Count, 0, ConsoleWatchers));
    }

    /// <summary>CB-3069: the nth question for a console's watchers (1-based) fails with this; null goes through.</summary>
    public Func<int, Exception?>? ConsoleWatchersFailure { get; set; }

    private int _watcherCalls;

    public Task<ConsoleWatchersAnswer> GetConsoleWatchersAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        ConsoleWatchersFailure?.Invoke(Interlocked.Increment(ref _watcherCalls)) is { } e
            ? Task.FromException<ConsoleWatchersAnswer>(e)
            : Task.FromResult(new ConsoleWatchersAnswer(ConsoleWatchers));

    /// <summary>What GET merge-commits answers (CB-97).</summary>
    public MergeCommits MergeCommitsResult { get; set; } = new(null, []);

    /// <summary>CB-3029: what the project says about counting removed and skipped tests.</summary>
    public TestChangeSetting TestChangeSettingResult { get; set; } = new(true, null);

    public Task<TestChangeSetting> GetTestChangeSettingAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        Task.FromResult(TestChangeSettingResult);

    public List<(string Handle, string? Card)> MergeCommitCalls { get; } = [];

    /// <summary>Cards the board wants checked against the trunk (CB-99).</summary>
    public List<TrunkCandidate> TrunkCandidates { get; } = [];

    public List<(string Handle, OnTrunkReport Report)> OnTrunk { get; } = [];

    public Task<IReadOnlyList<TrunkCandidate>> GetTrunkCandidatesAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TrunkCandidate>>([.. TrunkCandidates]);

    public Task<string> ReportOnTrunkAsync(string deviceToken, string project, string handle, OnTrunkReport report, CancellationToken ct)
    {
        lock (OnTrunk)
        {
            OnTrunk.Add((handle, report));
        }

        return Task.FromResult($"{report.Card} merged by board: already on {report.Trunk}");
    }

    public Task ReportWorkspaceAsync(string deviceToken, string project, string handle, WorkspaceReport report, CancellationToken ct)
    {
        lock (Workspaces)
        {
            Workspaces.Add((handle, report));
        }

        return Task.CompletedTask;
    }

    public Task<MergeCommits> GetMergeCommitsAsync(string deviceToken, string project, string handle, string? card, CancellationToken ct)
    {
        lock (MergeCommitCalls)
        {
            MergeCommitCalls.Add((handle, card));
        }

        return Task.FromResult(MergeCommitsResult);
    }

    public Task ReportLimitAsync(string deviceToken, string project, string handle, LimitReport report, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref _limitReportCalls);
        if (LimitReportFailure?.Invoke(report, n) is { } failure)
        {
            return Task.FromException(failure);
        }

        lock (Limits)
        {
            Limits.Add((handle, report));
        }

        return Task.CompletedTask;
    }

    public Task<string?> GetRoleBriefAsync(string agentToken, string project, string handle, CancellationToken ct) => Task.FromResult(RoleBrief);
}

public sealed class FakeProcess(ProcessSpec spec) : IAgentProcess
{
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ProcessSpec Spec { get; } = spec;

    public bool Killed { get; private set; }

    public ChannelReader<string> Output => _output.Reader;

    public Task<int> Exit => _exit.Task;

    public void Emit(string line) => _output.Writer.TryWrite(line);

    /// <summary>CB-2351: whether this process takes more messages, those it got, and whether its input was closed.</summary>
    public bool TakesMessages { get; set; }

    public System.Collections.Concurrent.ConcurrentQueue<string> SentQueue { get; } = new();

    public IReadOnlyList<string> Sent => [.. SentQueue];

    public bool InputClosed { get; private set; }

    public bool TrySend(string message)
    {
        if (!TakesMessages || InputClosed) return false;
        SentQueue.Enqueue(message);
        return true;
    }

    public void CloseInput() => InputClosed = true;

    public void ExitWith(int code)
    {
        _output.Writer.TryComplete();
        _exit.TrySetResult(code);
    }

    public void Kill()
    {
        Killed = true;
        ExitWith(137);
    }

    /// <summary>CB-498: how many times the host stopped this run through the graceful stop.</summary>
    public int GracefulStops { get; private set; }

    public Task<StopHow> StopAsync(StopTimings timings)
    {
        GracefulStops++;
        Kill();
        return Task.FromResult(StopHow.Killed);
    }

    public void Dispose()
    {
    }
}

public sealed class FakeProcessRunner : IProcessRunner
{
    private readonly List<FakeProcess> _started = [];

    public bool FailStart { get; set; }

    public IReadOnlyList<FakeProcess> Started
    {
        get
        {
            lock (_started)
            {
                return _started.ToList();
            }
        }
    }

    public FakeProcess Last => Started[^1];

    public IAgentProcess Start(ProcessSpec spec)
    {
        if (FailStart)
        {
            throw new System.ComponentModel.Win32Exception(2, "not found");
        }

        var p = new FakeProcess(spec);
        lock (_started)
        {
            _started.Add(p);
        }

        return p;
    }
}

public sealed class FakeDeviceTokens : IDeviceTokenSource
{
    public const string Token = "device-token";

    public int Invalidations;

    public Task<string> GetAsync(CancellationToken ct) => Task.FromResult(Token);

    public void Invalidate() => Interlocked.Increment(ref Invalidations);
}

public sealed class FakeAgentTokens : IAgentTokenSource, Coordboard.Client.Connection.ITokenProvider
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Project, string Handle, string CardKey), TaskToken> _taskTokens = new();

    public System.Collections.Concurrent.ConcurrentQueue<(string Handle, Guid SessionId)> TokenCalls { get; } = new();

    public List<string> Revoked { get; } = [];

    public int Invalidations;

    public Task<string> GetAsync(string handle, Guid sessionId, CancellationToken ct)
    {
        TokenCalls.Enqueue((handle, sessionId));
        return Task.FromResult($"agent-jwt-{handle}-{Invalidations}");
    }

    public void Invalidate(string handle, Guid sessionId) => Interlocked.Increment(ref Invalidations);

    public void Revoke(string handle) => Revoked.Add(handle);

    public System.Collections.Concurrent.ConcurrentQueue<(string Handle, Guid SessionId)> Ended { get; } = new();

    public void EndSession(string handle, Guid sessionId) => Ended.Enqueue((handle, sessionId));

    public System.Collections.Concurrent.ConcurrentQueue<(string Handle, string Card)> EndedTasks { get; } = new();

    public void EndTask(string handle, string cardKey) => EndedTasks.Enqueue((handle, cardKey));

    /// <summary>CB-1965: the proxy asks the token provider; these fakes answer for the agent's token.</summary>
    async ValueTask<string> Coordboard.Client.Connection.ITokenProvider.GetAsync(Coordboard.Client.Connection.TokenKind kind,
        Coordboard.Client.Connection.TokenScope scope, CancellationToken ct) => await GetAsync(scope.Handle!, scope.Session, ct);

    void Coordboard.Client.Connection.ITokenProvider.Invalidate(Coordboard.Client.Connection.TokenKind kind,
        Coordboard.Client.Connection.TokenScope scope, string? refused) => Invalidate(scope.Handle!, scope.Session);

    /// <summary>CB-4282: what the board answers when a turn's token is asked for.</summary>
    public Exception? MintFailure { get; set; }

    public Task<TaskToken> MintForTurnAsync(string handle, Guid sessionId, string cardKey, CancellationToken ct)
    {
        if (MintFailure is { } refused) return Task.FromException<TaskToken>(refused);
        var t = new TaskToken($"task-jwt-{handle}-{cardKey}", 600, cardKey, 1);
        _taskTokens[("", handle, cardKey)] = t;
        return Task.FromResult(t);
    }

    public TaskToken? CurrentTaskToken(string project, string handle, string cardKey) =>
        _taskTokens.TryGetValue((project, handle, cardKey), out var seeded) ? seeded
        : _taskTokens.TryGetValue(("", handle, cardKey), out var minted) ? minted : null;

    public void SeedTaskToken(string project, string handle, Guid sessionId, TaskToken token) =>
        _taskTokens[(project, handle, token.CardKey)] = token;
}

/// <summary>CB-1965: a token provider over a test's own device source and the fake agent tokens (nothing is kept).</summary>
public sealed class FakeTokenProvider(IDeviceTokenSource device, FakeAgentTokens? agents = null) : Coordboard.Client.Connection.ITokenProvider
{
    public async ValueTask<string> GetAsync(Coordboard.Client.Connection.TokenKind kind, Coordboard.Client.Connection.TokenScope scope, CancellationToken ct = default) =>
        kind == Coordboard.Client.Connection.TokenKind.Device
            ? await device.GetAsync(ct)
            : await (agents ?? throw new InvalidOperationException("no agent tokens here")).GetAsync(scope.Handle!, scope.Session, ct);

    public void Invalidate(Coordboard.Client.Connection.TokenKind kind, Coordboard.Client.Connection.TokenScope scope, string? refused = null)
    {
        if (kind == Coordboard.Client.Connection.TokenKind.Device)
        {
            device.Invalidate();
        }
        else
        {
            agents?.Invalidate(scope.Handle!, scope.Session);
        }
    }
}

/// <summary>Agent host wired to fakes: fake clock, fake server, fake agent processes.</summary>
public sealed class HostHarness : IDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 11, 26, 8, 0, 0, TimeSpan.Zero);

    public HostHarness(Action<ClientConfig>? configure = null, AgentStateStore? store = null, MachineSlots? slots = null, ClientMetrics? metrics = null, string? claudeHome = null, bool worktrees = false)
    {
        var cfg = new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            DeviceId = Guid.NewGuid(),
            Adapters =
            {
                ["fake"] = new AdapterConfig
                {
                    Command = "fake-agent",
                    FreshArgs = ["--session-id", "{sessionId}"],
                    ResumeArgs = ["--resume", "{sessionId}"],
                    PromptVia = "stdin",
                    Parser = "claude-stream-json",
                },
            },
        };
        configure?.Invoke(cfg);
        Config = new ConfigStore(null, cfg);
        Log = new ActivityLog(Clock);
        Slots = slots ?? new MachineSlots(Config, Clock);
        Sessions = new Coordboard.Client.Connection.SessionRegistry(Clock); // CB-1969: one list, as in ClientApp
        Loops = new LoopDetector(null, Sessions);
        McpSessions = new McpSessionStore(Sessions);
        Host = new AgentHost(Api, DeviceTokens, AgentTokens, new AdapterFactory(Config), Runner, LocalTokens, Loops, Config, Clock, Log, store, mcpSessions: McpSessions, slots: Slots, metrics: metrics, sessions: Sessions,
            worktrees: worktrees ? new WorktreeManager(Config, Clock, Log) : null,
            claudeWork: new ClaudeWorkCheck(claudeHome ?? Path.Combine(Path.GetTempPath(), "no-claude-home"))); // CB-2497: never this machine's own Claude settings
        // CB-2304: these fake folders hold no command rules; the rule (no work run without rules) is tested on its own (HeadlessPermissionsTests).
        Host.CommandRulesCheck = (_, _, _) => true;
    }

    /// <summary>The machine's run slots the host uses (CB-494: the supervisor loop reads the same gate).</summary>
    public MachineSlots Slots { get; }

    public FakeTimeProvider Clock { get; } = new(Start);

    public FakeServerApi Api { get; } = new();

    public FakeProcessRunner Runner { get; } = new();

    public FakeDeviceTokens DeviceTokens { get; } = new();

    public FakeAgentTokens AgentTokens { get; } = new();

    public LocalTokenRegistry LocalTokens { get; } = new();

    public Coordboard.Client.Connection.SessionRegistry Sessions { get; }

    public LoopDetector Loops { get; }

    public McpSessionStore McpSessions { get; }

    public ConfigStore Config { get; }

    public ActivityLog Log { get; }

    public AgentHost Host { get; }

    public Guid AddAgent(string handle = "claude-web-1", bool paused = false, string app = "fake")
    {
        var id = Guid.NewGuid();
        Host.SyncAgents([.. Host.Agents.Select(a => new AgentInfo(a.ParticipantId, a.Handle, a.Name, a.App, a.Model, a.Roles, a.ServerPaused, a.Retired, a.LimitUntil)),
            new AgentInfo(id, handle, handle, app, "opus", ["web"], paused, false, null)]);
        return id;
    }

    /// <summary>Wakes the agent and waits for its fake process to start.</summary>
    public async Task<(WakeResult Wake, FakeProcess Process)> StartRunAsync(string handle = "claude-web-1")
    {
        var before = Runner.Started.Count;
        var wake = await Host.WakeAsync(handle, "test");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        await Eventually(() => Runner.Started.Count > before);
        return (wake, Runner.Last);
    }

    /// <summary>Runs one agent turn: start, advance the clock, exit with the code.</summary>
    public async Task<RunRecord> RunOnceAsync(int exitCode, TimeSpan duration, string handle = "claude-web-1", params string[] output)
    {
        var (wake, process) = await StartRunAsync(handle);
        foreach (var line in output)
        {
            process.Emit(line);
        }

        Clock.Advance(duration);
        process.ExitWith(exitCode);
        return await wake.Run!;
    }

    /// <summary>
    /// CB-3826: waits for the end of a run the client started itself (a timer, a queued wake), which hands the test no task. The
    /// fake process can end before the wake that started it is through, and until then the client queues the next wake.
    /// </summary>
    public Task EndedAsync(string handle = "claude-web-1") => Eventually(() => !Host.IsWakeRunning(handle));

    public static async Task Eventually(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(10);
        }
    }

    public void Dispose() => Host.Dispose();
}

public static class Json
{
    public static JsonElement Parse(string s) => JsonDocument.Parse(s).RootElement.Clone();
}


/// <summary>
/// CB-1254: git for the work-folder set-up, without git. Folders in <see cref="Repos"/> are repositories (their top folder
/// and common git dir are given); <c>worktree add</c> makes the folder (with a <c>.git</c> file) unless <see cref="FailWorktreeAdd"/>.
/// Every call is recorded.
/// </summary>
public sealed class FakeGit : IGitCommands
{
    public Dictionary<string, (string Top, string CommonDir)> Repos { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Branches { get; } = new(StringComparer.Ordinal);

    public string? RemoteHead { get; set; } = "origin/main";

    /// <summary>CB-1327: the branch each checkout (by its top folder) has checked out; main when not set.</summary>
    public Dictionary<string, string> Heads { get; } = new(StringComparer.Ordinal);

    public bool FailWorktreeAdd { get; set; }

    /// <summary>CB-3386: no git on this computer: it can't start a repository.</summary>
    public bool Missing { get; set; }

    /// <summary>CB-3386: the subject of each repository's first commit, by its common git dir.</summary>
    public Dictionary<string, string> FirstCommits { get; } = new(StringComparer.Ordinal);

    /// <summary>CB-1576: each repository's <c>origin</c> address, by its common git dir (worktrees share it); none when not set.</summary>
    public Dictionary<string, string> Remotes { get; } = new(StringComparer.Ordinal);

    /// <summary>Runs after a worktree is made (tests put things in it, to make a later step fail).</summary>
    public Action<string>? AfterWorktreeAdd { get; set; }

    /// <summary>CB-3762: runs before each git call, with its folder (tests hold a check back with it).</summary>
    public Action<string>? OnRun { get; set; }

    public List<(string Dir, string[] Args)> Calls { get; } = [];

    public IEnumerable<string[]> CallsOf(string first, string? second = null)
    {
        lock (Calls)
        {
            return [.. Calls.Where(c => c.Args.Length > 0 && c.Args[0] == first && (second is null || (c.Args.Length > 1 && c.Args[1] == second))).Select(c => c.Args)];
        }
    }

    public string? Run(string dir, params string[] args)
    {
        OnRun?.Invoke(dir);
        lock (Calls)
        {
            Calls.Add((dir, args));
        }

        // The most specific checkout holding the folder (a worktree may sit inside the main checkout).
        var repo = Repos.Where(r => dir == r.Key || dir.StartsWith(r.Key + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .OrderByDescending(r => r.Key.Length)
            .Select(r => (Found: true, r.Value)).FirstOrDefault();
        switch (args)
        {
            case ["rev-parse", "--show-toplevel"]:
                return repo.Found ? repo.Value.Top : null;
            case ["rev-parse", "--path-format=absolute", "--git-common-dir"]:
                return repo.Found ? repo.Value.CommonDir : null;
            case ["rev-parse", "--path-format=absolute", "--git-dir"]:
                // CB-1304: the main checkout's git dir is the common dir; a worktree's is <common>/worktrees/<name>.
                return !repo.Found ? null
                    : IsMain(repo.Value) ? repo.Value.CommonDir
                    : Path.Combine(repo.Value.CommonDir, "worktrees", Path.GetFileName(repo.Value.Top));
            case ["worktree", "list", "--porcelain"]:
                return repo.Found ? WorktreeList(repo.Value.CommonDir) : null;
            case ["rev-parse", "--abbrev-ref", "origin/HEAD"]:
                return repo.Found ? RemoteHead : null;
            case ["rev-parse", "--abbrev-ref", "HEAD"]:
                return repo.Found ? Heads.GetValueOrDefault(repo.Value.Top, "main") : null;
            case ["rev-parse", "--verify", "--quiet", var rf] when rf.StartsWith("refs/heads/", StringComparison.Ordinal):
                return Branches.Contains(rf["refs/heads/".Length..]) ? "abc123" : null;
            case ["rev-parse", ..]:
                return null;
            case ["remote", "get-url", "origin"]:
                return repo.Found ? Remotes.GetValueOrDefault(repo.Value.CommonDir) : null;
            case ["worktree", "add", ..]:
                if (FailWorktreeAdd || !repo.Found) return null;
                var newBranch = args[2] == "-b";
                var folder = newBranch ? args[4] : args[2];
                if (newBranch) Branches.Add(args[3]);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: " + Path.Combine(repo.Value.CommonDir, "worktrees", Path.GetFileName(folder)));
                Repos[folder] = (folder, repo.Value.CommonDir); // a made worktree is a checkout of the same repository, as in git
                AfterWorktreeAdd?.Invoke(folder);
                return "";
            case ["worktree", "remove", "--force", var gone]:
                if (Directory.Exists(gone)) Directory.Delete(gone, recursive: true);
                Repos.Remove(gone);
                return "";
            case ["branch", "-D", var branch]:
                return Branches.Remove(branch) ? "" : null;
            case ["init", ..]:
                if (Missing) return null;
                Directory.CreateDirectory(Path.Combine(dir, ".git"));
                Repos[dir] = (dir, Path.Combine(dir, ".git"));
                return "";
            case ["log", ..]:
                return repo.Found ? FirstCommits.GetValueOrDefault(repo.Value.CommonDir) : null;
            case ["--version"]:
                return Missing ? null : "git version 2.50.0"; // CB-3608
            default:
                return "";
        }
    }

    /// <summary>
    /// CB-1304: a main checkout and its worktrees: <c>Repos[main] = (main, main/.git)</c>, each worktree
    /// <c>Repos[wt] = (wt, main/.git)</c>.
    /// </summary>
    public void AddRepo(string main, params string[] worktrees)
    {
        var common = Path.Combine(main, ".git");
        Repos[main] = (main, common);
        foreach (var wt in worktrees)
        {
            Repos[wt] = (wt, common);
        }
    }

    private static bool IsMain((string Top, string CommonDir) r) =>
        string.Equals(Path.Combine(r.Top, ".git"), r.CommonDir, StringComparison.Ordinal);

    /// <summary>The porcelain list: the main checkout first, then every worktree of the same common dir.</summary>
    private string WorktreeList(string commonDir)
    {
        var main = Path.GetFileName(commonDir) == ".git" ? Path.GetDirectoryName(commonDir)! : null;
        var tops = Repos.Values.Where(r => r.CommonDir == commonDir && r.Top != main).Select(r => r.Top).Distinct().OrderBy(t => t, StringComparer.Ordinal);
        var lines = new List<string>();
        if (main is not null)
        {
            lines.AddRange([$"worktree {main}", "HEAD abc123", "branch refs/heads/main", ""]);
        }

        foreach (var top in tops)
        {
            lines.AddRange([$"worktree {top}", "HEAD abc123", $"branch refs/heads/agent/{Path.GetFileName(top)}", ""]);
        }

        return string.Join('\n', lines);
    }
}

/// <summary>A browser that opens nothing real: it remembers the pages, or says that none can open here.</summary>
internal sealed class FakeBrowser(bool opens = true) : Coordboard.Client.Local.IBrowserLauncher
{
    public List<Uri> Pages { get; } = [];

    public bool Open(Uri url)
    {
        if (opens) Pages.Add(url);
        return opens;
    }
}
