using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// CB-428: <c>coordboard-client wait &lt;agent&gt; [--project KEY] [--seconds N]</c> blocks until the board has new work for the agent (a
/// message, a change to one of its cards), prints the board's [board] line and exits 0. An attached interactive session
/// (Claude Code) starts it as a background command before ending a turn, so its app wakes it when the command exits.
/// Exit codes: 0 new work; 1 the asked seconds passed with nothing new; 2 the board said stop (PAUSED, STOP, a limit), the
/// agent is not attached, the board can't be reached, or a newer wait replaced this one (the reason is printed).
/// CB-826: <c>--check</c> starts no wait: it asks whether one is running (a probing wait would replace the real one) and
/// exits 0 when a waiter is live, 1 when the agent is attached with no waiter, 2 when it is not attached or the client is down.
/// </summary>
public static class WaitCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error,
        HttpClient? localApi = null, Func<CancellationToken, Task<string?>>? secret = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(config);
        var handle = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : null;
        if (string.IsNullOrWhiteSpace(handle))
        {
            await error.WriteLineAsync("usage: coordboard-client wait <agent> [--project KEY] [--seconds N | --check]").ConfigureAwait(false);
            return 2;
        }

        int? seconds = null;
        var at = Array.IndexOf(args, "--seconds");
        if (at >= 0)
        {
            if (at + 1 >= args.Length || !int.TryParse(args[at + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) || s <= 0)
            {
                await error.WriteLineAsync("--seconds must be a positive number").ConfigureAwait(false);
                return 2;
            }

            seconds = s;
        }

        // CB-342: one client serves several projects; --project picks the agent's project (default: the first).
        var pi = Array.IndexOf(args, "--project");
        var project = pi >= 0 && pi + 1 < args.Length ? args[pi + 1] : null;
        var prefix = project is null || string.Equals(project, config.Current.Project, StringComparison.OrdinalIgnoreCase)
            ? "" : $"/projects/{Uri.EscapeDataString(project)}";
        var port = config.Current.Port;
        secret ??= async c => await CredentialStoreFactory.CreateForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        var owned = localApi is null;
        localApi ??= new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        try
        {
            if (args.Contains("--check"))
            {
                return await CheckAsync(localApi, $"{prefix}/api/local/agents/{Uri.EscapeDataString(handle)}/wait", handle,
                    await secret(ct).ConfigureAwait(false), output, error, ct).ConfigureAwait(false);
            }

            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"{prefix}/api/local/agents/{Uri.EscapeDataString(handle)}/wait{(seconds is { } n ? $"?seconds={n.ToString(CultureInfo.InvariantCulture)}" : "")}");
            req.Headers.Add(LocalAdmin.CliHeader, await secret(ct).ConfigureAwait(false) ?? "");
            using var res = await localApi.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                await error.WriteLineAsync($"wait {handle}: the coordboard client answered {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false)}").ConfigureAwait(false);
                return 2;
            }

            var result = await res.Content.ReadFromJsonAsync<WaitResult>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct).ConfigureAwait(false)
                         ?? new WaitResult(WaitStatus.Lost, "empty answer");
            switch (result.Status)
            {
                case WaitStatus.Work:
                    await output.WriteLineAsync(result.Text).ConfigureAwait(false);
                    return 0;
                case WaitStatus.Timeout:
                    await output.WriteLineAsync(result.Text).ConfigureAwait(false);
                    return 1;
                default:
                    await error.WriteLineAsync($"wait {handle} ({result.Status}): {result.Text}").ConfigureAwait(false);
                    return 2;
            }
        }
        catch (HttpRequestException e)
        {
            await error.WriteLineAsync($"wait {handle}: the coordboard client is not running on port {port.ToString(CultureInfo.InvariantCulture)} ({e.Message})").ConfigureAwait(false);
            return 2;
        }
        finally
        {
            if (owned)
            {
                localApi.Dispose();
            }
        }
    }

    private static async Task<int> CheckAsync(HttpClient localApi, string path, string handle, string? secret, TextWriter output,
        TextWriter error, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add(LocalAdmin.CliHeader, secret ?? "");
        using var res = await localApi.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            await error.WriteLineAsync($"wait {handle} --check: the coordboard client answered {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false)}").ConfigureAwait(false);
            return 2;
        }

        var state = await res.Content.ReadFromJsonAsync<WaiterState>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct).ConfigureAwait(false);
        switch (state)
        {
            case { Waiting: true }:
                await output.WriteLineAsync($"{handle}: a waiter is running").ConfigureAwait(false);
                return 0;
            case { Attached: true }:
                await output.WriteLineAsync($"{handle}: attached, but no waiter is running").ConfigureAwait(false);
                return 1;
            default:
                await error.WriteLineAsync($"{handle} is not attached on this device: no waiter can run").ConfigureAwait(false);
                return 2;
        }
    }
}
