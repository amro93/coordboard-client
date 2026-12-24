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

        var port = config.Current.Port;
        var secret = await CredentialStoreFactory.CreateForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync(
                $"coordboard-client is not running on port {port.ToString(CultureInfo.InvariantCulture)}: start it first (the running client updates itself).").ConfigureAwait(false);
            return 3;
        }

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = TimeSpan.FromMinutes(13), // the client bounds the download at 10 minutes and the new build's trial at one
        };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        using var resp = await http.PostAsync(new Uri("/api/local/update", UriKind.Relative), null).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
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
