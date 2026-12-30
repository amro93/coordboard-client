using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Setup;

namespace Coordboard.Client;

/// <summary>
/// CB-545: <c>coordboard-client kilo-session &lt;agent&gt; [--port N] [--project KEY] [--kilo PATH]</c> starts an interactive
/// Kilo session the board can wake: <c>kilo serve</c> in the agent's folder plus <c>kilo attach</c> in this terminal, so the
/// person still watches and types in it. The running client registers the session (port in client.json, a new server
/// password in the credential store, handed to the two processes only through their environment). When the board pushes
/// for the agent, the client posts a prompt into the session once it is idle. Closing the TUI stops the server and ends
/// the registration.
/// </summary>
public static class KiloSessionCommand
{
    public const int DefaultPort = 47800;

    /// <summary>CB-1676: the CLI process asking the service to start/restart; it must never be killed by the cleanup.</summary>
    public const string CallerPidHeader = "X-Coordboard-Caller-Pid";

    /// <summary>
    /// CB-2008: names the console this process runs in after the agent, so the Windows console window the board opened for
    /// the agent carries its handle. A redirected or unsupported console keeps its title.
    /// </summary>
    internal static void SetWindowTitle(string handle)
    {
        try
        {
            if (!System.Console.IsOutputRedirected)
            {
                System.Console.Title = handle;
            }
        }
        catch (System.IO.IOException)
        {
            // no console to name
        }
        catch (System.PlatformNotSupportedException)
        {
            // this platform has no console title
        }
    }

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(config);
        var handle = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : null;
        if (!string.IsNullOrWhiteSpace(handle))
        {
            SetWindowTitle(handle);
        }

        if (string.IsNullOrWhiteSpace(handle))
        {
            await error.WriteLineAsync("usage: coordboard-client kilo-session <agent> [--start | --restart [--force] | --attach [PORT] [--session ID] | --port N] [--project KEY] [--kilo PATH] [--new]").ConfigureAwait(false);
            return 2;
        }

