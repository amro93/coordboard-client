using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Local;
using Coordboard.Client.Security;

namespace Coordboard.Client.Update;

/// <summary>CB-728: the <c>update-apply</c> helper's arguments (the old and new build, the client to restart and how).</summary>
public sealed record UpdateApplyArgs(
    string OldDir,
    string NewDir,
    int OldPid,
    string WorkDir,
    int Port,
    string PointerPath,
    string From,
    string To,
    IReadOnlyList<string> ClientArgs)
{
    public IReadOnlyList<string> ToArgs() =>
    [
        UpdateApplier.HelperCommand,
        "--old", OldDir, "--new", NewDir, "--pid", OldPid.ToString(CultureInfo.InvariantCulture), "--cwd", WorkDir,
        "--port", Port.ToString(CultureInfo.InvariantCulture), "--pointer", PointerPath, "--from", From, "--to", To,
        "--", .. ClientArgs,
    ];

    /// <summary>The arguments after <c>update-apply</c>; null when one is missing or malformed.</summary>
    public static UpdateApplyArgs? Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var split = args.ToList().IndexOf("--");
        var head = split < 0 ? args.ToList() : args.Take(split).ToList();
        var tail = split < 0 ? [] : args.Skip(split + 1).ToList();
        string? Get(string name)
        {
            var i = head.IndexOf(name);
            return i >= 0 && i + 1 < head.Count ? head[i + 1] : null;
        }

        return Get("--old") is { } oldDir && Get("--new") is { } newDir && Get("--cwd") is { } cwd && Get("--pointer") is { } pointer
               && int.TryParse(Get("--pid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
               && int.TryParse(Get("--port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            ? new UpdateApplyArgs(oldDir, newDir, pid, cwd, port, pointer, Get("--from") ?? "unknown", Get("--to") ?? "unknown", tail)
            : null;
    }
}

/// <summary>CB-728: the processes the helper waits for, starts and ends (a fake in tests).</summary>
public interface IUpdateProcesses
{
    /// <summary>True when <paramref name="pid"/> has exited (or never ran) within <paramref name="timeout"/>.</summary>
    Task<bool> WaitForExitAsync(int pid, TimeSpan timeout, CancellationToken ct);

    /// <summary>Starts the client in its own visible window in <paramref name="workDir"/>; its process id.</summary>
    int StartVisible(string exe, IReadOnlyList<string> args, string workDir);

    bool IsRunning(int pid);

    void Kill(int pid);
}

/// <summary>CB-728: asks a client on its local port which version it runs (null: no answer yet).</summary>
public interface IClientProbe
{
    /// <summary>The version the client on <paramref name="port"/> answers, or null. CB-2086: <paramref name="readyToken"/>
    /// is the one-time handshake token the new build was started with and <paramref name="readyPath"/> the config/pointer
    /// file beside which the build writes its readiness acknowledgement (and where the token lives). When the token is
    /// present the probe reads that file first and asks <c>/api/local/update-ready</c> only as a fallback; neither needs
    /// the credential store or CLI secret.</summary>
    Task<string?> VersionAsync(int port, string? readyToken, string? readyPath, CancellationToken ct);
}

/// <summary>
/// CB-728: the hidden <c>update-apply</c> helper, run from the NEW build: waits for the old client to stop, switches the
/// build pointer to the new build, starts it the way the old one was started (same arguments and folder, a visible
/// window) and waits for it to confirm it is up with the new version (CB-2086: a readiness acknowledgement file first,
/// the one-time loopback readiness route as a fallback). When it does not: ends it, switches the pointer back, starts
/// the old build the same way and records the rollback with a plain reason. Either outcome is written into the
/// pointer's <c>lastUpdate</c>; the next client reports it to the board once. CB-3446: when the old build does not run
/// again either, no client is left to report it: the reason then has the command to type, and <paramref name="report"/>
/// tells the board from here.
/// </summary>
public sealed class UpdateApplier(IUpdateProcesses processes, IClientProbe probe, TimeProvider clock,
    Func<TimeSpan, CancellationToken, Task>? delay = null, TextWriter? log = null, Func<CancellationToken, Task>? report = null)
{
    public const string HelperCommand = "update-apply";
    /// <summary>
    /// How long the helper waits for the old client to stop. Its stop was already asked for (it drains its agents first),
    /// so this is generous: giving up early would leave the machine with no client once the old one does stop.
    /// </summary>
    public static readonly TimeSpan OldExitTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);

    /// <summary>CB-3446: how long the old build must keep running after a rollback to count as back.</summary>
    public static readonly TimeSpan OldStaysFor = TimeSpan.FromSeconds(10);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((d, ct) => Task.Delay(d, clock, ct));

    public async Task<ClientUpdateOutcome> ApplyAsync(UpdateApplyArgs a, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(a);
        var before = ClientBuilds.Read(a.PointerPath);
        Log($"update {a.From} -> {a.To}: waiting for the running client (pid {a.OldPid}) to stop");
        if (!await processes.WaitForExitAsync(a.OldPid, OldExitTimeout, ct).ConfigureAwait(false))
        {
            // The old client still runs: nothing is switched, it keeps running the old build.
            return Record(a, new ClientBuildPointer(before?.Active ?? a.OldDir, before?.Previous, null), ClientUpdateOutcomes.RolledBack,
                "the running client did not stop within 10 minutes, so the new build was not started; the old build still runs");
        }

        // CB-2086: snapshot client.json before the new build can migrate it. A rollback must hand the old
        // build its own config back: the migrated file (new agents/fields) broke agent homing on the old build.
        var configSnapshot = ConfigSnapshot.Take(a.PointerPath, Log);
        ClientBuilds.Write(a.PointerPath, new ClientBuildPointer(a.NewDir, a.OldDir, before?.LastUpdate));
        // CB-2086: the one-time nonce the new build answers its readiness check with, and the acknowledgement file it
        // writes once listening. A stale acknowledgement from an earlier attempt is removed before the start.
        UpdateReady.Discard(a.PointerPath, Log);
        var readyToken = UpdateReady.Issue(a.PointerPath, Log);
        int? pid = null;
        string? failure;
        try
        {
            pid = processes.StartVisible(ClientBuilds.ExeIn(a.NewDir), a.ClientArgs, a.WorkDir);
            Log($"new build started (pid {pid}); waiting for it on port {a.Port}");
            failure = await WaitHealthyAsync(a, pid.Value, readyToken, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            failure = $"the new build could not be started: {e.Message}";
        }
        finally
        {
            UpdateReady.Discard(a.PointerPath, Log);
        }

        if (failure is null)
        {
            configSnapshot?.Discard();
            return Record(a, new ClientBuildPointer(a.NewDir, a.OldDir, null), ClientUpdateOutcomes.Updated, null);
        }

        Log($"rolling back: {failure}");
        if (pid is { } started)
        {
            try
            {
                processes.Kill(started);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Log($"could not end the new build (pid {started}): {e.Message}");
            }
        }

        if (pid is { } killed && !await processes.WaitForExitAsync(killed, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false))
        {
            Log($"the new build (pid {killed}) is still running after the kill; the old build may conflict with it on the port/device");
        }

        // A build killed during startup may have written its acknowledgement after the first cleanup: remove it again
        // so no later attempt mistakes it for its own build.
        UpdateReady.Discard(a.PointerPath, Log);
        configSnapshot?.Restore(Log);
        // Written before the old build starts, and not again when it runs: it marks the outcome as reported in this file.
        var pointer = new ClientBuildPointer(a.OldDir, before?.Previous, null);
        var outcome = Record(a, pointer, ClientUpdateOutcomes.RolledBack, failure);
        var start = ClientBuilds.StartFileIn(a.OldDir, File.Exists);
        if (await StartOldAsync(a, start, ct).ConfigureAwait(false) is not { } problem)
        {
            Log("the previous build runs again");
            return outcome;
        }

        var command = Doctor.AppProcesses.JoinArgs([start ?? "coordboard-client", .. a.ClientArgs]);
        Log($"no client runs now; start it by hand: {command}");
        outcome = Record(a, pointer, ClientUpdateOutcomes.RolledBack,
            $"{failure}; the previous build did not start again either: {problem}. Start it by hand: {BuildTrial.WithoutHome(command)}");
        await ReportAsync(ct).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>Starts the old build again; null when it runs and goes on running, otherwise why not.</summary>
    private async Task<string?> StartOldAsync(UpdateApplyArgs a, string? start, CancellationToken ct)
    {
        if (start is null) return "its start file is missing";
        int pid;
        try
        {
            pid = processes.StartVisible(start, a.ClientArgs, a.WorkDir);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return BuildTrial.CouldNotStart(e);
        }

        // Outside Windows a shell starts it, so a file that can't run shows only as a process that ends at once.
        Log($"previous build started again (pid {pid}): {start}");
        for (var until = clock.GetUtcNow() + OldStaysFor; clock.GetUtcNow() < until;)
        {
            await _delay(PollEvery, ct).ConfigureAwait(false);
            if (!processes.IsRunning(pid)) return "it stopped right after it started";
        }

        return null;
    }

    private async Task ReportAsync(CancellationToken ct)
    {
        if (report is null) return;
        try
        {
            await report(ct).ConfigureAwait(false);
            Log("the board knows");
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log($"the board was not told ({e.Message}); the next client that runs tells it");
        }
    }

    private async Task<string?> WaitHealthyAsync(UpdateApplyArgs a, int pid, string? readyToken, CancellationToken ct)
    {
        var deadline = clock.GetUtcNow() + StartTimeout;
        while (true)
        {
            if (!processes.IsRunning(pid))
            {
                return "the new build stopped right after it started";
            }

            string? version;
            try
            {
                version = await probe.VersionAsync(a.Port, readyToken, a.PointerPath, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException)
            {
                version = null;
            }

            if (version is not null && ClientUpdater.SameVersion(version, a.To))
            {
                return null;
            }

            if (clock.GetUtcNow() >= deadline)
            {
                return version is null
                    ? $"the new build did not answer on port {a.Port.ToString(CultureInfo.InvariantCulture)} within {StartTimeout.TotalSeconds:0} seconds"
                    : $"the client on port {a.Port.ToString(CultureInfo.InvariantCulture)} answered with version {version}, not {a.To}";
            }

            await _delay(PollEvery, ct).ConfigureAwait(false);
        }
    }

    private ClientUpdateOutcome Outcome(UpdateApplyArgs a, string outcome, string? reason) =>
        new(a.From, a.To, outcome, reason, clock.GetUtcNow());

    private ClientUpdateOutcome Record(UpdateApplyArgs a, ClientBuildPointer pointer, string outcome, string? reason)
    {
        var o = Outcome(a, outcome, reason);
        ClientBuilds.Write(a.PointerPath, pointer with { LastUpdate = o });
        Log(reason is null ? $"{outcome}: {a.From} -> {a.To}" : $"{outcome}: {reason}");
        return o;
    }

    private void Log(string line) => log?.WriteLine($"{clock.GetUtcNow():O} {line}");

    /// <summary>The hidden command: <c>coordboard-client update-apply --old .. --new .. -- &lt;client args&gt;</c>.</summary>
    public static async Task<int> RunHelperAsync(string[] args)
    {
        if (UpdateApplyArgs.Parse(args) is not { } a)
        {
            Console.Error.WriteLine("usage: coordboard-client update-apply --old DIR --new DIR --pid N --cwd DIR --port N --pointer FILE --from V --to V -- [client args]");
            return 2;
        }

        var logPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(a.PointerPath)) ?? ".", "client-update.log");
        var writer = new StreamWriter(logPath, append: true) { AutoFlush = true };
        await using (writer.ConfigureAwait(false))
        {
            var applier = new UpdateApplier(new SystemUpdateProcesses(),
                new LocalClientProbe(problem => writer.WriteLine($"{DateTimeOffset.UtcNow:O} probe: {problem}")), TimeProvider.System, log: writer,
                report: ct => ClientUpdateReporter.ReportFromHelperAsync(a, ct));
            try
            {
                var outcome = await applier.ApplyAsync(a).ConfigureAwait(false);
                return outcome.Outcome == ClientUpdateOutcomes.Updated ? 0 : 1;
            }
            catch (Exception e)
            {
                await writer.WriteLineAsync($"{DateTimeOffset.UtcNow:O} update-apply failed: {e}").ConfigureAwait(false);
                return 1;
            }
        }
    }
}

/// <summary>
/// CB-2086: a byte copy of <c>client.json</c> (next to the build pointer) taken before the new build starts.
/// Restored atomically (temp file + move) on rollback, discarded on success. Best effort: a snapshot that
/// cannot be taken or restored is logged, never blocks the update or the rollback.
/// </summary>
public sealed class ConfigSnapshot
{
    private readonly string _configPath;
    private readonly string _snapshotPath;

    private ConfigSnapshot(string configPath, string snapshotPath)
    {
        _configPath = configPath;
        _snapshotPath = snapshotPath;
    }

    public static ConfigSnapshot? Take(string pointerPath, Action<string> log)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(pointerPath));
        if (dir is null) return null;
        var config = Path.Combine(dir, "client.json");
        if (!File.Exists(config)) return null;
        var snapshot = config + ".pre-update";
        try
        {
            File.Copy(config, snapshot, overwrite: true);
            return new ConfigSnapshot(config, snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"could not snapshot client.json before the update: {e.Message}");
            return null;
        }
    }

    public void Restore(Action<string> log)
    {
        try
        {
            var temp = _configPath + ".restore-" + Guid.NewGuid().ToString("N");
            File.Copy(_snapshotPath, temp);
            File.Move(temp, _configPath, overwrite: true);
            File.Delete(_snapshotPath);
            log("restored the pre-update client.json for the rolled-back build");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"could not restore the pre-update client.json: {e.Message}");
        }
    }

    public void Discard()
    {
        try
        {
            File.Delete(_snapshotPath);
        }
        catch (IOException)
        {
            // a leftover snapshot is overwritten by the next update
        }
        catch (UnauthorizedAccessException)
        {
            // a leftover snapshot is overwritten by the next update
        }
    }
}

