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
/// name clients before CB-1968 used; it is read, moved and cleaned up for one release. Made by <see cref="CredentialKeys"/>.
/// </summary>
/// <param name="Kind">What the secret is.</param>
/// <param name="Name">Its name in the OS store.</param>
/// <param name="OldName">Its name before CB-1968.</param>
/// <param name="KeepsOldName">Written under both names for one release: helpers started from an older build still read the old one.</param>
public sealed record CredentialName(CredentialKind Kind, string Name, string OldName, bool KeepsOldName = false)
{
    public override string ToString() => Name;
}

/// <summary>CB-1968: the only way to the OS credential store (CB-1958 plan, T8 to T16).</summary>
public interface ICredentialVault
{
    /// <summary>Human-readable name of the backing store (shown in the local UI).</summary>
    string StoreName { get; }

    /// <summary>The secret, by its new name or else its old one; null when there is none. A read never writes.</summary>
    Task<byte[]?> GetAsync(CredentialName name, CancellationToken ct = default);

    Task SetAsync(CredentialName name, byte[] secret, CancellationToken ct = default);

    /// <summary>Removes the secret under both names; false when there was nothing to remove.</summary>
    Task<bool> DeleteAsync(CredentialName name, CancellationToken ct = default);

    /// <summary>
    /// Copies each secret that still has its old name to the new one and checks the copy. Nothing is deleted. Safe on every
    /// start; the caller holds the client's instance lock.
    /// </summary>
    Task<CredentialMove> CopyOldNamesAsync(IEnumerable<CredentialName> names, CancellationToken ct = default);

    /// <summary>Deletes each old name whose secret is safe under the new one. Called once no older build may start again.</summary>
    Task<CredentialMove> DeleteOldNamesAsync(IEnumerable<CredentialName> names, CancellationToken ct = default);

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
/// CB-1968: one name scheme over the OS store. While a secret still has its old name, both names are kept the same, so an
/// update that rolls back finds its sign-in and device key. The old name is written first: if the two ever differ, the old
/// one is the newer (a stop between the two writes, or an older build that ran again after a rollback).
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
        return await store.GetAsync(name.Name, ct).ConfigureAwait(false)
               ?? await store.GetAsync(name.OldName, ct).ConfigureAwait(false);
    }

    public async Task SetAsync(CredentialName name, byte[] secret, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.KeepsOldName || await store.GetAsync(name.OldName, ct).ConfigureAwait(false) is not null)
        {
            await store.SetAsync(name.OldName, secret, ct).ConfigureAwait(false);
        }

        await store.SetAsync(name.Name, secret, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(CredentialName name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var old = await store.DeleteAsync(name.OldName, ct).ConfigureAwait(false);
        var current = await store.DeleteAsync(name.Name, ct).ConfigureAwait(false);
        return old || current;
    }

    public Task<CredentialMove> CopyOldNamesAsync(IEnumerable<CredentialName> names, CancellationToken ct = default) =>
        EachAsync(names, async name =>
        {
            var old = await store.GetAsync(name.OldName, ct).ConfigureAwait(false);
            if (old is null || Same(old, await store.GetAsync(name.Name, ct).ConfigureAwait(false)))
            {
                return null;
            }

            await store.DeleteAsync(name.OldName, ct).ConfigureAwait(false);
            return Same(old, await store.GetAsync(name.Name, ct).ConfigureAwait(false));
        }, ct);

    public Task<CredentialMove> DeleteOldNamesAsync(IEnumerable<CredentialName> names, CancellationToken ct = default) =>
        EachAsync(names, async name =>
        {
            var old = await store.GetAsync(name.OldName, ct).ConfigureAwait(false);
            if (old is null)
            {
                return null;
            }

            // Different or missing under the new name: the old one stays, and the next start copies it again.
            return Same(old, await store.GetAsync(name.Name, ct).ConfigureAwait(false))
                   && await store.DeleteAsync(name.OldName, ct).ConfigureAwait(false);
        }, ct);

    public Task<string?> CheckAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        CredentialStoreHealth.CheckAsync(store, timeout, ct);

    private static bool Same(byte[] a, byte[]? b) => b is not null && a.AsSpan().SequenceEqual(b);

    /// <summary>One secret that can't be moved never stops the others or the client's start: it stays readable by its old name.</summary>
    private static async Task<CredentialMove> EachAsync(IEnumerable<CredentialName> names, Func<CredentialName, Task<bool?>> step, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);
        List<CredentialName> done = [], failed = [];
        foreach (var name in names.Where(n => !n.KeepsOldName).DistinctBy(n => n.OldName))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await step(name).ConfigureAwait(false) is { } ok)
                {
                    (ok ? done : failed).Add(name);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed.Add(name);
            }
        }

        return new CredentialMove(done, failed);
    }
}
