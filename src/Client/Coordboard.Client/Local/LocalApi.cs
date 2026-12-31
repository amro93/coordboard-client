using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Local;

public sealed record SettingsDto(string? Server, string? Tenant, string? Project, string? DeviceName, int? ContextLimitTokens, int? MaxRunMinutes, string? BoardWebUrl, int? KiloAutoStartMinutes = null, int? Port = null,
    bool? AutoInstallClaudeAcp = null, int? ListeningPort = null);

/// <summary>CB-3350: the settings page's switch for the old per-agent HTTP address, and who called it.</summary>
public sealed record HttpAddressDto(bool On, bool Set, bool Allowed, IReadOnlyList<HttpAddressAgentDto> Agents);

public sealed record HttpAddressAgentDto(string Handle, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, long Calls);

public sealed record HttpAddressChanged(bool From, bool To);

/// <summary>CB-418: one homed agent's board receipts for the console's Inboxes page.</summary>
public sealed record InboxAgentDto(string Handle, IReadOnlyList<ReceiptStateDto> Receipts, string? Error);

/// <summary>CB-418: the Inboxes page's whole snapshot (also pushed over SSE).</summary>
public sealed record InboxesDto(DateTimeOffset At, IReadOnlyList<InboxAgentDto> Agents, string? Error);

/// <summary>
/// <c>run</c> attach: the agent and the wrapper's pid (a run whose wrapper dies is released). CB-357: <c>Via</c> says
/// which launcher (<c>run</c> or <c>mcp</c>) and <c>Command</c> its command line, shown on the board's client page.
/// </summary>
/// <summary>
/// CB-528: what a session attaching as an agent the client runs headless is told: board pushes start headless runs, which
/// this chat doesn't see, and how to see them. Null for an attached-only agent.
/// </summary>
public static partial class LocalApiNotices
{
    /// <summary>CB-528; <paramref name="address"/>: how the CLI names the agent (PROJECT/handle for a further project, CB-4318), null = the handle.</summary>
    public static string? ForAgent(bool attachedOnly, string? project, string handle, string? address = null) => attachedOnly
        ? null
        : $"{handle} is an agent this client runs headless{(project is null ? "" : $" in project {project}")}: while this session is attached the client starts no run for it, " +
          "but once it ends, board pushes start headless runs again, which this chat doesn't see. " +
          $"See them with `coordboard-client status {address ?? handle}` or on the Connected client page.";
}

/// <summary>
/// CB-697: <c>LauncherApp</c> is the app that started an <c>mcp</c> server (antigravity, kilo-code, claude-code; null when
/// unknown), <c>LauncherProcess</c>/<c>LauncherPid</c> its process, so the client refuses a server a stray app started.
/// </summary>
public sealed record AttachRequest(string Handle, int? Pid = null, bool Takeover = false, string? Via = null, string? Command = null, bool Force = false,
    string? LauncherApp = null, string? LauncherProcess = null, int? LauncherPid = null,
    string? FileName = null, IReadOnlyList<string>? Args = null, string? WorkDir = null);

/// <summary>CB-697: the problem title of an attach refused because another app started the agent's board server (final: not retried).</summary>
public static class AttachRefusals
{
    public const string WrongApp = "wrong-app";

    /// <summary>
    /// CB-1304: the problem title of an <c>mcp</c> attach refused because the session runs in the main checkout of the
    /// repository the agent has its own worktree of (final: not retried).
    /// </summary>
    public const string WrongFolder = "wrong-folder";

    /// <summary>CB-3609: the problem title of an <c>mcp</c> attach from the app the client started only to check it (final: not retried).</summary>
    public const string OnlyChecked = "only-checked";

    /// <summary>
    /// CB-1304: the refusal of an <c>mcp</c> attach from <paramref name="cwd"/> when the agent's recorded work folder
    /// <paramref name="workDir"/> is a worktree and <paramref name="cwd"/> is the main checkout of the same repository
    /// (the trunk's .mcp.json linking the agent made every session there take it over). Any other folder (inside the
    /// work folder, a parent folder, another repository, no git) is null: it attaches as before. Antigravity is exempt
    /// (its MCP config is global, CB-412).
    /// </summary>
    public static string? WrongFolderRefusal(IGitCommands git, string handle, string? app, string? launcherApp, string? cwd, string? workDir)
    {
        ArgumentNullException.ThrowIfNull(git);
        if (string.IsNullOrWhiteSpace(cwd) || string.IsNullOrWhiteSpace(workDir)
            || IsAntigravity(launcherApp) || IsAntigravity(app)
            || !Directory.Exists(cwd) || !Directory.Exists(workDir))
        {
            return null;
        }

        var here = Path.GetFullPath(cwd).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var own = Path.GetFullPath(workDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (here.Equals(own, comparison) || here.StartsWith(own + Path.DirectorySeparatorChar, comparison))
        {
            return null; // the agent's own folder
        }

        var agent = GitCheckout.Classify(git, own);
        if (!agent.Repo || agent.Main)
        {
            return null; // the agent works in no worktree: nothing to tell apart
        }

        var session = GitCheckout.Classify(git, here);
        return session.Repo && session.Main && session.SameRepo(agent)
            ? $"{handle} works in {workDir} on this device; this session runs in the main checkout {cwd}. " +
              $"Open {handle} from its own worktree, or run coordboard-client link {handle} --app {Agents.AgentFolders.LinkApp(app)} --folder {cwd} --force to move it."
            : null;
    }

    private static bool IsAntigravity(string? app) => !string.IsNullOrWhiteSpace(app) && DefaultAdapters.NormalizeApp(app) == "antigravity";
}

public sealed record DetachRequest(int ExitCode, bool StoppedByUser = false);

/// <summary>CB-370: doctor restart. <paramref name="Confirm"/> = the person said yes; <paramref name="Pid"/> picks one app process.</summary>
public sealed record RestartRequest(bool Confirm = false, int? Pid = null);

public sealed record TestRequest(string Handle);

/// <summary>CB-1450: where the folder window starts.</summary>
public sealed record PickFolderRequest(string? Start);

/// <summary>CB-655: the path a user set for a CLI.</summary>
public sealed record CliPathRequest(string? Path);


/// <summary>The local UI API (<c>/api/local/*</c>, SOP 25), the OIDC callback and the admin-cookie link.</summary>
public static class LocalApi
{
    /// <summary>CB-417: what changes the Live sessions page (ages excluded: the page counts them itself).</summary>
    private static string SessionsSignature(SessionsSnapshot snap) =>
        string.Join("|", snap.Live.Select(r => $"{r.Session.RunId}:{r.Session.Stale}:{r.Session.Card}:{r.Session.LastHeartbeatAt:O}:{r.Session.LastCallAt:O}:{r.Session.OutputTail.Count}:{r.Session.OutputTail.LastOrDefault()}:{r.Processes.Count}"))
        + "#" + string.Join("|", snap.Ended.Select(e => e.RunId));

    private static async Task<InboxesDto> InboxesSnapshotAsync(
        AgentHost host, IServerApi server, IDeviceTokenSource deviceTokens, ConfigStore config, CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.Project is not { } project || cfg.DeviceId is null)
            return new InboxesDto(DateTimeOffset.UtcNow, [], "not signed in");
        string token;
        try
        {
            token = await deviceTokens.GetAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new InboxesDto(DateTimeOffset.UtcNow, [], e.Message);
        }
        var handles = host.Agents.Select(a => a.Handle).Order(StringComparer.Ordinal).ToList();
        var rows = await Task.WhenAll(handles.Select(async handle =>
        {
            try
            {
                var receipts = await server.GetReceiptsAsync(token, project, handle, openOnly: false, ct);
                return new InboxAgentDto(handle, receipts, null);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return new InboxAgentDto(handle, [], e.Message);
            }
        }));
        return new InboxesDto(DateTimeOffset.UtcNow, rows, null);
    }

