using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Coordboard.Client.Doctor;

/// <summary>
/// The real probe. On Windows it asks CIM (through Windows PowerShell, which every Windows has) for every process with its
/// parent and command line, and for the listening TCP ports, in one call. Elsewhere it reads /proc. A probe that fails
/// returns an empty snapshot: the doctor then reports only what it can see without it.
/// </summary>
public sealed class SystemProbe(bool listeners = true) : ISystemProbe
{
    private const string Processes =
        "$ErrorActionPreference='SilentlyContinue';" +
        "$p=Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,CommandLine,@{n='Start';e={if($_.CreationDate){$_.CreationDate.ToUniversalTime().ToString('o')}}};";

    private const string Script = Processes +
        "$l=Get-NetTCPConnection -State Listen | Select-Object LocalPort,OwningProcess;" +
        "@{p=@($p);l=@($l)} | ConvertTo-Json -Depth 3 -Compress";

    /// <summary>CB-697: processes only (no listening ports), for <c>mcp</c>'s launcher check at start.</summary>
    private const string ProcessesOnly = Processes + "@{p=@($p);l=@()} | ConvertTo-Json -Depth 3 -Compress";

    public async Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        try
        {
            return OperatingSystem.IsWindows() ? await WindowsAsync(listeners ? Script : ProcessesOnly, ct).ConfigureAwait(false) : Proc();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or Win32Exception)
        {
            // CB-542: say why, so the doctor can report "process list unavailable: <reason>" instead of a silent healthy.
            return SystemSnapshot.Empty with { Error = e.Message };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SystemSnapshot.Empty with { Error = "the process probe timed out" };
        }
    }

    private static async Task<SystemSnapshot> WindowsAsync(string script, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // CB-542: Windows PowerShell writes its redirect in the console code page; command lines with non-ASCII
            // characters corrupted the JSON and the probe came back empty. Ask for UTF-8 on both sides.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            InheritedHandles = [],
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);" + script })
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // .NET 11: drain both pipes together, then wait for exit with the same deadline.
            var (json, stderr) = await process.ReadAllTextAsync(timeout.Token).ConfigureAwait(false);
            var status = await process.WaitForExitStatusAsync(timeout.Token).ConfigureAwait(false);
            if (status.ExitCode != 0)
                return SystemSnapshot.Empty with { Error = string.IsNullOrWhiteSpace(stderr) ? $"the process probe exited {status.ExitCode}" : stderr.Trim() };
            return Parse(json);
        }
        finally
        {
            try
            {
                process.Kill(entireProcessTree: true);
                if (!process.TryWaitForExitStatus(TimeSpan.FromSeconds(5), out _))
                {
                    // the probe process could not be confirmed gone; the OS will reap it
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already exited
            }
        }
    }

    /// <summary>Parses the probe script's JSON. Public for tests.</summary>
    public static SystemSnapshot Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return SystemSnapshot.Empty with { Error = "the process probe returned nothing" };
        }

        using var doc = JsonDocument.Parse(json);
        var processes = new List<ProcessInfo>();
        foreach (var e in Items(doc.RootElement, "p"))
        {
            DateTimeOffset? start = e.TryGetProperty("Start", out var s) && s.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(s.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            processes.Add(new ProcessInfo(Int(e, "ProcessId"), Int(e, "ParentProcessId"), Str(e, "Name") ?? "", Str(e, "CommandLine"), start));
        }

        var listeners = new Dictionary<int, List<int>>();
        foreach (var e in Items(doc.RootElement, "l"))
        {
            var port = Int(e, "LocalPort");
            var pid = Int(e, "OwningProcess");
            if (!listeners.TryGetValue(port, out var pids))
            {
                listeners[port] = pids = [];
            }

            if (!pids.Contains(pid))
            {
                pids.Add(pid);
            }
        }

        return new SystemSnapshot(processes, listeners.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value));
    }

    private static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [v] : [];

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Linux/macOS: processes from /proc (no ports; macOS has no /proc and gets an empty list).</summary>
    private static SystemSnapshot Proc()
    {
        if (!Directory.Exists("/proc"))
        {
            return SystemSnapshot.Empty with { Error = "this OS has no /proc process list" };
        }

        var list = new List<ProcessInfo>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            try
            {
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                list.Add(FromProc(pid, stat, File.ReadAllText(Path.Combine(dir, "cmdline")), () => Program(dir)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
            {
                // the process ended while we read it
            }
        }

        return new SystemSnapshot(list, new Dictionary<int, IReadOnlyList<int>>());
    }

    /// <summary>The longest process name Linux keeps in <c>/proc/N/stat</c>; a longer one is cut there.</summary>
    private const int LongestStatName = 15;

    /// <summary>
    /// One process as Linux gives it: <c>stat</c> and <c>cmdline</c> of <c>/proc/N</c>, and the program file, asked only when needed.
    /// CB-2972: a name of 15 characters may be cut ("coordboard-clie"), so nothing that looks for "coordboard-client" found it: the whole
    /// name is the program's, when that begins with the cut one. Public for tests.
    /// </summary>
    public static ProcessInfo FromProc(int pid, string stat, string cmdline, Func<string?> program)
    {
        ArgumentNullException.ThrowIfNull(stat);
        ArgumentNullException.ThrowIfNull(cmdline);
        ArgumentNullException.ThrowIfNull(program);
        var close = stat.LastIndexOf(')');
        var name = stat[(stat.IndexOf('(') + 1)..close];
        var parent = int.Parse(stat[(close + 2)..].Split(' ')[1], CultureInfo.InvariantCulture);
        var args = cmdline.TrimEnd('\0').Split('\0');
        if (Encoding.UTF8.GetByteCount(name) == LongestStatName)
        {
            var file = program();
            name = new[] { args[0], file }.Select(p => PortablePath.FileName(p ?? "")).FirstOrDefault(n => n.StartsWith(name, StringComparison.Ordinal)) ?? name;
            // Started by its bare name (from PATH) the line does not say which build it is; the program file does.
            if (file is not null && args[0] == name && PortablePath.FileName(file) == name) args[0] = file;
        }

        // An argument with a space stays one, as in a Windows command line. A single one is a line some programs write themselves.
        return new ProcessInfo(pid, parent, name, args.Length == 1 ? args[0].Trim() : AppProcesses.JoinArgs(args));
    }

    /// <summary>The program file of a process; null when it isn't ours to see. An updated client's file is gone while it still runs.</summary>
    private static string? Program(string dir)
    {
        const string Deleted = " (deleted)";
        try
        {
            var file = new FileInfo(Path.Combine(dir, "exe")).LinkTarget;
            return file?.EndsWith(Deleted, StringComparison.Ordinal) == true ? file[..^Deleted.Length] : file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