/// <summary>The real processes.</summary>
public sealed class SystemUpdateProcesses : IUpdateProcesses
{
    internal const string ServeLogTimestampVariable = "COORDBOARD_SERVE_LOG_TIMESTAMPS";
    private readonly Doctor.AppProcesses _apps = new(new Doctor.SystemProbe());

    public async Task<bool> WaitForExitAsync(int pid, TimeSpan timeout, CancellationToken ct)
    {
        Process p;
        try
        {
            p = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return true; // already gone
        }

        using (p)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    public int StartVisible(string exe, IReadOnlyList<string> args, string workDir)
    {
        // The client itself, not an agent's app: started as before (a console window on Windows, detached elsewhere).
        var dir = Directory.Exists(workDir) ? workDir : Path.GetDirectoryName(exe)!;
        if (OperatingSystem.IsWindows())
        {
            return _apps.StartDetached(exe, args, dir);
        }

        // CB-2086: elsewhere, keep the child's output (a failed start must leave evidence, not silence) and
        // name the runtime this helper itself is running on, so a framework-dependent build finds .NET even
        // when the old client was started without DOTNET_ROOT in its environment. The shell redirects the child
        // straight to the log and then execs it, so the client never writes to a pipe that closes with this helper.
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "coordboard", "client-serve.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logPath = "/dev/null";
        }

        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            WorkingDirectory = dir,
            InheritedHandles = [],
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("log=\"$1\"; shift; exec >>\"$log\" 2>&1; exec \"$@\"");
        psi.ArgumentList.Add("coordboard-client");
        psi.ArgumentList.Add(logPath);
        psi.ArgumentList.Add(exe);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        // CB-2086: timestamp each line the child writes to client-serve.log, so a failed start and the rolled-back
        // restart can be told apart and timed against client-update.log.
        psi.Environment[ServeLogTimestampVariable] = "1";

        if ((!psi.Environment.TryGetValue("DOTNET_ROOT", out var dotnetRoot) || string.IsNullOrEmpty(dotnetRoot))
            && DotnetRootFor(RuntimeEnvironment.GetRuntimeDirectory()) is { } root)
        {
            psi.Environment["DOTNET_ROOT"] = root;
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{exe} did not start");
        return process.Id;
    }

    internal static string? DotnetRootFor(string? runtimeDirectory)
    {
        if (string.IsNullOrWhiteSpace(runtimeDirectory)) return null;
        var version = new DirectoryInfo(runtimeDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (version.Parent?.Name is not "Microsoft.NETCore.App") return null;
        var root = version.Parent.Parent?.Parent;
        return root is not null && Directory.Exists(Path.Combine(root.FullName, "shared")) ? root.FullName : null;
    }

    public bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void Kill(int pid) => _apps.KillTree(pid);
}

/// <summary>
/// CB-2086: asks the new build for its version. With the helper's one-time nonce it reads the acknowledgement file the
/// build writes beside the token once it is listening and only falls back to the dedicated loopback readiness endpoint
/// (some sandboxes deny a .NET loopback TCP connection); neither needs the credential store or CLI secret. Without a
/// nonce (an older call site) it uses <c>/api/local/state</c> with the CLI secret the client stores for its port.
/// </summary>
public sealed class LocalClientProbe(Action<string>? log = null) : IClientProbe
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(5);
    private string? _lastProblem;

    public async Task<string?> VersionAsync(int port, string? readyToken, string? readyPath, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(readyToken))
        {
            if (readyPath is not null && UpdateReady.ReadAck(readyPath) is { } ack)
            {
                _lastProblem = null;
                return ack.Version;
            }

            return await ReadyVersionAsync(port, readyToken.Trim(), ct).ConfigureAwait(false);
        }

        var secret = await CredentialVault.ForCurrentOs().GetStringAsync(CredentialKeys.CliSecret(port), ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(secret)) return null;
        // CB-2086: the probe is loopback-only; an inherited http_proxy must never route it off the machine
        // (a proxied probe reads as "the new build did not answer" and rolls back a healthy build).
        using var http = new HttpClient(LoopbackHandler()) { Timeout = TimeSpan.FromSeconds(3) };
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/api/local/state"));
        req.Headers.Add(LocalAdmin.CliHeader, secret);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
        return doc.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private async Task<string?> ReadyVersionAsync(int port, string readyToken, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient(LoopbackHandler()) { Timeout = ReadyTimeout };
            using var req = new HttpRequestMessage(HttpMethod.Get,
                new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/api/local/update-ready"));
            req.Headers.Add(UpdateReady.Header, readyToken);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return Problem($"readiness check on port {port.ToString(CultureInfo.InvariantCulture)} answered HTTP {(int)resp.StatusCode}");
            }

            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            if (!doc.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.String || v.GetString() is not { Length: > 0 } version)
            {
                return Problem("readiness check answered without a version");
            }

            _lastProblem = null;
            return version;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or IOException
                                  || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Problem($"readiness check on port {port.ToString(CultureInfo.InvariantCulture)} failed: {e.Message}");
        }
    }

