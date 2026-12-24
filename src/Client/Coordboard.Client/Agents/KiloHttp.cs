using System.Globalization;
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
            DefaultRequestHeaders = { Authorization = new AuthenticationHeaderValue("Basic", password) },
        };
}