    /// <summary>"tool_calls,runs" as a set; null (all series) when empty.</summary>
    private static HashSet<string>? SeriesOf(string? series) =>
        string.IsNullOrWhiteSpace(series) ? null : [.. series.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string? AttachNotice(AgentHost host, ConfigStore config, string handle) =>
        LocalApiNotices.ForAgent(host.IsAttachedOnly(handle), config.Current.Project, handle, FolderOwner.Address(handle, config.Current));

    public static void Map(WebApplication app)
    {
        app.MapGet("/auth", (HttpContext ctx, LocalAdmin admin) =>
        {
            if (!LocalAdmin.Equal(ctx.Request.Query["t"].ToString(), admin.Secret))
            {
                return Results.Text("This link is not valid any more. Use the link the client printed on start.", "text/plain", statusCode: 403);
            }

            SetAdminCookie(ctx, admin);
            return Results.Redirect("/");
        });

        // CB-3675: the answer of the board's page to the browser sign-in that DeviceConnect started, for every entry.
        app.MapGet("/callback", async (HttpContext ctx, Setup.DeviceConnect connect, SignInService signIn, LocalAdmin admin, IServerApi api, ConfigStore config, ActivityLog log) =>
        {
            var q = ctx.Request.Query;
            var end = await connect.AnswerAsync(q["state"].ToString(), q["code"].ToString(), q["error"].ToString(), q["error_description"].ToString());
            if (end.Problem is null)
            {
                // The browser that finished the sign-in (it held the PKCE state) is the person at this machine:
                // let it into the local UI, where the setup continues (the agent's app and folder).
                SetAdminCookie(ctx, admin);
                return Results.Redirect("/?setup=1");
            }

            if (end.Cancelled)
            {
                log.Write(LogKinds.Info, null, "sign-in cancelled on the board's page");
                return Results.Content(EnrolRecovery.RenderCancelled(), "text/html");
            }

            log.Write(LogKinds.Error, null, $"sign-in failed: {end.Problem}");
            // CB-1568: the signed-in person's own claims and accessible projects, to tell a typo, a wrong tenant
            // and missing access apart without asking the board whether an inaccessible project exists.
            var (tokenTenant, accessible, lookupProblem) = end.SignedIn
                ? await EnrolContextAsync(signIn, api, ctx.RequestAborted)
                : (null, null, null);
            var title = end.SignedIn ? EnrolRecovery.EnrolTitle : EnrolRecovery.SignInTitle;
            var intro = end.SignedIn
                ? "You are signed in, but the board refused to enrol this device in the project below."
                : "The sign-in did not complete, so this device was not enrolled.";
            return Results.Content(EnrolRecovery.Render(config.Current, title, end.Problem, tokenTenant, accessible, lookupProblem, intro), "text/html");
        });

        var api = app.MapGroup("/api/local");

        api.MapGet("/state", async (DeviceService device, PushListener push, AgentHost host, SignInService signIn, ConfigStore config, ICredentialVault store, AgentCliRegistry clis, CliPathService paths, CancellationToken ct) =>
        {
            var cfg = config.Current;
            var signedIn = await signIn.IsSignedInAsync(ct);
            return Results.Json(new
            {
                device = new
                {
                    server = cfg.Server,
                    tenant = cfg.Tenant,
                    project = cfg.Project,
                    deviceId = cfg.DeviceId,
                    name = cfg.DeviceName ?? Environment.MachineName,
                    status = device.Status,
                    fingerprint = cfg.Fingerprint,
                    // CB-292: the page shows lastError; after single logout it carries the "Signed out" notice.
                    lastError = device.LastError ?? signIn.SignedOutReason,
                    push = push.State,
                    pushConnectedAt = push.ConnectedAt,
                    pushReconnects = push.Reconnects,
                    signedIn,
                    // CB-292: "Signed out" once the board refused the sign-in (single logout); the notice says how to sign in again.
                    signInState = signedIn ? "Signed in" : signIn.SignedOutReason is not null ? SignInService.SignedOutText : "Not signed in",
                    signInNotice = signIn.SignedOutReason,
                    approvalUrl = device.ApprovalUrl(),
                    // CB-3615: the project on the board, where bypass mode is chosen.
                    projectUrl = cfg.ServerUri is { } web && cfg.Project is { } key ? $"{web.GetLeftPart(UriPartial.Authority)}/projects/{Uri.EscapeDataString(key)}" : null,
                    // CB-4349: Claude Code refuses bypass mode for root, so the page doesn't offer it.
                    runsAsRoot = Agents.Claude.ClaudeStartArgs.RunsAsRoot,
                    credentialStore = store.StoreName,
                    contextLimitTokens = host.Limits.ContextTokensOn(cfg), // CB-3244: what counts here, the project's or a lower one of this computer
                    maxRunMinutes = host.Limits.RunMinutesOn(cfg),
                },
                // CB-584: the machine's build and the agent CLIs (CB-501), for the Devices and builds page.
                version = AgentReportBuilder.ClientVersion,
                port = config.LocalPort,
                // CB-3462: the port of client.json when it is another one: the client takes it at its next start.
                savedPort = cfg.Port,
                clis = await CliStatusesAsync(clis, paths, ct),
                agents = host.Agents.Select(host.View).OrderBy(a => a.Handle, StringComparer.Ordinal),
                // CB-2919: the agents that wait for the yes to the command list, can't work, or may change files elsewhere.
                rules = Setup.RulesOverview.Read(cfg, bypass: host.StartsUnasked).Where(r => r.WaitsForYes || !r.CanWork || r.Wider is not null)
                    .Select(r => new { r.Handle, r.CanWork, r.Why, r.WaitsForYes, r.Wider }),
                // CB-728: the last update from the board (updated, or rolled back with its reason).
                lastUpdate = Update.ClientBuilds.Read(Update.ClientBuilds.PathFor(config.FilePath))?.LastUpdate,
            }, Json);
        });

        // CB-2086: the update helper's one-time readiness check for the build it just started (authorized by its nonce,
        // no credential store or CLI secret involved): the version is enough to tell it this build is up and which one.
        api.MapGet("/update-ready", (Update.UpdateReadyGate ready) =>
            ready.Token is null ? Results.NotFound() : Results.Json(new { version = AgentReportBuilder.ClientVersion }, Json));

        // CB-728: the board's newest client build for this machine against the running one (the console's Update button).
        api.MapGet("/update/available", async (Update.ClientUpdater updater, CancellationToken ct) =>
            Results.Json(await updater.AvailableAsync(ct), Json));

        // CB-728: update from the board: download, check, unpack beside this build, then stop and start the new one
        // (rolled back when it does not start). One at a time.
        api.MapPost("/update", async (Update.ClientUpdater updater, CancellationToken ct) =>
        {
            var r = await updater.UpdateAsync(ct);
            return r.Outcome == Update.ClientUpdateResults.Busy
                ? Results.Json(r, Json, statusCode: StatusCodes.Status409Conflict)
                : Results.Json(r, Json);
        }).Audited("update", outcome: answer => answer is IValueHttpResult { Value: Update.ClientUpdateResult r }
            ? new AuditOutcome(r.Outcome is Update.ClientUpdateResults.Updating or Update.ClientUpdateResults.UpToDate or Update.ClientUpdateResults.NoBuild,
                $"{r.Outcome}: {r.Detail}")
            : null);

        // CB-357: how the agent runs here and how to open it (the same block as the board's Connected client page).
        api.MapGet("/agents/{handle}/report", (string handle, AgentHost host, AgentReportBuilder reports) =>
            host.Find(handle) is { } a
                ? Results.Json(new { report = reports.Build(a), runs = host.Runs(handle).Take(5) }, Json)
                : Results.NotFound());

        api.MapGet("/agents/{handle}/queue", (string handle, AgentHost host) => Results.Json(host.Queue(handle), Json));

        // CB-416: the selected agent's recent tool calls (the proxy logs "tools/call <tool>" with the agent) for the drawer.
        api.MapGet("/agents/{handle}/log", (string handle, int? max, ActivityLog log) =>
            Results.Json(log.Snapshot(e => e.Agent == handle && e.Kind == LogKinds.Proxy && e.Message.StartsWith("tools/call ", StringComparison.Ordinal),
                Math.Clamp(max ?? 50, 1, 500)).Reverse(), Json));

        // CB-416: the local action log (client state db): every console action with its result, for the drawer and Audit.
        api.MapGet("/actions", (string? handle, int? max, AgentStateStore store, ConfigStore config) =>
            Results.Json(store.Actions(config.Current.Project, handle, Math.Clamp(max ?? 100, 1, 500)), Json));

        // CB-418: the console's Inboxes page: every homed agent's message receipts from the board (unread, read and settle
        // times, escalations, impediments), so the page never guesses from the local queue.
        api.MapGet("/inboxes", async (AgentHost host, IServerApi server, IDeviceTokenSource deviceTokens, ConfigStore config, CancellationToken ct) =>
            Results.Json(await InboxesSnapshotAsync(host, server, deviceTokens, config, ct), Json));

        // CB-418: the same snapshot pushed to an open page (a new one every 5 s), so the Inboxes page never polls.
        api.MapGet("/inboxes/stream", async (HttpContext ctx, AgentHost host, IServerApi server, IDeviceTokenSource deviceTokens, ConfigStore config, PushListener push, IHostApplicationLifetime lifetime) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
            var ct = both.Token;
            await ctx.Response.WriteAsync(": inboxes\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var snapshot = await InboxesSnapshotAsync(host, server, deviceTokens, config, ct);
                    await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(snapshot, Json)}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    // CB-2179: a message push (including the agent's own self-posted console prompt) refreshes the
                    // snapshot at once instead of waiting for the 5 s cadence; the cadence stays when no push comes.
                    var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnInboxChanged() => changed.TrySetResult(true);
                    push.InboxChanged += OnInboxChanged;
                    try
                    {
                        await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
                        ct.ThrowIfCancellationRequested();
                    }
                    finally
                    {
                        push.InboxChanged -= OnInboxChanged;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // browser closed the stream
            }
        });

        api.MapGet("/runs", (string? handle, AgentHost host) => Results.Json(host.Runs(handle).Take(200), Json));

        api.MapGet("/issues", (ActivityLog log) => Results.Json(log.Snapshot(e => LogKinds.IsIssue(e.Kind), 200).Reverse(), Json));

        // CB-420: the Logs page's filters and export over the whole log buffer (oldest first): agent, kind, level, text.
        api.MapGet("/logs", (string? agent, string? kind, string? level, string? q, string? format, ActivityLog log, TimeProvider clock) =>
        {
            var rows = log.Snapshot(e => LogMatches(e, agent, kind, level, q), 2000);
            return format == "csv"
                ? CsvFile(clock, "coordboard-log", [["at", "level", "kind", "agent", "message"], .. rows.Select(e => new[] { e.At.ToString("O"), e.Level, e.Kind, e.Agent, e.Message })])
                : Results.Json(rows, Json);
        });

        // CB-420: the Audit page: the console's actions (newest first), filtered by action, result and text, and exported.
        api.MapGet("/audit", async (string? target, string? result, string? q, string? format, AgentStateStore store, ConfigStore config, AgentHost host, TimeProvider clock, IServerApi server, IDeviceTokenSource deviceTokens, CancellationToken ct) =>
        {
            // CB-583: the board's record is read while online (it survives a reinstall and has the other devices' rows);
            // the local log fills in what the board has not received yet, and is all the page has when offline.
            var local = store.Actions(config.Current.Project, null, AgentStateStore.KeepActions).Reverse().ToList();
            var board = await BoardAuditAsync(server, deviceTokens, config, target, ct);
            var rows = (board is null ? local : Merge(board, local))
                .Where(a => AuditMatches(a, target, result, q, host)).ToList();
            return format == "csv"
                ? CsvFile(clock, "coordboard-audit", [["at", "who", "action", "target", "result", "detail"],
                    .. rows.Select(a => new[] { a.At.ToString("O"), a.Who, a.Action, a.Handle, a.Ok ? "ok" : "failed", a.Result })])
                : Results.Json(rows, Json);
        });

        // CB-420: the Policies page: this machine's limits, each agent's app, model, roles and local switches, and the
        // agent CLIs' self-check (CB-501). Read-only: limits change in Settings or client.json.
        api.MapGet("/policies", (ConfigStore config, AgentHost host, AgentCliRegistry clis) =>
        {
            var cfg = config.Current;
            return Results.Json(new
            {
                limits = new
                {
                    ContextLimitTokens = host.Limits.ContextTokensOn(cfg),
                    MaxRunMinutes = host.Limits.RunMinutesOn(cfg),
                    cfg.MaxConcurrentTasks,
                    runSlots = cfg.RunSlots.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase).Select(r => new { app = r.Key, slots = r.Value }),
                },
                agents = host.Agents.Select(host.View).OrderBy(a => a.Handle, StringComparer.Ordinal).Select(a =>
                {
                    var local = cfg.Agents.GetValueOrDefault(a.Handle);
                    var app = local?.App ?? a.App;
                    var effectiveApp = DefaultAdapters.NormalizeApp(
                        local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : a.App ?? "");
                    return new
                    {
                        a.Handle,
                        App = app,
                        CanManageKilo = effectiveApp == "kilo-code",
                        a.Model,
                        a.Roles,
                        Supervised = local?.Supervised ?? false,
                        AutoClaim = local?.AutoClaim ?? false,
                        AttachedOnly = local?.IsAttachedOnly ?? false,
                        WorkDir = local?.WorkDir,
                        CliAvailable = app is null ? (bool?)null : clis.Get(app) is null ? null : clis.IsAvailable(app),
                    };
                }),
                clis = clis.AllStatuses,
            }, Json);
        });