    /// <summary>Logs a probe problem once when it changes (so a 90-second wait leaves the reason in the update log).</summary>
    private string? Problem(string problem)
    {
        if (log is not null && problem != _lastProblem)
        {
            log(problem);
        }

        _lastProblem = problem;
        return null;
    }

    internal static HttpClientHandler LoopbackHandler() => new() { UseProxy = false };
}

/// <summary>
/// CB-2086: prefixes every line written through it with a UTC timestamp (and flushes), used only for the new build's
/// output in <c>client-serve.log</c> when the update helper started it.
/// </summary>
internal sealed class TimestampedWriter(TextWriter inner) : TextWriter
{
    private readonly object _gate = new();
    private readonly StringBuilder _line = new();

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value)
    {
        lock (_gate)
        {
            Append(value);
        }
    }

    public override void Write(string? value)
    {
        if (value is null) return;
        lock (_gate)
        {
            foreach (var ch in value)
            {
                Append(ch);
            }
        }
    }

    public override void WriteLine(string? value)
    {
        lock (_gate)
        {
            if (value is not null)
            {
                foreach (var ch in value)
                {
                    if (ch is not '\r' and not '\n') _line.Append(ch);
                }
            }

            FlushLine();
        }
    }

    public override void Flush()
    {
        lock (_gate)
        {
            if (_line.Length > 0) FlushLine();
            inner.Flush();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                if (_line.Length > 0) FlushLine();
            }
        }

        base.Dispose(disposing);
    }

    private void Append(char ch)
    {
        if (ch == '\n')
        {
            FlushLine();
        }
        else if (ch != '\r')
        {
            _line.Append(ch);
        }
    }

    private void FlushLine()
    {
        inner.Write($"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {_line}");
        inner.WriteLine();
        _line.Clear();
        inner.Flush();
    }
}
