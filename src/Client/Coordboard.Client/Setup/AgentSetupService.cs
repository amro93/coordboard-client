using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Server;

namespace Coordboard.Client.Setup;

/// <summary>
/// The wanted handle exists and its home is another computer, or none: the page's API asks for <c>homeExisting</c>, the
/// terminal for <see cref="SetupArguments.Move"/> (CB-2610).
/// </summary>
public sealed class AgentHomedElsewhereException(string handle, string? home, bool attached, Exception inner) : InvalidOperationException(
    home is null
        ? $"{handle} already exists with no home device: home it on this device? (pass home_existing=true to confirm)"
        : $"{handle} is homed on {home}{(attached ? " and attached now" : "")}: move it here? (pass home_existing=true to confirm)", inner)
{
    public string Handle { get; } = handle;

    public string? Home { get; } = home;

    public bool Attached { get; } = attached;
}

/// <param name="App">The agent app.</param>
/// <param name="Folder">The project folder, as a full path.</param>
/// <param name="Handle">An agent that exists already; null registers a new one.</param>
/// <param name="HomeExisting">Confirms moving the agent here from another computer.</param>
/// <param name="Source">CB-1450: <see cref="ProjectFolder.Choose"/>, <see cref="ProjectFolder.Create"/> or
/// <see cref="ProjectFolder.Clone"/>; null uses the folder when it is there and makes it when it is not.</param>
/// <param name="CloneUrl">The project's web address, for <see cref="ProjectFolder.Clone"/>.</param>
/// <param name="WriteInstructions">CB-4345: when true, writes starter <c>AGENTS.md</c> if the folder has neither <c>AGENTS.md</c> nor <c>CLAUDE.md</c>.</param>
public sealed record AgentSetupRequest(string App, string Folder, string? Handle, bool HomeExisting = false, string? Source = null, string? CloneUrl = null, bool WriteInstructions = false);

public sealed record ConnectionTest(bool Ok, string Detail);

public sealed record AgentSetupResult(string Handle, string App, string Folder, bool Created, bool GitInit, string ConfigFile, ConnectionTest Test, bool Cloned = false,
    string? InstructionsFile = null, bool HasInstructions = false);

