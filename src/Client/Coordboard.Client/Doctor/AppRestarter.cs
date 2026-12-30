using System.Diagnostics;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Doctor;

/// <summary>What <c>doctor restart</c> did (CB-370).</summary>
public static class RestartOutcomes
{
    /// <summary>The app was started again on its conversation and attached to the board.</summary>
    public const string Restarted = "restarted";

    /// <summary>Nothing was done: the restart needs a person's yes (<c>--yes</c>) or the agent's policy (allowRestart).</summary>
    public const string NeedsConfirm = "needs-confirm";

    /// <summary>A check before the stop failed: the old app was not touched.</summary>
    public const string Refused = "refused";

    /// <summary>The old app was stopped but the new one could not be started: the detail says how to start it by hand.</summary>
    public const string StartFailed = "start-failed";

    /// <summary>The app was started on its conversation but did not attach to the board in time.</summary>
    public const string NotVerified = "not-verified";
}

public sealed record AppRestartResult(
    string Handle,
    string Outcome,
    string Detail,
    string? App = null,
    string? Conversation = null,
    int? OldPid = null,
    int? NewPid = null,
    string? Command = null);

/// <summary>The processes a restart reads, ends and starts. Swapped for a fake in tests.</summary>
public interface IAppProcesses
{
    Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default);

    /// <summary>Ends a process and everything it started; throws when it can't.</summary>
    void KillTree(int pid);

    /// <summary>
    /// Ends one process only, not the processes it started (CB-1875: a restart run from inside a session's own tree
    /// stops the session processes one by one so the CLI waiting for the answer survives).
    /// </summary>
    void Kill(int pid) => KillTree(pid);

    /// <summary>Starts the app in its own visible console in <paramref name="workDir"/>; answers its process id.</summary>
    int StartVisible(string fileName, IReadOnlyList<string> args, string workDir);

    /// <summary>
    /// CB-2008: as the three-argument StartVisible, with the window named <paramref name="title"/>
    /// (the agent's handle). The default leaves the title out, so existing implementations keep working.
    /// </summary>
    int StartVisible(string fileName, IReadOnlyList<string> args, string workDir, string? title) => StartVisible(fileName, args, workDir);

    /// <summary>
    /// Starts a GUI app (Antigravity) that needs no terminal: on Windows like <see cref="StartVisible(string, IReadOnlyList{string}, string)"/>, elsewhere as a
    /// plain detached process, never inside a terminal emulator (CB-1256).
    /// </summary>
    int StartDetached(string fileName, IReadOnlyList<string> args, string workDir);

    /// <summary>
    /// CB-4196: whether the process <see cref="StartVisible(string, IReadOnlyList{string}, string)"/> started is the window itself (Windows).
    /// Elsewhere it is a terminal, and some terminals hand the window to another process and end.
    /// </summary>
    bool ProcessIsWindow => false;

    /// <summary>CB-4196: whether the process still runs, without reading the whole process list; true when that can't be told.</summary>
    bool IsRunning(int pid) => true;
}

/// <summary>The real processes of this device.</summary>
public sealed class AppProcesses : IAppProcesses
{
    private readonly ISystemProbe _probe;
    private readonly ConsoleHost _host;
    private readonly Func<string, string?> _env;
    private readonly Func<string, string?> _find;
    private readonly Func<ProcessStartInfo, int> _start;
    private readonly string? _clientExe;

    public AppProcesses(ISystemProbe probe)
        : this(probe, VisibleConsole.Current, Environment.GetEnvironmentVariable, VisibleConsole.FindOnPath, null, AgentWindowOpener.CurrentClientExe())
    {
    }

    /// <summary>Tests choose the OS, the environment, what is on PATH, what "start a process" does and the client's own executable.</summary>
    public AppProcesses(ISystemProbe probe, ConsoleHost host, Func<string, string?> env, Func<string, string?> find,
        Func<ProcessStartInfo, int>? start, string? clientExe = null)
    {
        _probe = probe;
        _host = host;
        _env = env;
        _find = find;
        _start = start ?? StartProcess;
        _clientExe = clientExe;
    }

