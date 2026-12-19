using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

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

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(config);
        var handle = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : null;
        if (string.IsNullOrWhiteSpace(handle))
        {
            await error.WriteLineAsync("usage: coordboard-client kilo-session <agent> [--start | --restart [--force] | --attach [PORT] [--session ID] | --port N] [--project KEY] [--kilo PATH] [--new]").ConfigureAwait(false);
            return 2;
        }

        // CB-342: one client serves several projects; --project picks the agent's project (default: the first).
        var project = Option(args, "--project");
        var prefix = project is null || string.Equals(project, config.Current.Project, StringComparison.OrdinalIgnoreCase)
            ? "" : $"/projects/{Uri.EscapeDataString(project)}";
        var clientPort = config.Current.Port;
        var secret = await CredentialStoreFactory.CreateForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(clientPort), ct).ConfigureAwait(false);
        using var local = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{clientPort.ToString(CultureInfo.InvariantCulture)}") };
        local.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret ?? "");

        // CB-720: --start / --restart asks the running client service to start/restart the Kilo session and returns at once.
        var askStart = args.Contains("--start", StringComparer.Ordinal);
        var askRestart = args.Contains("--restart", StringComparer.Ordinal);
        if (askStart || askRestart)
        {
            var freshStart = args.Contains("--new", StringComparer.Ordinal);
            var forceRestart = args.Contains("--force", StringComparer.Ordinal);
            var startUrl = $"{prefix}/api/local/agents/{Uri.EscapeDataString(handle)}/kilo-session/start?restart={(askRestart ? "true" : "false")}&fresh={(freshStart ? "true" : "false")}&force={(forceRestart ? "true" : "false")}";
            try
            {
                using var res = await local.PostAsync(startUrl, null, ct).ConfigureAwait(false);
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

        // CB-720 / CB-1584: --attach [port] [--session <id>] attaches the TUI in the current terminal tab.
        // Port defaults to agents.<handle>.kiloSessionPort in client.json; session defaults to the active conversation on kilo serve.
        var attachIdx = Array.IndexOf(args, "--attach");
        if (attachIdx >= 0)
        {
            var rawPort = attachIdx + 1 < args.Length && !args[attachIdx + 1].StartsWith('-') ? args[attachIdx + 1] : null;
            int attachPort;
            if (rawPort is not null)
            {
                if (!int.TryParse(rawPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out attachPort) || attachPort is < 1024 or > 65535)
                {
                    await error.WriteLineAsync("--attach port must be 1024-65535").ConfigureAwait(false);
                    return 2;
                }
            }
            else if (config.Current.Agents.GetValueOrDefault(handle)?.KiloSessionPort is { } savedPort)
            {
                attachPort = savedPort;
            }
            else
            {
                await error.WriteLineAsync($"kilo-session {handle}: no registered kiloSessionPort in client.json (pass --attach <port> or run --start first)").ConfigureAwait(false);
                return 2;
            }

            var kiloExe = Option(args, "--kilo") ?? CommandResolver.TryFind("kilo");
            if (kiloExe is null)
            {
                await error.WriteLineAsync("kilo is not installed (or not on PATH)").ConfigureAwait(false);
                return 2;
            }

            var projectKey = project ?? config.Current.Project;
            if (string.IsNullOrWhiteSpace(projectKey))
            {
                await error.WriteLineAsync("client has no project configured").ConfigureAwait(false);
                return 2;
            }

            var pw = await CredentialStoreFactory.CreateForCurrentOs().GetStringAsync(CredentialKeys.KiloSessionPassword(projectKey, handle), ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(pw))
            {
                await error.WriteLineAsync($"kilo-session {handle}: no session password found in credential store").ConfigureAwait(false);
                return 2;
            }

            var workDir = config.Current.Agents.GetValueOrDefault(handle)?.WorkDir;
            var attachDir = string.IsNullOrWhiteSpace(workDir) ? Environment.CurrentDirectory : workDir;
            var attachUrl = $"http://127.0.0.1:{attachPort.ToString(CultureInfo.InvariantCulture)}";
            var sessionId = Option(args, "--session")
                ?? await ResolveActiveSessionIdAsync(attachPort, pw, attachDir, ct).ConfigureAwait(false);
            string[] attachArgs = string.IsNullOrWhiteSpace(sessionId)
                ? ["attach", attachUrl, "--dir", attachDir]
                : ["attach", attachUrl, "--dir", attachDir, "--session", sessionId];
            using var attachTui = Start(kiloExe, attachArgs, attachDir, pw, redirect: false);
            var attachStatus = await attachTui.WaitForExitStatusAsync(ct).ConfigureAwait(false);
            return attachStatus.ExitCode;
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
        Process? server = null;
        try
        {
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
        var psi = new ProcessStartInfo(kilo) { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = redirect, RedirectStandardError = redirect, InheritedHandles = [] };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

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

    private static HttpClient Client(int port, string password)
    {
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"kilo:{password}")));
        return http;
    }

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
    /// CB-1584: queries <c>kilo serve</c> for the latest active conversation in <paramref name="workDir"/> so
    /// <c>--attach</c> opens the live turn instead of a blank chat. Returns null on any error (falls back to default).
    /// </summary>
    private static async Task<string?> ResolveActiveSessionIdAsync(int port, string password, string workDir, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
                Timeout = TimeSpan.FromSeconds(3),
            };
            var auth = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"kilo:{password}"));
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", auth);
            using var res = await http.GetAsync($"/session?roots=true&limit=1&directory={Uri.EscapeDataString(workDir)}", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                var first = doc.RootElement[0];
                if (first.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    return id.GetString();
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            // best-effort: fall back to attaching without --session
        }

        return null;
    }

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
