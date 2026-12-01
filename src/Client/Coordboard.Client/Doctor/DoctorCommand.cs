using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client.Doctor;

/// <summary>
/// <c>coordboard-client doctor [--fix] [--json]</c> (CB-368): asks the running client to check this device and prints the
/// findings, most severe first. <c>--fix</c> (CB-369) first applies the auto fixes on the client's own state, each verified,
/// and prints what it did. Exit code 0 = healthy, 1 = findings, 3 = the client is not running.
/// </summary>
public static class DoctorCommand
{
    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        var port = config.Current.Port;
        var secret = await CredentialStoreFactory.CreateForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync($"coordboard-client is not running on port {port.ToString(CultureInfo.InvariantCulture)}: start it first (the doctor runs inside it).").ConfigureAwait(false);
            return 3;
        }

        // CB-369 review: --fix verifies each fix with up to 3 doctor runs (each takes a process snapshot), so it gets longer.
        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = args.Contains("--fix") ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(1),
        };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        // CB-342: --project KEY checks another project this client serves; without it, the first project.
        var project = args.SkipWhile(a => a != "--project").Skip(1).FirstOrDefault();
        var prefix = project is null ? "" : "/projects/" + Uri.EscapeDataString(project);
        var fix = args.Contains("--fix");
        string json;
        try
        {
            if (fix)
            {
                using var resp = await http.PostAsync(prefix + "/api/local/doctor/fix", null, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            else
            {
                json = await http.GetStringAsync(prefix + "/api/local/doctor", ct).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException e)
        {
            await error.WriteLineAsync($"the client did not answer: {e.Message}").ConfigureAwait(false);
            return 3;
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
