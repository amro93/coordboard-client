using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Coordboard.Client.Security;

/// <summary>
/// Windows Credential Manager (generic credentials, persisted per user on this machine). The
/// blob is DPAPI-protected (CurrentUser scope, with entropy) before it is stored, so a copied
/// credential export is useless elsewhere. Blobs over the 2 560-byte limit are split.
/// CB-1155: with several processes writing at once, Credential Manager can refuse a write (error 8) or not show a part it
/// just accepted for a moment. A write is retried and read back before <see cref="SetAsync"/> returns, and a part that
/// is missing while its first part says it exists is read again, with a short backoff (about 2.75 s at most).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialStore : ICredentialStore
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int ChunkSize = 2000; // below CRED_MAX_CREDENTIAL_BLOB_SIZE (5 * 512)
    private const int CryptProtectUiForbidden = 0x1;
    private const int ErrorNotEnoughMemory = 8;
    private const int ErrorOutOfMemory = 14;
    private const int ErrorNoSystemResources = 1450;

    /// <summary>CB-1155: tries per write or late part; the waits between them grow by <see cref="Backoff"/>.</summary>
    internal const int Attempts = 10;

    internal static readonly TimeSpan Backoff = TimeSpan.FromMilliseconds(50);
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("coordboard-client/v1");

    private readonly string _prefix;
    private readonly Func<string, byte[]?> _read;
    private readonly Action<string, byte[]> _write;
    private readonly Action<string> _delete;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public WindowsCredentialStore(string prefix = "coordboard:")
        : this(prefix, Read, Write, Delete, Task.Delay)
    {
    }

    /// <summary>CB-1155: the Credential Manager calls and the wait, replaceable in tests.</summary>
    internal WindowsCredentialStore(string prefix, Func<string, byte[]?> read, Action<string, byte[]> write, Action<string> delete,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _prefix = prefix;
        _read = read;
        _write = write;
        _delete = delete;
        _delay = delay;
    }

    public string Name => "Windows Credential Manager (DPAPI)";

    public string Requirements => "Windows Credential Manager for your user account";

    public async Task<byte[]?> GetAsync(string key, CancellationToken ct = default)
    {
        var first = _read(Target(key, 0));
        if (first is null || first.Length == 0)
        {
            return null;
        }

        int count = first[0];
        using var all = new MemoryStream();
        all.Write(first, 1, first.Length - 1);
        for (var i = 1; i < count; i++)
        {
            // CB-1155: the first part says this one exists; another process may still be writing it, or the store not
            // showing it yet.
            var target = Target(key, i);
            var part = await UntilAsync(() => _read(target), ct).ConfigureAwait(false)
                       ?? throw new InvalidOperationException($"Credential '{key}' is incomplete (part {i} missing).");
            all.Write(part);
        }

        return Unprotect(all.ToArray());
    }

    public async Task SetAsync(string key, byte[] secret, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var protectedBytes = Protect(secret);
        var parts = protectedBytes.Chunk(ChunkSize).ToList();
        if (parts.Count == 0)
        {
            parts.Add([]);
        }

        if (parts.Count > 200)
        {
            throw new InvalidOperationException($"Credential '{key}' is too large.");
        }

        var oldCount = PartCount(key);
        // The later parts first, the first part (which holds the count) last: a reader never sees a count whose parts
        // are not stored yet.
        for (var i = parts.Count - 1; i >= 0; i--)
        {
            byte[] blob = i == 0 ? [(byte)parts.Count, .. parts[0]] : parts[i];
            await WriteKeptAsync(Target(key, i), blob, ct).ConfigureAwait(false);
        }

        for (var i = parts.Count; i < oldCount; i++)
        {
            _delete(Target(key, i));
        }
    }

    public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        var count = PartCount(key);
        if (count == 0)
        {
            return Task.FromResult(false);
        }

        for (var i = 0; i < count; i++)
        {
            _delete(Target(key, i));
        }

        return Task.FromResult(true);
    }

    private string Target(string key, int part) => part == 0 ? _prefix + key : $"{_prefix}{key}#{part}";

    private int PartCount(string key)
    {
        var first = _read(Target(key, 0));
        return first is null || first.Length == 0 ? 0 : first[0];
    }

    /// <summary>
    /// CB-1155: writes a part and returns once it reads back the same. A write refused for lack of resources (error 8,
    /// 14 or 1450, what Credential Manager answers under concurrent writes) is tried again, as is one that does not show.
    /// </summary>
    private async Task WriteKeptAsync(string target, byte[] blob, CancellationToken ct)
    {
        Win32Exception? refused = null;
        for (var n = 1; ; n++)
        {
            try
            {
                _write(target, blob);
                refused = null;
                if (_read(target) is { } stored && stored.AsSpan().SequenceEqual(blob))
                {
                    return;
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is ErrorNotEnoughMemory or ErrorOutOfMemory or ErrorNoSystemResources)
            {
                refused = ex;
            }

            if (n >= Attempts)
            {
                throw refused is not null
                    ? new InvalidOperationException($"Credential Manager refused '{target}' {Attempts} times (error {refused.NativeErrorCode}: it may be full).", refused)
                    : new InvalidOperationException($"Credential Manager did not keep '{target}' after {Attempts} writes.");
            }

            await _delay(Backoff * n, ct).ConfigureAwait(false);
        }
    }

    /// <summary>CB-1155: <paramref name="read"/> until it gives a value, at most <see cref="Attempts"/> times.</summary>
    private async Task<byte[]?> UntilAsync(Func<byte[]?> read, CancellationToken ct)
    {
        for (var n = 1; ; n++)
        {
            var value = read();
            if (value is not null || n >= Attempts)
            {
                return value;
            }

            await _delay(Backoff * n, ct).ConfigureAwait(false);
        }
    }

    private static byte[]? Read(string target)
    {
        if (!NativeMethods.CredReadW(target, CredTypeGeneric, 0, out var ptr))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound)
            {
                return null;
            }

            throw new Win32Exception(err, $"CredRead failed for '{target}'.");
        }

        try
        {
            var cred = Marshal.PtrToStructure<NativeMethods.Credential>(ptr);
            var bytes = new byte[cred.CredentialBlobSize];
            if (cred.CredentialBlobSize > 0)
            {
                Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            }

            return bytes;
        }
        finally
        {
            NativeMethods.CredFree(ptr);
        }
    }

    private static void Write(string target, byte[] blob)
    {
        var blobPtr = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
        var targetPtr = Marshal.StringToHGlobalUni(target);
        var userPtr = Marshal.StringToHGlobalUni(Environment.UserName);
        try
        {
            Marshal.Copy(blob, 0, blobPtr, blob.Length);
            var cred = new NativeMethods.Credential
            {
                Type = CredTypeGeneric,
                TargetName = targetPtr,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                UserName = userPtr,
            };
            if (!NativeMethods.CredWriteW(ref cred, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CredWrite failed for '{target}'.");
            }
        }
        finally
        {
            Marshal.Copy(new byte[blob.Length], 0, blobPtr, blob.Length);
            Marshal.FreeHGlobal(blobPtr);
            Marshal.FreeHGlobal(targetPtr);
            Marshal.FreeHGlobal(userPtr);
        }
    }

    private static void Delete(string target)
    {
        if (!NativeMethods.CredDeleteW(target, CredTypeGeneric, 0))
        {
            var err = Marshal.GetLastWin32Error();
            if (err != ErrorNotFound)
            {
                throw new Win32Exception(err, $"CredDelete failed for '{target}'.");
            }
        }
    }

    private static byte[] Protect(byte[] data) => Dpapi(data, protect: true);

    private static byte[] Unprotect(byte[] data) => Dpapi(data, protect: false);

    private static byte[] Dpapi(byte[] data, bool protect)
    {
        var input = Pin(data);
        var entropy = Pin(Entropy);
        var output = default(NativeMethods.DataBlob);
        try
        {
            var ok = protect
                ? NativeMethods.CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref output)
                : NativeMethods.CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref output);
            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), protect ? "DPAPI protect failed." : "DPAPI unprotect failed.");
            }

            var result = new byte[output.CbData];
            Marshal.Copy(output.PbData, result, 0, output.CbData);
            return result;
        }
        finally
        {
            Free(input);
            Free(entropy);
            if (output.PbData != IntPtr.Zero)
            {
                NativeMethods.LocalFree(output.PbData);
            }
        }
    }

    private static NativeMethods.DataBlob Pin(byte[] data)
    {
        var ptr = Marshal.AllocHGlobal(Math.Max(1, data.Length));
        Marshal.Copy(data, 0, ptr, data.Length);
        return new NativeMethods.DataBlob { CbData = data.Length, PbData = ptr };
    }

    private static void Free(NativeMethods.DataBlob blob)
    {
        if (blob.PbData != IntPtr.Zero)
        {
            Marshal.Copy(new byte[blob.CbData], 0, blob.PbData, blob.CbData);
            Marshal.FreeHGlobal(blob.PbData);
        }
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Credential
        {
            public uint Flags;
            public uint Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DataBlob
        {
            public int CbData;
            public IntPtr PbData;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CredWriteW(ref Credential credential, int flags);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CredDeleteW(string target, int type, int flags);

        [DllImport("advapi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern void CredFree(IntPtr buffer);

        [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

        [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr LocalFree(IntPtr mem);
    }
}
