using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// CB-728: <c>coordboard-client update</c> asks the running client (<c>POST /api/local/update</c>) to update itself from the
/// board's build feed: it downloads and checks the new build, then stops and starts it in a new window; its agents come
/// back on their conversations. A build that does not start rolls back, and the board shows that.
/// </summary>
public static class UpdateCommand
{
    private const string Why = "the running client updates itself";

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(config);
        var configAt = Array.IndexOf(args, "--config");
        if (args.Where((_, i) => configAt < 0 || (i != configAt && i != configAt + 1)).Any())
        {
            await error.WriteLineAsync("usage: coordboard-client update").ConfigureAwait(false);
            return 2;
        }

        var port = config.LocalPort;
        var secret = await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync(await LocalClientMessage.NoKeyAsync(port, Why).ConfigureAwait(false)).ConfigureAwait(false);
            return LocalClientMessage.ExitCode;
        }

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = TimeSpan.FromMinutes(13), // the client bounds the download at 10 minutes and the new build's trial at one
        };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        return await RunAsync(http, output, error).ConfigureAwait(false);
    }

    /// <summary>Asks the running client through <paramref name="http"/> (CLI secret already set). Internal for tests.</summary>
    internal static async Task<int> RunAsync(HttpClient http, TextWriter output, TextWriter error)
    {
        try
        {
            return await AskAsync(http, output, error).ConfigureAwait(false);
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e))
        {
            await error.WriteLineAsync(LocalClientMessage.NoAnswer(e, http, Why)).ConfigureAwait(false); // CB-1638
            return LocalClientMessage.ExitCode;
        }
    }

    private static async Task<int> AskAsync(HttpClient http, TextWriter output, TextWriter error)
    {
        using var resp = await http.PostAsync(new Uri("/api/local/update", UriKind.Relative), null).ConfigureAwait(false);
        var body = await LocalClientMessage.ReadAsync(http, resp, LocalClientMessage.Has("outcome")).ConfigureAwait(false); // CB-2904
        string? outcome = null;
        string? detail = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            outcome = doc.RootElement.TryGetProperty("outcome", out var o) ? o.GetString() : null;
            detail = doc.RootElement.TryGetProperty("detail", out var d) ? d.GetString() : null;
        }
        catch (JsonException)
        {
            // not JSON: print the body
        }

        if (!resp.IsSuccessStatusCode && outcome is null)
        {
            await error.WriteLineAsync($"the update request failed: {detail ?? body}").ConfigureAwait(false);
            return 1;
        }

        await (outcome is "failed" or "busy" ? error : output).WriteLineAsync(detail ?? body).ConfigureAwait(false);
        return outcome is "updating" or "up-to-date" or "no-build" ? 0 : 1;
    }
}
