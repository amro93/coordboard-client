using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// <c>coordboard-client acp-check [&lt;handle&gt;]</c> (CB-1202): runs ACP discovery now for every agent homed here (or one)
/// and records it on the board; prints one line per agent. The running client does the work; exit code 3 when it is not
/// running, 1 when the agent is not homed here.
/// </summary>
public static class AcpCheckCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var port = config.LocalPort;
        var secret = await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync(await LocalClientMessage.NoKeyAsync(port, ct: ct).ConfigureAwait(false)).ConfigureAwait(false);
            return LocalClientMessage.ExitCode;
        }

        // A handshake may take up to the two ACP step timeouts per agent.
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"), Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        return await RunAsync(http, StatusCommand.HandleArg(args), output, error, ct).ConfigureAwait(false);
    }

    /// <summary>Asks the running client through <paramref name="http"/> (CLI secret already set). Internal for tests.</summary>
    internal static async Task<int> RunAsync(HttpClient http, string? handle, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        try
        {
            var url = "/api/local/acp-check" + (handle is null ? "" : "?handle=" + Uri.EscapeDataString(handle));
            using var response = await http.PostAsync(new Uri(url, UriKind.Relative), null, ct).ConfigureAwait(false);
            var body = await LocalClientMessage.ReadAsync(http, response,
                a => a.ValueKind == JsonValueKind.Array && a.EnumerateArray().All(LocalClientMessage.Has("handle", "result")), ct).ConfigureAwait(false); // CB-2904
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                await error.WriteLineAsync($"{handle}: not homed on this device").ConfigureAwait(false);
                return 1;
            }

            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                await error.WriteLineAsync("the running client refused the request (CLI secret): restart it and try again").ConfigureAwait(false);
                return 3;
            }

            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(body);
            var rows = doc.RootElement.EnumerateArray().ToList();
            if (rows.Count == 0) await output.WriteLineAsync("no agents homed on this device").ConfigureAwait(false);
            foreach (var row in rows)
            {
                await output.WriteLineAsync($"{row.GetProperty("handle").GetString()}: {row.GetProperty("result").GetString()}").ConfigureAwait(false);
            }

            return 0;
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e, ct))
        {
            await error.WriteLineAsync(LocalClientMessage.NoAnswer(e, http)).ConfigureAwait(false); // CB-1638
            return LocalClientMessage.ExitCode;
        }
    }
}
