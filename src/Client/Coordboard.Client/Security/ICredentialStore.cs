using System.Collections.Concurrent;
using System.Text;

namespace Coordboard.Client.Security;

/// <summary>
/// The OS credential store (Windows Credential Manager, macOS Keychain, Linux Secret Service).
/// Holds the refresh token and the device private key; nothing secret is ever written to a file. CB-1968: only
/// <see cref="CredentialVault"/> uses it.
/// </summary>
public interface ICredentialStore
{
    /// <summary>Human-readable name of the backing store (shown in the local UI).</summary>
    string Name { get; }

    /// <summary>CB-1255: what this store needs on this computer, named when <see cref="CredentialStoreHealth"/> finds it unusable.</summary>
    string Requirements => "the OS credential store";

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

/// <summary>
/// Credential names. One device key per (server, project): one enrolment = one project (SOP 04). CB-1968: every name has
/// one form, <c>coordboard/{scope}/{kind}/{id}</c>, and knows the name older clients gave the same secret.
/// </summary>
public static class CredentialKeys
{
    /// <summary>
    /// The sign-in of the first project, or (CB-342) of another project: each extra enrolment signs in on its own. The first
    /// one belongs to the board, because the person signs in before choosing a project.
    /// </summary>
    public static CredentialName RefreshToken(Uri server, string? enrolment = null) =>
        enrolment is null
            ? Of(CredentialKind.RefreshToken, server.Authority, "-", $"coordboard/{server.Authority}/refresh-token")
            : Of(CredentialKind.RefreshToken, enrolment, "-", $"coordboard/enrolment/{Scrub(enrolment)}/refresh-token");

    public static CredentialName DeviceKey(Uri server, string project) =>
        Of(CredentialKind.DeviceKey, $"{server.Authority}/{project.ToUpperInvariant()}", "-", $"coordboard/{server.Authority}/{project}/device-key");

    /// <summary>
    /// CB-676: a client merge credential (the push token) for one project handle. The board stores only the handle; this
    /// secret never leaves the device, is never in client.json, argv or an agent's environment.
    /// </summary>
    public static CredentialName MergeCredential(string project, string handle) =>
        Of(CredentialKind.MergeCredential, Local(project), handle, $"merge-cred:{project.ToUpperInvariant()}:{handle}");

    /// <summary>The commands' secret for the client on <paramref name="port"/>, new at each start.</summary>
    public static CredentialName CliSecret(int port)
    {
        var id = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Of(CredentialKind.CliSecret, LocalScope, id, $"coordboard/local/{id}/cli-secret", keepsOldName: false);
    }

    /// <summary>The local page's sign-in secret (one per user of this computer).</summary>
    public static CredentialName PageSecret { get; } = Of(CredentialKind.PageSecret, LocalScope, "-", "local-admin-secret");

    /// <summary>CB-545: the server password of an agent's live Kilo session (per project, since handles repeat across projects).</summary>
    public static CredentialName KiloSessionPassword(string project, string handle) =>
        Of(CredentialKind.KiloPassword, Local(project), handle, $"coordboard/local/kilo-session/{project}/{handle}");

    /// <summary>An agent's local MCP secret; (CB-342) another project's agents have their own, since handles repeat across projects.</summary>
    public static CredentialName AgentMcpSecret(string handle, string? enrolment = null) =>
        Of(CredentialKind.AgentSecret, enrolment ?? LocalScope, handle,
            enrolment is null ? $"coordboard/local/agent-mcp-secret/{handle}" : $"coordboard/local/{Scrub(enrolment)}/agent-mcp-secret/{handle}");

    private const string LocalScope = "local";

    private static string Local(string project) => $"{LocalScope}/{project.ToUpperInvariant()}";

    private static CredentialName Of(CredentialKind kind, string scope, string id, string oldName, bool keepsOldName = false) =>
        new(kind, $"coordboard/{Scrub(scope)}/{Segment(kind)}/{Uri.EscapeDataString(id)}", oldName, keepsOldName);

    private static string Segment(CredentialKind kind) => kind switch
    {
        CredentialKind.DeviceKey => "device-key",
        CredentialKind.RefreshToken => "refresh-token",
        CredentialKind.AgentSecret => "agent-secret",
        CredentialKind.MergeCredential => "merge-credential",
        CredentialKind.CliSecret => "cli-secret",
        CredentialKind.PageSecret => "page-secret",
        CredentialKind.KiloPassword => "kilo-password",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown credential kind"),
    };

    // An enrolment key ("https://board/tenant/PROJECT") as one credential-name segment.
    private static string Scrub(string scope) =>
        new([.. scope.Replace("https://", "", StringComparison.OrdinalIgnoreCase).Replace("http://", "", StringComparison.OrdinalIgnoreCase)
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
    private static readonly Lazy<ICredentialStore> Current = new(CreateNew);

    /// <summary>CB-1255: the store of this OS, one instance per process, shared by the client and every command.</summary>
    public static ICredentialStore CreateForCurrentOs() => Current.Value;

    private static ICredentialStore CreateNew()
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

/// <summary>
/// CB-1255: checked before the client starts, on the store it will use: saves, reads back and deletes a test secret. A
/// missing helper CLI, a locked or unreachable keyring, or one that does not answer becomes one message that says what to
/// do, instead of an unhandled exception on the first key write.
/// </summary>
public static class CredentialStoreHealth
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Null when the store works; else what is wrong and what the store needs.</summary>
    public static async Task<string?> CheckAsync(ICredentialStore store, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var limit = timeout ?? DefaultTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        // Per process: two clients starting together must not read each other's test secret.
        var key = $"coordboard/health-check/{Environment.ProcessId}";
        var probe = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        try
        {
            await store.SetAsync(key, probe, cts.Token).ConfigureAwait(false);
            var back = await store.GetAsync(key, cts.Token).ConfigureAwait(false);
            await store.DeleteAsync(key, cts.Token).ConfigureAwait(false);
            return back is not null && back.AsSpan().SequenceEqual(probe)
                ? null
                : Unusable(store, "a test secret was saved but could not be read back (is the keyring locked?)");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Unusable(store, $"it did not answer within {(int)limit.TotalSeconds} s (is the keyring locked, or waiting for an unlock prompt?)");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Unusable(store, e.Message);
        }
    }

    private static string Unusable(ICredentialStore store, string detail) =>
        $"The {store.Name} could not be used: {detail.TrimEnd('.')}. coordboard-client needs {store.Requirements}.";
}
