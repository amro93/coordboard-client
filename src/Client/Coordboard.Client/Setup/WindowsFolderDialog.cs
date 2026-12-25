using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-1450: Windows' own "Select folder" window (IFileOpenDialog), on a thread of its own because it needs a single-threaded
/// apartment. The client has no window, so a small one that stays on top owns the dialog: it then opens above the browser.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsFolderDialog
{
    private const int Cancelled = unchecked((int)0x800704C7);
    private const uint PickFolders = 0x20, ForceFileSystem = 0x40, NoChangeDir = 0x8, PathMustExist = 0x800;
    private const uint FileSystemPath = 0x80058000;
    private const string DialogClass = "#32770"; // the class of every Windows dialog
    private const uint TopMost = 0x8, ToolWindow = 0x80, Popup = 0x80000000, Visible = 0x10000000, Close = 0x10;

    /// <summary>The chosen folder; null when the window was closed. Cancelling <paramref name="ct"/> closes the window.</summary>
    public static async Task<string?> ShowAsync(string title, string? start, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var threadId = 0u;
        var thread = new Thread(() =>
        {
            Volatile.Write(ref threadId, GetCurrentThreadId());
            try
            {
                answer.TrySetResult(Show(title, start));
            }
#pragma warning disable CA1031 // handed to the caller
            catch (Exception e)
#pragma warning restore CA1031
            {
                answer.TrySetException(e);
            }
        })
        { IsBackground = true, Name = "folder window" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Asked again until it is gone: the request can end just before the window is there. What the window answers
            // after that is of no interest, an error neither.
            for (var i = 0; i < 100 && !answer.Task.IsCompleted; i++)
            {
                CloseDialogs(Volatile.Read(ref threadId));
                await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None).ConfigureAwait(false);
            }

            _ = answer.Task.Exception;
            throw;
        }
    }

    private static string? Show(string title, string? start)
    {
        var owner = CreateWindowEx(TopMost | ToolWindow, "STATIC", title, Popup | Visible, GetSystemMetrics(0) / 3, GetSystemMetrics(1) / 4, 0, 0, 0, 0, 0, 0);
        var dialog = (IFileOpenDialog)new FileOpenDialog();
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | PickFolders | ForceFileSystem | NoChangeDir | PathMustExist);
            dialog.SetTitle(title);
            if (start is not null && SHCreateItemFromParsingName(start, 0, typeof(IShellItem).GUID, out var at) == 0)
            {
                dialog.SetFolder(at);
            }

            _ = SetForegroundWindow(owner);
            var result = dialog.Show(owner);
            if (result == Cancelled) return null;
            Marshal.ThrowExceptionForHR(result);
            dialog.GetResult(out var item);
            item.GetDisplayName(FileSystemPath, out var path);
            return path;
        }
        finally
        {
            _ = Marshal.FinalReleaseComObject(dialog);
            if (owner != 0) _ = DestroyWindow(owner);
        }
    }

    /// <summary>
    /// Asks the thread's dialog to close: it then answers "cancelled". Only the dialog: when the window that owns it goes
    /// first, Windows takes the dialog away with an error.
    /// </summary>
    private static void CloseDialogs(uint threadId)
    {
        if (threadId == 0) return;
        _ = EnumThreadWindows(threadId, (window, state) =>
        {
            var name = new char[16];
            var length = GetClassName(window, name, name.Length);
            if (new string(name, 0, length) == DialogClass) _ = PostMessage(window, Close, 0, 0);
            return true;
        }, 0);
    }

    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialog;

    /// <summary>The first methods of IFileOpenDialog, in the order Windows has them; the later ones are not used.</summary>
    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(nint owner);
        void SetFileTypes(uint count, nint types);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(nint events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder(out IShellItem item);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid type, out nint result);
        void GetParent(out IShellItem item);
        void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }

    private delegate bool WindowCallback(nint window, nint state);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid type, out IShellItem item);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateWindowEx(uint extended, string kind, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint state);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool EnumThreadWindows(uint thread, WindowCallback callback, nint state);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetClassName(nint window, [Out] char[] name, int size);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool PostMessage(nint window, uint message, nint wide, nint state);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetCurrentThreadId();
}