        // CB-3067: the commands the owner of this computer allowed for this project's cards and merge step, and the cards
        // that wait for a yes. Read-only: the yes is typed in a terminal (coordboard-client card-commands approve).
        api.MapGet("/card-commands", (ConfigStore config, CardCommandLedger ledger) =>
            Results.Json(CardCommandsLocal.Overview(config.Current, ledger), Json));
        api.MapGet("/card-commands/merge", async (ConfigStore config, CardCommandLedger ledger, IServerApi server, CancellationToken ct) =>
            Results.Json(await CardCommandsLocal.ForMergeAsync(config.Current, ledger, server, ct), Json));
        api.MapGet("/card-commands/cards/{card}", async (string card, ConfigStore config, CardCommandLedger ledger, IServerApi server, CancellationToken ct) =>
            Results.Json(await CardCommandsLocal.ForCardAsync(card, config.Current, ledger, server, ct), Json));

        // CB-417: the console's Live sessions page: every session lease with its heartbeat, process tree and output tail,
        // and the sessions that ended lately with why. The stream sends a new snapshot when the sessions change (checked
        // every 2 s) and at least every 10 s, so the page never polls.
        api.MapGet("/sessions", async (LiveSessions sessions, CancellationToken ct) => Results.Json(await sessions.SnapshotAsync(ct), Json));

