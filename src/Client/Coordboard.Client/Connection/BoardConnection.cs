namespace Coordboard.Client.Connection;

/// <summary>
/// CB-1966: adds the board tenant header (<c>tenant</c>, the name the board reads) to every request of a connection, also
/// to those that carry no <see cref="BoardAuth"/> (the MCP proxy's). A request that already names a tenant keeps its own.
/// </summary>
public sealed class TenantHandler(string? tenant) : DelegatingHandler
{
    public const string HeaderName = "tenant";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrWhiteSpace(tenant) && !request.Headers.Contains(HeaderName))
        {
            request.Headers.TryAddWithoutValidation(HeaderName, tenant.Trim());
        }

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// CB-1966: one connection per joined project. Its pipeline is AuthHandler (the project's token), then TenantHandler (the
/// project's tenant), then the shared primary handler (the connect timeout and keepalive). The <see cref="HttpClient"/> is
/// built once and reused, so no call opens a client of its own.
/// </summary>
public sealed class BoardConnection : IBoardConnection, IDisposable
{
    private readonly HttpClient _http;
    private ConnectionHealth _health = new(ConnectionState.Unknown, null, null, null, null, false);

    public BoardConnection(Uri server, string project, string? tenant, ITokenProvider tokens, HttpMessageHandler primary)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(primary);

        Server = server;
        Project = project;
        Tenant = string.IsNullOrWhiteSpace(tenant) ? null : tenant.Trim();
        Tokens = tokens;
        EnrolmentKey = $"{server.AbsoluteUri.TrimEnd('/').ToLowerInvariant()}/{Tenant?.ToLowerInvariant() ?? "-"}/{project.ToUpperInvariant()}";

        var pipeline = new AuthHandler(tokens)
        {
            InnerHandler = new TenantHandler(Tenant) { InnerHandler = primary },
        };
        // No overall timeout: push streams stay open (the same as the shared client before, CB-1101).
        _http = new HttpClient(pipeline, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string EnrolmentKey { get; }

    public Uri Server { get; }

    public string Project { get; }

    public string? Tenant { get; }

    public HttpClient Http => _http;

    public ITokenProvider Tokens { get; }

    public ConnectionHealth Health => _health;

    public event EventHandler<ConnectionHealth>? HealthChanged;

    /// <summary>Records the connection's one health and tells the listeners (status and doctor read it from here).</summary>
    public void Report(ConnectionHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);
        _health = health;
        HealthChanged?.Invoke(this, health);
    }

    public void Dispose() => _http.Dispose();
}
