using System.Globalization;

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