        // CB-342: one client serves several projects; --project picks the agent's project (default: the first).
        var project = Option(args, "--project");
        var prefix = project is null || string.Equals(project, config.Current.Project, StringComparison.OrdinalIgnoreCase)
            ? "" : $"/projects/{Uri.EscapeDataString(project)}";
        var clientPort = config.LocalPort;
        var secret = await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(clientPort), ct).ConfigureAwait(false);
        using var local = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{clientPort.ToString(CultureInfo.InvariantCulture)}") };
        local.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret ?? "");

        // CB-720: --start / --restart asks the running client service to start/restart the Kilo session and returns at once.
        var askStart = args.Contains("--start", StringComparer.Ordinal);
        var askRestart = args.Contains("--restart", StringComparer.Ordinal);
        if (askStart || askRestart)
        {
            var freshStart = args.Contains("--new", StringComparer.Ordinal);
            // CB-1587: --force restarts past a running turn or recent activity (a session stuck on a prompt needs no --force).
            var force = askRestart && args.Contains("--force", StringComparer.Ordinal);
            var startUrl = $"{prefix}/api/local/agents/{Uri.EscapeDataString(handle)}/kilo-session/start?restart={(askRestart ? "true" : "false")}&fresh={(freshStart ? "true" : "false")}{(force ? "&force=true" : "")}";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, startUrl);
                request.Headers.Add(CallerPidHeader, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                using var res = await local.SendAsync(request, ct).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode)
                {
                    await error.WriteLineAsync($"kilo-session {handle}: the client answered {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false)}").ConfigureAwait(false);
                    return 2;
                }

                var actionResult = await res.Content.ReadFromJsonAsync<KiloSessionActionResult>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct).ConfigureAwait(false);
                if (actionResult is null)
                {
                    return 2;
                }

                var ok = actionResult.Outcome is KiloSessionOutcomes.Started or KiloSessionOutcomes.Restarted;
                await (ok ? output : error).WriteLineAsync($"{handle}: {actionResult.Outcome}: {actionResult.Detail}").ConfigureAwait(false);
                return ok ? 0 : 2;
            }
            catch (HttpRequestException e)
            {
                await error.WriteLineAsync($"kilo-session {handle}: the coordboard client is not running on port {clientPort.ToString(CultureInfo.InvariantCulture)} ({e.Message})").ConfigureAwait(false);
                return 2;
            }
        }

        // CB-720: --attach [<port>] [--session <id>] attaches the TUI in the current terminal tab (password read from credential
        // store). CB-1584: without a port it takes the session's port registered in client.json.
        if (args.Contains("--attach", StringComparer.Ordinal))
        {
            // CB-2966: a window the client opened tells it when it ends at once, and why.
            var report = Option(args, KiloWindowReport.Option);
            async Task<int> RefuseAsync(string why)
            {
                await error.WriteLineAsync(why).ConfigureAwait(false);
                KiloWindowReport.Ended(report, why);
                return 2;
            }

            // The agent as its own project sees it: the first project may have one of the same name, with another folder and port.
            ConfigStore own;
            try
            {
                own = new AgentAddress(project, handle).StoreIn(config);
            }
            catch (InvalidOperationException e)
            {
                return await RefuseAsync(e.Message).ConfigureAwait(false);
            }

            var agent = own.Current.Agents.GetValueOrDefault(handle);
            var (attachPort, attachError) = AttachPort(args, agent?.KiloSessionPort, handle);
            if (attachError is not null)
            {
                return await RefuseAsync(attachError).ConfigureAwait(false);
            }

            var kiloExe = Option(args, "--kilo") ?? CommandResolver.TryFind("kilo");
            if (kiloExe is null)
            {
                return await RefuseAsync("kilo is not installed (or not on PATH)").ConfigureAwait(false);
            }

            var projectKey = own.Current.Project;
            if (string.IsNullOrWhiteSpace(projectKey))
            {
                return await RefuseAsync("client has no project configured").ConfigureAwait(false);
            }

            var pw = await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.KiloSessionPassword(projectKey, handle), ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(pw))
            {
                return await RefuseAsync($"kilo-session {handle}: no session password found in credential store").ConfigureAwait(false);
            }

            var workDir = agent?.WorkDir;
            var attachDir = string.IsNullOrWhiteSpace(workDir) ? Environment.CurrentDirectory : workDir;
            var attachUrl = $"http://127.0.0.1:{attachPort.ToString(CultureInfo.InvariantCulture)}";
            // CB-1584: no --session: the conversation the board pushes to (the folder's latest), else Kilo starts a new one.
            var sessionId = Option(args, "--session") ?? await LatestConversationAsync(attachPort, pw, attachDir, ct).ConfigureAwait(false);
            string[] attachArgs = string.IsNullOrWhiteSpace(sessionId)
                ? ["attach", attachUrl, "--dir", attachDir]
                : ["attach", attachUrl, "--dir", attachDir, "--session", sessionId];
            try
            {
                using var attachTui = Start(kiloExe, attachArgs, attachDir, pw, redirect: false);
                KiloWindowReport.Opened(report);
                var attachStatus = await attachTui.WaitForExitStatusAsync(ct).ConfigureAwait(false);
                KiloWindowReport.Ended(report, $"Kilo ended (exit {attachStatus.ExitCode.ToString(CultureInfo.InvariantCulture)})");
                return attachStatus.ExitCode;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                return await RefuseAsync($"kilo-session {handle}: could not start Kilo: {e.Message}").ConfigureAwait(false);
            }
        }

        var port = DefaultPort;
        if (Option(args, "--port") is { } p && (!int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1024 or > 65535))
        {
            await error.WriteLineAsync("--port must be 1024-65535").ConfigureAwait(false);
            return 2;
        }

        var kilo = Option(args, "--kilo") ?? CommandResolver.TryFind("kilo");
        if (kilo is null)
        {
            await error.WriteLineAsync("kilo is not installed (or not on PATH): pass its path with --kilo").ConfigureAwait(false);
            return 2;
        }

        // CB-558: a port another server holds (Kilo Desktop's own, another agent's session) is refused before anything is
        // registered: kilo serve could not bind it, and the TUI would attach to that other server.
        if (PortInUse(port))
        {
            await error.WriteLineAsync($"port {port.ToString(CultureInfo.InvariantCulture)} is in use: pass --port with a free one").ConfigureAwait(false);
            return 2;
        }

        var path = $"{prefix}/api/local/agents/{Uri.EscapeDataString(handle)}/kilo-session";

        Registration reg;
        try
        {
            using var res = await local.PostAsync($"{path}?port={port.ToString(CultureInfo.InvariantCulture)}", null, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                await error.WriteLineAsync($"kilo-session {handle}: the client answered {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false)}").ConfigureAwait(false);
                return 2;
            }

            reg = (await res.Content.ReadFromJsonAsync<Registration>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct).ConfigureAwait(false))!;
        }
        catch (HttpRequestException e)
        {
            await error.WriteLineAsync($"kilo-session {handle}: the coordboard client is not running on port {clientPort.ToString(CultureInfo.InvariantCulture)} ({e.Message})").ConfigureAwait(false);
            return 2;
        }

        var dir = string.IsNullOrWhiteSpace(reg.WorkDir) ? Environment.CurrentDirectory : reg.WorkDir;
        var realWorkDir = !string.IsNullOrWhiteSpace(reg.WorkDir) && Directory.Exists(reg.WorkDir);
        Process? server = null;
        try
        {
            // CB-1583: the session needs the board server in kilo.json, or it wakes with zero board tools.
            if (Directory.Exists(dir))
            {
                try
                {
                    var kiloJson = Path.Combine(dir, "kilo.json");
                    AgentLink.EnsureKiloBoardServer(kiloJson,
                        Environment.ProcessPath ?? "coordboard-client", prefix.Length == 0 ? handle : new AgentAddress(project, handle).ToString(), config.FilePath);
                    // CB-2176: never write auto-approve into the current-directory fallback, only the agent's work folder.
                    if (realWorkDir)
                    {
                        KiloAutoApprove.Ensure(kiloJson, config.Current.Agents.GetValueOrDefault(handle)?.KiloAutoApprove ?? true);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    await error.WriteLineAsync($"kilo-session {handle}: could not update kilo.json for the session: {e.Message}").ConfigureAwait(false);
                    return 2;
                }
            }

            server = Start(kilo, ["serve", "--port", port.ToString(CultureInfo.InvariantCulture)], dir, reg.Password, redirect: true);
            // CB-558: kilo serve that exited (it lost the port in a race) is not ready, whatever answers on the port.
            if (!await ReadyAsync(port, ct).ConfigureAwait(false) || server.HasExited)
            {
                if (server.HasExited)
                {
                    await error.WriteLineAsync($"kilo serve ended at once (exit {server.ExitCode.ToString(CultureInfo.InvariantCulture)}): port {port.ToString(CultureInfo.InvariantCulture)} is probably in use: pass --port with a free one").ConfigureAwait(false);
                    return 3;
                }

                await error.WriteLineAsync($"kilo serve did not answer on port {port.ToString(CultureInfo.InvariantCulture)} within 60 s").ConfigureAwait(false);
                return 3;
            }

            await output.WriteLineAsync($"{handle}: Kilo session on {reg.Url} ({dir}); the board wakes it with a prompt when there is new work. Close the TUI to end it.").ConfigureAwait(false);
            // CB-571: open the TUI on the conversation the pusher prompts: the latest top-level session of this folder (asked
            // the same way as KiloSessionPusher). Not --continue: every worktree of one repository is one Kilo project, so
            // --continue opens the newest conversation of any agent's folder. No conversation yet: a new one (the person's first
            // message starts it, and pushes follow it from then on).
            // No conversation in the folder yet (a new agent): start one on the server, so the board can prompt it at once
            // without anyone typing first, and the TUI opens on it.
            // --new: always a fresh conversation (it takes the model kilo.json pins; CB-589), else the latest one.
            var fresh = args.Contains("--new", StringComparer.Ordinal);
            var conversation = (fresh ? null : await LatestConversationAsync(port, reg.Password, dir, ct).ConfigureAwait(false))
                               ?? await NewConversationAsync(port, reg.Password, dir, ct).ConfigureAwait(false);
            string[] attach = conversation is null ? ["attach", reg.Url, "--dir", dir] : ["attach", reg.Url, "--dir", dir, "--session", conversation];
            using var tui = Start(kilo, attach, dir, reg.Password, redirect: false);
            var tuiStatus = await tui.WaitForExitStatusAsync(ct).ConfigureAwait(false);
            return tuiStatus.ExitCode;
        }
        finally
        {
            if (server is not null)
            {
                try
                {
                    server.Kill(entireProcessTree: true);
                    await server.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (Exception e) when (e is InvalidOperationException or TimeoutException or OperationCanceledException)
                {
                    // already exited, or the OS will reap it
                }

                server.Dispose();
            }
            try
            {
                using var end = await local.DeleteAsync(path, CancellationToken.None).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // the client went away: its registration is stale but harmless (pushes report the session unreachable)
            }
        }
    }

    private sealed record Registration(string Password, int Port, string? WorkDir, string Url);

    /// <summary>The password goes to kilo through its environment only (KILO_SERVER_PASSWORD), never on a command line.</summary>
    private static Process Start(string kilo, string[] args, string dir, string password, bool redirect)
    {
        var psi = SafeStart.For(kilo, args);
        psi.WorkingDirectory = dir;
        psi.RedirectStandardOutput = redirect;
        psi.RedirectStandardError = redirect;
        psi.Environment["KILO_SERVER_PASSWORD"] = password;
        psi.Environment["KILO_SERVER_USERNAME"] = "kilo";
        var p = Process.Start(psi)!;
        if (redirect)
        {
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
        }

        return p;
    }

    /// <summary>CB-571: the latest top-level conversation in <paramref name="dir"/> on the session's server, or null.</summary>
    private static async Task<string?> LatestConversationAsync(int port, string password, string dir, CancellationToken ct)
    {
        try
        {
            using var http = Client(port, password);
            using var res = await http.GetAsync($"/session?roots=true&limit=1&directory={Uri.EscapeDataString(dir)}", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().Select(e => e.TryGetProperty("id", out var id) ? id.GetString() : null).FirstOrDefault(id => id is not null)
                : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null; // a new conversation then: nothing is lost
        }
    }

    /// <summary>CB-571: starts an empty top-level conversation in <paramref name="dir"/> on the session's server, or null.</summary>
    private static async Task<string?> NewConversationAsync(int port, string password, string dir, CancellationToken ct)
    {
        try
        {
            using var http = Client(port, password);
            using var body = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            using var res = await http.PostAsync($"/session?directory={Uri.EscapeDataString(dir)}", body, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null; // the TUI then starts a new conversation itself on the first message
        }
    }

    private static HttpClient Client(int port, string password) =>
        KiloHttp.Client(port, password, TimeSpan.FromSeconds(10));

    private static async Task<bool> ReadyAsync(int port, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var i = 0; i < 60; i++)
        {
            try
            {
                // The server answers 401 without the password: any answer means it is up.
                using var res = await http.GetAsync(new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/session/status"), ct).ConfigureAwait(false);
                if (res.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized)
                {
                    return true;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                // not up yet
            }

            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>CB-558: true when something already listens on 127.0.0.1:<paramref name="port"/> (public for tests).</summary>
    public static bool PortInUse(int port)
    {
        try
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            probe.Start();
            probe.Stop();
            return false;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return true;
        }
    }

    /// <summary>
    /// CB-1584: the port <c>--attach</c> names, or the agent's registered Kilo session port when it names none (the next word
    /// is missing or another option); an error text when neither gives a usable port.
    /// </summary>
    internal static (int Port, string? Error) AttachPort(string[] args, int? registered, string handle)
    {
        ArgumentNullException.ThrowIfNull(args);
        var i = Array.IndexOf(args, "--attach");
        var next = i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        if (next is not null && !next.StartsWith('-'))
        {
            return int.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is >= 1024 and <= 65535
                ? (port, null)
                : (0, "--attach port must be 1024-65535");
        }

        return registered is { } r
            ? (r, null)
            : (0, $"no Kilo session is registered for {handle}: start one with `coordboard-client kilo-session {handle} --start`");
    }

    /// <summary>An option's value, as the next word or in the same one (<c>--session=ID</c>, CB-2646).</summary>
    internal static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length
            ? args[i + 1]
            : Array.Find(args, a => a.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
    }
}
