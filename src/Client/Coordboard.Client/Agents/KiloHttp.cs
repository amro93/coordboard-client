using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Coordboard.Client.Agents;

/// <summary>CB-1968: adds the password of an agent's local <c>kilo serve</c> to each request; the only place that builds that header.</summary>
public sealed class KiloAuthHandler(string password, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly AuthenticationHeaderValue _header =
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"kilo:{password}")));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Headers.Authorization = _header;
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>CB-1968: the client's HTTP connection to an agent's local <c>kilo serve</c>.</summary>
public static class KiloHttp
{
    /// <param name="port">The server's port on this computer.</param>
    /// <param name="password">The session's server password.</param>
    /// <param name="timeout">For one request.</param>
    /// <param name="handler">A shared handler (tests); it is not disposed with the client.</param>
    public static HttpClient Client(int port, string password, TimeSpan timeout, HttpMessageHandler? handler = null) =>
        new(new KiloAuthHandler(password, handler ?? new HttpClientHandler()), disposeHandler: handler is null)
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}"),
            Timeout = timeout,
        };

    /// <summary>CB-2893: how often a <c>kilo serve</c> that was just started is asked whether it is up, a second apart.</summary>
    internal const int ReadyTries = 60;

    /// <summary>CB-2893: waits until the <c>kilo serve</c> just started on <paramref name="port"/> answers; false when it never does.</summary>
    /// <param name="port">The server's port on this computer.</param>
    /// <param name="ct">Ends the wait.</param>
    /// <param name="handler">A shared handler (tests); it is not disposed here.</param>
    /// <param name="clock">The clock of the pauses (tests).</param>
    public static async Task<bool> WaitReadyAsync(int port, CancellationToken ct, HttpMessageHandler? handler = null, TimeProvider? clock = null)
    {
        using var http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(2) };
        var url = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/session/status");
        for (var i = 0; i < ReadyTries; i++)
        {
            try
            {
                // The server answers 401 without the password: that too means it is up.
                using var res = await http.GetAsync(url, ct).ConfigureAwait(false);
                if (res.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized)
                {
                    return true;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                // not up yet
            }

            await Task.Delay(TimeSpan.FromSeconds(1), clock ?? TimeProvider.System, ct).ConfigureAwait(false);
        }

        return false;
    }
}
