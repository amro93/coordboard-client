using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client.Doctor;

/// <summary>
/// <c>coordboard-client doctor [--fix [--yes]] [--json]</c> (CB-368): asks the running client to check this device and prints the
/// findings, most severe first. <c>--fix</c> (CB-369) first applies the auto fixes on the client's own state, each verified,
/// and prints what it did. Exit code 0 = healthy, 1 = findings, 3 = the client is not running.
/// </summary>
public static class DoctorCommand
{
    private const string Why = "the doctor runs inside it";

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error, CancellationToken ct = default,
        ICredentialVault? credentials = null)
    {
        credentials ??= CredentialVault.ForCurrentOs();
        var port = config.LocalPort;
        var secret = await credentials.GetStringAsync(CredentialKeys.CliSecret(port), ct).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync(await LocalClientMessage.NoKeyAsync(port, Why, credentials, ct: ct).ConfigureAwait(false)).ConfigureAwait(false);
            return LocalClientMessage.ExitCode;
        }

        // CB-369 review: --fix verifies each fix with up to 3 doctor runs (each takes a process snapshot), so it gets longer.
        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = args.Contains("--fix") ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(1),
        };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        return await RunAsync(http, args, output, error, ct).ConfigureAwait(false);
    }

    /// <summary>Asks the running client through <paramref name="http"/> (CLI secret already set). Internal for tests.</summary>
    internal static async Task<int> RunAsync(HttpClient http, string[] args, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        // CB-342: --project KEY checks another project this client serves; without it, the first project.
        var project = args.SkipWhile(a => a != "--project").Skip(1).FirstOrDefault();
        var prefix = project is null ? "" : "/projects/" + Uri.EscapeDataString(project);
        if (args.FirstOrDefault() == "restart")
        {
            return await RestartAsync(http, project, args, output, error, ct).ConfigureAwait(false);
        }

        var fix = args.Contains("--fix");
        string json;
        try
        {
            if (fix)
            {
                // CB-697: --yes also runs the confirm fixes the client has (it edits another app's settings).
                using var resp = await http.PostAsync(prefix + "/api/local/doctor/fix" + (args.Contains("--yes") ? "?confirm=true" : ""), null, ct).ConfigureAwait(false);
                json = await LocalClientMessage.ReadAsync(http, resp, LocalClientMessage.Has("results", "after"), ct).ConfigureAwait(false); // CB-2904
                resp.EnsureSuccessStatusCode();
            }
            else
            {
                using var resp = await http.GetAsync(prefix + "/api/local/doctor", ct).ConfigureAwait(false);
                json = await LocalClientMessage.ReadAsync(http, resp, LocalClientMessage.Has("findings", "at", "processes"), ct).ConfigureAwait(false); // CB-2904
                resp.EnsureSuccessStatusCode();
            }
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e, ct))
        {
            await error.WriteLineAsync(LocalClientMessage.NoAnswer(e, http, Why)).ConfigureAwait(false); // CB-1638
            return LocalClientMessage.ExitCode;
        }

        if (args.Contains("--json"))
        {
            await output.WriteLineAsync(json).ConfigureAwait(false);
            return Healthy(fix ? After(json) : json) ? 0 : 1;
        }

        if (fix)
        {
            await output.WriteLineAsync(FormatFix(json)).ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
            json = After(json);
        }

        await output.WriteLineAsync(Format(json)).ConfigureAwait(false);
        return Healthy(json) ? 0 : 1;
    }

    /// <summary>
    /// CB-370: <c>doctor restart &lt;handle | PROJECT/handle&gt; [--project KEY] [--yes] [--pid N]</c>. Exit code 0 = restarted, 2 = needs --yes (nothing
    /// done), 1 = refused, failed or not verified, 3 = the client did not answer.
    /// </summary>
    private static async Task<int> RestartAsync(HttpClient http, string? project, string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        // CB-4318: PROJECT/handle as in run, mcp and link: the doctor's own advice names an agent of a further project so.
        var agent = AgentAddress.From(StatusCommand.HandleArg([.. args.Skip(1)], "--pid"), project, out var problem);
        if (agent is null || problem is not null)
        {
            await error.WriteLineAsync(problem ?? "usage: coordboard-client doctor restart <handle | PROJECT/handle> [--project KEY] [--yes] [--pid N]").ConfigureAwait(false);
            return 1;
        }

        int? pid = args.SkipWhile(a => a != "--pid").Skip(1).FirstOrDefault() is { } p && int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        http.Timeout = TimeSpan.FromMinutes(3); // stop, start and up to a minute of waiting for the attach
        string json;
        try
        {
            using var resp = await http.PostAsJsonAsync($"{agent.Prefix}/api/local/agents/{Uri.EscapeDataString(agent.Handle)}/restart",
                new { confirm = args.Contains("--yes"), pid }, ct).ConfigureAwait(false);
            json = await LocalClientMessage.ReadAsync(http, resp, LocalClientMessage.Has("outcome"), ct).ConfigureAwait(false); // CB-2904
            if (await LocalClientMessage.NotServedAsync(resp, ct).ConfigureAwait(false) is { } notServed)
            {
                await error.WriteLineAsync($"doctor restart {agent}: {notServed}").ConfigureAwait(false);
                return 1;
            }

            resp.EnsureSuccessStatusCode();
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e, ct))
        {
            await error.WriteLineAsync(LocalClientMessage.NoAnswer(e, http, Why)).ConfigureAwait(false); // CB-1638
            return LocalClientMessage.ExitCode;
        }

        if (args.Contains("--json"))
        {
            await output.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            await output.WriteLineAsync(FormatRestart(json, agent.ToString())).ConfigureAwait(false);
        }

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("outcome").GetString() switch
        {
            RestartOutcomes.Restarted => 0,
            RestartOutcomes.NeedsConfirm => 2,
            _ => 1,
        };
    }

    /// <summary>A restart result as text, for the agent as it was named. Public for tests.</summary>
    public static string FormatRestart(string json, string? agent = null)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return $"doctor restart {agent ?? S("handle")}: {S("outcome")}: {S("detail")}";
    }

    /// <summary>The doctor report after the fixes (the "after" of a fix report).</summary>
    private static string After(string fixJson)
    {
        using var doc = JsonDocument.Parse(fixJson);
        return doc.RootElement.GetProperty("after").GetRawText();
    }

    /// <summary>What --fix did, one line per finding. Public for tests.</summary>
    public static string FormatFix(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var results = doc.RootElement.GetProperty("results");
        var lines = new List<string> { $"doctor --fix: {results.GetArrayLength().ToString(CultureInfo.InvariantCulture)} finding(s) looked at" };
        foreach (var r in results.EnumerateArray())
        {
            string S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            lines.Add($"  {S("outcome"),-9} {S("id")}: {S("detail")}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static bool Healthy(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("findings").GetArrayLength() == 0;
    }

    /// <summary>The report as text. Public for tests.</summary>
    public static string Format(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var findings = root.GetProperty("findings");
        var lines = new List<string>
        {
            $"doctor {root.GetProperty("at").GetDateTimeOffset():u}: {findings.GetArrayLength().ToString(CultureInfo.InvariantCulture)} finding(s), {root.GetProperty("processes").GetInt32().ToString(CultureInfo.InvariantCulture)} processes seen",
        };
        if (findings.GetArrayLength() == 0)
        {
            lines.Add("healthy: nothing to fix");
        }

        foreach (var f in findings.EnumerateArray())
        {
            string S(string name) => f.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            lines.Add("");
            lines.Add($"[{S("severity").ToUpperInvariant()}] {S("title")}{(S("card") is { Length: > 0 } card ? $"  ({card})" : "")}");
            lines.Add($"  evidence: {S("evidence")}");
            lines.Add($"  fix ({S("fixKind")}): {S("fix")}");
        }

        return string.Join(Environment.NewLine, lines);
    }
}
