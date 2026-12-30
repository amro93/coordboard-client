using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Setup;

namespace Coordboard.Client;

/// <summary>
/// CB-3224: <c>connect</c> while a client runs already. The running client makes the code (<see cref="DeviceConnect"/>);
/// this process only shows it and says how it ended, so no second client starts.
/// </summary>
public static class ConnectCommand
{
    public const string Path = "/api/local/connect";

    /// <summary>What to do with a running client from before CB-3224, which can't start a sign-in for another window.</summary>
    public const string OlderClient =
        "The client that runs is an older build and can't make a new code for this window. If this computer is not connected yet: " +
        "press Ctrl+C in the client's window, then run the same connect command again.";

    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);

    public static async Task<int> ExecuteAsync(ConnectRequest request, ConfigStore config, ICredentialVault vault, TextWriter output, TextWriter error,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(vault);
        var port = config.LocalPort;
        if (await vault.GetStringAsync(CredentialKeys.CliSecret(port), ct).ConfigureAwait(false) is not { } secret)
        {
            await error.WriteLineAsync(await LocalClientMessage.NoKeyAsync(port, credentials: vault, ct: ct).ConfigureAwait(false)).ConfigureAwait(false);
            return LocalClientMessage.ExitCode;
        }

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = TimeSpan.FromMinutes(2),
        };
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        return await RunAsync(http, request, output, error, ct: ct).ConfigureAwait(false);
    }

    /// <summary>Asks the running client through <paramref name="http"/> (CLI secret already set). Internal for tests.</summary>
    internal static async Task<int> RunAsync(HttpClient http, ConnectRequest request, TextWriter output, TextWriter error,
        Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken ct = default)
    {
        try
        {
            using var asked = await http.PostAsJsonAsync(new Uri(Path, UriKind.Relative), request, ct).ConfigureAwait(false);
            var body = await LocalClientMessage.ReadAsync(http, asked, Progress, ct).ConfigureAwait(false); // CB-2904
            if (asked.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                await error.WriteLineAsync(OlderClient).ConfigureAwait(false);
                return 1;
            }

            asked.EnsureSuccessStatusCode();
            var progress = Read(body);
            if (progress.Reused)
            {
                await output.WriteLineAsync(progress.Way == ConnectWays.Browser ? "The page from before is still open:" : "The code from before is still valid:").ConfigureAwait(false);
            }

            var shown = await ShowAsync(progress, output, error).ConfigureAwait(false);
            while (progress.State == DeviceConnect.Waiting)
            {
                await (delay ?? Task.Delay)(PollEvery, ct).ConfigureAwait(false);
                using var answer = await http.GetAsync(new Uri($"{Path}/{progress.Id}?from={shown.ToString(CultureInfo.InvariantCulture)}", UriKind.Relative), ct).ConfigureAwait(false);
                body = await LocalClientMessage.ReadAsync(http, answer, Progress, ct).ConfigureAwait(false);
                if (answer.StatusCode == HttpStatusCode.NotFound)
                {
                    await error.WriteLineAsync("A later connect took this one's place: go on with what it printed.").ConfigureAwait(false);
                    return 1;
                }

                answer.EnsureSuccessStatusCode();
                progress = Read(body);
                shown += await ShowAsync(progress, output, error).ConfigureAwait(false);
            }

            return progress.State == DeviceConnect.Connected ? 0 : 1;
        }
        catch (Exception e) when (LocalClientMessage.IsNoAnswer(e, ct))
        {
            await error.WriteLineAsync(LocalClientMessage.NoAnswer(e, http)).ConfigureAwait(false);
            return LocalClientMessage.ExitCode;
        }
    }

    private static readonly Func<JsonElement, bool> Progress = LocalClientMessage.Has("id", "state", "lines");

    private static ConnectProgress Read(string body) =>
        JsonSerializer.Deserialize<ConnectProgress>(body, JsonSerializerOptions.Web)
        ?? throw new HttpRequestException("the client sent an empty answer");

    private static async Task<int> ShowAsync(ConnectProgress progress, TextWriter output, TextWriter error)
    {
        foreach (var line in progress.Lines)
        {
            await (line.Error ? error : output).WriteLineAsync(ConnectProgress.InTerminal(line, progress.CodeOver)).ConfigureAwait(false);
        }

        return progress.Lines.Count;
    }
}
