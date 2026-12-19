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
                var cmd = File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ').Trim();
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var close = stat.LastIndexOf(')');
                var name = stat[(stat.IndexOf('(') + 1)..close];
                var ppid = int.Parse(stat[(close + 2)..].Split(' ')[1], CultureInfo.InvariantCulture);
                list.Add(new ProcessInfo(pid, ppid, name, cmd));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
            {
                // the process ended while we read it
            }
        }

        return new SystemSnapshot(list, new Dictionary<int, IReadOnlyList<int>>());
    }
}

