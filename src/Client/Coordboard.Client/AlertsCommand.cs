using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// CB-681: <c>coordboard-client alerts [--all] [--json]</c> reads the running client's <c>GET /api/local/alerts</c> and
/// prints the R1-R10 supervisor alerts: severity, rule, evidence, how long the condition has held, and the runbook URL.
/// Without <c>--all</c> only firing alerts are printed. The exit code is 1 when at least one alert is firing.
/// </summary>
public static class AlertsCommand
{
    private const string Usage = "usage: coordboard-client alerts [--all] [--json]";

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error)
    {
        var all = args.Contains("--all", StringComparer.OrdinalIgnoreCase);
        var json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        if (args.Any(a => a is not ("--all" or "--json")))
        {
            error.WriteLine(Usage);
            return 2;
        }

        var port = config.LocalPort;
        var secret = await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync(await LocalClientMessage.NoKeyAsync(port).ConfigureAwait(false)).ConfigureAwait(false);
            return LocalClientMessage.ExitCode;
        }

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        return await RunAsync(http, all, json, output, error).ConfigureAwait(false);
    }

    /// <summary>Asks the running client through <paramref name="http"/> (CLI secret already set). Internal for tests.</summary>
    internal static async Task<int> RunAsync(HttpClient http, bool all, bool json, TextWriter output, TextWriter error)
    {
        string body;
        try
        {
            using var resp = await http.GetAsync("/api/local/alerts").ConfigureAwait(false);
            body = await LocalClientMessage.ReadAsync(http, resp, LocalClientMessage.Has("alerts")).ConfigureAwait(false); // CB-2904
            if (!resp.IsSuccessStatusCode)
            {
                await error.WriteLineAsync($"the alerts read failed: {body}").ConfigureAwait(false);
                return 1;
            }
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e))
        {
            await error.WriteLineAsync(LocalClientMessage.NoAnswer(e, http)).ConfigureAwait(false); // CB-1638
            return LocalClientMessage.ExitCode;
        }

        if (json)
        {
            await output.WriteLineAsync(body).ConfigureAwait(false);
            return HasFiring(body) ? 1 : 0;
        }

        using var doc = JsonDocument.Parse(body);
        var alerts = doc.RootElement.TryGetProperty("alerts", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().ToList()
            : [];
        var shown = alerts.Where(x => all || (x.TryGetProperty("firing", out var f) && f.ValueKind == JsonValueKind.True)).ToList();
        if (shown.Count == 0)
        {
            await output.WriteLineAsync(all ? "No supervisor alerts." : "All clear: no supervisor alert is firing.").ConfigureAwait(false);
            return 0;
        }

        foreach (var x in shown)
        {
            var severity = Text(x, "severity");
            var rule = Text(x, "rule");
            var title = Text(x, "title");
            var evidence = Text(x, "evidence");
            var age = Age(x);
            var runbook = Text(x, "runbookUrl");
            // CB-681 review fix: without a boardWebUrl there is no link to print, so print the section to work by.
            var runbookLine = runbook is { Length: > 0 }
                ? runbook
                : $"{Text(x, "runbookLabel")} (set boardWebUrl in client.json to open it)";
            await output.WriteLineAsync($"{severity.ToUpperInvariant(),-8} {rule,-3} {title} ({age})").ConfigureAwait(false);
            await output.WriteLineAsync($"         {evidence}").ConfigureAwait(false);
            await output.WriteLineAsync($"         runbook: {runbookLine}").ConfigureAwait(false);
        }

        return HasFiring(body) ? 1 : 0;
    }

    private static bool HasFiring(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("alerts", out var alerts)
                   && alerts.ValueKind == JsonValueKind.Array
                   && alerts.EnumerateArray().Any(x => x.TryGetProperty("firing", out var f) && f.ValueKind == JsonValueKind.True);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Age(JsonElement element)
    {
        if (!element.TryGetProperty("ageSeconds", out var value) || value.ValueKind != JsonValueKind.Number) return "new";
        var seconds = value.GetInt64();
        return seconds < 60 ? $"{seconds}s"
            : seconds < 3600 ? $"{seconds / 60} min"
            : $"{seconds / 3600.0:0.#} h";
    }
}