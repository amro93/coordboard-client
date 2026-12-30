using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client;

/// <summary>
/// CB-655: <c>coordboard-client cli set-path &lt;cli&gt; &lt;path&gt;</c>, <c>cli clear-path &lt;cli&gt;</c> and <c>cli
/// status</c>. A path is saved only after it runs <c>--version</c>; clearing it falls back to PATH. CB-656 adds
/// <c>cli install &lt;cli&gt;</c>, which the running client does after the PO approves on the board.
/// </summary>
public static class CliCommand
{
    private const string Usage = "usage: coordboard-client cli set-path <cli> <path> | cli clear-path <cli> | cli install <cli> | cli status";

    public static async Task<int> ExecuteAsync(string[] args, ConfigStore config, TextWriter output, TextWriter error)
    {
        var action = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "";
        if (args.Length < 2 && action != "status") // the only one that names no app
        {
            error.WriteLine(Usage);
            return 2;
        }

        var name = args.Length > 1 ? args[1].Trim() : "";
        if (action == "install")
        {
            return await InstallAsync(name, config, output, error).ConfigureAwait(false);
        }

        var registry = new AgentCliRegistry([new ClaudeCodeCli(), new KiloCli(), new AntigravityCli()],
            configuredPath: n => config.Current.AgentClis.TryGetValue(n, out var p) ? p.Path : null);
        var paths = new CliPathService(config, registry, new SystemProcessRunner());
        switch (action)
        {
            case "set-path":
                if (args.Length < 3)
                {
                    error.WriteLine("usage: coordboard-client cli set-path <cli> <path>");
                    return 2;
                }

                try
                {
                    var status = await paths.SetAsync(name, args[2]).ConfigureAwait(false);
                    output.WriteLine($"{status.Name}: {status.Path} ({status.Version}) - using the setting");
                    return 0;
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    error.WriteLine($"refused, nothing saved: {e.Message}");
                    return 1;
                }

            case "clear-path":
                paths.Clear(name);
                output.WriteLine($"{name}: path cleared; PATH/detection is used");
                return 0;

            case "status":
                var statuses = (await registry.CheckAllAsync().ConfigureAwait(false))
                    .Concat(await registry.CheckRecipesAsync().ConfigureAwait(false));
                foreach (var status in statuses)
                {
                    output.WriteLine($"{status.Name}: {(status.Available ? "found" : "missing")} {status.Path ?? "-"} {status.Version ?? ""} ({(status.Source ?? "detected")})");
                }

                return 0;

            default:
                error.WriteLine(Usage);
                return 2;
        }
    }

    private const string InstallWhy = "the PO's approval and the install run through it";

    /// <summary>CB-656: the running client installs it (it holds the board connection and asks the PO's approval).</summary>
    private static async Task<int> InstallAsync(string name, ConfigStore config, TextWriter output, TextWriter error)
    {
        var port = config.LocalPort;
        var secret = await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port)).ConfigureAwait(false);
        if (secret is null)
        {
            await error.WriteLineAsync(await LocalClientMessage.NoKeyAsync(port, InstallWhy).ConfigureAwait(false)).ConfigureAwait(false);
            return LocalClientMessage.ExitCode;
        }

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = TimeSpan.FromMinutes(15),
        };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        return await InstallAsync(http, name, output, error).ConfigureAwait(false);
    }

    /// <summary>Asks the running client through <paramref name="http"/> (CLI secret already set). Internal for tests.</summary>
    internal static async Task<int> InstallAsync(HttpClient http, string name, TextWriter output, TextWriter error)
    {
        try
        {
            return await AskInstallAsync(http, name, output, error).ConfigureAwait(false);
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e))
        {
            await error.WriteLineAsync(LocalClientMessage.NoAnswer(e, http, InstallWhy)).ConfigureAwait(false); // CB-1638
            return LocalClientMessage.ExitCode;
        }
    }

    private static async Task<int> AskInstallAsync(HttpClient http, string name, TextWriter output, TextWriter error)
    {
        using var resp = await http.PostAsync($"/api/local/clis/{Uri.EscapeDataString(name)}/install", null).ConfigureAwait(false);
        var body = await LocalClientMessage.ReadAsync(http, resp, LocalClientMessage.Has("outcome")).ConfigureAwait(false); // CB-2904
        if (!resp.IsSuccessStatusCode)
        {
            await error.WriteLineAsync($"install could not start: {body}").ConfigureAwait(false);
            return 1;
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var outcome = root.TryGetProperty("outcome", out var o) ? o.GetString() : null;
        await output.WriteLineAsync(root.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "").ConfigureAwait(false);
        if (root.TryGetProperty("signIn", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } hint)
        {
            await output.WriteLineAsync(hint).ConfigureAwait(false);
        }

        return outcome is "installed" or "already-available" ? 0 : 1;
    }
}