/// <summary>
/// Step 3 of the setup wizard on this computer (SOP 30): the person picks an installed agent app and the repository
/// folder; the client creates the folder (with <c>git init</c>) when it is new, registers the agent on the board
/// (readable handle, universal builder role, this device as home), writes the app's MCP setting into the folder
/// (environment variables only, no secrets), remembers folder and app in client.json and tests the connection with an
/// MCP <c>ping</c> through its own proxy.
/// </summary>
public sealed class AgentSetupService(
    IServerApi api,
    ConfigStore config,
    SignInService signIn,
    McpProxy proxy,
    LocalTokenRegistry localTokens,
    ProjectFolder folders,
    IAppLocator locator,
    ActivityLog log)
{
    public const string Role = "universal_agent";

    public IReadOnlyList<DetectedApp> Apps() => AgentApps.Detect(locator, config.Current);

    /// <summary>
    /// CB-1576: why the local page's folder cannot be the agent's (inside another agent's folder, another repository than
    /// the device's other agents', no write access); null when it can. Not-a-repository is left to the page's git init.
    /// </summary>
    public static string? FolderRefusal(IGitCommands git, string folder, string? handle, ClientConfig cfg, Func<string, bool>? canWrite = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        var references = WorkFolderCheck.References(handle, cfg);
        return WorkFolderCheck.Nested(handle ?? "", folder, cfg)
               ?? WorkFolderCheck.OtherRepository(git, folder, references)
               ?? WorkFolderCheck.NotWritable(folder, canWrite);
    }

    /// <summary>Where a new project goes by default: <c>Documents/coordboard/&lt;project&gt;</c> (CB-1450), or outside OneDrive (CB-3433).</summary>
    public string DefaultFolder() => ProjectFolder.Suggested(config.Current);

    /// <summary>
    /// CB-2704: this project's agent that works in the folder with the app already; null when there is none. A folder has one MCP
    /// setting for an app, so of several (made by an older client) the newest is taken.
    /// </summary>
    public static string? AgentIn(ClientConfig cfg, string app, string folder)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (AgentApps.Find(app) is not { } wanted || string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder.Trim())) return null;

        var full = Path.GetFullPath(folder.Trim());
        return cfg.Agents.LastOrDefault(a => a.Value.WorkDir is { Length: > 0 } dir && GitCheckout.SamePath(dir, full)
                                             && a.Value.App is { Length: > 0 } its && AgentApps.Find(its)?.Key == wanted.Key).Key;
    }

    public async Task<AgentSetupResult> SetupAsync(AgentSetupRequest req, CancellationToken ct)
    {
        var cfg = config.Current;
        if (!cfg.IsConfigured || cfg.DeviceId is not { } deviceId)
        {
            throw new InvalidOperationException("Connect this computer first: sign in and enrol the device (coordboard-client connect).");
        }

        var app = AgentApps.Find(req.App) ?? throw new InvalidOperationException($"Unknown agent app '{req.App}': one of {string.Join(", ", AgentApps.Known.Select(a => a.Key))}.");
        // Before any folder, git init or board registration: an app the writer cannot wire must not leave an agent behind.
        if (McpConfigWriter.SetupRefusal(app, req.Handle, req.Folder) is { } unsupported) throw new InvalidOperationException(unsupported);
        if (string.IsNullOrWhiteSpace(req.Folder) || !Path.IsPathFullyQualified(req.Folder.Trim()))
        {
            throw new InvalidOperationException("Choose the project folder as a full path (e.g. C:\\Users\\me\\Documents\\my-project or /home/me/my-project).");
        }

        var folder = Path.GetFullPath(req.Folder.Trim());
        // CB-1576: checked before anything is saved, with the reason shown on the page. CB-1450: made, used or copied as asked.
        // Signed in first: a copy that takes minutes is not thrown away for a sign-in that has ended.
        var userToken = await signIn.GetAccessTokenAsync(ct);
        var ready = await folders.PrepareAsync(req.Source, folder, req.CloneUrl, req.Handle, cfg, ct);
        var registered = await RegisterAsync(userToken, cfg.Project!, app, req.Handle, deviceId, req.HomeExisting, ct);
        // CB-2704: noted before anything else can fail, so that a second setup finds this agent and makes no other.
        config.Update(c =>
        {
            // CB-1450: an agent that gets another folder keeps its other settings.
            var entry = c.Agents.GetValueOrDefault(registered) ?? new AgentLocalConfig();
            entry.SetWorkDir(folder);
            entry.App = app.Key;
            c.Agents[registered] = entry;
        });
        var rules = HeadlessPermissions.RulesIfApproved(cfg);
        var approved = rules is not null;
        var file = McpConfigWriter.Write(app, folder, $"http://127.0.0.1:{config.LocalPort}{cfg.LocalPrefix}/mcp", approved, registered, rules, WorkRules.WrittenBefore(cfg), config.FilePath);
        if (app.Key == "claude-code" && !approved)
        {
            // CB-2304 (review item 1): a new agent gets no command rules until the sponsor says yes on this device.
            log.Write(LogKinds.Info, registered, $"no command rules yet: read them with `coordboard-client headless-rules show`, then run {WorkRules.ApproveCommand}, so headless runs can use commands");
        }

        string? instructionsFile = null;
        var hasInstructions = WorkGuidance.ExistingInstructionsFile(folder) is not null;
        if (req.WriteInstructions && !hasInstructions && WorkGuidance.TryWriteStarter(folder, app.Key, out var writtenInstructions, out _))
        {
            instructionsFile = writtenInstructions;
            hasInstructions = true;
            log.Write(LogKinds.Info, registered, $"wrote starter {WorkGuidance.FileName} in {folder}");
        }

        log.Write(LogKinds.Info, registered, $"registered as {app.Name} agent in {folder}; MCP setting in {file}");
        var test = await TestAsync(registered, ct);
        return new AgentSetupResult(registered, app.Key, folder, ready.Created, ready.GitInit, file, test, ready.Cloned, instructionsFile, hasInstructions);
    }

    /// <summary>
    /// CB-4345: writes starter <c>AGENTS.md</c> into a configured agent's work folder when neither <c>AGENTS.md</c> nor
    /// <c>CLAUDE.md</c> exists. Refuses without changing anything when a file already exists.
    /// </summary>
    public string WriteStarterInstructions(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var entry = config.Current.Agents.GetValueOrDefault(handle)
            ?? throw new InvalidOperationException($"Agent '{handle}' is not configured on this computer.");
        var folder = entry.WorkDir;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            throw new InvalidOperationException($"Agent '{handle}' has no work folder on this computer.");
        }

        if (!WorkGuidance.TryWriteStarter(folder, entry.App, out var path, out var existing))
        {
            throw new InvalidOperationException($"{existing} already exists in {folder} and was left unchanged.");
        }

        log.Write(LogKinds.Info, handle, $"wrote starter {WorkGuidance.FileName} in {folder}");
        return path;
    }

    /// <summary>Registers the agent with a readable handle (&lt;app&gt;-builder-&lt;n&gt;, the first free n).</summary>
    private async Task<string> RegisterAsync(string userToken, string project, AgentApp app, string? wanted, Guid deviceId, bool homeExisting, CancellationToken ct)
    {
        var candidates = string.IsNullOrWhiteSpace(wanted)
            ? Enumerable.Range(1, 9).Select(n => $"{app.HandlePrefix}-builder-{n}").ToList()
            : [wanted.Trim().ToLowerInvariant()];
        ServerApiException? last = null;
        foreach (var handle in candidates)
        {
            try
            {
                var r = await api.RegisterAgentAsync(userToken, project, new RegisterAgentRequest(handle, $"{app.Name} builder", app.Key, null, [Role], deviceId), ct);
                return r.Handle;
            }
            catch (ServerApiException e) when (e.Status is 400 or 409 && e.Message.Contains(" exists", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(wanted))
                {
                    if (!homeExisting)
                    {
                        var info = await api.GetAgentHomeAsync(userToken, project, handle, ct);
                        if (info.HomeDeviceId == deviceId)
                        {
                            return handle; // CB-2610: set up on this computer before: nothing to move
                        }

                        throw new AgentHomedElsewhereException(handle, info.HomeDeviceName, info.Attached, e);
                    }

                    await api.CallToolAsync(userToken, project, "agent_save", new { handle, home_device = deviceId.ToString() }, ct);
                    return handle;
                }

                last = e;
            }
        }

        throw (Exception?)last ?? new InvalidOperationException("No free agent handle.");
    }

    /// <summary>The connection test: an MCP ping sent through the client's own proxy as the agent.</summary>
    public async Task<ConnectionTest> TestAsync(string handle, CancellationToken ct)
    {
        var project = config.Current.Project ?? throw new InvalidOperationException("No project is configured.");
        var token = localTokens.Issue(new AgentBinding(project, handle, Guid.CreateVersion7(), Guid.CreateVersion7()));
        try
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/mcp";
            ctx.Request.ContentType = "application/json";
            ctx.Request.Headers.Accept = "application/json, text/event-stream";
            ctx.Request.Headers.Authorization = $"Bearer {token}";
            ctx.Request.Body = new MemoryStream("""{"jsonrpc":"2.0","id":"connection-test","method":"ping"}"""u8.ToArray());
            ctx.Response.Body = new MemoryStream();
            ctx.RequestAborted = ct;
            await proxy.HandleAsync(ctx);
            ctx.Response.Body.Position = 0;
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync(ct);
            var result = Interpret(ctx.Response.StatusCode, body);
            log.Write(result.Ok ? LogKinds.Info : LogKinds.Error, handle, $"connection test: {result.Detail}");
            return result;
        }
        finally
        {
            localTokens.Revoke(token);
        }
    }

    internal static ConnectionTest Interpret(int status, string body)
    {
        if (status != 200)
        {
            string detail = body;
            try
            {
                using var doc = JsonDocument.Parse(body);
                detail = doc.RootElement.TryGetProperty("detail", out var d) ? d.GetString() ?? body : body;
            }
            catch (JsonException)
            {
                // plain text
            }

            return new ConnectionTest(false, $"HTTP {status}: {detail}".Trim());
        }

        // The answer is JSON or one SSE event carrying the JSON-RPC response.
        var json = body.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].Trim()).LastOrDefault() ?? body;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                return new ConnectionTest(false, e.TryGetProperty("message", out var m) ? m.GetString() ?? "error" : "error");
            }

            return doc.RootElement.TryGetProperty("result", out _)
                ? new ConnectionTest(true, "ping answered by the board through the local proxy")
                : new ConnectionTest(false, "unexpected answer: " + json);
        }
        catch (JsonException)
        {
            return new ConnectionTest(false, "unexpected answer: " + body);
        }
    }
}
