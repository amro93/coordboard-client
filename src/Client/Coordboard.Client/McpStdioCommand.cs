using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// <c>coordboard-client mcp &lt;handle&gt;</c> (SOP 05 step 5): a stdio MCP server for agent apps the PO runs interactively
/// (Claude Code, Kilo Code, Antigravity). It attaches the agent through the running client, exactly like <c>run</c> with
/// its own process as the owner, then forwards each JSON-RPC message from stdin to the client's MCP proxy with the local
/// token and writes the answers to stdout. The token never leaves this process: no settings file, no environment
/// variable the app can show. Logs go to stderr only (stdout is the protocol).
/// CB-4427: without a handle it serves the one agent of this computer, also when the sign-in that brings it is still to come.
/// </summary>
public static class McpStdioCommand
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// CB-766: MCP stdio is UTF-8 without BOM by spec; using <c>Console.In</c>/<c>Console.Out</c> on Windows
    /// decodes/encodes in the OEM code page (e.g. CP437), mangling non-ASCII characters.
    /// </summary>
    public static async Task<int> ExecuteStdioAsync(string[] args, ConfigStore config, TextWriter log, CancellationToken ct = default)
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        return await ExecuteAsync(args, config, stdin, stdout, log, ct).ConfigureAwait(false);
    }

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, Stream stdin, Stream stdout, TextWriter log, CancellationToken ct = default)
    {
        using var input = new StreamReader(stdin, Utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        using var output = new StreamWriter(stdout, Utf8NoBom, leaveOpen: true) { AutoFlush = true };
        return await ExecuteAsync(args, config, input, output, log, ct).ConfigureAwait(false);
    }

    /// <param name="args">The handle and options.</param>
    /// <param name="config">client.json.</param>
    /// <param name="input">The app's messages.</param>
    /// <param name="output">What the app reads.</param>
    /// <param name="log">stderr.</param>
    /// <param name="ct">Ends the server.</param>
    /// <param name="cliSecret">For tests: the client's CLI secret for a port, instead of the OS credential store.</param>
    /// <param name="probe">For tests: the process table.</param>
    /// <param name="firstWait">For tests: <see cref="McpEarlyAnswer.DefaultFirstWait"/>.</param>
    /// <param name="clientAnswers">For tests: whether a coordboard client answers on a port.</param>
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextReader input, TextWriter output, TextWriter log, CancellationToken ct = default,
        Func<int, CancellationToken, Task<string?>>? cliSecret = null, Doctor.ISystemProbe? probe = null, TimeSpan? firstWait = null,
        Func<int, CancellationToken, Task<bool>>? clientAnswers = null)
    {
        var handle = args.FirstOrDefault(a => !a.StartsWith('-') && a != Option(args, "--config") && a != Option(args, "--workspace"));
        var workspace = Option(args, "--workspace");
        if (handle is null && args.Contains("--workspace"))
        {
            await log.WriteLineAsync("usage: coordboard-client mcp [<handle>] [--config <client.json>] | mcp <handle> --workspace <folder>").ConfigureAwait(false);
            return 2;
        }

        // CB-4427: without a handle, inside a run the client started (CB-426, below) it is that run's agent.
        handle ??= Environment.GetEnvironmentVariable("COORDBOARD_AGENT") is { Length: > 0 } inRun && RunToken(inRun, Environment.GetEnvironmentVariable) is not null ? inRun : null;

        // CB-426: inside a run the client started itself (headless agent), the app's MCP server is a child of that run and
        // inherits its local token: use it, no attach (the client already holds the run, so an attach would be refused).
        if (handle is not null && RunToken(Config.AgentAddress.Parse(handle).Handle, Environment.GetEnvironmentVariable) is { } run)
        {
            await log.WriteLineAsync($"{handle}: inside a client-started run, board tools through {run.Url}").ConfigureAwait(false);
            using var proxy = new HttpClient { Timeout = Agents.BoardCallLimits.Bridge };
            try
            {
                await PumpAsync(proxy, run.Url, run.Token, input, output, log, ct).ConfigureAwait(false);
                return 0;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                return 1;
            }
        }

        var name = handle ?? "mcp"; // in the log lines; the agent's own once it is known
        var explicitConfig = Option(args, "--config");
        var port = config.LocalPort;

        // Open the per-agent decision log for all mcp runs (gated or not) so attach results and port are always recorded.
        StreamWriter? file = null;
        try
        {
            // CB-4427: Create, because a new user's folder may not exist yet: its path is "" then, and the log went into the app's folder.
            var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "coordboard-cb", "logs");
            Directory.CreateDirectory(logDir);
            var stream = new FileStream(Path.Combine(logDir, handle is null ? "mcp.log" : $"mcp-{handle.Replace('/', '-')}.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            file = new StreamWriter(stream) { AutoFlush = true };
            await file.WriteLineAsync($"{DateTimeOffset.UtcNow:u} pid {Environment.ProcessId} cwd {Environment.CurrentDirectory} port {port}{(port != config.Current.Port ? $" (the running client's; client.json says {config.Current.Port})" : "")} config {config.FilePath ?? "(in-memory)"}{(workspace is not null ? $" workspace {workspace}" : "")}").ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await log.WriteLineAsync($"decision log unavailable: {e.Message}").ConfigureAwait(false);
        }

        await using var fileOwner = file;
        using var both = new TeeWriter(log, file ?? TextWriter.Null);
        log = both;

        // Without a handle a missing client.json is a computer that is not signed in yet: waited for, like an agent (CB-4427).
        if (handle is not null && explicitConfig is not null && !config.FileExists)
        {
            var missing = $"client.json not found at {Path.GetFullPath(explicitConfig)}";
            await log.WriteLineAsync($"{handle}: {missing}").ConfigureAwait(false);
            using var missingProxy = new HttpClient { Timeout = Agents.BoardCallLimits.Bridge };
            await PumpAsync(missingProxy, (_, _) => Task.FromResult<(string, string)?>(null), input, output, log, ct, () => missing, port).ConfigureAwait(false);
            return 2;
        }

        // CB-331: the stdio server stays up whatever happens to the attach. It takes over an earlier session of the
        // agent on this device once, at start; later it re-attaches (never taking over) when the client restarted or
        // was not running yet, and answers each call with the reason while it can't.
        // CB-3462: the port is asked for at every attempt (the running client leaves the one it listens on beside
        // client.json), and a reason names another port a coordboard client answers on.
        await using var attacher = new LocalAttacher(() => config.LocalPort, handle, log, (tried, token) => OtherClientAsync(config, tried, null, token),
            cliSecret ?? ((p, token) => RunningClientKeyring.CliSecretAsync(config, p, token)),
            runningPort: () => config.RunningPort);

        // CB-697: say which app started this server, so the client refuses one a stray app started (Antigravity's global
        // MCP config listing a Kilo agent) instead of letting it take the agent's session over. CB-3462: looked up beside
        // the app's first messages, not before them: the process table can take seconds, and every attach waits for it.
        var launcher = Task.Run(async () =>
        {
            var took = System.Diagnostics.Stopwatch.StartNew();
            attacher.Launcher = await LauncherAsync(probe ?? new Doctor.SystemProbe(listeners: false), Environment.ProcessId, ct).ConfigureAwait(false);
            await log.WriteLineAsync($"{name}: started by {(attacher.Launcher is { } l ? $"{l.Process} pid {l.Pid}{(l.App is null ? "" : $" ({l.App})")}" : "an unknown app")} (the look at the process table took {took.ElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)} ms)").ConfigureAwait(false);
        }, CancellationToken.None);

        async Task<bool> AttachAsync(bool takeover, TimeSpan wait, CancellationToken token)
        {
            await AgentAsync(token).ConfigureAwait(false);
            await launcher.WaitAsync(token).ConfigureAwait(false);
            var ok = await attacher.TryAttachAsync(takeover, wait, token).ConfigureAwait(false);
            await log.WriteLineAsync($"{name}: attach on port {attacher.LastPort?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"} -> {(ok ? "ok" : attacher.LastReason ?? "failed")}").ConfigureAwait(false);
            return ok;
        }

        // CB-4427: without a handle the first attach begins when this computer has one agent; until then each call is answered
        // with what is missing. The attach's own, longer pauses between tries only start after that.
        async Task AgentAsync(CancellationToken token)
        {
            while (!attacher.Named)
            {
                config.Reload();
                var (agent, why, _) = Config.OnlyAgent.In(config.Current, "mcp");
                if (agent is not null)
                {
                    name = agent.ToString();
                    attacher.Name(agent);
                    await log.WriteLineAsync($"{name}: the only agent on this computer").ConfigureAwait(false);
                    return;
                }

                attacher.NoAgent(why);
                await Task.Delay(Config.OnlyAgent.LookEvery, token).ConfigureAwait(false);
            }
        }

        // CB-412: an app with a global MCP config (Antigravity) starts this server in every window: attach only in the
        // window whose workspace is the agent's worktree.
        if (workspace is not null && handle is not null)
        {
            return await GatedAsync(handle, workspace, attacher, AttachAsync, input, output, log, ct).ConfigureAwait(false);
        }

        // CB-3462: the app's first call is answered within two seconds whether the client is reachable or not; the attach
        // (which takes over an earlier session once, and waits for a client that is starting) goes on in the background.
        // While a client answers on the port, the first call waits for the attach instead (it waits for the look at the
        // process table): only the board's own initialize answer carries the board's instructions.
        using var writer = new FilteringWriter(output);
        var early = new McpEarlyAnswer(handle, writer, log,
            (first, token) => AttachAsync(first, first ? TimeSpan.FromSeconds(20) : TimeSpan.Zero, token),
            () => !attacher.Named && attacher.LastReason is { } noAgent ? noAgent : NotAttached(attacher.LastReason, attacher.LastPort ?? port, attacher.RefusedForGood),
            () => attacher.RefusedForGood, firstWait,
            clientAnswers: token => (clientAnswers ?? Setup.PortOption.IsCoordboardClientAsync)(config.LocalPort, token),
            reasonKnown: () => attacher.LastReason is not null);
        var exit = 0;
        try
        {
            using var proxy = new HttpClient { Timeout = Agents.BoardCallLimits.Bridge };
            var pump = PumpAsync(proxy, attacher.ConnectionAsync, early.Forwarded, writer, log, ct, () => attacher.LastReason, port, () => attacher.RefusedForGood, () => attacher.LastPort, attacher.UnreachableAsync);
            await early.RunAsync(input, ct).ConfigureAwait(false);
            await pump.ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            exit = 1;
        }
        finally
        {
            attacher.ExitCode = exit;
        }

        return exit;
    }

    /// <summary>
    /// CB-3462: what a board call is answered with while the agent is not attached. <paramref name="final"/>: the client
    /// refused this server for good, and its reason is the whole answer.
    /// </summary>
    public static string NotAttached(string? reason, int? port, bool final = false)
    {
        var where = port?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?";
        return final && reason is { Length: > 0 }
            ? reason
            : reason is { Length: > 0 }
                ? reason.StartsWith("client.json not found", StringComparison.Ordinal)
                    ? reason
                    : $"This agent is not attached to the coordboard client yet (port {where}: {reason}). Try again shortly."
                : $"This agent is not attached to the coordboard client yet (port {where}: still connecting; is the client running? is the agent homed on this device?). Try again shortly.";
    }

    /// <summary>
    /// CB-3462: nothing answered on <paramref name="tried"/>: the first other port a coordboard client answers on, out of
    /// the one in client.json, the one a client last left beside it and the default; null when none does.
    /// </summary>
    public static async Task<int?> OtherClientAsync(ConfigStore config, int tried, Func<int, CancellationToken, Task<bool>>? answers = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        int?[] candidates =
        [
            config.Current.Port,
            config.FilePath is { } file ? Hosting.ListeningPort.ReadFile(file)?.Port : null,
            new ClientConfig().Port,
        ];
        // All ports are asked at the same moment (each has its own time limit of seconds); the first in the order above wins.
        var ports = candidates.OfType<int>().Distinct().Where(p => p != tried).ToList();
        var asked = ports.Select(p => (answers ?? Setup.PortOption.IsCoordboardClientAsync)(p, ct)).ToList();
        int? found = null;
        for (var i = 0; i < ports.Count; i++)
        {
            bool answered;
            try
            {
                answered = await asked[i].ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                answered = false;
            }

            if (answered && found is null)
            {
                found = ports[i];
            }
        }

        return found;
    }

    private static async Task<int> GatedAsync(string handle, string workspace, LocalAttacher attacher, Func<bool, TimeSpan, CancellationToken, Task<bool>> attach,
        TextReader input, TextWriter output, TextWriter log, CancellationToken ct)
    {
        using var writer = new FilteringWriter(output);
        var gate = new WorkspaceGate(handle, workspace, writer, log, (takeover, token) => attach(takeover, TimeSpan.FromSeconds(20), token));
        var exit = 0;
        try
        {
            using var proxy = new HttpClient { Timeout = Agents.BoardCallLimits.Bridge };
            var pump = PumpAsync(proxy, attacher.ConnectionAsync, gate.Forwarded, writer, log, ct, () => attacher.LastReason, null, () => attacher.RefusedForGood, () => attacher.LastPort, attacher.UnreachableAsync);
            await gate.RunAsync(input, ct).ConfigureAwait(false);
            await pump.ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            exit = 1;
        }
        finally
        {
            attacher.ExitCode = exit;
        }

        return exit;
    }

    /// <summary>
    /// CB-426: the local token and MCP URL of a client-started run of <paramref name="handle"/> (set by the adapter in
    /// COORDBOARD_AGENT_TOKEN / COORDBOARD_MCP_URL / COORDBOARD_AGENT), or null outside such a run or for another agent.
    /// </summary>
    public static (string Url, string Token)? RunToken(string handle, Func<string, string?> env)
    {
        var token = env("COORDBOARD_AGENT_TOKEN");
        var url = env("COORDBOARD_MCP_URL");
        var agent = env("COORDBOARD_AGENT");
        return !string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(url) && string.Equals(agent, handle, StringComparison.OrdinalIgnoreCase)
            ? (url, token)
            : null;
    }

    /// <summary>
    /// CB-697: the app above this <c>mcp</c> server in the live process table (through any shell or board helper), or null
    /// when the table can't be read in time or nothing above it is an app. Public for tests.
    /// </summary>
    public static async Task<McpLauncher?> LauncherAsync(Doctor.ISystemProbe probe, int pid, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var snapshot = await probe.SnapshotAsync(timeout.Token).ConfigureAwait(false);
            return Doctor.LauncherApps.Above(snapshot, pid) is { } above ? new McpLauncher(above.App, above.Process.Name, above.Process.Pid) : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The local token and MCP URL of the current attach, or null with the reason (CB-331).</summary>
    public delegate Task<(string Url, string Token)?> Connection(bool renew, CancellationToken ct);

    /// <summary>Forwards with a fixed token (no re-attach). Public for tests.</summary>
    public static Task PumpAsync(HttpClient http, string mcpUrl, string token, TextReader input, TextWriter output, TextWriter log, CancellationToken ct = default) =>
        PumpAsync(http, (renew, _) => Task.FromResult<(string, string)?>(renew ? null : (mcpUrl, token)), input, output, log, ct);

    /// <summary>
    /// Forwards newline-delimited JSON-RPC messages (MCP stdio transport) to the streamable HTTP endpoint and writes each
    /// answer as one line. Calls go one after another, in the app's order; only a <c>board_wait</c> stays open beside them, so
    /// that a call sent during it is answered at once (CB-4082). Keeps the MCP session id the server hands out. <paramref name="unreachable"/>: told the address a
    /// call could not connect to, before the next try asks for the connection again (CB-3632). Public for tests.
    /// </summary>
    public static async Task PumpAsync(HttpClient http, Connection connection, TextReader input, TextWriter output, TextWriter log, CancellationToken ct = default, Func<string?>? reason = null, int? port = null, Func<bool>? final = null, Func<int?>? portTried = null,
        Func<string, CancellationToken, Task>? unreachable = null)
    {
        string? session = null;
        string? lastEventId = null;
        string? token = null; // the newest one the connection gave
        using var renewing = new SemaphoreSlim(1, 1);
        using var writing = new SemaphoreSlim(1, 1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var open = new Dictionary<string, CancellationTokenSource>(StringComparer.Ordinal); // the board_wait calls without an answer yet, by request id
        var waits = new List<(Task Done, CancellationTokenSource Cancel)>(); // only this loop cancels and disposes them
        try
        {
            while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                foreach (var ended in waits.FindAll(w => w.Done.IsCompleted))
                {
                    waits.Remove(ended);
                    ended.Cancel.Dispose();
                    await ended.Done.ConfigureAwait(false); // the app reads no more: that ends the server, as for any other call
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (OpenWaitId(line) is { } id && Started(id) is { } cancel)
                {
                    waits.Add((WaitBesideAsync(id, line, cancel), cancel));
                    continue;
                }

                if (CancelledId(line) is { } gone)
                {
                    lock (open)
                    {
                        if (open.TryGetValue(gone, out var wait))
                        {
                            wait.Cancel();
                        }
                    }
                }

                await ForwardAsync(line, beside: false, ct).ConfigureAwait(false);
            }

            await Task.WhenAll(waits.Select(w => w.Done)).ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(waits.Select(w => w.Done)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            waits.ForEach(w => w.Cancel.Dispose());
        }

        CancellationTokenSource? Started(string id)
        {
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            lock (open)
            {
                if (open.TryAdd(id, cancel))
                {
                    return cancel;
                }
            }

            cancel.Dispose();
            return null;
        }

        async Task WaitBesideAsync(string id, string line, CancellationTokenSource cancel)
        {
            try
            {
                await ForwardAsync(line, beside: true, cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                // The app cancelled it: a cancelled request gets no answer.
            }
            finally
            {
                lock (open)
                {
                    open.Remove(id);
                }
            }
        }

        // A call's connection. After a 401 it is renewed, but once for all calls that were refused with the same token: a
        // second renewal would drop the attach the first one has just made.
        async Task<(string Url, string Token)?> ConnectAsync(string? refusedToken, CancellationToken callCt)
        {
            if (refusedToken is null)
            {
                return Newest(await connection(false, callCt).ConfigureAwait(false));
            }

            await renewing.WaitAsync(callCt).ConfigureAwait(false);
            try
            {
                return Newest(await connection(refusedToken == token, callCt).ConfigureAwait(false));
            }
            finally
            {
                renewing.Release();
            }
        }

        (string Url, string Token)? Newest((string Url, string Token)? got)
        {
            token = got?.Token ?? token;
            return got;
        }

        async Task WriteAsync(params IEnumerable<string> lines)
        {
            await writing.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                foreach (var one in lines)
                {
                    await output.WriteLineAsync(one).ConfigureAwait(false);
                }

                await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                writing.Release();
            }
        }

        async Task ForwardAsync(string line, bool beside, CancellationToken ct)
        {
            var (sessionThen, lastEventIdThen) = (session, lastEventId);

            // CB-3995: sent again only when it never left; else the board may have done it, and the agent looks first.
            var toolCall = Proxy.McpProxy.ToolNames(Encoding.UTF8.GetBytes(line)).Count > 0;
            HttpResponseMessage? response = null;
            string? failure = null;
            string? refused = null;
            var reattached = false;
            string? refusedToken = null;
            for (var attempt = 0; attempt < 4 && response is null; attempt++)
            {
                // attempt > 0 after 401: re-attach; after transient network/502/503: retry with backoff and Last-Event-ID.
                var conn = await ConnectAsync(refusedToken, ct).ConfigureAwait(false);
                refusedToken = null;
                if (conn is not { } c)
                {
                    var r = reason?.Invoke();
                    // CB-697: a final refusal (another app started this server) is the whole answer: no "try again".
                    // CB-3462: the port named is the one the last attempt really tried.
                    failure = final?.Invoke() == true && r is { Length: > 0 } ? r : !reattached
                        ? (r is { Length: > 0 }
                            ? NotAttached(r, portTried?.Invoke() ?? port)
                            : "This agent is not attached to the coordboard client yet (is it running? is the agent homed on this device?). Try again shortly.")
                        : $"The board refused the call (401): {Trim(refused ?? "")}. The coordboard client restarted or another session of this agent took it over; this app stays up and re-attaches on the next call. Retry this call when the client is back.";
                    break;
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, c.Url) { Content = new StringContent(line, Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.Token);
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.Accept.ParseAdd("text/event-stream");
                if (session is not null)
                {
                    request.Headers.Add("Mcp-Session-Id", session);
                }

                if (lastEventId is not null)
                {
                    request.Headers.Add("Last-Event-ID", lastEventId);
                }

                HttpResponseMessage sent;
                try
                {
                    sent = await http.SendAsync(request, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException e)
                {
                    await log.WriteLineAsync($"board unreachable: {e.Message}").ConfigureAwait(false);
                    if (toolCall && !Proxy.McpProxy.NeverSent(e))
                    {
                        failure = Proxy.McpProxy.AwayText;
                        break;
                    }

                    failure = $"The coordboard client is not reachable right now (port {new Uri(c.Url).Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}: nothing answers). Try again shortly.";
                    if (attempt < 3)
                    {
                        if (unreachable is not null)
                        {
                            await unreachable(c.Url, ct).ConfigureAwait(false);
                        }

                        await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), ct).ConfigureAwait(false);
                        continue;
                    }

                    break;
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    // CB-826: the call's own deadline (the proxy HttpClient's timeout) passed with no answer. Answer this
                    // call with an error the caller sees, and keep serving: never end the stdio server or leave the call
                    // unanswered. Not retried: the board may still be running it.
                    var limit = http.Timeout == Timeout.InfiniteTimeSpan ? "its deadline" : $"{http.Timeout.TotalSeconds:0.#} s";
                    await log.WriteLineAsync($"board call got no answer within {limit}").ConfigureAwait(false);
                    failure = $"The board call got no answer within {limit}; it may still be running on the board. Check its effect before retrying.";
                    break;
                }

                if (sent.StatusCode == System.Net.HttpStatusCode.Unauthorized && !reattached)
                {
                    await log.WriteLineAsync("local token refused: re-attaching").ConfigureAwait(false);
                    refused = await sent.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    sent.Dispose();
                    reattached = true;
                    refusedToken = c.Token;
                    continue;
                }

                if (toolCall && sent.StatusCode is System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.GatewayTimeout)
                {
                    await log.WriteLineAsync($"board away: {(int)sent.StatusCode}").ConfigureAwait(false);
                    sent.Dispose();
                    failure = Proxy.McpProxy.AwayText;
                    break;
                }

                if (sent.StatusCode is System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable && attempt < 3)
                {
                    await log.WriteLineAsync($"board transient {(int)sent.StatusCode}: retrying").ConfigureAwait(false);
                    sent.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), ct).ConfigureAwait(false);
                    continue;
                }

                response = sent;
            }

            if (response is null)
            {
                await WriteAsync(ErrorAnswers(line, failure ?? "The board call failed.")).ConfigureAwait(false);
                return;
            }

            using (response)
            {
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
                {
                    // A wait can end long after it was sent: what a later call has brought meanwhile stays.
                    var given = ids.FirstOrDefault() ?? session;
                    if (!beside || session == sessionThen)
                    {
                        session = given;
                    }
                }

                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    await log.WriteLineAsync($"board answered {(int)response.StatusCode}").ConfigureAwait(false);
                    await WriteAsync(ErrorAnswers(line, $"The board refused the call ({(int)response.StatusCode}): {Trim(body)}")).ConfigureAwait(false);
                    return;
                }

                if (!beside || lastEventId == lastEventIdThen)
                {
                    lastEventId = ExtractLastEventId(body) ?? lastEventId;
                }

                var toolsChanged = false;
                var answers = new List<string>();
                foreach (var message in Messages(body, response.Content.Headers.ContentType?.MediaType))
                {
                    // CB-408: the daemon sends list_changed itself, so the initialize answer says so; a result the board
                    // marks as changing the caller's tools is followed by notifications/tools/list_changed.
                    answers.Add(Proxy.ToolListRelay.AdvertiseListChanged(message));
                    toolsChanged |= Proxy.ToolListRelay.Changed(message);
                }

                if (toolsChanged)
                {
                    answers.Add(Proxy.ToolListRelay.Notification);
                }

                await WriteAsync(answers).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The request id (as JSON) of a line that is one <c>board_wait</c> call; null for anything else.</summary>
    private static string? OpenWaitId(string line)
    {
        if (!line.Contains("board_wait", StringComparison.Ordinal) || Proxy.McpProxy.ToolNames(Encoding.UTF8.GetBytes(line)) is not [var tool] || !Hosting.MetricSeries.IsLongPoll(tool))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("id", out var id) ? id.GetRawText() : null;
    }

    /// <summary>The request id (as JSON) the app no longer wants an answer for (<c>notifications/cancelled</c>), or null.</summary>
    private static string? CancelledId(string line)
    {
        if (!line.Contains("notifications/cancelled", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String && method.GetString() == "notifications/cancelled"
                   && doc.RootElement.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("requestId", out var id)
                ? id.GetRawText()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The JSON-RPC messages in an answer: a JSON body, or the <c>data:</c> lines of an event stream. Empty for 202.</summary>
    public static IEnumerable<string> Messages(string body, string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            yield break;
        }

        if (mediaType == "text/event-stream" || body.TrimStart().StartsWith("event:", StringComparison.Ordinal) || body.TrimStart().StartsWith("data:", StringComparison.Ordinal))
        {
            var data = new StringBuilder();
            foreach (var raw in body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                if (raw.StartsWith("data:", StringComparison.Ordinal))
                {
                    data.Append(raw[5..].TrimStart());
                }
                else if (raw.Length == 0 && data.Length > 0)
                {
                    yield return data.ToString();
                    data.Clear();
                }
            }

            if (data.Length > 0)
            {
                yield return data.ToString();
            }

            yield break;
        }

        // One line per message on stdio: compact the JSON.
        using var doc = JsonDocument.Parse(body);
        yield return JsonSerializer.Serialize(doc.RootElement);
    }

    /// <summary>A JSON-RPC error answer for a request (notifications get none).</summary>
    private static string[] ErrorAnswers(string requestLine, string message)
    {
        JsonElement id;
        try
        {
            using var doc = JsonDocument.Parse(requestLine);
            if (!doc.RootElement.TryGetProperty("id", out var found))
            {
                return [];
            }

            id = found.Clone();
        }
        catch (JsonException)
        {
            return [];
        }

        var error = new { jsonrpc = "2.0", id, error = new { code = -32000, message } };
        return [JsonSerializer.Serialize(error)];
    }

    private static string? ExtractLastEventId(string body)
    {
        string? last = null;
        foreach (var raw in body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.StartsWith("id:", StringComparison.Ordinal))
            {
                last = raw[3..].Trim();
            }
        }

        return string.IsNullOrEmpty(last) ? null : last;
    }

    private static string Trim(string body) => body.Length <= 300 ? body : body[..300];

    private static string? Option(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }
}

/// <summary>Writes each line to two writers (stderr and the per-agent log).</summary>
/// <remarks>
/// CB-3462: several tasks write to it (the launcher lookup, the background connect, the read loop), and a StreamWriter
/// throws when two writes meet. One line at a time.
/// </remarks>
internal sealed class TeeWriter(TextWriter a, TextWriter b) : TextWriter
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public override System.Text.Encoding Encoding => a.Encoding;

    public override void WriteLine(string? value)
    {
        _gate.Wait();
        try
        {
            a.WriteLine(value);
            b.WriteLine($"{DateTimeOffset.UtcNow:u} {value}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public override async Task WriteLineAsync(string? value)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await a.WriteLineAsync(value).ConfigureAwait(false);
            await b.WriteLineAsync($"{DateTimeOffset.UtcNow:u} {value}").ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gate.Dispose();
        }

        base.Dispose(disposing);
    }
}
