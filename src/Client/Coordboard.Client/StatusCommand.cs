using System.Globalization;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// <c>coordboard-client status [&lt;handle | PROJECT/handle&gt;] [--project KEY]</c> (CB-528): how each agent homed here runs (headless by this client, or a
/// session attached by hand), the run going now and its last runs, so a headless agent's work can be seen from a chat that
/// is not running it. The running client answers; exit code 3 when it is not running.
/// </summary>
public static class StatusCommand
{
    public const int RunsShown = 10;

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error, CancellationToken ct = default,
        ICredentialVault? credentials = null)
    {
        credentials ??= CredentialVault.ForCurrentOs();
        var port = config.LocalPort;
        var secret = await credentials.GetStringAsync(CredentialKeys.CliSecret(port), ct).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync(await LocalClientMessage.NoKeyAsync(port, credentials: credentials, ct: ct).ConfigureAwait(false)).ConfigureAwait(false);
            return LocalClientMessage.ExitCode;
        }

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"), Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        return await RunAsync(http, args, config.Current, output, error, ct).ConfigureAwait(false);
    }

    /// <summary>The options of <c>status</c> that take a value (their value is never the handle, CB-559).</summary>
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase) { "--config", "--project" };

    /// <summary>
    /// The handle asked for: the first argument that is neither an option nor an option's value (CB-559).
    /// <paramref name="valueOptions"/>: the command's own options with a value, beside --config and --project.
    /// </summary>
    public static string? HandleArg(IReadOnlyList<string> args, params string[] valueOptions)
    {
        ArgumentNullException.ThrowIfNull(args);
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a.StartsWith('-'))
            {
                if ((ValueOptions.Contains(a) || valueOptions.Contains(a, StringComparer.OrdinalIgnoreCase)) && !a.Contains('=', StringComparison.Ordinal)) i++;
                continue;
            }

            return a;
        }

        return null;
    }

    /// <summary>Asks the running client through <paramref name="http"/> (CLI secret already set). Internal for tests.</summary>
    internal static async Task<int> RunAsync(HttpClient http, string[] args, ClientConfig cfg, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        try
        {
            // CB-4318: an agent, or all agents, of a further project: PROJECT/handle or --project KEY.
            var project = args.SkipWhile(a => !string.Equals(a, "--project", StringComparison.OrdinalIgnoreCase)).Skip(1).FirstOrDefault();
            var asked = AgentAddress.From(HandleArg(args), project, out var problem);
            if (problem is not null)
            {
                await error.WriteLineAsync(problem).ConfigureAwait(false);
                return 1;
            }

            var of = new AgentAddress(asked?.Project ?? project, "");
            var handles = new List<string>();
            if (asked is not null)
            {
                handles.Add(asked.Handle);
            }
            else
            {
                using var stateResponse = await http.GetAsync($"{of.Prefix}/api/local/state", ct).ConfigureAwait(false);
                var stateBody = await LocalClientMessage.ReadAsync(http, stateResponse, LocalClientMessage.Has("agents"), ct).ConfigureAwait(false); // CB-2904
                if (await LocalClientMessage.NotServedAsync(stateResponse, ct).ConfigureAwait(false) is { } notServed)
                {
                    await error.WriteLineAsync(notServed).ConfigureAwait(false);
                    return 1;
                }

                if (Refused(stateResponse) is { } why)
                {
                    await error.WriteLineAsync(why).ConfigureAwait(false);
                    return 3;
                }

                stateResponse.EnsureSuccessStatusCode();
                using var state = JsonDocument.Parse(stateBody);
                handles.AddRange(state.RootElement.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("handle").GetString()!));
            }

            var sb = new StringBuilder();
            var further = string.Equals(of.Project, cfg.Project, StringComparison.OrdinalIgnoreCase)
                ? null : cfg.Projects.FirstOrDefault(p => string.Equals(p.Project, of.Project, StringComparison.OrdinalIgnoreCase));
            sb.Append(CultureInfo.InvariantCulture, $"project {(further is null ? cfg.Project : further.Project) ?? "-"} on {(further is null ? cfg.Server : further.Server) ?? "-"}\n");
            foreach (var h in handles)
            {
                var name = (of with { Handle = h }).ToString();
                using var reportResponse = await http.GetAsync($"{of.Prefix}/api/local/agents/{Uri.EscapeDataString(h)}/report", ct).ConfigureAwait(false);
                var report = await LocalClientMessage.ReadAsync(http, reportResponse,
                    r => LocalClientMessage.Has("report")(r) || LocalClientMessage.Has("mode")(r), ct).ConfigureAwait(false);
                if (Refused(reportResponse) is { } why)
                {
                    await error.WriteLineAsync(why).ConfigureAwait(false);
                    return 3;
                }

                if (await LocalClientMessage.NotServedAsync(reportResponse, ct).ConfigureAwait(false) is { } notServed)
                {
                    await error.WriteLineAsync($"{name}: {notServed}").ConfigureAwait(false);
                    return 1;
                }

                if (reportResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"\n{name}: not homed on this device\n");
                    continue;
                }

                reportResponse.EnsureSuccessStatusCode();
                using var runsResponse = await http.GetAsync($"{of.Prefix}/api/local/runs?handle={Uri.EscapeDataString(h)}", ct).ConfigureAwait(false);
                var runs = await LocalClientMessage.ReadAsync(http, runsResponse, r => r.ValueKind == JsonValueKind.Array, ct).ConfigureAwait(false);
                runsResponse.EnsureSuccessStatusCode();
                sb.Append('\n').Append(Format(name, report, runs));
            }

            await output.WriteAsync(sb.ToString()).ConfigureAwait(false);
            return 0;
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e, ct))
        {
            await error.WriteLineAsync(LocalClientMessage.NoAnswer(e, http)).ConfigureAwait(false); // CB-1638
            return LocalClientMessage.ExitCode;
        }
    }

    /// <summary>A 401/403 means the running client refused the CLI secret (an older client, or one restarted since), not that the agent is missing.</summary>
    private static string? Refused(HttpResponseMessage r) =>
        r.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
            ? $"the client refused the CLI secret ({(int)r.StatusCode}): restart coordboard-client and try again"
            : null;

    /// <summary>One agent's block: how it runs, the run going now and its last runs. Public for tests.</summary>
    public static string Format(string handle, string reportJson, string runsJson)
    {
        using var report = JsonDocument.Parse(reportJson);
        using var runs = JsonDocument.Parse(runsJson);
        // CB-559: GET /agents/{h}/report answers { report: {...}, runs: [...] }; the block is the inner report.
        var r = report.RootElement.TryGetProperty("report", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : report.RootElement;
        var mode = Str(r, "mode");
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{handle}: {ModeText(mode, Str(r, "app"))}\n");
        sb.Append(CultureInfo.InvariantCulture, $"  status {Str(r, "status") ?? "-"}{(Str(r, "statusReason") is { } why ? $" ({why})" : "")}\n");
        // CB-2919: an agent that gets no work, or works with older or wider rules, says so here too.
        if (r.TryGetProperty("canWork", out var can) && can.ValueKind == JsonValueKind.False)
        {
            sb.Append(CultureInfo.InvariantCulture, $"  gets no work: {Str(r, "cannotWorkReason") ?? "no reason given"}\n");
        }

        if (r.TryGetProperty("rulesNotice", out var notice) && notice.ValueKind == JsonValueKind.Object)
        {
            if (notice.TryGetProperty("waitsForYes", out var waits) && waits.ValueKind == JsonValueKind.True && can.ValueKind != JsonValueKind.False)
            {
                sb.Append(CultureInfo.InvariantCulture, $"  works with old rules, waits for your yes: run {Setup.WorkRules.ApproveCommand} in a terminal on this computer\n");
            }

            if (Str(notice, "wider") is { } wider)
            {
                sb.Append(CultureInfo.InvariantCulture, $"  may change files outside its work folder: {wider}\n");
            }
        }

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
