using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Security;
using Coordboard.Client.Setup;

namespace Coordboard.Client;

/// <summary>
/// CB-1638: the one line a terminal command prints when the running client can't be asked. A client that ran before leaves
/// its CLI secret behind, so a command finds out only at the call that nothing listens; several ended there with a stack trace.
/// </summary>
public static class LocalClientMessage
{
    /// <summary>The exit code of a command that needs the running client and doesn't get an answer.</summary>
    public const int ExitCode = 3;

    /// <param name="port">The port of client.json.</param>
    /// <param name="why">What the command needs the running client for; null: nothing to add.</param>
    public static string NotRunning(int port, string? why = null) =>
        $"coordboard-client is not running on port {port.ToString(CultureInfo.InvariantCulture)}: start it first{(why is null ? "" : $" ({why})")}.";

    /// <summary>
    /// CB-2708: the line for a command that found no CLI secret. A client that stopped has removed it, but it is also missing
    /// in a terminal that can't open the keyring (over ssh, in cron, with docker exec) while the client runs, so the port is
    /// asked first: <see cref="NotRunning"/> only when nothing listens there.
    /// </summary>
    public static async Task<string> NoKeyAsync(int port, string? why = null, ICredentialVault? credentials = null, bool? linux = null, CancellationToken ct = default)
    {
        if (await PortOption.IsCoordboardClientAsync(port, ct).ConfigureAwait(false))
        {
            return KeyNotReadable(port, (credentials ?? CredentialVault.ForCurrentOs()).StoreName, linux ?? OperatingSystem.IsLinux());
        }

        return PortOption.IsFree(port)
            ? NotRunning(port, why)
            : $"something listens on port {port.ToString(CultureInfo.InvariantCulture)} but does not answer as coordboard-client: if the client is just starting, try again in a moment; else another program uses the port.";
    }

    /// <summary>The client runs, this terminal can't read its key: what to do instead of starting a second client.</summary>
    private static string KeyNotReadable(int port, string store, bool linux) =>
        $"coordboard-client is running on port {port.ToString(CultureInfo.InvariantCulture)}, but its key can't be read from the keyring ({store}) in this terminal. Do not start a second client. "
        + (linux
            ? $"Take over the message bus of the running client, then run the command again:{Environment.NewLine}  {TakeBus}{Environment.NewLine}"
              + "If that does not help, unlock the keyring, and use the account the client runs under."
            : "Unlock the keyring, and use the account the client runs under, then run the command again.");

    /// <summary>The same line as in the user guide. The kernel cuts a process name to 15 characters.</summary>
    internal const string TakeBus = "export $(tr '\\0' '\\n' < /proc/$(pgrep -o -x coordboard-clie)/environ | grep ^DBUS_SESSION_BUS_ADDRESS=)";

    /// <summary>How the client answers (404) a call under /projects/{key} for a project it does not serve; the key follows.</summary>
    internal const string NotServed = "This client does not serve project";

    /// <summary>CB-4318: that answer's sentence, or null for any other answer (an unknown agent is a 404 too).</summary>
    internal static async Task<string?> NotServedAsync(HttpResponseMessage response, CancellationToken ct = default)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.NotFound) return null;
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String
                && detail.GetString() is { } text && text.StartsWith(NotServed, StringComparison.Ordinal) ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a call to the running client failed on the way, so <see cref="NoAnswer"/> says why.</summary>
    public static bool IsNoAnswer(Exception e, CancellationToken ct = default) =>
        e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested);

    /// <summary>
    /// Nothing listens: <see cref="NotRunning"/>. Anything else (the client stopped in the middle, answered with an error or
    /// took too long) is named as it is: to start it again would be the wrong advice.
    /// </summary>
    public static string NoAnswer(Exception e, HttpClient http, string? why = null)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(http);
        return e switch
        {
            HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => NotRunning(http.BaseAddress!.Port, why),
            TaskCanceledException => $"the client did not answer within {http.Timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s",
            _ => $"the client did not answer: {e.Message}",
        };
    }
}
