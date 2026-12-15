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
    int StartServe(string kiloExe, int port, string workDir, string password, string? clientBinDir);
    Task<bool> WaitServeReadyAsync(int port, CancellationToken ct);
    int StartAttachTab(string handle, int port, string workDir, string? conversationId, string? clientExe, string kiloExe, string password);
}

public sealed class RealKiloProcessLauncher : IKiloProcessLauncher
{
    public bool IsPortInUse(int port) => KiloSessionCommand.PortInUse(port);

    public string? FindExe(string command) => CommandResolver.TryFind(command);

    public int StartServe(string kiloExe, int port, string workDir, string password, string? clientBinDir)
    {
        var psi = new ProcessStartInfo(kiloExe)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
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

    public int StartAttachTab(string handle, int port, string workDir, string? conversationId, string? clientExe, string kiloExe, string password)
    {
        // Prefer running `coordboard-client kilo-session <handle> --attach <port>` inside a named Windows Terminal tab
        // so the server password stays in the OS credential store (never on any command line) and uses the running client build (CB-693).
        if (!string.IsNullOrWhiteSpace(clientExe) && File.Exists(clientExe))
        {
            var attachArgs = new List<string> { "kilo-session", handle, "--attach", port.ToString(CultureInfo.InvariantCulture) };
            if (!string.IsNullOrWhiteSpace(conversationId))
            {
                attachArgs.Add("--session");
                attachArgs.Add(conversationId);
            }

            if (OperatingSystem.IsWindows() && CommandResolver.TryFind("wt") is { } wtExe)
            {
                var wtPsi = new ProcessStartInfo(wtExe)
                {
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                };
                wtPsi.ArgumentList.Add("-w");
                wtPsi.ArgumentList.Add("coordboard");
                wtPsi.ArgumentList.Add("new-tab");
                wtPsi.ArgumentList.Add("--title");
                wtPsi.ArgumentList.Add(handle);
                wtPsi.ArgumentList.Add("-d");
                wtPsi.ArgumentList.Add(workDir);
                wtPsi.ArgumentList.Add(clientExe);
                foreach (var a in attachArgs) wtPsi.ArgumentList.Add(a);
                using var wtProc = Process.Start(wtPsi) ?? throw new InvalidOperationException("could not start Windows Terminal");
                return wtProc.Id;
            }

            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
                && CommandResolver.TryFind("xfce4-terminal") is { } xfceTerm)
            {
                // CB-1584: launch a separate visible terminal window (--disable-server) detached via systemd-run --user
                // when available so it is neither hidden in an existing window nor reaped if the daemon restarts.
                var innerCmd = $"'{clientExe.Replace("'", "'\\''")}' {AppProcesses.JoinArgs(attachArgs)}";
                if (CommandResolver.TryFind("systemd-run") is { } systemdRun)
                {
                    var sdPsi = new ProcessStartInfo(systemdRun) { WorkingDirectory = workDir, UseShellExecute = false };
                    sdPsi.ArgumentList.Add("--user");
                    sdPsi.ArgumentList.Add("--collect");
                    sdPsi.ArgumentList.Add($"--setenv=DISPLAY={Environment.GetEnvironmentVariable("DISPLAY")}");
                    if (Environment.GetEnvironmentVariable("XAUTHORITY") is { Length: > 0 } xauth)
                    {
                        sdPsi.ArgumentList.Add($"--setenv=XAUTHORITY={xauth}");
                    }

                    sdPsi.ArgumentList.Add(xfceTerm);
                    sdPsi.ArgumentList.Add("--disable-server");
                    sdPsi.ArgumentList.Add("--title");
                    sdPsi.ArgumentList.Add($"{handle} ({port.ToString(CultureInfo.InvariantCulture)})");
                    sdPsi.ArgumentList.Add("--command");
                    sdPsi.ArgumentList.Add($"bash -lc \"{innerCmd}; exec bash\"");
                    using var sdProc = Process.Start(sdPsi) ?? throw new InvalidOperationException("could not start xfce4-terminal via systemd-run");
                    return sdProc.Id;
                }

                var termPsi = new ProcessStartInfo(xfceTerm) { WorkingDirectory = workDir, UseShellExecute = false };
                termPsi.ArgumentList.Add("--disable-server");
                termPsi.ArgumentList.Add("--title");
                termPsi.ArgumentList.Add($"{handle} ({port.ToString(CultureInfo.InvariantCulture)})");
                termPsi.ArgumentList.Add("--command");
                termPsi.ArgumentList.Add($"bash -lc \"{innerCmd}; exec bash\"");
                using var termProc = Process.Start(termPsi) ?? throw new InvalidOperationException("could not start xfce4-terminal");
                return termProc.Id;
            }

            var psi = OperatingSystem.IsWindows()
                ? new ProcessStartInfo(clientExe, AppProcesses.JoinArgs(attachArgs)) { UseShellExecute = true, WorkingDirectory = workDir, WindowStyle = ProcessWindowStyle.Normal }
                : new ProcessStartInfo(clientExe, AppProcesses.JoinArgs(attachArgs)) { UseShellExecute = false, WorkingDirectory = workDir };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {clientExe}");
            return proc.Id;
        }

        // Fallback: start kilo attach directly in a console window.
        var url = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}";
        var kiloPsi = new ProcessStartInfo(kiloExe) { WorkingDirectory = workDir, UseShellExecute = false };
        kiloPsi.ArgumentList.Add("attach");
        kiloPsi.ArgumentList.Add(url);
        kiloPsi.ArgumentList.Add("--dir");
        kiloPsi.ArgumentList.Add(workDir);
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            kiloPsi.ArgumentList.Add("--session");
            kiloPsi.ArgumentList.Add(conversationId);
        }
        kiloPsi.Environment["KILO_SERVER_PASSWORD"] = password;
        kiloPsi.Environment["KILO_SERVER_USERNAME"] = "kilo";
        using var kp = Process.Start(kiloPsi) ?? throw new InvalidOperationException($"could not start {kiloExe} attach");
        return kp.Id;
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
    ICredentialStore credentials,
    IAppProcesses processes,
    KiloSessionPusher pusher,
    TimeProvider clock,
    ActivityLog log,
    IKiloProcessLauncher? launcher = null,
    HttpMessageHandler? handler = null,
    string? clientExeOverride = null)
{
    public static readonly TimeSpan RecentActivityWindow = TimeSpan.FromMinutes(2);

    private readonly IKiloProcessLauncher _launcher = launcher ?? new RealKiloProcessLauncher();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _servePids = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _waitingSince = new(StringComparer.OrdinalIgnoreCase);

    public async Task<KiloSessionActionResult> StartOrRestartAsync(
        string handle,
        bool restart = false,
        bool fresh = false,
        bool force = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var gate = _gates.GetOrAdd(handle, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await CoreAsync(handle, restart, fresh, force, ct).ConfigureAwait(false);
            log.Write(result.Outcome is KiloSessionOutcomes.Started or KiloSessionOutcomes.Restarted ? LogKinds.Info : LogKinds.Error,
                handle, $"kilo-session: {result.Outcome}: {result.Detail}");
            return result;
        }
        finally
        {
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
                await StartOrRestartAsync(agent.Handle, restart: false, fresh: false, force: false, ct: ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<KiloSessionActionResult> CoreAsync(string handle, bool restart, bool fresh, bool force, CancellationToken ct)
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
        if (string.IsNullOrWhiteSpace(kiloCommand) || _launcher.FindExe(kiloCommand) is not { } kiloExe)
        {
            return new(handle, KiloSessionOutcomes.Failed, "kilo is not installed (or not on PATH)");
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
                return new(handle, KiloSessionOutcomes.AlreadyRunning,
                    $"{handle}'s Kilo session is already running on port {livePort.ToString(CultureInfo.InvariantCulture)}", livePort);
            }
        }

        // CB-720 rule 4: never restart a session that is mid-turn or whose conversation moved in the last 2 minutes,
        // unless --force is passed or the session is stuck waiting for an interactive permission prompt (CB-1587).
        var waitingPermission = pusher.PendingPermission(handle) is not null;
        if (!force && !waitingPermission && local.KiloSessionPort is { } existingPort)
        {
            if (pusher.IsBusy(handle) == true)
            {
                return new(handle, KiloSessionOutcomes.Refused, $"cannot restart {handle}: a turn is currently running in its Kilo session");
            }

            if (pusher.LastPushedAt(handle) is { } pushedAt && clock.GetUtcNow() - pushedAt < RecentActivityWindow)
            {
                return new(handle, KiloSessionOutcomes.Refused, $"cannot restart {handle}: its conversation moved less than 2 minutes ago");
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

        // CB-720 rule 3: kill the whole set (serve, attach, mcp) before starting again, so we never hit 409 or leave an orphan attach.
        await KillProcessSetAsync(handle, local.KiloSessionPort, workDir, ct).ConfigureAwait(false);
        await credentials.DeleteAsync(CredentialKeys.KiloSessionPassword(project, handle), ct).ConfigureAwait(false);

        var port = PickFreePort(local.KiloSessionPort);
        if (port is null)
        {
            return new(handle, KiloSessionOutcomes.Failed, "no free port found in range 47800-47899");
        }

        var password = "kilo_" + Base64Url.Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        await credentials.SetStringAsync(CredentialKeys.KiloSessionPassword(project, handle), password, ct).ConfigureAwait(false);

        var clientExe = ResolveClientExe();
        var clientBinDir = clientExe is null ? null : Path.GetDirectoryName(clientExe);

        // CB-1583: ensure kilo.json has mcp.coordboard and coordboard_* allow before starting kilo serve.
        if (Directory.Exists(workDir))
        {
            try
            {
                if (Setup.AgentLink.EnsureKiloMcp(workDir, handle, clientExe ?? "coordboard-client"))
                {
                    log.Write(LogKinds.Info, handle, $"kilo-session: added missing mcp.coordboard to {Path.Combine(workDir, "kilo.json")}");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                log.Write(LogKinds.Error, handle, $"kilo-session: could not ensure mcp.coordboard in kilo.json: {e.Message}");
            }
        }

        int servePid;
        try
        {
            servePid = _launcher.StartServe(kiloExe, port.Value, workDir, password, clientBinDir);
            _servePids[handle] = servePid;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new(handle, KiloSessionOutcomes.Failed, $"could not start kilo serve: {e.Message}");
        }

        if (!await _launcher.WaitServeReadyAsync(port.Value, ct).ConfigureAwait(false))
        {
            processes.KillTree(servePid);
            _servePids.TryRemove(handle, out _);
            return new(handle, KiloSessionOutcomes.Failed, $"kilo serve did not answer on port {port.Value.ToString(CultureInfo.InvariantCulture)}");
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
            _launcher.StartAttachTab(handle, port.Value, workDir, conversation, clientExe, kiloExe, password);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            processes.KillTree(servePid);
            _servePids.TryRemove(handle, out _);
            config.Update(c => { if (c.Agents.TryGetValue(handle, out var l)) l.KiloSessionPort = null; });
            return new(handle, KiloSessionOutcomes.Failed, $"kilo serve started, but could not open TUI tab: {e.Message}", port, conversation);
        }

        host.SubscribeKiloSessions();
        pusher.ClearError(handle); // CB-1589: clear stale push-failed from before/during the restart
        await pusher.RefreshAsync(host.KiloSessionTargets().Where(t => string.Equals(t.Handle, handle, StringComparison.OrdinalIgnoreCase)), ct).ConfigureAwait(false);
        _ = host.WakeAsync(handle, restart ? "kilo-session restart" : "kilo-session start", ct);

        var outcome = restart || local.KiloSessionPort is not null ? KiloSessionOutcomes.Restarted : KiloSessionOutcomes.Started;
        var detail = $"{outcome} Kilo session on port {port.Value.ToString(CultureInfo.InvariantCulture)}" +
                     (conversation is null ? "" : $" (conversation {conversation})");
        return new(handle, outcome, detail, port, conversation);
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
                    return new(handle, KiloSessionOutcomes.Refused, $"cannot restart {handle}: a turn is currently running in its Kilo session");
                }
            }

            using var listRes = await http.GetAsync($"/session?roots=true&limit=1&directory={Uri.EscapeDataString(workDir)}", ct).ConfigureAwait(false);
            if (listRes.IsSuccessStatusCode)
            {
                using var listDoc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (LatestUpdatedAt(listDoc.RootElement) is { } updatedAt && clock.GetUtcNow() - updatedAt < RecentActivityWindow)
                {
                    return new(handle, KiloSessionOutcomes.Refused, $"cannot restart {handle}: its conversation moved less than 2 minutes ago");
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Existing session is unreachable/dead — safe to clean up and start fresh.
        }

        return null;
    }

    private async Task KillProcessSetAsync(string handle, int? oldPort, string workDir, CancellationToken ct)
    {
        if (_servePids.TryRemove(handle, out var trackedPid))
        {
            processes.KillTree(trackedPid);
        }

        var snap = await processes.SnapshotAsync(ct).ConfigureAwait(false);
        var pidsToKill = new HashSet<int>();
        foreach (var p in snap.Processes)
        {
            var cmd = p.CommandLine;
            if (string.IsNullOrWhiteSpace(cmd)) continue;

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

            if (HasMcpToken(cmd, handle))
            {
                pidsToKill.Add(p.Pid);
            }
        }

        foreach (var pid in pidsToKill)
        {
            processes.KillTree(pid);
        }
    }

    private static bool HasMcpToken(string cmd, string handle)
    {
        var tokens = cmd.Split([' ', '"', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length - 1; i++)
        {
            if (string.Equals(tokens[i], "mcp", StringComparison.OrdinalIgnoreCase)
                && string.Equals(tokens[i + 1], handle, StringComparison.OrdinalIgnoreCase))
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

    private int? PickFreePort(int? preferred)
    {
        if (preferred is >= 1024 and <= 65535 && !_launcher.IsPortInUse(preferred.Value))
        {
            return preferred.Value;
        }

        for (var port = KiloSessionCommand.DefaultPort; port < KiloSessionCommand.DefaultPort + 100; port++)
        {
            if (!_launcher.IsPortInUse(port))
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

    private HttpClient CreateKiloClient(int port, string password)
    {
        var http = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        http.BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}");
        http.Timeout = TimeSpan.FromSeconds(5);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"kilo:{password}")));
        return http;
    }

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
}
