using System.Globalization;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// <c>coordboard-client status [&lt;handle&gt;]</c> (CB-528): how each agent homed here runs (headless by this client, or a
/// session attached by hand), the run going now and its last runs, so a headless agent's work can be seen from a chat that
/// is not running it. The running client answers; exit code 3 when it is not running.
/// </summary>
public static class StatusCommand
{
    public const int RunsShown = 10;

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        var port = config.Current.Port;
        var secret = await CredentialStoreFactory.CreateForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync($"coordboard-client is not running on port {port.ToString(CultureInfo.InvariantCulture)}: start it first.").ConfigureAwait(false);
            return 3;
        }

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"), Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        try
        {
            var handle = args.FirstOrDefault(a => !a.StartsWith('-'));
            var handles = new List<string>();
            if (handle is not null)
            {
                handles.Add(handle);
            }
            else
            {
                using var state = JsonDocument.Parse(await http.GetStringAsync("/api/local/state", ct).ConfigureAwait(false));
                handles.AddRange(state.RootElement.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("handle").GetString()!));
            }

            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"project {config.Current.Project ?? "-"} on {config.Current.Server ?? "-"}\n");
            foreach (var h in handles)
            {
                using var reportResponse = await http.GetAsync($"/api/local/agents/{Uri.EscapeDataString(h)}/report", ct).ConfigureAwait(false);
                if (!reportResponse.IsSuccessStatusCode)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"\n{h}: not homed on this device\n");
                    continue;
                }

                var report = await reportResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var runs = await http.GetStringAsync($"/api/local/runs?handle={Uri.EscapeDataString(h)}", ct).ConfigureAwait(false);
                sb.Append('\n').Append(Format(h, report, runs));
            }

            await output.WriteAsync(sb.ToString()).ConfigureAwait(false);
            return 0;
        }
        catch (HttpRequestException e)
        {
            await error.WriteLineAsync($"the client did not answer: {e.Message}").ConfigureAwait(false);
            return 3;
        }
    }

    /// <summary>One agent's block: how it runs, the run going now and its last runs. Public for tests.</summary>
    public static string Format(string handle, string reportJson, string runsJson)
    {
        using var report = JsonDocument.Parse(reportJson);
        using var runs = JsonDocument.Parse(runsJson);
        var r = report.RootElement;
        var mode = Str(r, "mode");
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{handle}: {ModeText(mode, Str(r, "app"))}\n");
        sb.Append(CultureInfo.InvariantCulture, $"  status {Str(r, "status") ?? "-"}{(Str(r, "statusReason") is { } why ? $" ({why})" : "")}\n");
        if (Str(r, "workDir") is { } dir)
        {
            sb.Append(CultureInfo.InvariantCulture, $"  folder {dir}{(Str(r, "branch") is { } b ? $" (branch {b})" : "")}\n");
        }

        var list = runs.RootElement.EnumerateArray().OrderByDescending(x => x.GetProperty("startedAt").GetDateTimeOffset()).ToList();
        var now = list.FirstOrDefault(x => x.TryGetProperty("endedAt", out var e) && e.ValueKind == JsonValueKind.Null);
        if (now.ValueKind == JsonValueKind.Object)
        {
            sb.Append(CultureInfo.InvariantCulture, $"  run now: {RunLine(now)}\n");
        }
        else
        {
            sb.Append("  run now: none\n");
        }

        var done = list.Where(x => x.TryGetProperty("endedAt", out var e) && e.ValueKind != JsonValueKind.Null).Take(RunsShown).ToList();
        sb.Append(CultureInfo.InvariantCulture, $"  last {done.Count} run(s):\n");
        foreach (var run in done)
        {
            sb.Append(CultureInfo.InvariantCulture, $"    {RunLine(run)}\n");
        }

        return sb.ToString();
    }

    private static string ModeText(string? mode, string? app) => mode switch
    {
        "client-run" => $"run headless by this client{(app is null ? "" : $" ({app})")}: board pushes start runs this client owns, not any chat",
        "run-attached" => "a session attached by hand (coordboard-client run)",
        "mcp-attached" => "a session connected by its app's MCP settings (coordboard-client mcp / link)",
        _ => mode ?? "unknown",
    };

    private static string RunLine(JsonElement run)
    {
        var started = run.GetProperty("startedAt").GetDateTimeOffset().ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var card = Str(run, "card") ?? "no card";
        var exit = run.TryGetProperty("exitCode", out var x) && x.ValueKind == JsonValueKind.Number ? $"exit {x.GetInt32().ToString(CultureInfo.InvariantCulture)}" : "running";
        var note = Str(run, "error") ?? FirstLine(Str(run, "summary"));
        var kind = run.TryGetProperty("handStarted", out var hs) && hs.ValueKind == JsonValueKind.True ? "session" : "headless";
        return $"{started} {kind} {card} {exit}{(Str(run, "result") is { } res ? $" {res}" : "")}{(note is null ? "" : $": {note}")}";
    }

    private static string? FirstLine(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Split('\n')[0].Trim();

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