    public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => _probe.SnapshotAsync(ct);

    public bool ProcessIsWindow => _host == ConsoleHost.Windows;

    public bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false; // gone
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true; // it is there, but may not be asked
        }
    }

    public void KillTree(int pid)
    {
        Process p;
        try
        {
            p = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return; // already gone
        }

        using (p)
        {
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                return; // already gone
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return; // already gone or cannot be signalled
            }

            // CB-2197: TryWaitForExitStatus throws PlatformNotSupportedException on Unix for a process this one did not
            // start (a Kilo serve that outlived a client update), which aborted the restart after the kill. WaitForExit
            // (TimeSpan) polls the process and works for a non-child; either way the wait is best effort.
            try
            {
                p.WaitForExit(TimeSpan.FromSeconds(10));
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // the kill was sent; the OS will reap it
            }
        }
    }

    public void Kill(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited)
            {
                return;
            }

            p.Kill(entireProcessTree: false);
            p.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (ArgumentException)
        {
            // already gone
        }
        catch (InvalidOperationException)
        {
            // already gone
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // already gone or cannot be signalled
        }
    }

    public int StartVisible(string fileName, IReadOnlyList<string> args, string workDir) =>
        StartVisible(fileName, args, workDir, null);

    public int StartVisible(string fileName, IReadOnlyList<string> args, string workDir, string? title)
    {
        if (_host == ConsoleHost.Windows)
        {
            // CB-2635: the client's own agent-window command names the console after the agent and runs the app in it. A program
            // that is not there, or one only the shell can open, starts as before, so the start itself reports the error.
            return title is { Length: > 0 } && _clientExe is { } client && File.Exists(client)
                && AgentWindowCommand.CanRun(fileName) && File.Exists(fileName)
                ? StartDetached(client, [AgentWindowCommand.HelperCommand, title, "--", fileName, .. args], workDir)
                : StartDetached(fileName, args, workDir);
        }

        // CB-1256: elsewhere a plain child has no terminal (Claude Code then drops to print mode and exits): start the app
        // inside the system's terminal, or refuse with the reason (no desktop session, no terminal) before starting anything.
        var launch = VisibleConsole.For(_host, fileName, args, workDir, _env, _find, title);
        var psi = new ProcessStartInfo(launch.FileName) { UseShellExecute = false, WorkingDirectory = launch.WorkDir, InheritedHandles = [] };
        foreach (var a in launch.Args)
        {
            psi.ArgumentList.Add(a);
        }

        return _start(psi);
    }

    /// <summary>
    /// Starts the exe itself: on Windows in a console window of its own (shell execute opens the console app, or npm's
    /// .cmd, like a person would); elsewhere as a plain detached process. The client update uses it to start the new build.
    /// </summary>
    public int StartDetached(string fileName, IReadOnlyList<string> args, string workDir)
    {
        var psi = _host == ConsoleHost.Windows
            ? new ProcessStartInfo(fileName, JoinArgs(args)) { UseShellExecute = true, WorkingDirectory = workDir, WindowStyle = ProcessWindowStyle.Normal }
            : new ProcessStartInfo(fileName) { UseShellExecute = false, WorkingDirectory = workDir, InheritedHandles = [] };
        if (_host != ConsoleHost.Windows)
        {
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }
        }

        return _start(psi);
    }

    private static int StartProcess(ProcessStartInfo psi)
    {
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{psi.FileName} did not start");
        return p.Id;
    }

    /// <summary>Windows command-line quoting (CommandLineToArgvW rules). Public for tests.</summary>
    public static string JoinArgs(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var sb = new StringBuilder();
        foreach (var a in args)
        {
            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            if (a.Length > 0 && a.All(c => !char.IsWhiteSpace(c) && c != '"'))
            {
                sb.Append(a);
                continue;
            }

            sb.Append('"');
            var slashes = 0;
            foreach (var c in a)
            {
                if (c == '\\')
                {
                    slashes++;
                    continue;
                }

                sb.Append('\\', c == '"' ? (slashes * 2) + 1 : slashes);
                slashes = 0;
                sb.Append(c);
            }

            sb.Append('\\', slashes * 2).Append('"');
        }

        return sb.ToString();
    }
}

