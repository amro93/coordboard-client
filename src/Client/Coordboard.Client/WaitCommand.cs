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
/// exits 0 when a waiter is live, 1 when the agent is attached with no waiter, 2 when it is not attached. CB-2931: 3 when it
/// could not find out (the client is down, refused the question or gave no answer), so nobody takes that for "not attached".
/// CB-861: <c>--follow</c> never exits on work: it prints one [board] line per wake (flushed at once) and waits again
/// straight away, asking the board only for work since that wake (<c>fresh</c>), so the agent's waiter stays attached the
/// whole session, also while the session works a card. A monitor (Claude Code's Monitor tool) wakes the session on each
/// line. While the board can't be reached (a redeploy) or the agent is briefly not attached (its MCP connection reloading)
/// it retries every <see cref="FollowRetry"/>; it exits 2 when the board says stop (the line goes to stdout, so the session
/// is woken for it) or a newer wait replaces it.
/// </summary>
public static class WaitCommand
{
    /// <summary>CB-861: how long <c>--follow</c> waits before it tries again when the board can't be reached.</summary>
    public static readonly TimeSpan FollowRetry = TimeSpan.FromSeconds(15);

    /// <summary>CB-2931: the exit code of <c>--check</c> when the question itself failed.</summary>
    public const int CheckFailed = 3;

    /// <summary>CB-2931: how long <c>--check</c> waits for the client's answer, which it has at once.</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error,
        HttpClient? localApi = null, Func<CancellationToken, Task<string?>>? secret = null, CancellationToken ct = default,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(config);
        var handle = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : null;
        if (string.IsNullOrWhiteSpace(handle))
        {
            await error.WriteLineAsync("usage: coordboard-client wait <agent> [--project KEY] [--seconds N | --check | --follow]").ConfigureAwait(false);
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

        var follow = args.Contains("--follow");
        if (follow && (seconds is not null || args.Contains("--check")))
        {
            await error.WriteLineAsync("--follow waits for the whole session: it can't be used with --seconds or --check").ConfigureAwait(false);
            return 2;
        }

        // CB-342: one client serves several projects; --project picks the agent's project (default: the first).
        var pi = Array.IndexOf(args, "--project");
        var project = pi >= 0 && pi + 1 < args.Length ? args[pi + 1] : null;
        var prefix = project is null || string.Equals(project, config.Current.Project, StringComparison.OrdinalIgnoreCase)
            ? "" : $"/projects/{Uri.EscapeDataString(project)}";
        var port = config.LocalPort;
        secret ??= async c => await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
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

            var path = $"{prefix}/api/local/agents/{Uri.EscapeDataString(handle)}/wait";
            var cliSecret = await secret(ct).ConfigureAwait(false) ?? "";
            if (follow)
            {
                return await FollowAsync(localApi, path, handle, cliSecret, port, output, error, delay ?? Task.Delay, ct).ConfigureAwait(false);
            }

            var (result, refusal) = await PostWaitAsync(localApi,
                $"{path}{(seconds is { } n ? $"?seconds={n.ToString(CultureInfo.InvariantCulture)}" : "")}", cliSecret, ct).ConfigureAwait(false);
            if (result is null)
            {
                await error.WriteLineAsync($"wait {handle}: {refusal}").ConfigureAwait(false);
                return 2;
            }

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

    /// <summary>One wait through the local client: the result, or why the client refused it.</summary>
    private static async Task<(WaitResult? Result, string? Refusal)> PostWaitAsync(HttpClient localApi, string pathAndQuery, string secret, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, pathAndQuery);
        req.Headers.Add(LocalAdmin.CliHeader, secret);
        using var res = await localApi.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            return (null, $"the coordboard client answered {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false)}");
        }

        return (await res.Content.ReadFromJsonAsync<WaitResult>(new JsonSerializerOptions(JsonSerializerDefaults.Web), ct).ConfigureAwait(false)
                ?? new WaitResult(WaitStatus.Lost, "empty answer"), null);
    }

    /// <summary>CB-861: <c>--follow</c>, see the class summary.</summary>
    private static async Task<int> FollowAsync(HttpClient localApi, string path, string handle, string secret, int port,
        TextWriter output, TextWriter error, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        var fresh = false; // the first wait also reports mail that is already unread
        var lost = false;
        while (true)
        {
            WaitResult? result;
            string? refusal;
            try
            {
                (result, refusal) = await PostWaitAsync(localApi, fresh ? $"{path}?fresh=true" : path, secret, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                (result, refusal) = (new WaitResult(WaitStatus.Lost, $"the coordboard client is not running on port {port.ToString(CultureInfo.InvariantCulture)} ({e.Message})"), null);
            }

            if (result is null)
            {
                await error.WriteLineAsync($"wait {handle}: {refusal}").ConfigureAwait(false);
                return 2;
            }

            switch (result.Status)
            {
                case WaitStatus.Work:
                    await output.WriteLineAsync(result.Text).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                    fresh = true;
                    lost = false;
                    continue;
                case WaitStatus.Timeout:
                    lost = false;
                    continue;
                case WaitStatus.Lost or WaitStatus.NotAttached: // a redeploy, or the session's MCP connection reloading
                    if (!lost)
                    {
                        await error.WriteLineAsync($"wait {handle}: {result.Text}; trying again every {(int)FollowRetry.TotalSeconds} s").ConfigureAwait(false);
                    }

                    lost = true;
                    await delay(FollowRetry, ct).ConfigureAwait(false);
                    continue;
                case WaitStatus.Stopped:
                    // The board said stop (PAUSED, STOP, a limit): the session must hear it, so it goes to the monitored output.
                    await output.WriteLineAsync(result.Text).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                    return 2;
                default:
                    await error.WriteLineAsync($"wait {handle} ({result.Status}): {result.Text}").ConfigureAwait(false);
                    return 2;
            }
        }
    }

    private static async Task<int> CheckAsync(HttpClient localApi, string path, string handle, string? secret, TextWriter output,
        TextWriter error, CancellationToken ct)
    {
        WaiterState? state = null;
        string? failed = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CheckTimeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add(LocalAdmin.CliHeader, secret ?? "");
            using var res = await localApi.SendAsync(req, limit.Token).ConfigureAwait(false);
            if (res.IsSuccessStatusCode)
            {
                state = await res.Content.ReadFromJsonAsync<WaiterState>(new JsonSerializerOptions(JsonSerializerDefaults.Web), limit.Token).ConfigureAwait(false);
                failed = state is null ? "the coordboard client gave an empty answer" : null;
            }
            else
            {
                failed = $"the coordboard client answered {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false)}";
            }
        }
        catch (HttpRequestException e)
        {
            failed = $"the coordboard client is not running or can't be reached ({e.Message})";
        }
        catch (JsonException)
        {
            failed = "the answer is not the coordboard client's";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            failed = $"the coordboard client gave no answer within {CheckTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s";
        }

        if (failed is not null)
        {
            await error.WriteLineAsync($"wait {handle} --check could not find out whether a waiter is running: {failed}. This does not mean that {handle} is not attached: start no second waiter because of it.").ConfigureAwait(false);
            return CheckFailed;
        }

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
