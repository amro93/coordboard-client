using System.Net;
using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Config;
using Coordboard.Client.Security;

namespace Coordboard.Client.Local;

/// <summary>
/// Local admin secret. The console prints <c>http://127.0.0.1:7788/auth?t=…</c>; opening it sets an HttpOnly,
/// SameSite=Strict cookie that the local API requires. The secret is kept in the OS credential store (never a file),
/// so the link and an open page keep working across restarts. A second, per-boot secret lets
/// <c>coordboard-client run</c> attach.
/// </summary>
public sealed class LocalAdmin
{
    public const string CookieName = "coordboard_admin";
    public const string CliHeader = "X-Coordboard-Cli";

    public LocalAdmin(string? secret = null, string? cliSecret = null)
    {
        Secret = secret ?? Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        CliSecret = cliSecret ?? Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
    }

    public string Secret { get; }

    /// <summary>The page secret alone, created and stored on first use: for the link a second start prints.</summary>
    public static async Task<string> LoadOrCreatePageSecretAsync(ICredentialVault vault, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vault);
        if (await vault.GetStringAsync(CredentialKeys.PageSecret, ct).ConfigureAwait(false) is { Length: > 0 } saved)
        {
            return saved;
        }

        var secret = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        await vault.SetStringAsync(CredentialKeys.PageSecret, secret, ct).ConfigureAwait(false);
        await vault.SetStringAsync(CredentialKeys.CliSecret(7788), secret, ct).ConfigureAwait(false);
        return secret;
    }

    /// <summary>The page secret and the CLI secret of the client on <paramref name="port"/>, created and stored on first use.</summary>
    public static async Task<LocalAdmin> LoadOrCreateAsync(ICredentialVault vault, int port, CancellationToken ct = default)
    {
        var page = await LoadOrCreatePageSecretAsync(vault, ct).ConfigureAwait(false);
        var savedCli = await vault.GetStringAsync(CredentialKeys.CliSecret(port), ct).ConfigureAwait(false);
        var admin = new LocalAdmin(page, string.IsNullOrEmpty(savedCli) ? null : savedCli);
        // Also when it was found under one name only: it is stored under both for one release.
        await vault.SetStringAsync(CredentialKeys.CliSecret(port), admin.CliSecret, ct).ConfigureAwait(false);
        return admin;
    }

    /// <summary>The per-agent local MCP secret from the credential store, created and stored on first use (CB-334).</summary>
    public static async Task<string> LoadOrCreateAgentMcpSecretAsync(ICredentialVault store, string handle, CancellationToken ct = default, string? enrolment = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        var key = CredentialKeys.AgentMcpSecret(handle, enrolment);
        var saved = await store.GetStringAsync(key, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(saved))
        {
            return saved;
        }

        var secret = "cbs_" + Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        await store.SetStringAsync(key, secret, ct).ConfigureAwait(false);
        return secret;
    }

    public string CliSecret { get; }

    public string SignInLink(int port) => $"http://127.0.0.1:{port}/auth?t={Secret}";

    public bool IsAdmin(HttpRequest request) =>
        request.Cookies.TryGetValue(CookieName, out var v) && Equal(v, Secret);

    public bool IsCli(HttpRequest request) =>
        request.Headers.TryGetValue(CliHeader, out var v) && Equal(v.ToString(), CliSecret);

    public static bool Equal(string? a, string b) =>
        a is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>
    /// Loopback-only guard for every request: the peer must be loopback and the Host header must be
    /// 127.0.0.1 / localhost (stops DNS-rebinding pages from reaching the API). Unsafe methods with an
    /// Origin header must come from this same origin.
    /// </summary>
    public static bool IsLocalRequest(HttpContext ctx, ConfigStore config, out string? reason)
    {
        reason = null;
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote is not null && !IPAddress.IsLoopback(remote))
        {
            reason = "loopback only";
            return false;
        }

        var host = ctx.Request.Host.Host;
        if (!string.IsNullOrEmpty(host) && host is not ("127.0.0.1" or "localhost" or "[::1]" or "::1"))
        {
            reason = "unexpected Host header";
            return false;
        }

        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
            && ctx.Request.Headers.Origin.ToString() is { Length: > 0 } origin
            && !IsOwnOrigin(origin, config.Current.Port))
        {
            reason = "cross-origin request refused";
            return false;
        }

        return true;
    }

    private static bool IsOwnOrigin(string origin, int port) =>
        origin == $"http://127.0.0.1:{port}" || origin == $"http://localhost:{port}";
}
