using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Net.Sockets;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;

namespace Coordboard.Client.Server;

/// <summary>
/// HTTP implementation of <see cref="IServerApi"/> against the configured server. CB-1958: with a token provider, a call
/// given <see cref="BoardBearer.Device"/> is sent through <see cref="AuthHandler"/>, which adds the device token and owns
/// the 401 rule; a call given a real token sets it by hand as before (migrated slice by slice).
/// </summary>
public sealed class HttpServerApi(HttpClient http, ConfigStore config, TimeSpan? retryBase = null, TimeSpan? pushHeadersTimeout = null,
    ITokenProvider? tokens = null, TimeSpan? callTimeout = null, TimeSpan? approvalTimeout = null) : IServerApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // CB-514 (sop-v2/07 §4): 5 retries with jittered exponential back-off from 500 ms; never on 409 or 422.
    private const int MaxRetries = 5;
    private readonly TimeSpan _retryBase = retryBase ?? TimeSpan.FromMilliseconds(500);

    /// <summary>The board's answer time for an ordinary call, per attempt.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// CB-1448 (test case CB-2588): the tools the board answers only when the PO decides. The board holds them for its
    /// Approval wait (up to <see cref="BoardCallLimits.BoardWait"/>), so the client waits longer than the board does, and its
    /// own timeout never ends a call the board still answers.
    /// </summary>
    public static readonly TimeSpan ApprovalCallTimeout = BoardCallLimits.BoardWait + TimeSpan.FromSeconds(30);

    /// <summary>The tools that wait for the PO's decision (see <see cref="ApprovalCallTimeout"/>).</summary>
    private static readonly HashSet<string> ApprovalTools = new(StringComparer.Ordinal) { "approval_request", "acp_permission_request" };

    private readonly TimeSpan _callTimeout = callTimeout ?? CallTimeout;
    private readonly TimeSpan _approvalTimeout = approvalTimeout ?? ApprovalCallTimeout;

    // CB-1958: the auth pipeline for calls that ask for their token (BoardBearer); null = none of this API's calls may.
    private readonly HttpMessageInvoker? _authed = tokens is null ? null
        : new HttpMessageInvoker(new AuthHandler(tokens) { InnerHandler = new HttpClientSender(http) }, disposeHandler: true);

    public async Task<OidcDiscovery> DiscoverAsync(CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, "/.well-known/openid-configuration", null);
        using var resp = await SendAsync(req, ct);
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        return new OidcDiscovery(
            new Uri(doc.GetProperty("authorization_endpoint").GetString()!),
            new Uri(doc.GetProperty("token_endpoint").GetString()!),
            doc.TryGetProperty("end_session_endpoint", out var e) && e.GetString() is { } s ? new Uri(s) : null,
            doc.TryGetProperty("device_authorization_endpoint", out var d) && d.GetString() is { } ds ? new Uri(ds) : null);
    }

    public async Task<DeviceAuthorizationResponse> RequestDeviceAuthorizationAsync(Uri endpoint, IReadOnlyDictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        AddTenant(req);
        using var resp = await SendAsync(req, ct);
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        return new DeviceAuthorizationResponse(
            doc.GetProperty("device_code").GetString()!,
            doc.GetProperty("user_code").GetString()!,
            doc.GetProperty("verification_uri").GetString()!,
            doc.TryGetProperty("verification_uri_complete", out var c) ? c.GetString() : null,
            doc.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 600,
            doc.TryGetProperty("interval", out var iv) ? iv.GetInt32() : 5);
    }

    public async Task<OidcTokenResponse> RequestTokenAsync(Uri tokenEndpoint, IReadOnlyDictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        AddTenant(req);
        using var resp = await SendAsync(req, ct);
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        return new OidcTokenResponse(
            doc.GetProperty("access_token").GetString()!,
            doc.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 300,
            doc.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
            doc.TryGetProperty("id_token", out var it) ? it.GetString() : null);
    }

    public Task<EnrollResponse> EnrollDeviceAsync(string userToken, string project, EnrollRequest request, CancellationToken ct) =>
        PostAsync<EnrollResponse>($"/api/v1/coord/projects/{Esc(project)}/devices/enroll", userToken, request, ct);

    /// <summary>CB-1568: the projects this person can open (their own list only; the server never names others).</summary>
    public async Task<IReadOnlyList<AccessibleProject>?> GetAccessibleProjectsAsync(string userToken, CancellationToken ct)
    {
        var list = await GetAsync<List<ProjectRow>>("/api/v1/coord/projects", userToken, ct);
        return [.. list.Where(p => !string.IsNullOrWhiteSpace(p.Key)).Select(p => new AccessibleProject(p.Key, p.Name))];
    }

    private sealed record ProjectRow(string Key, string? Name);

    public Task<DeviceInfo> GetDeviceAsync(string bearer, string project, Guid deviceId, CancellationToken ct) =>
        GetAsync<DeviceInfo>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}", bearer, ct);

    public Task RevokeDeviceAsync(string userToken, string project, Guid deviceId, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/revoke", userToken, new { }, ct);

    public Task<IssuedToken> GetDeviceTokenAsync(Guid deviceId, string assertion, CancellationToken ct) =>
        PostAsync<IssuedToken>("/api/v1/coord/devices/token", null, new { deviceId, assertion }, ct);

    public async Task<string> RotateKeyAsync(string deviceToken, Guid deviceId, string newPublicKey, string proof, CancellationToken ct)
    {
        var r = await PostAsync<JsonElement>($"/api/v1/coord/devices/{deviceId}/rotate", deviceToken, new { newPublicKey, proof }, ct);
        return r.GetProperty("fingerprint").GetString()!;
    }

    public async Task<IReadOnlyList<AgentInfo>> GetAgentsAsync(string deviceToken, string project, Guid deviceId, CancellationToken ct) =>
        await GetAsync<List<AgentInfo>>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/agents", deviceToken, ct);

    public async Task<IReadOnlyList<ReceiptStateDto>> GetReceiptsAsync(string deviceToken, string project, string handle, bool openOnly, CancellationToken ct) =>
        await GetAsync<List<ReceiptStateDto>>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/receipts?open={openOnly}", deviceToken, ct);

    public Task<AgentHomeInfo> GetAgentHomeAsync(string bearer, string project, string handle, CancellationToken ct) =>
        GetAsync<AgentHomeInfo>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/home", bearer, ct);

    public Task<RegisteredAgent> RegisterAgentAsync(string userToken, string project, RegisterAgentRequest request, CancellationToken ct) =>
        PostAsync<RegisteredAgent>($"/api/v1/coord/projects/{Esc(project)}/agents", userToken, request, ct);

    public async Task<string> CallToolAsync(string bearer, string project, string tool, object args, CancellationToken ct)
    {
        var r = await PostAsync<JsonElement>($"/api/v1/coord/projects/{Esc(project)}/tools/{Esc(tool)}", bearer, args, ct,
            ApprovalTools.Contains(tool) ? _approvalTimeout : null);
        return r.ValueKind == JsonValueKind.Object && r.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
    }

    public Task<IssuedToken> GetAgentTokenAsync(string deviceToken, string project, string handle, Guid sessionId, IReadOnlyList<string> scopes, CancellationToken ct) =>
        PostAsync<IssuedToken>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/token", deviceToken, new { sessionId, scopes }, ct);

    public Task<TaskToken> GetTaskTokenAsync(string deviceToken, string project, string handle, string cardKey, Guid sessionId, CancellationToken ct) =>
        PostAsync<TaskToken>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/cards/{Esc(cardKey)}/token", deviceToken, new { sessionId }, ct);

    /// <summary>
    /// CB-89: the push stream's read deadline. The board heartbeats every 15 s, so more than 45 s of silence is a dead
    /// connection; the listener catches the timeout and reconnects instead of showing a connected stream that wakes nothing.
    /// </summary>
    public static readonly TimeSpan PushIdleTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// CB-1101: the longest the push request waits for the board's response headers. The idle limit above starts only once
    /// the stream is open, so without this a request the board never answers waited forever, with no reconnect.
    /// </summary>
    public static readonly TimeSpan PushHeadersTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _pushHeadersTimeout = pushHeadersTimeout ?? PushHeadersTimeout;

    public async IAsyncEnumerable<PushEvent> PushAsync(string deviceToken, string project, long? lastSeq,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // CB-352: resume from the last sequence the client applied; absent = a new client starts at the board's head.
        // CB-30: digest=1 asks for a long gap coalesced to the latest state (this client accepts the gaps it announces).
        // CB-2361: beat=1 says this client sends its own heartbeats (ClientWorker), so an open stream alone is no sign of life.
        var query = lastSeq is { } seq ? $"?lastSeq={seq}&digest=1&beat=1" : "?digest=1&beat=1";
        using var req = Request(HttpMethod.Get, $"/api/v1/coord/projects/{Esc(project)}/push{query}", deviceToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var resp = await PushHeadersAsync(req, ct);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await foreach (var (name, id, data) in SseReader.ReadAsync(stream, ct, PushIdleTimeout))
        {
            JsonElement payload;
            try
            {
                payload = JsonDocument.Parse(data).RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            yield return new PushEvent(name, payload, long.TryParse(id, out var idSeq) ? idSeq : null);
        }
    }

    public Task<ClaimResponse> ClaimAsync(string deviceToken, string project, string handle, ClaimRequest request, CancellationToken ct) =>
        PostAsync<ClaimResponse>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/claim", deviceToken, request, ct);

    // CB-676: the client merge worker. The device token only; the board stores the credential handle, never the secret.
    public Task<MergeWorkerQueue?> GetMergeQueueAsync(string deviceToken, string project, CancellationToken ct) =>
        // CB-3067: commandCheck says this client runs the merge commands only after the owner of its computer allowed them.
        GetAsync<MergeWorkerQueue?>($"/api/v1/coord/projects/{Esc(project)}/client/merge/queue?commandCheck=true", deviceToken, ct);

    public Task<MergeWorkerTurn?> ClaimMergeAsync(string deviceToken, string project, string credentialHandle, CancellationToken ct) =>
        PostAsync<MergeWorkerTurn?>($"/api/v1/coord/projects/{Esc(project)}/client/merge/claim", deviceToken, new { credentialHandle, commandCheck = true }, ct);

    public Task ReportMergeDoneAsync(string deviceToken, string project, string card, string mergeCommit, string rebased, string? gate,
        string? migrations, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/client/merge/{Esc(card)}/done", deviceToken,
            new { mergeCommit, rebased, gate, migrations }, ct);

    public Task ReportMergeAlreadyAsync(string deviceToken, string project, string card, string? mergeCommit, string? rebased,
        CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/client/merge/{Esc(card)}/already", deviceToken,
            new { mergeCommit, rebased }, ct);

    public Task ReportMergeConflictAsync(string deviceToken, string project, string card, string detail, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/client/merge/{Esc(card)}/conflict", deviceToken,
            new { detail }, ct);

    public Task ReportMergeVerifyFailedAsync(string deviceToken, string project, string card, string detail, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/client/merge/{Esc(card)}/verify_failed", deviceToken,
            new { detail }, ct);

    public Task ReportMergeReleaseAsync(string deviceToken, string project, string card, string reason, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/client/merge/{Esc(card)}/release", deviceToken,
            new { reason }, ct);

    public Task ReportWorkspaceAsync(string deviceToken, string project, string handle, WorkspaceReport report, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/workspace", deviceToken, report, ct);

    public Task ReportAcpAsync(string deviceToken, string project, string handle, AcpReport report, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/acp", deviceToken, report, ct);

    public async Task<bool> SetAgentAppAsync(string deviceToken, string project, string handle, string app, CancellationToken ct)
    {
        var answer = await PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/app", deviceToken, new { app }, ct);
        return answer is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("changed", out var changed) && changed.ValueKind == JsonValueKind.True;
    }

    public Task<ConsoleUploadAnswer> UploadConsoleEventsAsync(string deviceToken, string project, string handle, Guid sessionId,
        ConsoleUploadRequest request, CancellationToken ct) =>
        PostAsync<ConsoleUploadAnswer>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/console/{sessionId}/events", deviceToken, request, ct);

    public Task<ConsoleWatchersAnswer> GetConsoleWatchersAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        GetAsync<ConsoleWatchersAnswer>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/console/watchers", deviceToken, ct);

    public async Task<StartModeAnswer?> AskStartModeAsync(string deviceToken, string project, Guid deviceId, string handle, string start, bool setByHand, bool peek, string? noBypass, string? auto, CancellationToken ct) =>
        await PostAsync<StartModeAnswer?>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/agents/{Esc(handle)}/start-mode", deviceToken,
            new { start, setByHand, peek, noBypass, auto }, ct).ConfigureAwait(false);

    public async Task ChooseChecksAsync(string deviceToken, string project, string handle, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Put, $"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/start-mode", deviceToken);
        req.Content = JsonContent.Create(new { mode = StartModeAnswer.Checks }, options: Json);
        using var _ = await SendAsync(req, ct).ConfigureAwait(false);
    }

    public Task<MergeCommits> GetMergeCommitsAsync(string deviceToken, string project, string handle, string? card, CancellationToken ct) =>
        GetAsync<MergeCommits>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/merge-commits{(string.IsNullOrWhiteSpace(card) ? "" : "?card=" + Esc(card))}", deviceToken, ct);

    public Task<TestChangeSetting> GetTestChangeSettingAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        GetAsync<TestChangeSetting>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/test-changes", deviceToken, ct);

    public async Task<IReadOnlyList<TrunkCandidate>> GetTrunkCandidatesAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        await GetAsync<List<TrunkCandidate>>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/trunk-candidates", deviceToken, ct);

    public async Task<string> ReportOnTrunkAsync(string deviceToken, string project, string handle, OnTrunkReport report, CancellationToken ct)
    {
        var answer = await PostAsync<JsonElement>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/on-trunk", deviceToken, report, ct);
        return answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "";
    }

    public Task StartSessionAsync(string deviceToken, string project, string handle, SessionStart request, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/sessions", deviceToken, request, ct);

    public Task ReportRunAsync(string deviceToken, string project, string handle, RunReport report, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/runs", deviceToken, report, ct);

    public Task PostRunFeedAsync(string deviceToken, string project, string handle, string card, Guid runId, long fence,
        IReadOnlyList<RunFeedLineDto> lines, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/cards/{Esc(card)}/feed",
            deviceToken, new { runId, fence, lines }, ct);

    public Task ReportLimitAsync(string deviceToken, string project, string handle, LimitReport report, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/limit", deviceToken, report, ct);

    public Task ReportWipAsync(string deviceToken, string project, string handle, WipReport report, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/wip", deviceToken, report, ct);

    public Task ReportClientAsync(string deviceToken, string project, Guid deviceId, ClientReport report, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/report", deviceToken, report, ct);

    public Task ReportHealthAsync(string deviceToken, string project, Guid deviceId, HealthReport report, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/health", deviceToken, report, ct);

    public Task ReportCardCommandsAsync(string deviceToken, string project, Guid deviceId, CardCommandsReport report, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/card-commands", deviceToken, report, ct);

    public Task RecordClientActionAsync(string deviceToken, string project, Guid deviceId, ClientActionReport action, CancellationToken ct) =>
        PostAsync<JsonElement?>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/actions", deviceToken, action, ct);

    public Task<DeviceCommandProgressAnswer> ReportDeviceCommandAsync(string deviceToken, string project, Guid deviceId, Guid commandId,
        string status, string? detail, CancellationToken ct) =>
        PostAsync<DeviceCommandProgressAnswer>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/commands/{commandId}/progress",
            deviceToken, new { status, detail }, ct);

    public async Task<ClientBuildManifest?> GetLatestClientBuildAsync(string deviceToken, string project, string os, CancellationToken ct)
    {
        // CB-728: 204 = the board offers no build (no build folder configured, or none for this OS).
        using var req = Request(HttpMethod.Get, $"/api/v1/coord/projects/{Esc(project)}/client/latest?os={Esc(os)}", deviceToken);
        using var resp = await SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NoContent) return null;
        return await resp.Content.ReadFromJsonAsync<ClientBuildManifest>(Json, ct).ConfigureAwait(false);
    }

    public async Task DownloadClientBuildAsync(string deviceToken, string project, string file, Stream destination, CancellationToken ct)
    {
        // CB-728: streamed (a build is tens of MB); the caller bounds the time with ct.
        using var req = Request(HttpMethod.Get, $"/api/v1/coord/projects/{Esc(project)}/client/builds/{Esc(file)}", deviceToken);
        using var resp = await SendAsync(req, ct, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            await body.CopyToAsync(destination, ct).ConfigureAwait(false);
        }
    }

    /// <summary>CB-1758: the board answers a short-lived link to the file store; the device token goes to the board only, never there.</summary>
    public async Task DownloadPromptFileAsync(string deviceToken, string project, Guid deviceId, Guid commandId, Guid fileId, Stream destination, long size, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var link = await GetAsync<PromptFileLink>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/commands/{commandId}/files/{fileId}", deviceToken, ct).ConfigureAwait(false);
        if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http")) throw new InvalidDataException("the board gave no usable address for the file");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await SendAsync(req, ct, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        var most = size + Math.Max(1024, size / 100); // the board allows the same slack
        var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if ((total += read) > most) throw new InvalidDataException("the file is bigger than the board said");
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
    }

    private sealed record PromptFileLink(string Url);

    public async Task<IReadOnlyList<ClientActionDto>> GetClientActionsAsync(string deviceToken, string project, Guid deviceId,
        string? agent, int max, CancellationToken ct) =>
        await GetAsync<List<ClientActionDto>>(
            $"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/actions?max={max}{(string.IsNullOrWhiteSpace(agent) || agent == "all" ? "" : "&agent=" + Esc(agent))}",
            deviceToken, ct);

    public Task<CardLease> RenewCardLeaseAsync(string deviceToken, string project, string handle, string cardKey, long fence,
        SupervisedCheckpoint? checkpoint, CancellationToken ct) =>
        PostAsync<CardLease>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/cards/{Esc(cardKey)}/heartbeat", deviceToken, new { fence, checkpoint }, ct);

    public Task<CardLease> AdvanceRunStepAsync(string deviceToken, string project, string handle, string cardKey, long fence, string from, string to, CancellationToken ct) =>
        PostAsync<CardLease>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/cards/{Esc(cardKey)}/run-step", deviceToken, new { fence, from, to }, ct);

    public async Task<CardRunDto?> GetCardRunAsync(string deviceToken, string project, string handle, string cardKey, CancellationToken ct)
    {
        try
        {
            return await GetAsync<CardRunDto>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/cards/{Esc(cardKey)}/run", deviceToken, ct);
        }
        catch (ServerApiException e) when (e.Status == 404)
        {
            return null;
        }
    }

    public async Task<string> BlockCardAsync(string deviceToken, string project, string handle, string cardKey, long fence, string reason, CancellationToken ct)
    {
        var response = await PostAsync<ResultText>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/cards/{Esc(cardKey)}/block",
            deviceToken, new { fence, reason }, ct).ConfigureAwait(false);
        return response.Result ?? $"{cardKey} blocked";
    }

    public async Task<string> ReleaseCardAsync(string deviceToken, string project, string handle, string cardKey, long fence, string kind, DateTimeOffset? notBefore, string reason, CancellationToken ct)
    {
        var response = await PostAsync<ResultText>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/cards/{Esc(cardKey)}/release",
            deviceToken, new { fence, kind, notBefore, reason }, ct).ConfigureAwait(false);
        return response.Result ?? $"{cardKey} released";
    }

    public Task<ProviderBreakerDto> TripProviderBreakerAsync(string deviceToken, string project, string handle, string provider, string kind, DateTimeOffset pausedUntil, string reason, CancellationToken ct) =>
        PostAsync<ProviderBreakerDto>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/providers/trip",
            deviceToken, new { provider, kind, pausedUntil, reason }, ct);

    public async Task<bool> EndSignInPauseAsync(string deviceToken, string project, string handle, string provider, CancellationToken ct) =>
        (await PostAsync<EndedPauseDto>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/providers/signed-in",
            deviceToken, new { provider }, ct).ConfigureAwait(false)).Ended;

    [Obsolete("CB-1958: no caller; remove after the connection service lands (slice 7).")]
    public async Task<IReadOnlyList<ProviderBreakerDto>> GetProviderBreakersAsync(string deviceToken, string project, string handle, CancellationToken ct) =>
        await GetAsync<List<ProviderBreakerDto>>($"/api/v1/coord/projects/{Esc(project)}/agents/{Esc(handle)}/providers", deviceToken, ct);

    private sealed record ResultText(string? Result);

    public Task<SupervisorStateDto> RegisterSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct) =>
        PostAsync<SupervisorStateDto>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/register", deviceToken, new SupervisorInstanceBody(instance), ct);

    public Task<SupervisorStateDto> HeartbeatSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct) =>
        PostAsync<SupervisorStateDto>($"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/heartbeat", deviceToken, new SupervisorInstanceBody(instance), ct);

    public async Task UnregisterSupervisorAsync(string deviceToken, string project, Guid deviceId, Guid instance, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Delete, $"/api/v1/coord/projects/{Esc(project)}/devices/{deviceId}/register?instance={instance}", deviceToken);
        using var _ = await SendAsync(req, ct);
    }

    public async Task<string?> GetRoleBriefAsync(string agentToken, string project, string handle, CancellationToken ct)
    {
        var rpc = new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "role_brief", arguments = new { handle } },
        };
        using var req = Request(HttpMethod.Post, $"/mcp?project={Esc(project)}", agentToken);
        req.Content = JsonContent.Create(rpc, options: Json);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var resp = await http.SendAsync(req, timeout.Token);
        if (!resp.IsSuccessStatusCode
            || resp.Content.Headers.ContentType?.MediaType != "application/json")
        {
            return null;
        }

        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(Json, timeout.Token);
        if (!doc.TryGetProperty("result", out var result) || !result.TryGetProperty("content", out var content))
        {
            return null;
        }

        var text = new StringBuilder();
        foreach (var item in content.EnumerateArray())
        {
            if (item.TryGetProperty("text", out var t))
            {
                text.AppendLine(t.GetString());
            }
        }

        return text.Length == 0 ? null : text.ToString().Trim();
    }

    public async Task<PushPollResult> PollEventsAsync(string deviceToken, string project, long after, int waitSeconds, CancellationToken ct)
    {
        var body = await GetAsync<JsonElement>(
            $"/api/v1/coord/projects/{Esc(project)}/events?after={after}&wait={waitSeconds}&digest=1&beat=1", deviceToken, ct);
        var events = new List<PushEvent>();
        if (body.TryGetProperty("events", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in list.EnumerateArray())
            {
                var kind = e.TryGetProperty("kind", out var k) ? k.GetString() : null;
                if (string.IsNullOrEmpty(kind)) continue;
                long? seq = e.TryGetProperty("seq", out var s) && s.TryGetInt64(out var n) ? n : null;
                events.Add(new PushEvent(kind, e.TryGetProperty("data", out var d) ? d.Clone() : default, seq));
            }
        }
        JsonElement? digest = body.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.Object ? dg.Clone() : null;
        return new PushPollResult(
            body.TryGetProperty("head", out var h) && h.TryGetInt64(out var head) ? head : 0,
            body.TryGetProperty("resync", out var r) && r.ValueKind == JsonValueKind.True,
            digest, events);
    }

    private async Task<T> GetAsync<T>(string path, string? bearer, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, path, bearer);
        using var resp = await SendAsync(req, ct);
        return (await resp.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }

    private async Task<T> PostAsync<T>(string path, string? bearer, object body, CancellationToken ct, TimeSpan? attemptTimeout = null)
    {
        using var req = Request(HttpMethod.Post, path, bearer);
        req.Content = JsonContent.Create(body, body.GetType(), options: Json);
        using var resp = await SendAsync(req, ct, attemptTimeout: attemptTimeout);
        if (resp.Content.Headers.ContentLength is 0 || resp.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return default!;
        }

        return (await resp.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? bearer)
    {
        var server = config.Current.ServerUri ?? throw new InvalidOperationException("No server is configured.");
        var req = new HttpRequestMessage(method, new Uri(server, path));
        if (BoardBearer.TryParse(bearer, out var auth))
        {
            if (_authed is null)
            {
                req.Dispose();
                throw new InvalidOperationException("CB-1958: this board API has no token provider, so a deferred bearer cannot be sent.");
            }

            // CB-1958: AuthHandler adds the token (and retries once after a 401); the placeholder is never sent.
            req.Options.Set(AuthHandler.AuthKey, auth);
        }
        else if (bearer is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        AddTenant(req);
        return req;
    }

    private void AddTenant(HttpRequestMessage req)
    {
        var tenant = config.Current.Tenant;
        if (!string.IsNullOrWhiteSpace(tenant))
        {
            req.Headers.TryAddWithoutValidation("tenant", tenant);
        }
    }

    /// <summary>CB-1101: sends the push request and waits at most the headers timeout for the answer.</summary>
    private async Task<HttpResponseMessage> PushHeadersAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headers.CancelAfter(_pushHeadersTimeout);
        try
        {
            return await SendAsync(req, headers.Token, HttpCompletionOption.ResponseHeadersRead);
        }
        catch (OperationCanceledException) when (headers.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the board did not answer the push request within {_pushHeadersTimeout.TotalSeconds:0} s"));
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct, HttpCompletionOption option = HttpCompletionOption.ResponseContentRead,
        TimeSpan? attemptTimeout = null)
    {
        var limit = attemptTimeout ?? _callTimeout;
        for (var attempt = 0; ; attempt++)
        {
            // The shared HttpClient has no timeout (push streams stay open); plain calls get the call timeout per attempt.
            using var timeout = option == HttpCompletionOption.ResponseContentRead ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            timeout?.CancelAfter(limit);
            var request = attempt == 0 ? req : await CloneAsync(req, ct);
            HttpResponseMessage resp;
            try
            {
                resp = await SendOnceAsync(request, option, timeout?.Token ?? ct);
            }
            catch (Exception ex) when (attempt < MaxRetries && option == HttpCompletionOption.ResponseContentRead && IsRetryableException(req.Method, ex, ct))
            {
                if (attempt > 0) request.Dispose();
                await BackoffAsync(attempt, ct);
                continue;
            }
            catch (OperationCanceledException) when (timeout is { IsCancellationRequested: true } && !ct.IsCancellationRequested)
            {
                // CB-1448: our own limit ended the call (not the caller's cancel): it is a failure the caller reports, never a silent cancel.
                if (attempt > 0) request.Dispose();
                throw new HttpRequestException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"the board did not answer {req.Method} {req.RequestUri?.AbsolutePath} within {limit.TotalSeconds:0} s"));
            }

            if (resp.IsSuccessStatusCode)
            {
                if (attempt > 0) request.Dispose();
                return resp;
            }

            // 409 fenced and 422 are never retried (sop-v2/03 §2); other 4xx are not transient either.
            if (attempt >= MaxRetries || option != HttpCompletionOption.ResponseContentRead || !IsRetryableStatus(req.Method, resp))
            {
                if (attempt > 0) request.Dispose();
                return await FailAsync(req, resp, ct);
            }

            resp.Dispose();
            if (attempt > 0) request.Dispose();
            await BackoffAsync(attempt, ct);
        }
    }

    private Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, HttpCompletionOption option, CancellationToken ct)
    {
        if (_authed is not null && request.Options.TryGetValue(AuthHandler.AuthKey, out _))
        {
            request.Options.Set(HttpClientSender.CompletionKey, option);
            return _authed.SendAsync(request, ct);
        }

        return http.SendAsync(request, option, ct);
    }

    private static bool IsRetryableStatus(HttpMethod method, HttpResponseMessage resp)
    {
        var idempotent = method == HttpMethod.Get || method == HttpMethod.Head;
        var status = (int)resp.StatusCode;
        if (idempotent) return status is 408 or 425 or 429 or >= 500;
        // A non-idempotent call is only retried when the board answered without doing anything: 429/503 with Retry-After.
        return (status is 429 or 503) && resp.Headers.RetryAfter is not null;
    }

    private static bool IsRetryableException(HttpMethod method, Exception ex, CancellationToken ct)
    {
        var idempotent = method == HttpMethod.Get || method == HttpMethod.Head;
        if (idempotent) return ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested);
        // POST/PUT/DELETE: only a connection that never reached the board (refused/host or network unreachable).
        if (ex is not HttpRequestException http) return false;
        for (Exception? inner = http; inner is not null; inner = inner.InnerException)
            if (inner is SocketException socket && socket.SocketErrorCode is SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.NetworkUnreachable)
                return true;
        return false;
    }

    private async Task BackoffAsync(int attempt, CancellationToken ct)
    {
        // 500 ms, 1 s, 2 s, 4 s, 8 s with ±50% jitter.
        var baseMs = _retryBase.TotalMilliseconds * Math.Pow(2, attempt);
        var jittered = baseMs * (0.5 + Random.Shared.NextDouble());
        await Task.Delay(TimeSpan.FromMilliseconds(jittered), ct);
    }

    // CB-1958: the shared copy also keeps the request options, so a retried call keeps its BoardAuth.
    private static Task<HttpRequestMessage> CloneAsync(HttpRequestMessage req, CancellationToken ct) => RequestCopy.CloneAsync(req, ct);

    private static async Task<HttpResponseMessage> FailAsync(HttpRequestMessage req, HttpResponseMessage resp, CancellationToken ct)
    {
        string detail;
        string? errorCode = null;
        try
        {
            detail = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(detail);
            if (doc.RootElement.TryGetProperty("error", out var er) && er.ValueKind == JsonValueKind.String)
                errorCode = er.GetString();
            detail = doc.RootElement.TryGetProperty("detail", out var d) ? d.GetString() ?? detail
                : doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? detail
                : doc.RootElement.TryGetProperty("error_description", out var ed) ? ed.GetString() ?? detail
                : errorCode ?? detail;
            // CB-3489: "detail" keeps the old words for older clients; "message" says which of the two it was.
            if (errorCode is Auth.AgentTokenSource.SessionEndedCode or Auth.AgentTokenSource.SessionRevokedCode
                && doc.RootElement.TryGetProperty("message", out var said) && said.ValueKind == JsonValueKind.String)
                detail = said.GetString() ?? detail;
        }
        catch (JsonException)
        {
            detail = resp.ReasonPhrase ?? "error";
        }

        var status = (int)resp.StatusCode;
        resp.Dispose();
        if (ServerApiException.IsBrowserOnly(status, detail))
            throw new ServerApiException(status, ServerApiException.BrowserOnlyMessage, errorCode);
        throw new ServerApiException(status, $"{req.Method} {req.RequestUri?.AbsolutePath} → {status}: {Truncate(detail, 300)}", errorCode);
    }

    private static string Esc(string s) => Uri.EscapeDataString(s);

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