        api.MapGet("/sessions/stream", async (HttpContext ctx, LiveSessions sessions, TimeProvider clock, IHostApplicationLifetime lifetime) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
            var ct = both.Token;
            string? last = null;
            var sentAt = DateTimeOffset.MinValue;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var snap = await sessions.SnapshotAsync(ct);
                    var signature = SessionsSignature(snap);
                    var now = clock.GetUtcNow();
                    if (signature != last || now - sentAt >= TimeSpan.FromSeconds(10))
                    {
                        await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(snap, Json)}\n\n", ct);
                        await ctx.Response.Body.FlushAsync(ct);
                        last = signature;
                        sentAt = now;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(2), clock, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // browser closed the stream, or the client stops
            }
        });

        api.MapGet("/log", async (HttpContext ctx, ActivityLog log, IHostApplicationLifetime lifetime) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            // Ends when the browser goes or the client stops (an open stream must not hold up the stop).
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
            var ct = both.Token;
            foreach (var e in log.Snapshot(max: 200))
            {
                await WriteEvent(ctx, e, ct);
            }

            await ctx.Response.Body.FlushAsync(ct);
            try
            {
                await foreach (var e in log.SubscribeAsync(ct))
                {
                    await WriteEvent(ctx, e, ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // browser closed the stream
            }
        });

        // CB-414: the metrics (per-minute points of the last 24 h): a read and a live stream (no polling in the page).
        api.MapGet("/metrics", (DateTimeOffset? from, DateTimeOffset? to, string? series, ClientMetrics metrics, TimeProvider clock) =>
        {
            var now = clock.GetUtcNow();
            var start = from ?? now.AddHours(-1);
            if (start < now - ClientMetrics.Retention) start = now - ClientMetrics.Retention;
            return Results.Json(metrics.Read(start, to ?? now, SeriesOf(series)), Json);
        });

        // CB-680: the supervisor's OTel meters as a snapshot (the meter itself is exported to any collector that listens).
        api.MapGet("/otel-metrics", (SupervisorMetrics supervisorMetrics) => Results.Json(supervisorMetrics.Snapshot(), Json));

        // CB-681: R1-R10 from the client and board data the supervisor holds, with each rule's runbook and evidence.
        // The console's Alerts page and `coordboard-client alerts` read it; the Dashboards page reads /otel-metrics.
        api.MapGet("/alerts", (SupervisorAlertService alerts) => Results.Json(alerts.Take(), Json));

        api.MapGet("/metrics/stream", async (HttpContext ctx, string? series, ClientMetrics metrics, IHostApplicationLifetime lifetime) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
            var ct = both.Token;
            var wanted = SeriesOf(series);
            var channel = System.Threading.Channels.Channel.CreateBounded<MetricPoint>(new System.Threading.Channels.BoundedChannelOptions(1000)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest, // a slow page loses old points, never blocks the pipeline
            });
            using var sub = R3.ObservableSubscribeExtensions.Subscribe(metrics.Points, p =>
            {
                if (wanted is null || wanted.Contains(p.Series)) channel.Writer.TryWrite(p);
            });
            await ctx.Response.WriteAsync(": metrics\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
            try
            {
                await foreach (var p in channel.Reader.ReadAllAsync(ct))
                {
                    await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(p, Json)}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // browser closed the stream
            }
        });

        // CB-428: block until new work for the agent (coordboard-client wait); a newer wait for the agent replaces this one.
        api.MapPost("/clis/{cli}/path", async (string cli, CliPathRequest? req, CliPathService paths, AgentStateStore store, ConfigStore config, TimeProvider clock, ClientActionQueue queue, CancellationToken ct) =>
        {
            var oldPath = paths.Get(cli);
            try
            {
                var status = await paths.SetAsync(cli, req?.Path ?? "", ct);
                Record(store, config, clock, $"cli:{cli}", "set-path", $"{oldPath ?? "(none)"} -> {status.Path}", true, queue);
                return Results.Ok(status);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                Record(store, config, clock, $"cli:{cli}", "set-path", e.Message, false, queue);
                return Results.Problem(e.Message);
            }
        });
        api.MapDelete("/clis/{cli}/path", async (string cli, CliPathService paths, AgentCliRegistry clis, AgentStateStore store, ConfigStore config, TimeProvider clock, ClientActionQueue queue, CancellationToken ct) =>
        {
            var oldPath = paths.Get(cli);
            paths.Clear(cli);
            Record(store, config, clock, $"cli:{cli}", "clear-path", oldPath ?? "(none)", true, queue);
            await clis.Settled.WaitAsync(ct); // CB-3177: the page then reads what is used now, not the path just cleared
            return Results.NoContent();
        });
        // CB-3177: look for every agent CLI again, for one that was installed or changed by hand while the client runs.
        api.MapPost("/clis/recheck", async (AgentCliRegistry clis, CliPathService paths, CancellationToken ct) =>
        {
            await clis.RecheckAsync().WaitAsync(ct);
            return Results.Json(await CliStatusesAsync(clis, paths, ct), Json);
        });
        // CB-656: install a missing CLI. It asks the PO on the board first and installs only after Approve; the call stays
        // open while the request waits (the project's approval wait), then reports what happened.
        api.MapPost("/clis/{cli}/install", async (HttpContext http, string cli, CliInstallService installs, LocalAdmin admin, CancellationToken ct) =>
        {
            try
            {
                var who = admin.IsCli(http.Request) ? ConsoleAudit.CliPerson : ConsoleAudit.Person;
                return Results.Json(await installs.InstallAsync(cli, who, ct), Json);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return Results.Problem(e.Message);
            }
        });

        api.MapPost("/agents/{handle}/wait", async (string handle, int? seconds, bool? fresh, AgentWaiter waiter, CancellationToken ct) =>
            Results.Json(await waiter.WaitAsync(handle, seconds, fresh ?? false, ct), Json));

        // CB-1202: run ACP discovery now for one agent (or every agent homed here) and report it to the board (acp-check).
        api.MapPost("/acp-check", async (string? handle, AgentHost host, Agents.Acp.AcpDiscovery discovery, CancellationToken ct) =>
        {
            var agents = host.Agents.Where(a => handle is null || a.Handle == handle).Select(a => (a.Handle, a.App)).ToList();
            if (handle is not null && agents.Count == 0) return Results.NotFound();
            var done = await discovery.ReportAsync(agents, force: true, ct);
            return Results.Json(done.Select(d => new { handle = d.Handle, result = d.Result.ToString(), supported = d.Result.Supported }), Json);
        });

        // CB-826: read whether the agent has a live waiter, without starting one (a new wait would replace the real one).
        api.MapGet("/agents/{handle}/wait", (string handle, AgentWaiter waiter) => Results.Json(waiter.State(handle), Json));

        // CB-545: register (or end) the agent's live Kilo session: the port goes in client.json, a new server password in the
        // credential store; the password is returned once, to the CLI that starts kilo serve and kilo attach with it. Ending it
        // clears the port only, so an agent the client ran before is run by it again (AttachedOnly is never touched).
        api.MapPost("/agents/{handle}/kilo-session", async (string handle, int port, AgentHost host, ConfigStore config, ICredentialVault store, KiloSessionManager manager, CancellationToken ct) =>
        {
            if (port is < 1024 or > 65535)
            {
                return Results.BadRequest(new { error = "port must be 1024-65535" });
            }

            if (!host.Agents.Any(a => a.Handle == handle) || config.Current.Project is not { } project)
            {
                return Results.NotFound(new { error = $"{handle} is not homed on this device" });
            }

            // CB-1676: two agents sharing a port, or a second Kilo session for one agent, make their pushes and takeovers fight.
            var other = config.Current.Agents.FirstOrDefault(kv =>
                !string.Equals(kv.Key, handle, StringComparison.OrdinalIgnoreCase) && kv.Value.KiloSessionPort == port);
            if (!string.IsNullOrEmpty(other.Key))
            {
                return Results.Conflict(new { error = $"port {port} is already registered for {other.Key} on this computer: choose another --port" });
            }

            if (manager.IsStarting(handle) || manager.IsDirectStartActive(handle, out _) || await manager.HasLiveSessionAsync(handle, ct))
            {
                return Results.Conflict(new { error = $"{handle} already has a Kilo session starting or running on this computer: close it first or use --restart" });
            }

            if (manager.SettleFolder(handle, config.Current.Agents.GetValueOrDefault(handle)?.WorkDir) is { } folder)
            {
                return Results.Conflict(new { error = folder }); // CB-3461
            }

            if (!manager.TryReserveDirectSession(handle, port))
            {
                return Results.Conflict(new { error = $"{handle} already has a Kilo session starting on this computer: close it first" });
            }

            var password = "kilo_" + Base64Url.Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
            await store.SetStringAsync(CredentialKeys.KiloSessionPassword(project, handle), password, ct);
            var cfg = config.Update(c =>
            {
                var local = c.Agents.TryGetValue(handle, out var l) ? l : c.Agents[handle] = new AgentLocalConfig();
                local.KiloSessionPort = port; // attached-only while set (IsAttachedOnly): the person drives the session
            });
            return Results.Json(new { password, port, workDir = cfg.Agents[handle].WorkDir, url = $"http://127.0.0.1:{port}" }, Json);
        });

        api.MapPost("/agents/{handle}/kilo-session/start", async (string handle, bool? restart, bool? fresh, bool? force, HttpContext http, KiloSessionManager manager, CancellationToken ct) =>
        {
            int? callerPid = null;
            if (http.Request.Headers.TryGetValue(KiloSessionCommand.CallerPidHeader, out var values)
                && int.TryParse(values.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pid)
                && pid > 0)
            {
                callerPid = pid;
            }

            // CB-1587: force skips the running-turn and recent-activity checks of a restart.
            return Results.Json(await manager.StartOrRestartAsync(handle, restart ?? false, fresh ?? false, ct, callerPid, force ?? false), Json);
        })
            .Audited("kilo-session-start", c => c.HttpContext.GetRouteValue("handle")?.ToString());

        api.MapDelete("/agents/{handle}/kilo-session", async (string handle, ConfigStore config, ICredentialVault store, KiloSessionManager manager, CancellationToken ct) =>
        {
            manager.ReleaseDirectSession(handle);
            if (config.Current.Project is { } project)
            {
                await store.DeleteAsync(CredentialKeys.KiloSessionPassword(project, handle), ct);
            }

            config.Update(c =>
            {
                if (c.Agents.TryGetValue(handle, out var l))
                {
                    l.KiloSessionPort = null;
                }
            });
            return Results.Json(new { ended = true }, Json);
        });

        api.MapPost("/agents/{handle}/{action}", async (string handle, string action, HttpRequest request, AgentHost host, AgentStateStore store, ConfigStore config, TimeProvider clock, ClientActionQueue queue, CancellationToken ct) =>
        {
            // CB-669: the operator's text travels in a small JSON body (never in the URL, where it would sit in history and
            // request logs and hit URL limits). The other actions take no body.
            string? message = null;
            if (action is "interrupt" or "send-message")
            {
                try
                {
                    using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
                    if (body.RootElement.ValueKind == JsonValueKind.Object
                        && body.RootElement.TryGetProperty("message", out var value)
                        && value.ValueKind == JsonValueKind.String)
                    {
                        message = value.GetString();
                    }
                }
                catch (JsonException)
                {
                    return Results.Problem("interrupt and send-message take a JSON body: { \"message\": \"...\" }", statusCode: 400);
                }

                if (string.IsNullOrWhiteSpace(message))
                {
                    return Results.Problem("the message is empty", statusCode: 400);
                }

                if (message.Length > 4000)
                {
                    return Results.Problem($"the message is {message.Length} characters; shorten it to 4000 or fewer", statusCode: 400);
                }
            }

            var (ok, result) = action switch
            {
                "pause" => (host.Pause(handle), "paused"),
                "resume" => (host.Resume(handle), "resumed"),
                "fresh" => (host.RequestFreshSession(handle), host.FreshSessionResult(handle)),
                "revoke-token" => (host.RevokeToken(handle), "token revoked"),
                "stop" => (host.StopAgent(handle, kill: false), "stopped"),
                "kill" => (host.StopAgent(handle, kill: true), "killed"),
                "interrupt" => (host.Interrupt(handle, message!), "interrupted; the next turn starts with the message"),
                "send-message" => (host.SendMessage(handle, message!), "message kept for the agent's next turn"),
                "wake" => await WakeAsync(handle, host),
                // CB-3615: the answer "with permission checks". Bypass is chosen on the board only, where the person is known.
                "with-checks" => await ChecksAsync(handle, host, ct),
                _ => (false, "unknown action"),
            };
            Record(store, config, clock, handle, action, result, ok, queue);
            // CB-89: return the outcome instead of a bare 204 so the console can show what the wake did (started,
            // paused, at limit, nothing new, slots busy, ...), not just that the button worked.
            return ok ? Results.Json(new { ok, result }, Json) : Results.NotFound();
        });

        // CB-416: opens the agent's work folder (or the app's install folder) in the file manager; both are audited.
        api.MapPost("/agents/{handle}/open-worktree", (string handle, AgentHost host, AgentStateStore store, ConfigStore config, TimeProvider clock, ClientActionQueue queue) =>
        {
            var workDir = config.Current.Agents.TryGetValue(handle, out var local) ? local.WorkDir : null;
            if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            {
                Record(store, config, clock, handle, "open-worktree", "no work folder", false, queue);
                return Results.NotFound();
            }

            try
            {
                OpenFolder(workDir);
                Record(store, config, clock, handle, "open-worktree", workDir, true, queue);
                return Results.NoContent();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Record(store, config, clock, handle, "open-worktree", e.Message, false, queue);
                return Results.Problem(e.Message);
            }
        });

        api.MapPost("/agents/{handle}/open-app", (string handle, AgentHost host, AgentCliRegistry clis, AgentStateStore store, ConfigStore config, TimeProvider clock, ClientActionQueue queue) =>
        {
            var app = host.Find(handle)?.App;
            var path = app is null ? null : clis.Get(app) is { } cli ? CommandResolver.TryFind(cli.Command) : null;
            var dir = string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path);
            if (dir is null || !Directory.Exists(dir))
            {
                Record(store, config, clock, handle, "open-app", "app not found on this machine", false, queue);
                return Results.NotFound();
            }

            try
            {
                OpenFolder(dir);
                Record(store, config, clock, handle, "open-app", dir, true, queue);
                return Results.NoContent();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Record(store, config, clock, handle, "open-app", e.Message, false, queue);
                return Results.Problem(e.Message);
            }
        });

        api.MapPost("/device/rotate", async (DeviceService device, CancellationToken ct) =>
            await Try(async () => Results.Json(new { fingerprint = await device.RotateAsync(ct) }, Json))).Audited("rotate-key");

        api.MapPost("/device/enroll", async (DeviceService device, ClientWorker worker, SignInService signIn, IServerApi api, ConfigStore config, CancellationToken ct) =>
        {
            try
            {
                var r = await device.EnrollAsync(ct);
                worker.Kick();
                return Results.Json(r, Json);
            }
            catch (ServerApiException e)
            {
                var (tenant, accessible, problem) = await EnrolContextAsync(signIn, api, ct);
                return Results.Problem(detail: EnrolRecovery.Summary(config.Current, e.Message, tenant, accessible, problem), statusCode: 502);
            }
            catch (Exception e) when (e is InvalidOperationException or NotSignedInException or HttpRequestException or IOException or UnauthorizedAccessException)
            {
                var (tenant, accessible, problem) = await EnrolContextAsync(signIn, api, ct);
                return Results.Problem(detail: EnrolRecovery.Summary(config.Current, e.Message, tenant, accessible, problem), statusCode: 409);
            }
        }).Audited("enroll");

        api.MapPost("/drain", (SupervisorState supervisor) =>
        {
            supervisor.LocalDraining = true;
            return Results.Json(new { draining = true }, Json);
        }).Audited("drain");

        api.MapDelete("/drain", (SupervisorState supervisor) =>
        {
            supervisor.LocalDraining = false;
            return Results.Json(new { draining = false }, Json);
        }).Audited("undrain");

        api.MapGet("/settings", (ConfigStore config) =>
        {
            var c = config.Current;
            return Results.Json(new SettingsDto(c.Server, c.Tenant, c.Project, c.DeviceName, c.ContextLimitTokens, c.MaxRunMinutes, c.BoardWebUrl, c.KiloAutoStartMinutes, c.Port, c.AutoInstallClaudeAcp, config.LocalPort), Json);
        });

        api.MapPut("/settings", async (SettingsDto dto, ConfigStore config, DeviceService device, AgentHost host, Setup.PortChangeLog ports, CancellationToken ct) =>
        {
            if (dto.Server is { Length: > 0 } s && !Uri.TryCreate(s, UriKind.Absolute, out _))
            {
                return Results.Problem(detail: "Server must be an absolute URL.", statusCode: 400);
            }

            if (dto.BoardWebUrl is { Length: > 0 } web && !Uri.TryCreate(web, UriKind.Absolute, out _))
            {
                return Results.Problem(detail: "The board web address must be an absolute URL.", statusCode: 400);
            }

            // CB-1568: refuse a malformed project key here too, before the page starts the browser sign-in.
            if (!string.IsNullOrWhiteSpace(dto.Project) && Setup.ProjectKey.Problem(dto.Project) is { } keyProblem)
            {
                return Results.Problem(detail: keyProblem, statusCode: 400);
            }

            // The local port is 1024-65535; a change applies when the client restarts (the page says so).
            if (dto.Port is { } requestedPort && (requestedPort < Setup.PortOption.Min || requestedPort > Setup.PortOption.Max))
            {
                return Results.Problem(detail: "Port must be 1024-65535.", statusCode: 400);
            }

            var before = config.Current;
            var project = string.IsNullOrWhiteSpace(dto.Project) ? dto.Project : Setup.ProjectKey.Normalize(dto.Project);
            var target = (Server: dto.Server?.TrimEnd('/'), Project: project);
            var retarget = !string.Equals(before.Server, target.Item1, StringComparison.OrdinalIgnoreCase)
                           || !string.Equals(before.Project, target.Project, StringComparison.Ordinal);
            if (retarget && before.EnrolmentKey is not null)
            {
                // CB-342: another project's server and project name its enrolment: remove it and add the other one.
                return Results.Problem(detail: "This project's server and project can't change: remove it and add the other project.", statusCode: 400);
            }
            if (retarget && before.DeviceId is not null)
            {
                // A device enrolment is for one server + project: switching means re-enrolment (SOP 25).
                host.StopAll("server or project changed");
                host.SyncAgents([]);
                await device.ForgetAsync(ct);
            }

            if (dto.Port is { } changedPort && changedPort != before.Port)
            {
                ports.By(Setup.PortChangeLog.SettingsPage); // CB-3462: the log says what moved the port
            }

            config.Update(c =>
            {
                c.Server = target.Item1;
                c.Tenant = dto.Tenant;
                c.Project = project;
                c.DeviceName = dto.DeviceName;
                c.BoardWebUrl = dto.BoardWebUrl?.TrimEnd('/');
                if (dto.ContextLimitTokens is > 0)
                {
                    c.ContextLimitTokens = dto.ContextLimitTokens.Value;
                }

                if (dto.MaxRunMinutes is > 0)
                {
                    c.MaxRunMinutes = dto.MaxRunMinutes.Value;
                }

                if (dto.KiloAutoStartMinutes is >= 0)
                {
                    c.KiloAutoStartMinutes = dto.KiloAutoStartMinutes.Value;
                }

                if (dto.AutoInstallClaudeAcp is { } autoInstall)
                {
                    c.AutoInstallClaudeAcp = autoInstall;
                }

                if (dto.Port is { } newPort)
                {
                    c.Port = newPort;
                }
            });
            return Results.NoContent();
        }).Audited("settings");

        // CB-3350: the old per-agent HTTP address: a switch of its own, so that the log keeps the old and the new value.
        api.MapGet("/settings/http-address", async (Proxy.AgentHttpAddress address, AgentHost host, CancellationToken ct) =>
        {
            var agents = host.Agents.Select(a => a.Handle).ToList();
            var state = await address.StateAsync(agents, ct);
            return Results.Json(new HttpAddressDto(state.On, state.Set, address.Allowed,
                [.. agents.Select(h => (Handle: h, Use: address.Use(h))).Where(x => x.Use is not null)
                    .Select(x => new HttpAddressAgentDto(x.Handle, x.Use!.FirstSeen, x.Use.LastSeen, x.Use.Calls))]), Json);
        });
        api.MapPut("/settings/http-address", async (JsonElement body, Proxy.AgentHttpAddress address, AgentHost host, ConfigStore config, CancellationToken ct) =>
        {
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("on", out var on) || on.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return Results.Problem(detail: "The HTTP address is switched with \"on\": true or false; the setting stays as it was.", statusCode: 400);
            }

            var before = await address.StateAsync(host.Agents.Select(a => a.Handle), ct);
            var now = on.GetBoolean();
            config.Update(c => c.HttpAgentAddress = now);
            return Results.Json(new HttpAddressChanged(before.On, now), Json);
        }).Audited("http-address", outcome: answer => answer is IValueHttpResult { Value: HttpAddressChanged c }
            ? new AuditOutcome(true, $"HTTP address of agents: {(c.From ? "on" : "off")} -> {(c.To ? "on" : "off")}")
            : null);

        // CB-3462: the settings page's "Restart now" after a port change: the same restart as the board's Restart client.
        // A --port of the first start is left out, or it would put the old number back into client.json.
        api.MapPost("/restart", (IServiceProvider services) =>
        {
            if (services.GetService<Update.ClientRestarter>() is not { } restarter)
            {
                return Results.Problem(detail: "This client can't restart itself: stop it and start it again.", statusCode: 409);
            }

            if (restarter.Problem is { } problem)
            {
                return Results.Problem(detail: $"The client was not restarted: {problem}.", statusCode: 409);
            }

            try
            {
                restarter.Restart(withoutPortOption: true);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                return Results.Problem(detail: $"The client could not start its restart: {e.Message}. Stop it and start it again.", statusCode: 409);
            }

            return Results.Json(new { restarting = true }, Json);
        }).Audited("restart-client");

        // The page's own Sign in: the person reads this in a browser, so it is the browser way, or the short code when they
        // pick it (?code=true). In the address, not in a body: the cloud script posts without one and without a content type,
        // and a route that reads a body would not match that. It gets the page's address, also when no browser can open here.
        api.MapPost("/signin", async (bool? code, Setup.DeviceConnect connect, ConfigStore config, CancellationToken ct) =>
            await Try(async () =>
            {
                var c = config.Current;
                var way = code == true ? Setup.ConnectWays.Code : Setup.ConnectWays.Browser;
                var p = await connect.AskAsync(new Setup.ConnectRequest(c.Server, c.Project, null, way), ct);
                return p.State == Setup.DeviceConnect.Failed
                    ? Results.Problem(detail: p.Lines[^1].Text, statusCode: 409)
                    : Results.Json(p, Json);
            })).Audited("sign-in");

        // CB-3224: connect from another terminal window (coordboard-client connect while this client runs).
        api.MapPost("/connect", async (Setup.ConnectRequest request, Setup.DeviceConnect connect, CancellationToken ct) =>
            Results.Json(await connect.AskAsync(request, ct), Json)).Audited("sign-in");
        api.MapGet("/connect/{id:guid}", (Guid id, int? from, Setup.DeviceConnect connect) =>
            connect.Read(id, from ?? 0) is { } progress ? Results.Json(progress, Json) : Results.NotFound());

        api.MapPost("/signout", async (SignInService signIn, CancellationToken ct) =>
        {
            await signIn.SignOutAsync(ct);
            return Results.NoContent();
        }).Audited("sign-out");

        // CB-368: the doctor (read-only checks of this device's agents, launchers, bridges and connection).
        // CB-371: plus the findings whose fix waits for a person's yes (the console prompt).
        api.MapGet("/doctor", async (Coordboard.Client.Doctor.DoctorService doctor, Coordboard.Client.Doctor.DoctorReporter reporter, CancellationToken ct) =>
        {
            var report = await doctor.RunAsync(ct);
            return Results.Json(new { report.At, report.Processes, report.Findings, report.Healthy, confirm = reporter.PendingConfirms }, Json);
        });

        // CB-369: doctor --fix: auto fixes on the client's own state only, each verified; the rest is reported.
        // CB-371: each fix's outcome goes to the board (agent.health fixed / fix-failed).
        // CB-697: ?confirm=true (doctor --fix --yes) also runs the confirm fixes the client has (e.g. stray Antigravity entries).
        api.MapPost("/doctor/fix", async (bool? confirm, Coordboard.Client.Doctor.DoctorFixer fixer, Coordboard.Client.Doctor.DoctorReporter reporter, CancellationToken ct) =>
        {
            var fixes = await fixer.FixAsync(confirm == true, ct);
            await reporter.ReportFixesAsync(fixes, ct);
            return Results.Json(fixes, Json);
        }).Audited("doctor-fix");

        // CB-370: doctor restart: stop the agent's app and start it again on the same conversation, then verify it attached.
        // Without confirm (and without the agent's allowRestart policy) it only answers what it would do.
        api.MapPost("/agents/{handle}/restart", async (string handle, RestartRequest? req, Coordboard.Client.Doctor.AppRestarter restarter, CancellationToken ct) =>
            Results.Json(await restarter.RestartAsync(handle, req?.Confirm == true, req?.Pid, ct), Json))
            .Audited("restart", c => c.HttpContext.GetRouteValue("handle")?.ToString(), ConsoleAudit.RestartOutcome); // CB-420 (review r1)

        // coordboard-client run <handle> -- <command>
        api.MapPost("/attach", async (AttachRequest req, AgentHost host, Coordboard.Client.Hosting.ClientWorker worker, IServerApi server, IDeviceTokenSource deviceTokens, ConfigStore config, Coordboard.Client.Doctor.DoctorWatchdog watchdog, Coordboard.Client.Doctor.AppRestarter restarter, Coordboard.Client.Doctor.AntigravityHomesSource antigravity, IGitCommands git, Coordboard.Client.Hosting.HandAttachedRestarter? handAttached, CancellationToken ct) =>
        {
            // CB-3609: before anything is recorded: no run, no health finding, nothing for Open window to report.
            if (req.Via == AttachVia.Mcp && Agents.Acp.AcpChecks.Started(req.Pid, req.LauncherPid))
            {
                return Results.Problem(detail: $"{req.Handle}: the coordboard client started this app only to see how it can be reached; it does not join the board",
                    statusCode: 409, title: AttachRefusals.OnlyChecked);
            }

            var result = await AttachAsync(req, host, worker, server, deviceTokens, config, antigravity, git, handAttached, ct);
            if (result is IStatusCodeHttpResult { StatusCode: 409 })
            {
                watchdog.Trigger($"attach refused: {req.Handle}"); // CB-371
                if (host.Find(req.Handle) is not null && result is Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult { ProblemDetails.Detail: { Length: > 0 } why })
                {
                    host.NoteAttachRefused(req.Handle, why); // CB-3389: Open window and Restart say it
                }
            }
            else
            {
                _ = restarter.RememberAsync(req.Handle, CancellationToken.None); // CB-370: the conversation a restart resumes
            }

            return result;
        });

        static async Task<IResult> AttachAsync(AttachRequest req, AgentHost host, Coordboard.Client.Hosting.ClientWorker worker, IServerApi server, IDeviceTokenSource deviceTokens, ConfigStore config, Coordboard.Client.Doctor.AntigravityHomesSource antigravity, IGitCommands git, Coordboard.Client.Hosting.HandAttachedRestarter? handAttached, CancellationToken ct)
        {
            try
            {
                if (host.Find(req.Handle) is null)
                {
                    // An agent added on the board since the last sync (every 30 s): sync now, then retry.
                    worker.Kick();
                    for (var i = 0; i < 20 && host.Find(req.Handle) is null; i++)
                    {
                        await Task.Delay(250, ct);
                    }
                }

                // CB-697: an mcp server another app started (Antigravity's global MCP config listing a Kilo agent) is
                // refused before it attaches, so it never takes the agent's session over. Unknown on either side: attach.
                if (req.Via == AttachVia.Mcp && host.Find(req.Handle) is { } agent
                    && Coordboard.Client.Doctor.LauncherApps.Refusal(req.Handle, agent.App, req.LauncherApp, req.LauncherProcess, req.LauncherPid,
                        [.. antigravity.Homes().Select(h => Path.Combine(h, "mcp_config.json")).Where(File.Exists)]) is { } wrongApp)
                {
                    return Results.Problem(detail: wrongApp, statusCode: 409, title: AttachRefusals.WrongApp);
                }

                // CB-1304: a session in the trunk of the repository the agent has its own worktree of would take the agent
                // over from its real session (the trunk's .mcp.json linked it): refused for good, never retried.
                if (req.Via == AttachVia.Mcp && host.Find(req.Handle) is { } held
                    && AttachRefusals.WrongFolderRefusal(git, req.Handle,
                        config.Current.Agents.GetValueOrDefault(req.Handle)?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : held.App,
                        req.LauncherApp, req.WorkDir, config.Current.Agents.GetValueOrDefault(req.Handle)?.WorkDir) is { } wrongFolder)
                {
                    return Results.Problem(detail: wrongFolder, statusCode: 409, title: AttachRefusals.WrongFolder);
                }

                var (token, sessionId, runId) = await host.AttachAsync(req.Handle, req.Pid, req.Takeover, req.Via, req.Command, stopHeadless: req.Force,
                    origin: new AttachOrigin(req.LauncherApp, req.LauncherPid, req.WorkDir));
                if (req.Via == AttachVia.Run && !string.IsNullOrWhiteSpace(req.FileName))
                {
                    handAttached?.Remember(req.Handle, req.FileName, req.Args ?? [], req.WorkDir ?? "");
                }
                else
                {
                    handAttached?.OnAttachedElsewhere(req.Handle, req.Via);
                }
                return Results.Json(new { token, sessionId, runId, mcpUrl = host.McpUrl, notice = AttachNotice(host, config, req.Handle) }, Json);
            }
            catch (KeyNotFoundException e)
            {
                var detail = e.Message;
                if (config.Current.Project is { } project)
                {
                    try
                    {
                        var bearer = await deviceTokens.GetAsync(ct);
                        var info = await server.GetAgentHomeAsync(bearer, project, req.Handle, ct);
                        detail = AttachRefusal.Detail(req.Handle, project, info, config.Current.DeviceId);
                    }
                    catch
                    {
                        // Offline or unconfigured: keep the local message.
                    }
                }

                return Results.Problem(detail: detail, statusCode: 409);
            }
            catch (InvalidOperationException e)
            {
                return Results.Problem(detail: e.Message, statusCode: 409);
            }
        }

        // SOP 30 step 3: the installed agent apps, then app + folder -> registered agent, MCP setting, connection test.
        api.MapGet("/setup", (AgentSetupService setup, ConfigStore config, DeviceService device) => Results.Json(new
        {
            server = config.Current.Server,
            project = config.Current.Project,
            deviceStatus = device.Status,
            defaultFolder = setup.DefaultFolder(),
            folderRoot = ProjectFolder.Root(),
            apps = setup.Apps(),
            agents = config.Current.Agents.Select(kv => new { handle = kv.Key, app = kv.Value.App, workDir = kv.Value.WorkDir }),
        }, Json));

        api.MapPost("/setup/agent", async (AgentSetupRequest req, AgentSetupService setup, ClientWorker worker, CancellationToken ct) =>
            await Try(async () =>
            {
                var result = await setup.SetupAsync(req, ct);
                worker.Kick();
                return Results.Json(result, Json);
            })).Audited("setup-agent", c => c.Arg<AgentSetupRequest>()?.Handle);

        // CB-1450: this computer's own folder window; it closes when the page is left.
        api.MapPost("/setup/pick-folder", async (PickFolderRequest req, IFolderPicker picker, CancellationToken ct) =>
            await Try(async () => Results.Json(await picker.PickAsync(req.Start, ct), Json))).Audited("setup-pick-folder", _ => null);

        api.MapPost("/setup/test", async (TestRequest req, AgentSetupService setup, CancellationToken ct) =>
            await Try(async () => Results.Json(await setup.TestAsync(req.Handle, ct), Json))).Audited("setup-test", c => c.Arg<TestRequest>()?.Handle);

        // CB-4345: offers starter AGENTS.md with work rules for a configured agent's folder when none exists; refuses to overwrite.
        api.MapPost("/setup/instructions", async (TestRequest req, AgentSetupService setup) =>
            await Try(() => Task.FromResult(Results.Json(new { file = setup.WriteStarterInstructions(req.Handle) }, Json))))
            .Audited("setup-instructions", c => c.Arg<TestRequest>()?.Handle);

        api.MapPost("/attach/{runId:guid}/end", async (Guid runId, DetachRequest req, AgentHost host, Coordboard.Client.Doctor.DoctorWatchdog watchdog, Coordboard.Client.Doctor.AppRestarter restarter, Coordboard.Client.Hosting.HandAttachedRestarter? handAttached) =>
        {
            if (req.ExitCode is { } code && code != 0)
            {
                watchdog.Trigger($"mcp exit {code}"); // CB-371: an attached app or its mcp ended with an error
            }

            var handle = host.AttachedRuns().FirstOrDefault(r => r.RunId == runId)?.Handle;
            // CB-1927: forgotten (or its backoff set) before the agent counts as free: a run the person closed is not restarted.
            if (!await host.DetachAsync(runId, req.ExitCode, beforeFree: () =>
                {
                    if (handle is not null) handAttached?.OnRunEnded(handle, req.ExitCode, req.StoppedByUser);
                }))
            {
                return Results.NotFound();
            }

            if (handle is not null)
            {
                _ = restarter.RememberAsync(handle, CancellationToken.None); // CB-370: the conversation it ended on
            }

            return Results.NoContent();
        });
    }

    /// <summary>
    /// CB-656/CB-2205: the registry's CLI statuses (including installable recipes with no run adapter yet, like the Claude
    /// ACP adapter) so every row and its Install/Upgrade button shows. A saved path is validated with --version; a missing
    /// one is "not installed".
    /// </summary>
    private static async Task<IReadOnlyList<CliStatus>> CliStatusesAsync(AgentCliRegistry clis, CliPathService paths, CancellationToken ct)
    {
        // CB-3387: an app installed since the start is checked now and is in a next answer (the page asks every few seconds);
        // no answer waits for it, nor for the first check.
        if (clis.HasChecked) _ = clis.EnsureCheckedAsync(CancellationToken.None);
        var list = clis.AllStatuses.ToList();
        foreach (var recipe in CliInstallCatalog.All)
        {
            if (list.Any(s => string.Equals(DefaultAdapters.NormalizeApp(s.Name), recipe.Cli, StringComparison.OrdinalIgnoreCase))) continue;
            CliStatus? saved = null;
            if (paths.Get(recipe.Cli) is { Length: > 0 } path)
            {
                try
                {
                    saved = await paths.CheckAsync(recipe.Cli, path, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    // the saved binary no longer runs: show it as not installed
                }
            }

            list.Add(saved ?? new CliStatus(recipe.Cli, recipe.Provider, Available: false, Path: null, Version: null,
                Reason: "not installed", Source: null));
        }

        return [.. list.Select(CliInstallCatalog.WithPin).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static void Record(AgentStateStore store, ConfigStore config, TimeProvider clock, string? handle, string action, string result, bool ok,
        ClientActionQueue? queue = null)
    {
        var at = clock.GetUtcNow();
        store.AddAction(config.Current.Project, handle ?? ConsoleAudit.Device, at, action, result, ok, ConsoleAudit.Person); // CB-420: who
        // CB-583: the board keeps the same row too (the Audit page reads it while online); the queue never blocks the
        // console and drops the report when the board is unreachable (the local log still has it).
        if (queue is not null && config.Current is { Project: { } project, DeviceId: { } device })
            queue.Enqueue(project, device, new Coordboard.Client.Server.ClientActionReport(handle, action, result, ok, ConsoleAudit.Person, null, at));
    }

    private static async Task<(bool Ok, string Result)> WakeAsync(string handle, AgentHost host)
    {
        var w = await host.WakeByHandAsync(handle);
        return (w.Outcome != WakeOutcome.Unknown, w.Outcome.ToString());
    }

    /// <summary>CB-3615: the board keeps the answer, so without the board there is none; a start is with checks then anyway.</summary>
    private static async Task<(bool Ok, string Result)> ChecksAsync(string handle, AgentHost host, CancellationToken ct)
    {
        try
        {
            return await host.ChooseChecksAsync(handle, ct) ? (true, "starts with permission checks from now on") : (false, "not a Claude Code agent of this computer");
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException or InvalidOperationException)
        {
            return (true, $"the board could not store the answer: {e.Message}. A start asks the board again and is with checks while the board can't be reached");
        }
    }

    private static void OpenFolder(string path)
    {
        var psi = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }
            : new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false, ArgumentList = { path } };
        using var _ = System.Diagnostics.Process.Start(psi);
    }

    private static void SetAdminCookie(HttpContext ctx, LocalAdmin admin) =>
        ctx.Response.Cookies.Append(LocalAdmin.CookieName, admin.Secret, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = false, // plain http on loopback
            Path = "/",
            IsEssential = true,
        });

    // CB-420: the Logs page's filters (each optional; "all" = no filter; q is a case-insensitive text search).
    private static bool LogMatches(LogEntry e, string? agent, string? kind, string? level, string? q) =>
        (string.IsNullOrEmpty(agent) || agent == "all" || string.Equals(e.Agent, agent, StringComparison.Ordinal))
        && (string.IsNullOrEmpty(kind) || kind == "all" || string.Equals(e.Kind, kind, StringComparison.Ordinal))
        && (string.IsNullOrEmpty(level) || level == "all" || string.Equals(e.Level, level, StringComparison.Ordinal))
        && (string.IsNullOrWhiteSpace(q) || e.Message.Contains(q, StringComparison.OrdinalIgnoreCase)
            || (e.Agent?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) || e.Kind.Contains(q, StringComparison.OrdinalIgnoreCase));

    // CB-583: the board's actions for this device (null when offline: the local log is then the audit). A board row and a
    // local row of the same action (same handle, action, at, result, ok, who) are one row, the board's.
    private static async Task<List<ActionRecord>?> BoardAuditAsync(IServerApi server, IDeviceTokenSource tokens, ConfigStore config,
        string? target, CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.Project is not { } project || cfg.DeviceId is not { } device) return null;
        try
        {
            var token = await tokens.GetAsync(ct);
            var agent = target is null or "" or "all" or "agents" or "device" ? null : target;
            var rows = await server.GetClientActionsAsync(token, project, device, agent, ClientActionLimit, ct);
            return rows.Select((r, i) => new ActionRecord(i, project, r.Handle, r.At, r.Action, r.Result, r.Ok, r.Who)).ToList();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    private const int ClientActionLimit = 5000;

    private static List<ActionRecord> Merge(IEnumerable<ActionRecord> board, IEnumerable<ActionRecord> local) =>
        board.Concat(local)
            .GroupBy(a => (a.Handle, a.Action, a.At, a.Result, a.Ok, a.Who))
            .Select(g => g.First())
            .OrderByDescending(a => a.At)
            .ToList();

    // CB-420: the Audit page's filters: the target (agents = a homed agent, device = the device itself, or one handle),
    // the result (ok, failed) and a case-insensitive search of the action, target, person and result text.
    private static bool AuditMatches(ActionRecord a, string? target, string? result, string? q, AgentHost host) =>
        (target switch
        {
            null or "" or "all" => true,
            "agents" => host.Find(a.Handle) is not null,
            ConsoleAudit.Device => a.Handle == ConsoleAudit.Device,
            _ => string.Equals(a.Handle, target, StringComparison.Ordinal),
        })
        && (result switch { null or "" or "all" => true, "ok" => a.Ok, "failed" => !a.Ok, _ => false })
        && (string.IsNullOrWhiteSpace(q) || new[] { a.Action, a.Handle, a.Who, a.Result }.Any(s => s?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));

    // CB-420: an export download (UTF-8 with a BOM, so a spreadsheet opens it as UTF-8).
    private static IResult CsvFile(TimeProvider clock, string name, IEnumerable<string?[]> rows) =>
        Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(Csv.Write(rows))).ToArray(),
            "text/csv; charset=utf-8", $"{name}-{clock.GetUtcNow():yyyyMMdd-HHmm}.csv");

    /// <summary>
    /// CB-1568: the signed-in tenant and the projects this sign-in can open, for an enrolment failure page. Best
    /// effort: an unsigned-in client or an unreachable board leaves them unknown and the page shows the entered
    /// project and tenant with the general guidance.
    /// </summary>
    private static async Task<(string? Tenant, IReadOnlyList<AccessibleProject>? Accessible, string? Problem)> EnrolContextAsync(
        SignInService signIn, IServerApi api, CancellationToken ct)
    {
        string? tenant = null;
        IReadOnlyList<AccessibleProject>? accessible = null;
        string? problem = null;
        try
        {
            var token = await signIn.GetAccessTokenAsync(ct);
            tenant = EnrolRecovery.TokenTenant(token);
            try
            {
                accessible = await api.GetAccessibleProjectsAsync(token, ct);
            }
            catch (Exception lookup) when (lookup is not OperationCanceledException)
            {
                problem = lookup.Message;
            }
        }
        catch (Exception token) when (token is not OperationCanceledException)
        {
            // Not signed in (the sign-in itself failed): the caller still names the entered project and tenant.
        }

        return (tenant, accessible, problem);
    }

    private static async Task<IResult> Try(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ServerApiException e)
        {
            return Results.Problem(detail: e.Message, statusCode: 502);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSignedInException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            return Results.Problem(detail: e.Message, statusCode: 409);
        }
    }

    private static async Task WriteEvent(HttpContext ctx, LogEntry e, CancellationToken ct) =>
        await ctx.Response.WriteAsync($"event: log\ndata: {JsonSerializer.Serialize(e, Json)}\n\n", ct);
}
