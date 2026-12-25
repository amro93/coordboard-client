using System.Text;

namespace Coordboard.Client.Security;

/// <summary>CB-1968: the kinds of secret the client keeps in the OS credential store.</summary>
public enum CredentialKind
{
    DeviceKey,
    RefreshToken,
    AgentSecret,
    MergeCredential,
    CliSecret,
    PageSecret,
    KiloPassword,
}

/// <summary>
/// CB-1968: the name of one secret, never the secret: <c>coordboard/{scope}/{kind}/{id}</c>. <see cref="OldName"/> is the
/// name clients before CB-1968 used. Made by <see cref="CredentialKeys"/>.
/// </summary>
/// <param name="Kind">What the secret is.</param>
/// <param name="Name">Its name in the OS store.</param>
/// <param name="OldName">Its name before CB-1968.</param>
public sealed record CredentialName(CredentialKind Kind, string Name, string OldName)
{
    public override string ToString() => Name;
}

/// <summary>CB-1968: the only way to the OS credential store (CB-1958 plan, T8 to T16).</summary>
public interface ICredentialVault
{
    /// <summary>Human-readable name of the backing store (shown in the local UI).</summary>
    string StoreName { get; }

    /// <summary>The secret, by its old name or else its new one (a sign-in: by its old name only); null when there is none. A read never writes.</summary>
    Task<byte[]?> GetAsync(CredentialName name, CancellationToken ct = default);

    /// <summary>Stores the secret under both names.</summary>
    Task SetAsync(CredentialName name, byte[] secret, CancellationToken ct = default);

    /// <summary>Removes the secret under both names; false when there was nothing to remove.</summary>
    Task<bool> DeleteAsync(CredentialName name, CancellationToken ct = default);

    /// <summary>
    /// Copies each secret that has its old name to the new one and checks the copy. No old name is deleted; the new name of a
    /// sign-in that an older client ended is. Safe on every start; the caller holds the client's instance lock.
    /// </summary>
    Task<CredentialMove> CopyOldNamesAsync(IEnumerable<CredentialName> names, CancellationToken ct = default);

    /// <summary>CB-1255: null when the store works; else what is wrong and what the store needs.</summary>
    Task<string?> CheckAsync(TimeSpan? timeout = null, CancellationToken ct = default);
}

/// <summary>What one pass over the old names did: secret names only, for the log.</summary>
public sealed record CredentialMove(IReadOnlyList<CredentialName> Done, IReadOnlyList<CredentialName> Failed);

public static class CredentialVaultExtensions
{
    public static async Task<string?> GetStringAsync(this ICredentialVault vault, CredentialName name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vault);
        var bytes = await vault.GetAsync(name, ct).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public static Task SetStringAsync(this ICredentialVault vault, CredentialName name, string value, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vault);
        return vault.SetAsync(name, Encoding.UTF8.GetBytes(value), ct);
    }
}

/// <summary>
/// CB-1968: one name scheme over the OS store. CB-2926: for one release every secret has both names and the old one counts.
/// The store belongs to the person, not to one client: another client of theirs (another port, another project) may still be
/// an older build, which reads, renews and removes the old name only. So the old name is written first and read first, and
/// nothing but the removal of the secret itself deletes it. That also lets the older build run again after an update.
/// </summary>
public sealed class CredentialVault(ICredentialStore store) : ICredentialVault
{
    private static readonly Lazy<CredentialVault> Current = new(() => new CredentialVault(CredentialStoreFactory.CreateForCurrentOs()));

    /// <summary>The vault of this OS, one instance per process, shared by the client and every command.</summary>
    public static ICredentialVault ForCurrentOs() => Current.Value;

    /// <summary>A vault in process memory, for tests.</summary>
    public static CredentialVault InMemory() => new(new InMemoryCredentialStore());

    public string StoreName => store.Name;

    public async Task<byte[]?> GetAsync(CredentialName name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        return await store.GetAsync(name.Name, ct).ConfigureAwait(false) ?? await store.GetAsync(name.OldName, ct).ConfigureAwait(false)
               ?? (SignedOutWithoutOldName(name) ? null : await store.GetAsync(name.Name, ct).ConfigureAwait(false));
    }

    public async Task SetAsync(CredentialName name, byte[] secret, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (await store.GetAsync(name.OldName, ct).ConfigureAwait(false) is not null) await store.SetAsync(name.OldName, secret, ct).ConfigureAwait(false);
        await store.SetAsync(name.Name, secret, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(CredentialName name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var old = await store.DeleteAsync(name.OldName, ct).ConfigureAwait(false);
        var current = await store.DeleteAsync(name.Name, ct).ConfigureAwait(false);
        return old || current;
    }

    public async Task<CredentialMove> CopyOldNamesAsync(IEnumerable<CredentialName> names, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        List<CredentialName> done = [], failed = [];
        foreach (var name in names.DistinctBy(n => n.OldName))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var old = await store.GetAsync(name.OldName, ct).ConfigureAwait(false);
                if (old is null && SignedOutWithoutOldName(name))
                {
                    await store.DeleteAsync(name.Name, ct).ConfigureAwait(false);
                    continue;
                }

                if (old is null || Same(old, await store.GetAsync(name.Name, ct).ConfigureAwait(false)))
                {
                    continue;
                }

                await store.SetAsync(name.Name, old, ct).ConfigureAwait(false);
                (Same(old, await store.GetAsync(name.Name, ct).ConfigureAwait(false)) ? done : failed).Add(name);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed.Add(name); // stops neither the others nor the client's start: it stays readable by its old name
            }
        }

        return new CredentialMove(done, failed);
    }

    public Task<string?> CheckAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        CredentialStoreHealth.CheckAsync(store, timeout, ct);

    /// <summary>
    /// A sign-in without its old name was ended in an older client: it must not come back by its new name. Every other secret
    /// that has only its new name is still used (test builds before CB-2926 removed the old names).
    /// </summary>
    private static bool SignedOutWithoutOldName(CredentialName name) => name.Kind == CredentialKind.RefreshToken;

    private static bool Same(byte[] a, byte[]? b) => b is not null && a.AsSpan().SequenceEqual(b);
}
