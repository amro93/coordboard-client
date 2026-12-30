using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents;

public static class KiloSessionOutcomes
{
    public const string Started = "started";
    public const string Restarted = "restarted";
    public const string AlreadyRunning = "already_running";
    public const string Refused = "refused";
    public const string Failed = "failed";
}

public sealed record KiloSessionActionResult(
    string Handle,
    string Outcome,
    string Detail,
    int? Port = null,
    string? Conversation = null);

/// <summary>Process-spawning seam for <see cref="KiloSessionManager"/>; swapped for a fake in tests.</summary>
public interface IKiloProcessLauncher
{
    bool IsPortInUse(int port);
    string? FindExe(string command);

    /// <summary>
    /// CB-1582: checks whether a visible terminal can be opened in <paramref name="workDir"/> before stopping an existing
    /// session. Returns null when available (always null on Windows), else the plain reason.
    /// </summary>
    string? CheckVisibleConsole(string workDir) => null;

    int StartServe(string kiloExe, int port, string workDir, string password, string? clientBinDir);
    Task<bool> WaitServeReadyAsync(int port, CancellationToken ct);

    /// <summary>
    /// Opens the window. CB-2966: <paramref name="configPath"/> is this client's settings file when it isn't the default one, and
    /// <paramref name="reportFile"/> the file the window's command tells how it went (<see cref="KiloWindowReport"/>);
    /// <paramref name="project"/> is the agent's project when it isn't the client's first one.
    /// </summary>
    int StartAttachTab(string handle, int port, string workDir, string? conversationId, string? clientExe, string kiloExe, string password,
        string? configPath = null, string? reportFile = null, string? project = null);
}

public sealed class RealKiloProcessLauncher : IKiloProcessLauncher
{
    private readonly ConsoleHost _host;
    private readonly Func<string, string?> _env;
    private readonly Func<string, string?> _find;
    private readonly Func<ProcessStartInfo, int> _start;
    private readonly Func<string, bool> _fileExists;

    public RealKiloProcessLauncher()
        : this(VisibleConsole.Current, Environment.GetEnvironmentVariable, FindCommand, StartProcess, File.Exists)
    {
    }

    /// <summary>Tests choose the OS, environment, PATH lookup, process starter and file check.</summary>
    public RealKiloProcessLauncher(
        ConsoleHost host,
        Func<string, string?> env,
        Func<string, string?> find,
        Func<ProcessStartInfo, int> start,
        Func<string, bool>? fileExists = null)
    {
        _host = host;
        _env = env;
        _find = find;
        _start = start;
        _fileExists = fileExists ?? File.Exists;
    }

    public bool IsPortInUse(int port) => KiloSessionCommand.PortInUse(port);

    public string? FindExe(string command) => CommandResolver.TryFind(command);

    public string? CheckVisibleConsole(string workDir)
    {
        if (_host == ConsoleHost.Windows)
        {
            return null;
        }

        try
        {
            _ = VisibleConsole.For(_host, "kilo", [], workDir, _env, _find);
            return null;
        }
        catch (VisibleConsoleUnavailableException e)
        {
            return e.Message;
        }
    }

    public int StartServe(string kiloExe, int port, string workDir, string password, string? clientBinDir)
    {
        var psi = SafeStart.For(kiloExe, ["serve", "--port", port.ToString(CultureInfo.InvariantCulture)]);
        psi.WorkingDirectory = workDir;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        psi.Environment["KILO_SERVER_PASSWORD"] = password;
        psi.Environment["KILO_SERVER_USERNAME"] = "kilo";
        if (!string.IsNullOrWhiteSpace(clientBinDir))
        {
            var existingPath = psi.Environment.TryGetValue("PATH", out var p) ? p : Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = clientBinDir + Path.PathSeparator + existingPath;
        }

        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {kiloExe} serve");
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return proc.Id;
    }

