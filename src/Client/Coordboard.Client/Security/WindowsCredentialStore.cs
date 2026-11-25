using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Coordboard.Client.Security;

/// <summary>
/// Windows Credential Manager (generic credentials, persisted per user on this machine). The
/// blob is DPAPI-protected (CurrentUser scope, with entropy) before it is stored, so a copied
/// credential export is useless elsewhere. Blobs over the 2 560-byte limit are split.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialStore : ICredentialStore
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int ChunkSize = 2000; // below CRED_MAX_CREDENTIAL_BLOB_SIZE (5 * 512)
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("coordboard-client/v1");

    private readonly string _prefix;

    public WindowsCredentialStore(string prefix = "coordboard:")
    {
        _prefix = prefix;
    }

    public string Name => "Windows Credential Manager (DPAPI)";

    public Task<byte[]?> GetAsync(string key, CancellationToken ct = default)
    {
        var first = Read(Target(key, 0));
        if (first is null || first.Length == 0)
        {
            return Task.FromResult<byte[]?>(null);
        }

        int count = first[0];
        using var all = new MemoryStream();
        all.Write(first, 1, first.Length - 1);
        for (var i = 1; i < count; i++)
        {
            var part = Read(Target(key, i)) ?? throw new InvalidOperationException($"Credential '{key}' is incomplete (part {i} missing).");
            all.Write(part);
        }

        return Task.FromResult<byte[]?>(Unprotect(all.ToArray()));
    }

    public Task SetAsync(string key, byte[] secret, CancellationToken ct = default)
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
        for (var i = 0; i < parts.Count; i++)
        {
            var blob = i == 0 ? [(byte)parts.Count, .. parts[0]] : parts[i];
            Write(Target(key, i), blob);
        }

        for (var i = parts.Count; i < oldCount; i++)
        {
            Delete(Target(key, i));
        }

        return Task.CompletedTask;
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
            Delete(Target(key, i));
        }

        return Task.FromResult(true);
    }

    private string Target(string key, int part) => part == 0 ? _prefix + key : $"{_prefix}{key}#{part}";

    private int PartCount(string key)
    {
        var first = Read(Target(key, 0));
        return first is null || first.Length == 0 ? 0 : first[0];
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