/// <summary>
/// CB-370 (plan/client-revamp section 9, D17): restarts an agent's app on the same conversation. The conversation is the
/// app's current one in the agent's folder (<see cref="AppConversationLocator"/>), else the one recorded at its last attach
/// or detach. Every check runs before anything is stopped (agent folder, app, conversation, executable, which process is
/// the app, the person's yes), so a refused restart leaves the old app untouched. Then: stop the app's process tree, start
/// <c>claude --resume &lt;id&gt;</c> / <c>kilo --session &lt;id&gt;</c> in its folder in a visible console, and verify the new
/// app's board connection attached (the board then shows the agent active). Confirm-kind: it runs only with the person's
/// yes or when the agent's policy allows it (<c>agents.&lt;handle&gt;.allowRestart</c> in client.json).
/// </summary>
public sealed class AppRestarter(
    ConfigStore config,
    AgentHost host,
    AgentStateStore store,
    AppConversationLocator locator,
    IAppProcesses processes,
    TimeProvider clock,
    ActivityLog log,
    Func<string, string?>? find = null,
    string? clientExe = null)
{
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "bash", "sh", "zsh", "conhost", "openconsole", "windowsterminal", "wt", "explorer",
    };

    /// <summary>Script runtimes an app can run in (npm's claude.cmd runs node): the only non-app-named process taken as the app.</summary>
    private static readonly HashSet<string> ScriptRuntimes = new(StringComparer.OrdinalIgnoreCase) { "node", "bun", "deno" };

    private readonly Func<string, string?> _find = find ?? CommandResolver.TryFind;
    private readonly AgentLanes _lanes = new(); // CB-3636: an app that is waited for holds up only its own agent

    /// <summary>How often, and how far apart, the new app's attach is looked for (default: 30 × 2 s = 1 min).</summary>
    public int VerifyReads { get; init; } = 30;

    public TimeSpan VerifyDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Records the app conversation the agent works in now (at attach and detach); best effort. At attach a fresh Claude Code
    /// session has no transcript yet, so this may record the previous one; that only matters for the fallback, since a
    /// restart locates the current conversation first.
    /// </summary>
    public async Task RememberAsync(string handle, CancellationToken ct = default)
    {
        try
        {
            if (Target(handle) is not { } t || config.Current.Project is not { } project)
            {
                return;
            }

            if (await locator.LocateAsync(t.App, t.WorkDir, ct).ConfigureAwait(false) is { } id)
            {
                store.SaveConversation(project, handle, new AppConversation(t.App, id, t.WorkDir, clock.GetUtcNow()));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Write(LogKinds.Error, handle, $"could not record the app conversation: {e.Message}");
        }
    }

    /// <param name="handle">The agent.</param>
    /// <param name="confirmed">The person said yes (<c>--yes</c>, or the console's button).</param>
    /// <param name="pid">The app process to restart, when the agent has more than one.</param>
    /// <param name="ct">Cancels the wait for the attach (a stop already done is not undone).</param>
    public Task<AppRestartResult> RestartAsync(string handle, bool confirmed, int? pid = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        return _lanes.RunAsync(handle, async () =>
        {
            var result = await RestartCoreAsync(handle, confirmed, pid, ct).ConfigureAwait(false);
            log.Write(result.Outcome is RestartOutcomes.Restarted or RestartOutcomes.NeedsConfirm ? LogKinds.Info : LogKinds.Error, handle,
                $"doctor restart: {result.Outcome}: {result.Detail}");
            return result;
        }, ct);
    }

    private async Task<AppRestartResult> RestartCoreAsync(string handle, bool confirmed, int? pid, CancellationToken ct)
    {
        AppRestartResult Refuse(string why, string? app = null, string? conversation = null) =>
            new(handle, RestartOutcomes.Refused, why + ": nothing was stopped", app, conversation);

        // CB-3616: the agent's own start options; CB-3615: with checks or in bypass mode, as the board says (peek: only asked).
        async Task<(ClaudeWindow? Window, string? Refusal)> PlanWindowAsync(string folder, string? resume, string program, bool peek)
        {
            var chosen = await host.ClaudeStartArgsAsync(handle, Agents.Claude.ClaudeStartKind.Window, program, peek, ct: ct).ConfigureAwait(false);
            return (ClaudeWindow.Plan(config, handle, folder, resume, clientExe ?? AgentWindowOpener.CurrentClientExe(), out var why, chosen), why);
        }

        if (host.Find(handle) is null)
        {
            return Refuse($"{handle} is not homed on this device");
        }

        if (Target(handle) is not { } t)
        {
            return Refuse($"{handle} has no work folder in client.json (agents.{handle}.workDir)");
        }

        if (!AppConversationLocator.CanResume(t.App))
        {
            return Refuse($"{handle}'s app ({t.App}) can't be resumed on a conversation (Claude Code and Kilo can)", t.App);
        }

        var conversation = await locator.LocateAsync(t.App, t.WorkDir, ct).ConfigureAwait(false);
        var recorded = config.Current.Project is { } project ? store.LoadConversation(project, handle) : null;
        if (conversation is null && recorded is not null && recorded.App == t.App
            && string.Equals(recorded.WorkDir, t.WorkDir, StringComparison.OrdinalIgnoreCase))
        {
            conversation = recorded.Id;
        }

        if (conversation is null)
        {
            return Refuse($"no {t.App} conversation of {handle} was found in {t.WorkDir} or recorded at its last attach (a restart would lose it)", t.App);
        }

        var command = DefaultAdapters.Resolve(config.Current, t.App).Command;
        if (string.IsNullOrWhiteSpace(command) || _find(command) is not { } exe)
        {
            return Refuse($"{t.App} is not installed here ({command} was not found)", t.App, conversation);
        }

        // CB-3461: not in a folder linked for another agent that works here; one of an agent that is gone is linked again below.
        if (FolderOwner.HeldByOther(handle, t.App, t.WorkDir, config, host.IsAtHome) is { } held)
        {
            return Refuse(held, t.App, conversation);
        }

        // CB-3389: a Claude Code window gets its own board connection, as Open window gives it.
        ClaudeWindow? window = null;
        if (t.App == "claude-code")
        {
            (window, var refusal) = await PlanWindowAsync(t.WorkDir, conversation, exe, peek: true).ConfigureAwait(false);
            if (window is null)
            {
                return Refuse(refusal!, t.App, conversation);
            }
        }

        var args = window?.Args ?? AppConversationLocator.ResumeArgs(t.App, conversation);
        var line = $"{exe} {window?.Line() ?? AppProcesses.JoinArgs(args)} (in {t.WorkDir})";
        var snapshot = await processes.SnapshotAsync(ct).ConfigureAwait(false);
        var apps = AppProcessesOf(snapshot, handle, exe, config.Current, out var unidentified);
        ProcessInfo? old;
        if (pid is { } wanted)
        {
            // --pid may name an app the client could not identify: the person chose it.
            old = apps.FirstOrDefault(p => p.Pid == wanted) ?? unidentified.FirstOrDefault(p => p.Pid == wanted);
            if (old is null)
            {
                return Refuse($"pid {wanted} is not {handle}'s app (its app processes: {Pids([.. apps, .. unidentified])})", t.App, conversation);
            }
        }
        else if (unidentified.Count > 0)
        {
            return Refuse($"the app process of {handle} could not be identified (nearest: {Pids(unidentified)}): name it with --pid", t.App, conversation);
        }
        else if (apps.Count > 1)
        {
            return Refuse($"{handle} runs in {apps.Count} app processes ({Pids(apps)}): name the one to restart with --pid", t.App, conversation);
        }
        else
        {
            old = apps.FirstOrDefault();
        }

        var plan = old is null
            ? $"start {line} (no running app of {handle} was found)"
            : $"stop {old.Name} (pid {old.Pid}) and everything it started, then start {line}";
        if (!confirmed && config.Current.Agents.GetValueOrDefault(handle)?.AllowRestart != true)
        {
            return new(handle, RestartOutcomes.NeedsConfirm, $"would {plan}: confirm with --yes (or set agents.{handle}.allowRestart)",
                t.App, conversation, old?.Pid, null, line);
        }

        if (FolderOwner.Settle(handle, t.App, t.WorkDir, config, clientExe ?? AgentWindowOpener.CurrentClientExe() ?? Environment.ProcessPath, config.FilePath,
                host.IsAtHome, log) is { } others)
        {
            return Refuse(others, t.App, conversation);
        }

        if (window is not null)
        {
            // CB-3615: now it starts: the board is asked again, and records the mode.
            (window, var refusal) = await PlanWindowAsync(t.WorkDir, conversation, exe, peek: false).ConfigureAwait(false);
            if (window is null) return Refuse(refusal!, t.App, conversation);
            args = window.Args;
            line = $"{exe} {window.Line()} (in {t.WorkDir})";
        }

        try
        {
            window?.Write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Refuse($"could not write the window's board setting {window!.File}: {e.Message}", t.App, conversation);
        }

        var before = host.AttachedFor(handle)?.RunId; // the old app's board connection: the new app must attach a new one
        if (old is not null)
        {
            try
            {
                processes.KillTree(old.Pid);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return new(handle, RestartOutcomes.Refused, $"could not stop {old.Name} (pid {old.Pid}): {e.Message}; nothing was started",
                    t.App, conversation, old.Pid, null, line);
            }
        }

        var startedAt = clock.GetUtcNow();
        int newPid;
        try
        {
            newPid = processes.StartVisible(window?.Program ?? exe, args, t.WorkDir, handle);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new(handle, RestartOutcomes.StartFailed,
                $"{(old is null ? "" : $"stopped pid {old.Pid}, but ")}could not start the app: {e.Message}. Start it by hand: {line}",
                t.App, conversation, old?.Pid, null, line);
        }

        for (var read = 0; read < Math.Max(1, VerifyReads); read++)
        {
            if (read > 0 && VerifyDelay > TimeSpan.Zero)
            {
                await Task.Delay(VerifyDelay, clock, ct).ConfigureAwait(false);
            }

            if (host.AttachedFor(handle) is { } attached && attached.RunId != before && attached.AttachedAt >= startedAt)
            {
                if (config.Current.Project is { } p)
                {
                    store.SaveConversation(p, handle, new AppConversation(t.App, conversation, t.WorkDir, clock.GetUtcNow()));
                }

                return new(handle, RestartOutcomes.Restarted,
                    $"{(old is null ? "started" : $"stopped pid {old.Pid}, started")} pid {newPid} on conversation {conversation}; its board connection attached",
                    t.App, conversation, old?.Pid, newPid, line);
            }
        }

        var why = window is null
            ? $"check the app's MCP setting (coordboard-client link {FolderOwner.Address(handle, config.Current)})"
            : await ClaudeWindow.WhyNotAttachedAsync(host, processes, handle, config.Current, newPid, startedAt, ct).ConfigureAwait(false);
        return new(handle, RestartOutcomes.NotVerified,
            $"started pid {newPid} on conversation {conversation}, but its board connection did not attach in time: {why}",
            t.App, conversation, old?.Pid, newPid, line);
    }

    private (string App, string WorkDir)? Target(string handle)
    {
        var local = config.Current.Agents.GetValueOrDefault(handle);
        if (local?.WorkDir is not { Length: > 0 } dir)
        {
            return null;
        }

        var app = local.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : host.Find(handle)?.App ?? "generic";
        return (DefaultAdapters.NormalizeApp(app), dir);
    }

    /// <summary>
    /// The agent's running app processes: the app above each <c>coordboard-client mcp &lt;handle&gt;</c> it started (the
    /// nearest ancestor named like the app, else the nearest non-shell one when it is a script runtime that runs the app:
    /// node, bun or deno, as npm's <c>claude.cmd</c>), and the app under a <c>run &lt;handle&gt;</c> wrapper. The agent is the
    /// one of the project <paramref name="config"/> shows (CB-3503): one with the same name in another project is never its
    /// app. Public for tests.
    /// </summary>
    public static IReadOnlyList<ProcessInfo> AppProcessesOf(SystemSnapshot snapshot, string handle, string exe, ClientConfig config) =>
        AppProcessesOf(snapshot, handle, exe, config, out _);

    /// <summary>
    /// As <see cref="AppProcessesOf(SystemSnapshot, string, string, ClientConfig)"/>; <paramref name="unidentified"/> gets the nearest
    /// non-shell ancestor of each board connection whose app could not be identified (no app-named ancestor and not a script
    /// runtime, e.g. an IDE host such as Code.exe). Those are never stopped unless named with --pid: stopping a host's
    /// process tree is irreversible.
    /// </summary>
    public static IReadOnlyList<ProcessInfo> AppProcessesOf(SystemSnapshot snapshot, string handle, string exe, ClientConfig config, out IReadOnlyList<ProcessInfo> unidentified)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var appName = PortablePath.FileNameWithoutExtension(exe);
        var found = new Dictionary<int, ProcessInfo>();
        var unknown = new Dictionary<int, ProcessInfo>();
        var clients = snapshot.Processes.Select(p => (Process: p, Client: ClientProcess.From(p)))
            .Where(x => x.Client?.Address?.Means(handle, config) == true)
            .ToList();

        foreach (var (mcp, _) in clients.Where(x => x.Client!.Mode == "mcp"))
        {
            var chain = Ancestors(snapshot, mcp).TakeWhile(p => ClientProcess.From(p)?.Mode is not "run").ToList();
            if (chain.FirstOrDefault(p => NameIs(p, appName)) is { } named)
            {
                found[named.Pid] = named;
            }
            else if (chain.FirstOrDefault(p => !IsShell(p) && ClientProcess.From(p) is null) is { } nearest)
            {
                (ScriptRuntimes.Contains(PortablePath.FileNameWithoutExtension(nearest.Name)) ? found : unknown)[nearest.Pid] = nearest;
            }
        }

        unidentified = [.. unknown.Values.Where(p => !found.ContainsKey(p.Pid)).OrderBy(p => p.Pid)];

        foreach (var (wrapper, _) in clients.Where(x => x.Client!.Mode == "run"))
        {
            foreach (var child in snapshot.ChildrenOf(wrapper.Pid).Where(p => NameIs(p, appName)))
            {
                found[child.Pid] = child;
            }
        }

        return [.. found.Values.OrderBy(p => p.Pid)];
    }

    private static IEnumerable<ProcessInfo> Ancestors(SystemSnapshot snapshot, ProcessInfo p)
    {
        var seen = new HashSet<int> { p.Pid };
        while (snapshot.Find(p.ParentPid) is { } parent && seen.Add(parent.Pid))
        {
            yield return parent;
            p = parent;
        }
    }

    /// <summary>CB-4196: whether the process is the app itself or a script runtime that may run it (npm's claude), not a terminal or shell around it.</summary>
    internal static bool RunsApp(ProcessInfo p, string appName) =>
        NameIs(p, appName) || ScriptRuntimes.Contains(PortablePath.FileNameWithoutExtension(p.Name));

    private static bool NameIs(ProcessInfo p, string appName) =>
        string.Equals(PortablePath.FileNameWithoutExtension(p.Name), appName, StringComparison.OrdinalIgnoreCase);

    private static bool IsShell(ProcessInfo p) => Shells.Contains(PortablePath.FileNameWithoutExtension(p.Name));

    private static string Pids(IReadOnlyList<ProcessInfo> apps) =>
        apps.Count == 0 ? "none" : string.Join(", ", apps.Select(p => $"{p.Name} {p.Pid}"));
}
