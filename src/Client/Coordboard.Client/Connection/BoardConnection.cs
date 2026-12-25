namespace Coordboard.Client.Connection;

/// <summary>
/// CB-1966: where a project's board is and which organisation it belongs to. Read at each use, so a server or tenant set
/// while the client runs (the settings page, the first setup) is the one the next request sends with.
/// </summary>
public sealed record BoardAddress(Uri? Server, string? Project, string? Tenant)
{
    /// <summary>The address of a project's configuration; a server that is not an absolute URL is no board yet (null).</summary>
    public static BoardAddress From(string? server, string? project, string? tenant) =>
        new(Uri.TryCreate(server?.Trim(), UriKind.Absolute, out var uri) ? uri : null, project, tenant);
}

/// <summary>
/// CB-1966: adds the board tenant header (<c>tenant</c>, the name the board reads) to a request that goes to the board's
/// own host, and only there: a download from another host (Node.js) never carries it. A request that already names a
/// tenant keeps its own. The tenant is read at each request.
/// </summary>
public sealed class TenantHandler(Func<BoardAddress> address) : DelegatingHandler
{
    public const string HeaderName = "tenant";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = address();
        if (now.Server is { } board
            && request.RequestUri is { } target
            && string.Equals(target.Host, board.Host, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(now.Tenant)
            && !request.Headers.Contains(HeaderName))
        {
            request.Headers.TryAddWithoutValidation(HeaderName, now.Tenant.Trim());
        }

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// CB-1966: one connection per joined project. Its HTTP client is TenantHandler (this project's tenant, to this project's
/// board) over the shared primary handler (the connect timeout and keepalive). It does not add a token: the callers that
/// need one wrap it in <see cref="AuthHandler"/> themselves (HttpServerApi does), so the 401 rule runs once per request.
/// The client is built once and reused.
/// </summary>
public sealed class BoardConnection : IBoardConnection, IDisposable
{
    private readonly Func<BoardAddress> _address;
    private readonly HttpClient _http;
    private ConnectionHealth _health = new(ConnectionState.Unknown, null, null, null, null, false);

    public BoardConnection(Func<BoardAddress> address, ITokenProvider tokens, HttpMessageHandler primary)
    {
        _address = address ?? throw new ArgumentNullException(nameof(address));
        Tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        ArgumentNullException.ThrowIfNull(primary);

        var pipeline = new TenantHandler(address) { InnerHandler = primary };
        // No overall timeout: push streams stay open (the same as the shared client before, CB-1101).
        _http = new HttpClient(pipeline, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>A connection with fixed settings (tests and the one-off callers).</summary>
    public BoardConnection(Uri server, string project, string? tenant, ITokenProvider tokens, HttpMessageHandler primary)
        : this(() => new BoardAddress(server, project, tenant), tokens, primary)
    {
        ArgumentNullException.ThrowIfNull(server);
    }

    /// <summary>The board's address as it is now (the server is the local placeholder until one is set).</summary>
    public Uri Server => _address().Server ?? new Uri("https://localhost");

    public string Project => string.IsNullOrWhiteSpace(_address().Project) ? "-" : _address().Project!;

    public string? Tenant => string.IsNullOrWhiteSpace(_address().Tenant) ? null : _address().Tenant!.Trim();

    public string EnrolmentKey =>
        $"{Server.AbsoluteUri.TrimEnd('/').ToLowerInvariant()}/{Tenant?.ToLowerInvariant() ?? "-"}/{Project.ToUpperInvariant()}";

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
