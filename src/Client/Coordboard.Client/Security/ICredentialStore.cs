using System.Collections.Concurrent;
using System.Text;

namespace Coordboard.Client.Security;

/// <summary>
/// The OS credential store (Windows Credential Manager, macOS Keychain, Linux Secret Service).
/// Holds the refresh token and the device private key; nothing secret is ever written to a file.
/// </summary>
public interface ICredentialStore
{
    /// <summary>Human-readable name of the backing store (shown in the local UI).</summary>
    string Name { get; }

    Task<byte[]?> GetAsync(string key, CancellationToken ct = default);

    Task SetAsync(string key, byte[] secret, CancellationToken ct = default);

    Task<bool> DeleteAsync(string key, CancellationToken ct = default);
}

public static class CredentialStoreExtensions
{
    public static async Task<string?> GetStringAsync(this ICredentialStore store, string key, CancellationToken ct = default)
    {
        var bytes = await store.GetAsync(key, ct);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public static Task SetStringAsync(this ICredentialStore store, string key, string value, CancellationToken ct = default) =>
        store.SetAsync(key, Encoding.UTF8.GetBytes(value), ct);
}

/// <summary>Credential names. One device key per (server, project): one enrolment = one project (SOP 04).</summary>
public static class CredentialKeys
{
    /// <summary>The sign-in of the first project, or (CB-342) of another project: each extra enrolment signs in on its own.</summary>
    public static string RefreshToken(Uri server, string? enrolment = null) =>
        enrolment is null ? $"coordboard/{server.Authority}/refresh-token" : $"coordboard/enrolment/{Scrub(enrolment)}/refresh-token";

    public static string DeviceKey(Uri server, string project) => $"coordboard/{server.Authority}/{project}/device-key";

    /// <summary>
    /// CB-676: a client merge credential (the push token) for one project handle. The board stores only the handle; this
    /// secret never leaves the device, is never in client.json, argv or an agent's environment.
    /// </summary>
    public static string MergeCredential(string project, string handle) => $"merge-cred:{project.ToUpperInvariant()}:{handle}";

    public static string CliSecret(int port) => $"coordboard/local/{port}/cli-secret";

    /// <summary>CB-545: the server password of an agent's live Kilo session (per project, since handles repeat across projects).</summary>
    public static string KiloSessionPassword(string project, string handle) => $"coordboard/local/kilo-session/{project}/{handle}";

    /// <summary>An agent's local MCP secret; (CB-342) another project's agents have their own, since handles repeat across projects.</summary>
    public static string AgentMcpSecret(string handle, string? enrolment = null) =>
        enrolment is null ? $"coordboard/local/agent-mcp-secret/{handle}" : $"coordboard/local/{Scrub(enrolment)}/agent-mcp-secret/{handle}";

    // An enrolment key ("https://board/tenant/PROJECT") as one credential-name segment.
    private static string Scrub(string enrolment) =>
        new([.. enrolment.Replace("https://", "", StringComparison.OrdinalIgnoreCase).Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_')]);
}

/// <summary>Process-memory store for tests (and as a last resort when no OS store exists).</summary>
public sealed class InMemoryCredentialStore : ICredentialStore
{
    private readonly ConcurrentDictionary<string, byte[]> _items = new(StringComparer.Ordinal);

    public string Name => "in-memory";

    public IReadOnlyCollection<string> Keys => _items.Keys.ToList();

    public Task<byte[]?> GetAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(_items.TryGetValue(key, out var v) ? (byte[])v.Clone() : null);

    public Task SetAsync(string key, byte[] secret, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        _items[key] = (byte[])secret.Clone();
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(_items.TryRemove(key, out _));
}

public static class CredentialStoreFactory
{
    public static ICredentialStore CreateForCurrentOs()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsCredentialStore();
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacKeychainCredentialStore(new SystemCommandRunner());
        }

        if (OperatingSystem.IsLinux())
        {
            return new SecretToolCredentialStore(new SystemCommandRunner());
        }

        throw new PlatformNotSupportedException("No OS credential store is supported on this platform.");
    }
}