    public async Task<bool> WaitServeReadyAsync(int port, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var i = 0; i < 60; i++)
        {
            try
            {
                using var res = await http.GetAsync(new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/session/status"), ct).ConfigureAwait(false);
                if (res.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized)
                {
                    return true;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                // not ready yet
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        return false;
    }

    public int StartAttachTab(string handle, int port, string workDir, string? conversationId, string? clientExe, string kiloExe, string password,
        string? configPath = null, string? reportFile = null, string? project = null)
    {
        // Prefer running `coordboard-client kilo-session <handle> --attach <port>` inside a visible terminal
        // so the server password stays in the OS credential store (never on any command line) and uses the running client build (CB-693).
        if (!string.IsNullOrWhiteSpace(clientExe) && _fileExists(clientExe))
        {
            var attachArgs = new List<string> { "kilo-session", handle, "--attach", port.ToString(CultureInfo.InvariantCulture) };
            if (!string.IsNullOrWhiteSpace(conversationId))
            {
                attachArgs.Add("--session");
                attachArgs.Add(conversationId);
            }

            // CB-2966: without its project the command looks for the password of the first project's session and ends; without the
            // settings file it reads the default client.json, which may not exist or be another client's.
            if (!string.IsNullOrWhiteSpace(project)) attachArgs.AddRange(["--project", project]);
            if (!string.IsNullOrWhiteSpace(configPath)) attachArgs.AddRange(["--config", configPath]);
            if (!string.IsNullOrWhiteSpace(reportFile)) attachArgs.AddRange([KiloWindowReport.Option, reportFile]);

            if (_host == ConsoleHost.Windows)
            {
                if (_find("wt") is { } wtExe)
                {
                    var wtPsi = new ProcessStartInfo(wtExe)
                    {
                        WorkingDirectory = workDir,
                        UseShellExecute = false,
                        InheritedHandles = [],
                    };
                    wtPsi.ArgumentList.Add("-w");
                    wtPsi.ArgumentList.Add("coordboard");
                    wtPsi.ArgumentList.Add("new-tab");
                    wtPsi.ArgumentList.Add("--title");
                    wtPsi.ArgumentList.Add(handle);
                    // CB-2008: keep the handle as the tab's name; the app inside (Kilo, Claude Code) must not overwrite it.
                    wtPsi.ArgumentList.Add("--suppressApplicationTitle");
                    wtPsi.ArgumentList.Add("-d");
                    wtPsi.ArgumentList.Add(workDir);
                    wtPsi.ArgumentList.Add(clientExe);
                    foreach (var a in attachArgs) wtPsi.ArgumentList.Add(a);
                    return _start(wtPsi);
                }

                // CB-2008: no wt: the window runs this client's kilo-session, which names its own console after the handle.
                var winPsi = new ProcessStartInfo(clientExe, AppProcesses.JoinArgs(attachArgs))
                {
                    UseShellExecute = true,
                    WorkingDirectory = workDir,
                    WindowStyle = ProcessWindowStyle.Normal,
                };
                return _start(winPsi);
            }

            // CB-1582: on Linux/macOS a plain child has no TTY so Kilo's TUI opens no window; reuse VisibleConsole (CB-1256).
            var launch = VisibleConsole.For(_host, clientExe, attachArgs, workDir, _env, _find, handle);
            var psi = new ProcessStartInfo(launch.FileName) { UseShellExecute = false, WorkingDirectory = launch.WorkDir, InheritedHandles = [] };
            foreach (var a in launch.Args) psi.ArgumentList.Add(a);
            return _start(psi);
        }

        // Fallback: start kilo attach directly in a visible console window.
        var url = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}";
        var kiloArgs = new List<string> { "attach", url, "--dir", workDir };
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            kiloArgs.Add("--session");
            kiloArgs.Add(conversationId);
        }

        ProcessStartInfo kiloPsi;
        if (_host == ConsoleHost.Windows)
        {
            kiloPsi = SafeStart.For(kiloExe, kiloArgs);
            kiloPsi.WorkingDirectory = workDir;
        }
        else
        {
            var launch = VisibleConsole.For(_host, kiloExe, kiloArgs, workDir, _env, _find, handle);
            kiloPsi = new ProcessStartInfo(launch.FileName) { WorkingDirectory = launch.WorkDir, UseShellExecute = false, InheritedHandles = [] };
            foreach (var a in launch.Args) kiloPsi.ArgumentList.Add(a);
        }

        kiloPsi.Environment["KILO_SERVER_PASSWORD"] = password;
        kiloPsi.Environment["KILO_SERVER_USERNAME"] = "kilo";
        return _start(kiloPsi);
    }

    private static string? FindCommand(string name) => VisibleConsole.FindOnPath(name) ?? CommandResolver.TryFind(name);

    private static int StartProcess(ProcessStartInfo psi)
    {
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {psi.FileName}");
        return p.Id;
    }
}

/// <summary>
/// CB-720: starts and restarts interactive Kilo sessions (<c>kilo serve</c> + <c>kilo attach</c> TUI tab) from the
/// running client service, killing the whole process set (serve, attach, mcp) on restart and refusing when a turn is
/// running or the conversation moved in the last 2 minutes.
/// </summary>
public sealed class KiloSessionManager(
    ConfigStore config,
    AgentHost host,
    ICredentialVault credentials,
    IAppProcesses processes,
    KiloSessionPusher pusher,
    TimeProvider clock,
    ActivityLog log,
    IKiloProcessLauncher? launcher = null,
    HttpMessageHandler? handler = null,
    string? clientExeOverride = null,
    KiloPortProbe? portProbe = null)
{
    public static readonly TimeSpan RecentActivityWindow = TimeSpan.FromMinutes(2);

    /// <summary>CB-3461: the folder's kilo.json is linked for this agent, or why a session can't start there (<see cref="FolderOwner.Settle"/>).</summary>
    public string? SettleFolder(string handle, string? workDir) =>
        workDir is { Length: > 0 } && Directory.Exists(workDir)
            ? FolderOwner.Settle(handle, "kilo-code", workDir, config, ResolveClientExe() ?? Environment.ProcessPath ?? "coordboard-client", config.FilePath, host.IsAtHome, log)
            : null;

    public static readonly TimeSpan DirectStartHold = TimeSpan.FromMinutes(2);

    /// <summary>CB-2966: how long a new window has to say that Kilo starts in it, and how long it must stay then to count as open.</summary>
    internal TimeSpan WindowReportWait { get; set; } = TimeSpan.FromSeconds(10);

    internal TimeSpan WindowStays { get; set; } = TimeSpan.FromMilliseconds(1500);

    private readonly IKiloProcessLauncher _launcher = launcher ?? new RealKiloProcessLauncher();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _servePids = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _waitingSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _starting = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _directGate = new();
    private readonly Dictionary<string, (int Port, DateTimeOffset Until)> _directStarts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>CB-1676: true while the service is starting/restarting this agent's Kilo session.</summary>
    public bool IsStarting(string handle) => _starting.ContainsKey(handle);

    /// <summary>CB-1676: reserves a direct CLI start for this agent so a second CLI or service start cannot race it.</summary>
    public bool TryReserveDirectSession(string handle, int port)
    {
        var now = clock.GetUtcNow();
        lock (_directGate)
        {
            if (_directStarts.TryGetValue(handle, out var existing) && existing.Until > now)
            {
                return false;
            }

            _directStarts[handle] = (port, now + DirectStartHold);
            return true;
        }
    }

    /// <summary>CB-1676: the direct CLI session ended (or was replaced), so its start is no longer in flight.</summary>
    public void ReleaseDirectSession(string handle)
    {
        lock (_directGate)
        {
            _directStarts.Remove(handle);
        }
    }

    /// <summary>CB-1676: whether a direct CLI start for this agent is still inside its hold window.</summary>
    public bool IsDirectStartActive(string handle, out int port)
    {
        var now = clock.GetUtcNow();
        lock (_directGate)
        {
            if (_directStarts.TryGetValue(handle, out var existing) && existing.Until > now)
            {
                port = existing.Port;
                return true;
            }

            if (_directStarts.ContainsKey(handle))
            {
                _directStarts.Remove(handle);
            }

            port = 0;
            return false;
        }
    }

    /// <summary>CB-1676: true when the agent's registered Kilo session answers on its port with its stored password.</summary>
    public async Task<bool> HasLiveSessionAsync(string handle, CancellationToken ct = default)
    {
        if (config.Current.Project is not { } project
            || !config.Current.Agents.TryGetValue(handle, out var local)
            || local.KiloSessionPort is not { } port)
        {
            return false;
        }

        var password = await credentials.GetStringAsync(CredentialKeys.KiloSessionPassword(project, handle), ct).ConfigureAwait(false);
        return !string.IsNullOrEmpty(password) && await IsServeReachableAsync(port, password, ct).ConfigureAwait(false);
    }

    public async Task<KiloSessionActionResult> StartOrRestartAsync(
        string handle,
        bool restart = false,
        bool fresh = false,
        CancellationToken ct = default,
        int? callerPid = null,
        bool force = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var gate = _gates.GetOrAdd(handle, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        _starting[handle] = true;
        try
        {
            var result = await CoreAsync(handle, restart, fresh, ct, callerPid, force).ConfigureAwait(false);
            log.Write(result.Outcome is KiloSessionOutcomes.Started or KiloSessionOutcomes.Restarted ? LogKinds.Info : LogKinds.Error,
                handle, $"kilo-session: {result.Outcome}: {result.Detail}");
            return result;
        }
        finally
        {
            _starting.TryRemove(handle, out _);
            gate.Release();
        }
    }

    /// <summary>
    /// CB-725: opens a visible window on the agent's Kilo session. A live session gets one more <c>kilo attach</c> window on
    /// its current conversation (nothing is restarted, a running turn goes on); with no live session it starts one, which
    /// opens its window.
    /// </summary>
    public async Task<KiloSessionActionResult> OpenWindowAsync(string handle, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var gate = _gates.GetOrAdd(handle, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        _starting[handle] = true;
        try
        {
            var local = config.Current.Agents.GetValueOrDefault(handle);
            var project = config.Current.Project;
            if (local?.KiloSessionPort is { } port && local.WorkDir is { Length: > 0 } workDir && !string.IsNullOrWhiteSpace(project)
                && await credentials.GetStringAsync(CredentialKeys.KiloSessionPassword(project, handle), ct).ConfigureAwait(false) is { Length: > 0 } password
                && await IsServeReachableAsync(port, password, ct).ConfigureAwait(false))
            {
                var kiloCommand = DefaultAdapters.Resolve(config.Current, "kilo-code").Command;
                if (string.IsNullOrWhiteSpace(kiloCommand) || _launcher.FindExe(kiloCommand) is not { } kiloExe)
                {
                    return new(handle, KiloSessionOutcomes.Failed, "kilo is not installed (or not on PATH)");
                }

                var conversation = await LatestConversationAsync(port, password, workDir, ct).ConfigureAwait(false);
                try
                {
                    await OpenTabAsync(handle, port, workDir, conversation, ResolveClientExe(), kiloExe, password, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    var why = $"could not open a window on {handle}'s Kilo session: {e.Message}. Run by hand: {ManualAttachCommand(handle, port, conversation)}";
                    log.Write(LogKinds.Error, handle, $"kilo-session: {why}");
                    return new(handle, KiloSessionOutcomes.Failed, why, port, conversation);
                }

                log.Write(LogKinds.Info, handle, "kilo-session: window opened on the live session");
                return new(handle, KiloSessionOutcomes.AlreadyRunning,
                    $"opened a window on {handle}'s running Kilo session" + (conversation is null ? "" : $" (conversation {conversation})"), port, conversation);
            }

            var started = await CoreAsync(handle, restart: false, fresh: false, ct).ConfigureAwait(false);
            log.Write(started.Outcome is KiloSessionOutcomes.Started or KiloSessionOutcomes.Restarted ? LogKinds.Info : LogKinds.Error,
                handle, $"kilo-session: {started.Outcome}: {started.Detail}");
            return started;
        }
        finally
        {
            _starting.TryRemove(handle, out _);
            gate.Release();
        }
    }

    /// <summary>
    /// CB-720: automatically starts a Kilo session when <see cref="ClientConfig.KiloAutoStartMinutes"/> &gt; 0 and a Kilo
    /// agent has had work waiting with no live session for that many minutes.
    /// </summary>
    public async Task AutoStartDueAsync(Func<string, CancellationToken, Task<bool>> hasOpenWork, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hasOpenWork);
        var minutes = config.Current.KiloAutoStartMinutes;
        if (minutes <= 0)
        {
            _waitingSince.Clear();
            return;
        }

        var threshold = TimeSpan.FromMinutes(minutes);
        var now = clock.GetUtcNow();
        foreach (var agent in host.Agents)
        {
            var local = config.Current.Agents.GetValueOrDefault(agent.Handle);
            var app = DefaultAdapters.NormalizeApp(local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : agent.App ?? "");
            if (app != "kilo-code" || string.IsNullOrWhiteSpace(local?.WorkDir))
            {
                continue;
            }

            if (host.KiloSession(agent.Handle) is not null)
            {
                _waitingSince.TryRemove(agent.Handle, out _);
                continue;
            }

            if (!await hasOpenWork(agent.Handle, ct).ConfigureAwait(false))
            {
                _waitingSince.TryRemove(agent.Handle, out _);
                continue;
            }

            var firstSeen = _waitingSince.GetOrAdd(agent.Handle, now);
            if (now - firstSeen >= threshold)
            {
                _waitingSince.TryRemove(agent.Handle, out _);
                await StartOrRestartAsync(agent.Handle, restart: false, fresh: false, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<KiloSessionActionResult> CoreAsync(string handle, bool restart, bool fresh, CancellationToken ct, int? callerPid = null,
        bool force = false)
    {
        if (host.Find(handle) is not { } agent)
        {
            return new(handle, KiloSessionOutcomes.Refused, $"{handle} is not homed on this device");
        }

        var local = config.Current.Agents.GetValueOrDefault(handle);
        if (local?.WorkDir is not { Length: > 0 } workDir)
        {
            return new(handle, KiloSessionOutcomes.Refused, $"{handle} has no work folder in client.json (agents.{handle}.workDir)");
        }

        var app = DefaultAdapters.NormalizeApp(local.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : agent.App ?? "");
        if (app != "kilo-code")
        {
            return new(handle, KiloSessionOutcomes.Refused, $"{handle}'s app is {app}, not kilo");
        }

        var kiloCommand = DefaultAdapters.Resolve(config.Current, "kilo-code").Command;
        // CB-4169: the command's name, also when client.json has a path: a recipe is compared by name.
        var expectedCommand = string.IsNullOrWhiteSpace(kiloCommand) ? "kilo" : Path.GetFileNameWithoutExtension(kiloCommand);
        var usedRecipe = false;
        var recipeNote = "";
        string? recipeText = null;
        // CB-721 slice 2: set when the recipe came from an answer to the pending ask, so a working one is saved back.
        var replyRecipe = false;
        long? replyAsk = null;
        string? replyCommand = null;
        // CB-721 slice 3: set when the pending ask was checked and no reply carried a usable recipe.
        var askedWithoutAnswer = false;
        string? learnedReason = null;
        var kiloExe = string.IsNullOrWhiteSpace(kiloCommand) ? null : _launcher.FindExe(kiloCommand);
        if (kiloExe is null)
        {
            // CB-721: the launcher gives up on the configured Kilo command: the board's run recipe, then a recipe
            // learned from an answer, then a reply to the pending ask, then ask a connected agent how to run it.
            var (recipe, boardReason) = AgentStartFallback.ResolveRecipe(agent, expectedCommand, config.Current.AllowedRunFlags);
            if (recipe is null)
            {
                (recipe, learnedReason) = AgentStartFallback.ResolveRecipe(agent.FallbackRecipeCommand, agent.FallbackRecipeArgs,
                    agent.Handle, expectedCommand, config.Current.AllowedRunFlags);
                if (recipe is not null)
                {
                    recipeNote = " (learned recipe)";
                }
            }
            else
            {
                recipeNote = " (board run recipe)";
            }

            if (recipe is null && agent.FallbackAskMessage is { } askNo)
            {
                var answer = await TryReplyRecipeAsync(agent, askNo, expectedCommand, ct).ConfigureAwait(false);
                if (answer is not null)
                {
                    recipe = answer.Value.Recipe;
                    recipeNote = $" (recipe from {answer.Value.Sender})";
                    replyRecipe = true;
                    replyAsk = askNo;
                    replyCommand = answer.Value.Command;
                }
                else
                {
                    askedWithoutAnswer = true;
                }
            }

            if (recipe is null)
            {
                log.Write(LogKinds.Error, handle, $"kilo-session: fallback: no usable run recipe: {boardReason}");
                var tried = string.IsNullOrWhiteSpace(kiloCommand)
                    ? $"no Kilo command is configured and the board has no usable run recipe for it ({boardReason})"
                    : $"the configured Kilo command '{kiloCommand}' is not on PATH and the board has no usable run recipe for it ({boardReason})";
                if (!AgentStartAsk.ShouldAsk(agent.FallbackAskedAt, clock.GetUtcNow()))
                {
                    return new(handle, KiloSessionOutcomes.Failed,
                        $"kilo is not installed (or not on PATH); already asked a connected agent how to run it at {agent.FallbackAskedAt!.Value:HH:mm} UTC, waiting for an answer");
                }

                // CB-721 slice 3: an hour with no usable answer to the pending ask — the client gives up for now
                // and the doctor raises one incident naming what was tried; the re-ask below keeps trying.
                if (askedWithoutAnswer && agent.FallbackAskMessage is { } unansweredAsk)
                {
                    var learnedPart = string.IsNullOrWhiteSpace(agent.FallbackRecipeCommand) || learnedReason is null
                        ? ""
                        : $"; the learned recipe was unusable ({learnedReason})";
                    RecordFallbackFailure(agent, clock.GetUtcNow(),
                        $"asked #{unansweredAsk.ToString(CultureInfo.InvariantCulture)} at {agent.FallbackAskedAt:u} " +
                        $"and got no usable answer within an hour; {tried}{learnedPart}");
                }

                var asked = await host.AskForRunRecipeAsync(handle, tried,
                    "kilo is not installed (or not on PATH)", expectedCommand, ct).ConfigureAwait(false);
                return new(handle, KiloSessionOutcomes.Failed,
                    asked
                        ? "kilo is not installed (or not on PATH); asked a connected agent how to run it"
                        : "kilo is not installed (or not on PATH); asking a connected agent how to run it failed (see the client log)");
            }

            kiloExe = recipe.ExePath;
            usedRecipe = true;
            // CB-721 rework round 3: a recipe names the command only; the client always runs it as
            // "serve --port <its port>", so the recipe's args are never run and never quoted as if they were.
            recipeText = recipe.Command;
            log.Write(LogKinds.Info, handle, $"kilo-session: fallback: configured Kilo command not found; starting with the run recipe {recipe.Command}{recipeNote}");
        }

        var project = config.Current.Project;
        if (string.IsNullOrWhiteSpace(project))
        {
            return new(handle, KiloSessionOutcomes.Refused, "client has no project configured");
        }

        // CB-720: Start (without --restart) on a live, healthy session returns "already running" instead of tearing it down.
        if (!restart && local.KiloSessionPort is { } livePort)
        {
            var existingPw = await credentials.GetStringAsync(CredentialKeys.KiloSessionPassword(project, handle), ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(existingPw) && await IsServeReachableAsync(livePort, existingPw, ct).ConfigureAwait(false))
            {
                // CB-721 slice 3: the agent runs — any fallback failure is over.
                ClearFallbackFailure(agent);
                await RefreshAfterStartAsync(handle, livePort, ct).ConfigureAwait(false);
                return new(handle, KiloSessionOutcomes.AlreadyRunning,
                    $"{handle}'s Kilo session is already running on port {livePort.ToString(CultureInfo.InvariantCulture)}", livePort);
            }
        }

        // CB-1676: a direct CLI start that registered its port but has not answered yet is still starting; do not race it.
        if (!restart && IsDirectStartActive(handle, out var directPort))
        {
            return new(handle, KiloSessionOutcomes.Refused,
                $"{handle}'s Kilo session is already starting on port {directPort.ToString(CultureInfo.InvariantCulture)}; use --restart to replace it");
        }

        // CB-720 rule 4: never restart a session that is mid-turn or whose conversation moved in the last 2 minutes.
        // CB-1587: except a turn that waits on a permission prompt nobody answers (it never ends by itself), or --force.
        if (force && local.KiloSessionPort is not null)
        {
            log.Write(LogKinds.Info, handle, "kilo-session: --force: restarting without the running-turn and recent-activity checks");
        }
        else if (local.KiloSessionPort is { } existingPort)
        {
            if (pusher.PendingPermission(handle) is { } stuck)
            {
                log.Write(LogKinds.Info, handle, $"kilo-session: the running turn waits on a permission prompt ({stuck.Text}); restarting drops it");
            }
            else if (pusher.IsBusy(handle) == true)
            {
                return new(handle, KiloSessionOutcomes.Refused, $"cannot restart {handle}: a turn is currently running in its Kilo session{ForceHint}");
            }
            else if (pusher.LastPushedAt(handle) is { } pushedAt && clock.GetUtcNow() - pushedAt < RecentActivityWindow)
            {
                return new(handle, KiloSessionOutcomes.Refused, $"cannot restart {handle}: its conversation moved less than 2 minutes ago{ForceHint}");
            }

            var existingPw = await credentials.GetStringAsync(CredentialKeys.KiloSessionPassword(project, handle), ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(existingPw))
            {
                var guard = await CheckExistingSessionAsync(handle, existingPort, existingPw, workDir, ct).ConfigureAwait(false);
                if (guard is not null)
                {
                    return guard;
                }
            }
        }

        // CB-1582: verify a visible terminal can be opened before stopping an existing session so a missing
        // desktop session or terminal emulator never leaves the old session stopped without an actionable message.
        if (_launcher.CheckVisibleConsole(workDir) is { Length: > 0 } consoleErr)
        {
            return new(handle, KiloSessionOutcomes.Refused,
                $"cannot open a Kilo window: {consoleErr}. Nothing was stopped. Run by hand: {ManualStartCommand(handle)}");
        }

        // CB-1583: a kilo.json written only for the model (or never linked) must still start the board server, or the
        // session wakes with zero board tools. Done before stopping an old session, so a failed write leaves it running.
        var clientExe = ResolveClientExe();
        if (Directory.Exists(workDir))
        {
            // CB-3461: a folder linked for another agent is linked again, or refused while that agent works here.
            if (SettleFolder(handle, workDir) is { } others)
            {
                return new(handle, KiloSessionOutcomes.Refused, others);
            }

            try
            {
                var kiloJson = Path.Combine(workDir, "kilo.json");
                if (AgentLink.EnsureKiloBoardServer(kiloJson, clientExe ?? Environment.ProcessPath ?? "coordboard-client", FolderOwner.Address(handle, config.Current), config.FilePath))
                {
                    log.Write(LogKinds.Info, handle, $"kilo-session: added the board server to {kiloJson}");
                }

                if (KiloAutoApprove.Ensure(kiloJson, local.KiloAutoApprove))
                {
                    log.Write(LogKinds.Info, handle, "kilo-session: auto-approve on (edit/bash/webfetch allowed in kilo.json)");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                return new(handle, KiloSessionOutcomes.Failed, $"could not update kilo.json for the session: {e.Message}");
            }
        }

        // CB-720 rule 3: kill the whole set (serve, attach, mcp) before starting again, so we never hit 409 or leave an orphan attach.
        // CB-1676: never kill the CLI process that asked for this start/restart, and never reuse a port registered to another agent.
        await KillProcessSetAsync(handle, local.KiloSessionPort, workDir, callerPid, ct).ConfigureAwait(false);
        ReleaseDirectSession(handle);
        await credentials.DeleteAsync(CredentialKeys.KiloSessionPassword(project, handle), ct).ConfigureAwait(false);

        var port = PickFreePort(local.KiloSessionPort, handle);
        if (port is null)
        {
            return new(handle, KiloSessionOutcomes.Failed, "no free port found in range 47800-47899");
        }

        var password = "kilo_" + Base64Url.Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        await credentials.SetStringAsync(CredentialKeys.KiloSessionPassword(project, handle), password, ct).ConfigureAwait(false);

        var clientBinDir = clientExe is null ? null : Doctor.PortablePath.DirectoryName(clientExe);

        int servePid;
        try
        {
            servePid = _launcher.StartServe(kiloExe, port.Value, workDir, password, clientBinDir);
            _servePids[handle] = servePid;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var failDetail = $"could not start kilo serve: {e.Message}";
            if (usedRecipe)
            {
                failDetail += await OnRecipeServeFailedAsync(agent, handle, expectedCommand, recipeText, e.Message,
                    replyRecipe, replyAsk, replyCommand, ct).ConfigureAwait(false);
            }

            return new(handle, KiloSessionOutcomes.Failed, failDetail);
        }

        if (!await _launcher.WaitServeReadyAsync(port.Value, ct).ConfigureAwait(false))
        {
            processes.KillTree(servePid);
            _servePids.TryRemove(handle, out _);
            var failDetail = $"kilo serve did not answer on port {port.Value.ToString(CultureInfo.InvariantCulture)}";
            if (usedRecipe)
            {
                failDetail += await OnRecipeServeFailedAsync(agent, handle, expectedCommand, recipeText, failDetail,
                    replyRecipe, replyAsk, replyCommand, ct).ConfigureAwait(false);
            }

            return new(handle, KiloSessionOutcomes.Failed, failDetail);
        }

        config.Update(c =>
        {
            var entry = c.Agents.TryGetValue(handle, out var l) ? l : c.Agents[handle] = new AgentLocalConfig();
            entry.KiloSessionPort = port.Value;
        });

        var conversation = fresh
            ? await NewConversationAsync(port.Value, password, workDir, ct).ConfigureAwait(false)
            : (await LatestConversationAsync(port.Value, password, workDir, ct).ConfigureAwait(false)
               ?? await NewConversationAsync(port.Value, password, workDir, ct).ConfigureAwait(false));

        try
        {
            await OpenTabAsync(handle, port.Value, workDir, conversation, clientExe, kiloExe, password, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            processes.KillTree(servePid);
            _servePids.TryRemove(handle, out _);
            config.Update(c => { if (c.Agents.TryGetValue(handle, out var l)) l.KiloSessionPort = null; });
            return new(handle, KiloSessionOutcomes.Failed,
                $"kilo serve started, but could not open TUI tab: {e.Message}. Run by hand: {ManualStartCommand(handle)}", port, conversation);
        }

        await RefreshAfterStartAsync(handle, port.Value, ct).ConfigureAwait(false);
        _ = host.WakeAsync(handle, restart ? "kilo-session restart" : "kilo-session start", ct);

        var outcome = restart || local.KiloSessionPort is not null ? KiloSessionOutcomes.Restarted : KiloSessionOutcomes.Started;
        var detail = $"{outcome} Kilo session on port {port.Value.ToString(CultureInfo.InvariantCulture)}" +
                     (conversation is null ? "" : $" (conversation {conversation})") +
                     recipeNote;

        // CB-721 slice 2: the session runs on a recipe from an answer: keep it for the next failure and say so in the
        // thread. CB-4169: the client can't save it on the board: only the person who answers for this computer may (CB-1463).
        if (replyRecipe && replyAsk is { } saveAsk)
        {
            lock (agent.Gate)
            {
                agent.FallbackAskMessage = null;
                agent.FallbackAskRecipient = null;
                agent.FallbackRecipeCommand = replyCommand;
                agent.FallbackRecipeArgs = null;
            }

            await host.ReplyToAskAsync(saveAsk, handle,
                $"Tried it: {handle} is running with command: {replyCommand} (run as serve on the client's own port). The client keeps it until it restarts. To keep it for good, the person who answers for this computer saves it as the run recipe on the agent's page.",
                ct).ConfigureAwait(false);
        }

        // CB-721 slice 3: the agent runs — any fallback failure is over.
        ClearFallbackFailure(agent);
        return new(handle, outcome, detail, port, conversation);
    }

    /// <summary>
    /// CB-2966: opens the window and waits until its command says that Kilo started and stayed. Throws with the reason when the
    /// command ended at once; before, that window closed and the board was told it had opened.
    /// </summary>
    private async Task OpenTabAsync(string handle, int port, string workDir, string? conversation, string? clientExe, string kiloExe, string password, CancellationToken ct)
    {
        // Only the client's own command reports; Kilo started directly (no client program known) can't.
        using var report = clientExe is not null && File.Exists(clientExe) ? KiloWindowReport.Create() : null;
        _launcher.StartAttachTab(handle, port, workDir, conversation, clientExe, kiloExe, password, config.OwnFilePath, report?.FilePath, FurtherProject);
        if (report is null) return;
        var (ended, silent) = await report.WaitAsync(WindowReportWait, WindowStays, ct).ConfigureAwait(false);
        if (ended is not null) throw new InvalidOperationException($"the window closed at once: {ended}");
        if (silent)
        {
            // A slow computer, or a program that waits for a yes in the new window: not known to have failed.
            log.Write(LogKinds.Error, handle,
                $"kilo-session: the new window has not said within {WindowReportWait.TotalSeconds:0} s that Kilo started in it; if no window is there, run by hand: {ManualAttachCommand(handle, port, conversation)}");
        }
    }

    /// <summary>CB-1589: a successful start/restart clears the stale push failure and probes the new session at once.</summary>
    private async Task RefreshAfterStartAsync(string handle, int? port, CancellationToken ct)
    {
        pusher.ClearError(handle);
        if (portProbe is not null)
        {
            portProbe.Reset(handle);
            if (port is { } listeningPort)
            {
                _ = portProbe.Stopped(handle, listeningPort);
            }
        }

        await pusher.RefreshAsync(host.KiloSessionTargets().Where(t => string.Equals(t.Handle, handle, StringComparison.OrdinalIgnoreCase)), ct).ConfigureAwait(false);
        host.SubscribeKiloSessions();
    }

    /// <summary>CB-721 slice 3: records that the fallback gave up on this agent (for the one doctor incident).</summary>
    private static void RecordFallbackFailure(AgentState agent, DateTimeOffset now, string detail)
    {
        lock (agent.Gate)
        {
            agent.FallbackFailedAt = now;
            agent.FallbackFailureDetail = detail;
        }
    }

    /// <summary>CB-721 slice 3: the agent runs again — the fallback failure is over.</summary>
    private static void ClearFallbackFailure(AgentState agent)
    {
        lock (agent.Gate)
        {
            agent.FallbackFailedAt = null;
            agent.FallbackFailureDetail = null;
        }
    }

    /// <summary>
    /// CB-721 slice 2: reads the pending ask's thread for the newest reply carrying a run recipe, and validates it
    /// the same way as a board recipe. CB-721 rework round 2: a reply counts only from a trusted sender (the asked
    /// role holder, a project manager, or a person) and only when its args carry no shell characters and start
    /// with the serve subcommand. Replies without a recipe are skipped (the helper may still be looking); a reply
    /// that fails any check is logged and skipped, so a later reply can still answer.
    /// </summary>
    private async Task<(ResolvedRunRecipe Recipe, string Sender, string Command)?> TryReplyRecipeAsync(
        AgentState agent, long askNumber, string expectedCommand, CancellationToken ct)
    {
        var thread = await host.ReadAskThreadAsync(askNumber, agent.Handle, ct).ConfigureAwait(false);
        if (thread is null)
        {
            return null;
        }

        // CB-721 rework round 3: who sent a reply (a person, the asked role holder, a PM, or another agent) is read
        // from the board's list of the project's participants, not from the agents homed on this device. Null (the
        // board could not be read) trusts no one this round.
        var participants = await host.ReadBoardParticipantsAsync(agent.Handle, ct).ConfigureAwait(false);

        foreach (var reply in AgentStartAsk.FindReplies(thread, askNumber).Reverse())
        {
            // CB-4169: the client writes there as the agent itself, how a recipe went: no answer to its own question.
            if (string.Equals(reply.Sender, agent.Handle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!AgentStartAsk.IsTrustedReplySender(reply.Sender, agent.FallbackAskRecipient, participants))
            {
                log.Write(LogKinds.Error, agent.Handle,
                    $"kilo-session: fallback: ask #{askNumber.ToString(CultureInfo.InvariantCulture)} reply #{reply.Number.ToString(CultureInfo.InvariantCulture)} from {reply.Sender} is not from the asked recipient or a project admin/person, ignoring it");
                continue;
            }

            var (command, args, _) = AgentStartAsk.ParseReply(reply.Body, expectedCommand);
            if (command is null)
            {
                continue;
            }

            var (argsValid, argsReason) = AgentStartAsk.ValidateReplyArgs(args);
            if (argsValid && AgentStartAsk.CheckReplyCommand(command) is { } pathReason)
            {
                (argsValid, argsReason) = (false, pathReason);
            }

            if (!argsValid)
            {
                log.Write(LogKinds.Error, agent.Handle,
                    $"kilo-session: fallback: ask #{askNumber.ToString(CultureInfo.InvariantCulture)} reply #{reply.Number.ToString(CultureInfo.InvariantCulture)} from {reply.Sender} cannot be used: {argsReason}");
                continue;
            }

            var (recipe, reason) = AgentStartFallback.ResolveRecipe(command, args, agent.Handle, expectedCommand, config.Current.AllowedRunFlags);
            if (recipe is null)
            {
                log.Write(LogKinds.Error, agent.Handle,
                    $"kilo-session: fallback: ask #{askNumber.ToString(CultureInfo.InvariantCulture)} reply #{reply.Number.ToString(CultureInfo.InvariantCulture)} from {reply.Sender} cannot be used: {reason}");
                continue;
            }

            return (recipe, reply.Sender, command);
        }

        return null;
    }

    /// <summary>
    /// CB-721 slice 2: a run recipe that was tried failed to start serve. When the recipe came from an answer, the
    /// failure is reported in the ask thread and that ask is done; otherwise the client asks a connected agent how
    /// to run it (once per hour). Returns the detail suffix for the Failed result.
    /// </summary>
    private async Task<string> OnRecipeServeFailedAsync(AgentState agent, string handle, string expectedCommand,
        string? recipeText, string error, bool wasReplyRecipe, long? replyAsk, string? replyCommand,
        CancellationToken ct)
    {
        if (wasReplyRecipe && replyAsk is { } askNo)
        {
            await host.ReplyToAskAsync(askNo, handle,
                $"Tried the recipe (command: {replyCommand}, run as serve) — it failed to start: {error}. How else should {handle} run?",
                ct).ConfigureAwait(false);
            // CB-721 slice 3: the answer's recipe failed — the client gives up and the doctor raises one incident
            // naming what was tried.
            RecordFallbackFailure(agent, clock.GetUtcNow(),
                $"asked #{askNo.ToString(CultureInfo.InvariantCulture)} and the reply's recipe (command: {replyCommand}) failed to start serve: {error}");
            lock (agent.Gate)
            {
                agent.FallbackAskMessage = null;
                agent.FallbackAskRecipient = null;
            }

            return "; the recipe from the answer failed too — told the helper in the ask thread";
        }

        if (!AgentStartAsk.ShouldAsk(agent.FallbackAskedAt, clock.GetUtcNow()))
        {
            return $"; already asked a connected agent how to run it at {agent.FallbackAskedAt!.Value:HH:mm} UTC, waiting for an answer";
        }

        var asked = await host.AskForRunRecipeAsync(handle,
            $"the run recipe '{recipeText}' failed to start: {error}", error, expectedCommand, ct).ConfigureAwait(false);
        return asked
            ? "; asked a connected agent how to run it"
            : "; asking a connected agent how to run it failed (see the client log)";
    }

    private async Task<KiloSessionActionResult?> CheckExistingSessionAsync(string handle, int port, string password, string workDir, CancellationToken ct)
    {
        try
        {
            using var http = CreateKiloClient(port, password);
            using var statusRes = await http.GetAsync("/session/status", ct).ConfigureAwait(false);
            if (statusRes.IsSuccessStatusCode)
            {
                using var statusDoc = JsonDocument.Parse(await statusRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (IsAnyBusy(statusDoc.RootElement))
                {
                    // CB-1587: a turn stuck on a permission prompt nobody answers may be replaced; any other running turn not.
                    if (await KiloSessionPusher.PendingPermissionAsync(http, null, ct).ConfigureAwait(false) is { } stuck)
                    {
                        log.Write(LogKinds.Info, handle, $"kilo-session: the running turn waits on a permission prompt ({stuck.Text}); restarting drops it");
                        return null;
                    }

                    return new(handle, KiloSessionOutcomes.Refused, $"cannot restart {handle}: a turn is currently running in its Kilo session{ForceHint}");
                }
            }

            using var listRes = await http.GetAsync($"/session?roots=true&limit=1&directory={Uri.EscapeDataString(workDir)}", ct).ConfigureAwait(false);
            if (listRes.IsSuccessStatusCode)
            {
                using var listDoc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (LatestUpdatedAt(listDoc.RootElement) is { } updatedAt && clock.GetUtcNow() - updatedAt < RecentActivityWindow)
                {
                    return new(handle, KiloSessionOutcomes.Refused, $"cannot restart {handle}: its conversation moved less than 2 minutes ago{ForceHint}");
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Existing session is unreachable/dead — safe to clean up and start fresh.
        }

        return null;
    }

    private async Task KillProcessSetAsync(string handle, int? oldPort, string workDir, int? callerPid, CancellationToken ct)
    {
        var selfPid = Environment.ProcessId;
        var snap = await processes.SnapshotAsync(ct).ConfigureAwait(false);
        // CB-1875: keep the process that asked for the start/restart, its descendants, and this service process; when the
        // caller runs inside the Kilo session's own process tree, killing that tree with KillTree(trackedPid) would kill
        // the CLI waiting for the answer too.
        var keep = new HashSet<int> { selfPid };
        if (callerPid is { } caller && caller != selfPid)
        {
            keep.Add(caller);
            foreach (var p in snap.DescendantsOf(caller)) keep.Add(p.Pid);
        }
        var killed = new HashSet<int>();
        void KillRoot(int root)
        {
            var nodes = new List<int> { root };
            nodes.AddRange(snap.DescendantsOf(root).Select(p => p.Pid));
            nodes = nodes.Where(pid => !killed.Contains(pid)).ToList();
            if (nodes.Count == 0) return;
            if (!nodes.Any(keep.Contains))
            {
                TryKill(() => processes.KillTree(root));
                foreach (var pid in nodes) killed.Add(pid);
                return;
            }

            foreach (var pid in nodes.Where(pid => !keep.Contains(pid)))
            {
                TryKill(() => processes.Kill(pid));
                killed.Add(pid);
            }
        }

        if (_servePids.TryRemove(handle, out var trackedPid))
        {
            KillRoot(trackedPid);
        }

        // CB-1676: if the stored port now belongs to another agent, do not treat that agent's server or session as ours.
        if (oldPort is { } port0
            && config.Current.Agents.Any(kv => !string.Equals(kv.Key, handle, StringComparison.OrdinalIgnoreCase) && kv.Value.KiloSessionPort == port0))
        {
            oldPort = null;
        }

        var pidsToKill = new HashSet<int>();
        foreach (var p in snap.Processes)
        {
            var cmd = p.CommandLine;
            if (string.IsNullOrWhiteSpace(cmd)) continue;
            if (keep.Contains(p.Pid)) continue;
            if (IsKiloSessionStartCommand(cmd)) continue; // the CLI asking the service to start/restart is not a session process

            if (oldPort is { } port && HasPortToken(cmd, port)
                && (cmd.Contains("kilo", StringComparison.OrdinalIgnoreCase) || cmd.Contains("--attach", StringComparison.OrdinalIgnoreCase)))
            {
                pidsToKill.Add(p.Pid);
            }

            if (cmd.Contains("kilo", StringComparison.OrdinalIgnoreCase)
                && cmd.Contains("attach", StringComparison.OrdinalIgnoreCase)
                && HasWorkDirToken(cmd, workDir))
            {
                pidsToKill.Add(p.Pid);
            }

            if (HasMcpToken(cmd, handle, config.Current))
            {
                pidsToKill.Add(p.Pid);
            }
        }

        foreach (var pid in pidsToKill)
        {
            KillRoot(pid);
        }
    }

    /// <summary>CB-2197: one process that cannot be confirmed or signalled must not abort the restart of the others.</summary>
    private static void TryKill(Action kill)
    {
        try
        {
            kill();
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // the process is gone or the kill is best effort; the serve start and port check report a real failure
        }
    }

    private static bool IsKiloSessionStartCommand(string cmd)
    {
        if (!cmd.Contains("kilo-session", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var tokens = cmd.Split([' ', '"', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => string.Equals(t, "--start", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, "--restart", StringComparison.OrdinalIgnoreCase));
    }

    // CB-3503: by project too: the agent with the same handle in another project keeps its processes.
    private static bool HasMcpToken(string cmd, string handle, ClientConfig config)
    {
        var tokens = cmd.Split([' ', '"', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length - 1; i++)
        {
            if (string.Equals(tokens[i], "mcp", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(tokens[i + 1]) && AgentAddress.Parse(tokens[i + 1]).Means(handle, config))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> IsServeReachableAsync(int port, string password, CancellationToken ct)
    {
        try
        {
            using var http = CreateKiloClient(port, password);
            using var res = await http.GetAsync("/session/status", ct).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private static bool HasWorkDirToken(string cmd, string workDir)
    {
        var trimmed = workDir.TrimEnd('\\', '/');
        if (trimmed.Length == 0) return false;
        var idx = 0;
        while ((idx = cmd.IndexOf(trimmed, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var beforeOk = idx == 0 || cmd[idx - 1] is ' ' or '\t' or '"' or '=';
            var afterIdx = idx + trimmed.Length;
            if (afterIdx < cmd.Length && cmd[afterIdx] is '\\' or '/') afterIdx++;
            var afterOk = afterIdx == cmd.Length || cmd[afterIdx] is ' ' or '\t' or '"';
            if (beforeOk && afterOk) return true;
            idx += trimmed.Length;
        }
        return false;
    }

    private static bool HasPortToken(string cmd, int port)
    {
        var token = port.ToString(CultureInfo.InvariantCulture);
        var idx = 0;
        while ((idx = cmd.IndexOf(token, idx, StringComparison.Ordinal)) >= 0)
        {
            var beforeOk = idx == 0 || cmd[idx - 1] is ':' or ' ' or '\t' or '"' or '=';
            var afterIdx = idx + token.Length;
            var afterOk = afterIdx == cmd.Length || cmd[afterIdx] is ' ' or '\t' or '"' or '/' or ',';
            if (beforeOk && afterOk) return true;
            idx += token.Length;
        }
        return false;
    }

    private int? PickFreePort(int? preferred, string handle)
    {
        // CB-1676: never share a port with another agent's registered Kilo session, even when that server is down now.
        var reserved = config.Current.Agents
            .Where(kv => !string.Equals(kv.Key, handle, StringComparison.OrdinalIgnoreCase) && kv.Value.KiloSessionPort is not null)
            .Select(kv => kv.Value.KiloSessionPort!.Value)
            .ToHashSet();
        if (preferred is >= 1024 and <= 65535 && !reserved.Contains(preferred.Value) && !_launcher.IsPortInUse(preferred.Value))
        {
            return preferred.Value;
        }

        for (var port = KiloSessionCommand.DefaultPort; port < KiloSessionCommand.DefaultPort + 100; port++)
        {
            if (!reserved.Contains(port) && !_launcher.IsPortInUse(port))
            {
                return port;
            }
        }

        return null;
    }

    private string? ResolveClientExe()
    {
        if (clientExeOverride is not null) return clientExeOverride;
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        var name = Path.GetFileNameWithoutExtension(path);
        return string.Equals(name, "coordboard-client", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private HttpClient CreateKiloClient(int port, string password) =>
        KiloHttp.Client(port, password, TimeSpan.FromSeconds(5), handler);

    private async Task<string?> LatestConversationAsync(int port, string password, string dir, CancellationToken ct)
    {
        try
        {
            using var http = CreateKiloClient(port, password);
            using var res = await http.GetAsync($"/session?roots=true&limit=1&directory={Uri.EscapeDataString(dir)}", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().Select(e => e.TryGetProperty("id", out var id) ? id.GetString() : null).FirstOrDefault(id => id is not null)
                : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private async Task<string?> NewConversationAsync(int port, string password, string dir, CancellationToken ct)
    {
        try
        {
            using var http = CreateKiloClient(port, password);
            using var body = new StringContent("{}", Encoding.UTF8, "application/json");
            using var res = await http.PostAsync($"/session?directory={Uri.EscapeDataString(dir)}", body, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>CB-1587: how a refused restart names the way past its guard.</summary>
    internal const string ForceHint = " (add --force to restart anyway: the running turn is lost)";

    private static bool IsAnyBusy(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object
                && prop.Value.TryGetProperty("type", out var t)
                && string.Equals(t.GetString(), "busy", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTimeOffset? LatestUpdatedAt(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in root.EnumerateArray())
        {
            if (item.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Object
                && time.TryGetProperty("updated", out var updated))
            {
                if (updated.ValueKind == JsonValueKind.Number && updated.TryGetInt64(out var ms))
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(ms);
                }

                if (updated.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(updated.GetString(), out var dt))
                {
                    return dt;
                }
            }
        }

        return null;
    }

    /// <summary>CB-2966: the project this manager works for when it isn't the client's first one, which a command means without naming it.</summary>
    private string? FurtherProject => config.EnrolmentKey is null ? null : config.Current.Project;

    /// <summary>CB-2966: a command for a person names the project and this client's settings file too, when they aren't the default ones.</summary>
    private string ConfigOption() => (FurtherProject is { } project ? $" --project {project}" : "") + (config.OwnFilePath is { } own ? $" --config \"{own}\"" : "");

    private string ManualStartCommand(string handle) => $"coordboard-client kilo-session {handle}{ConfigOption()}";

    private string ManualAttachCommand(string handle, int port, string? conversationId) =>
        $"coordboard-client kilo-session {handle} --attach {port.ToString(CultureInfo.InvariantCulture)}"
        + (string.IsNullOrWhiteSpace(conversationId) ? "" : $" --session {conversationId}") + ConfigOption();
}
