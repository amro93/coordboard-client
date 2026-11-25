using System.Net;
using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Config;
using Coordboard.Client.Security;

namespace Coordboard.Client.Local;

/// <summary>
/// Per-boot local admin secret. The console prints <c>http://127.0.0.1:7788/auth?t=…</c>; opening it
/// sets an HttpOnly, SameSite=Strict cookie that the local API requires. A second per-boot secret
/// (kept in the OS credential store, never a file) lets <c>coordboard-client run</c> attach.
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
