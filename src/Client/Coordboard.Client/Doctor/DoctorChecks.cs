using System.Globalization;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;

namespace Coordboard.Client.Doctor;

/// <summary>
/// A coordboard-client process read from its command line: serve, <c>run &lt;handle&gt;</c>, <c>mcp &lt;handle&gt;</c>, or the
/// command that holds an agent's window open (<see cref="IsWindow"/>).
/// </summary>
public sealed record ClientProcess(ProcessInfo Process, string Exe, string Mode, string? Handle, string? ConfigPath, string? Child)
{
    /// <summary>The install folder (one per build, e.g. coordboard-cb-client-2c83c00).</summary>
    public string Install => PortablePath.FileName(PortablePath.DirectoryName(Exe) ?? Exe);

    /// <summary>The agent it runs for, as named on its command line: <c>handle</c> or <c>PROJECT/handle</c>; null when it names none.</summary>
    public AgentAddress? Address => string.IsNullOrWhiteSpace(Handle) ? null : AgentAddress.Parse(Handle);

    /// <summary>
    /// CB-2879: it only holds an agent's window open (<c>agent-window</c>, <c>kilo-session</c>) and ends with it. It launches no
    /// board connection, so it names no agent here: with a <see cref="Handle"/> it would count as a second launcher.
    /// </summary>
    public bool IsWindow => Mode is AgentWindowCommand.HelperCommand or KiloWindow;

    private const string KiloWindow = "kilo-session";

    public static ClientProcess? From(ProcessInfo p)
    {
        if (p.CommandLine is null || !p.Name.StartsWith("coordboard-client", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var t = CommandLine.Split(p.CommandLine);
        if (t.Count == 0)
        {
            return null;
        }

        var sep = t.IndexOf("--");
        var head = sep >= 0 ? t[..sep] : t;
        string? config = null;
        var words = new List<string>();
        for (var i = 1; i < head.Count; i++)
        {
            if (head[i] == "--config" && i + 1 < head.Count)
            {
                config = head[++i];
            }
            else if (!head[i].StartsWith('-'))
            {
                words.Add(head[i]);
            }
        }

        var mode = words.Count > 0 && words[0] is "run" or "mcp" or AgentWindowCommand.HelperCommand or KiloWindow ? words[0] : "serve";
        var handle = mode is "run" or "mcp" ? words.ElementAtOrDefault(1) : null;
        var child = sep >= 0 && sep + 1 < t.Count ? string.Join(' ', t[(sep + 1)..]) : null;
        return new ClientProcess(p, t[0], mode, handle?.ToLowerInvariant(), config, child);
    }
}

/// <summary>Windows-style command-line splitting (quotes group, backslashes are literal except before a quote).</summary>
public static class CommandLine
{
    public static List<string> Split(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var ch in line)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (any || current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (any || current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }
}

/// <summary>The checks of CB-368, each reproducing a failure debugged by hand on 2026-11-27.</summary>
public static class DoctorChecks
{
    public static IReadOnlyList<IDoctorCheck> All { get; } =
    [
        new Check("connection", Connection),
        new Check("not-homed", NotHomed),
        new Check("two-launchers", TwoLaunchers),
        new Check("app-without-board-tools", AppWithoutBoardTools),
        new Check("orphaned-bridge", OrphanedBridge),
        new Check("lost-run", LostRun),
        new Check("loop-stopped", LoopStopped),
        new Check("waiting-for-session", WaitingForSession),
        new Check("fallback-failed", FallbackFailed),
        new Check("mixed-installs", MixedInstalls),
        new Check("adapter-missing", AdapterMissing),
        new Check("acp-adapter", AcpAdapterMissing),
        new Check("work-folder", WorkFolders),
        new Check("folder-link", FolderLinks),
        new Check("kilo-board-tools", KiloBoardTools),
        new Check("app-sessions", AppSessions),
        new Check("packaged-appdata", PackagedAppData),
        new Check("stray-antigravity-entry", StrayAntigravityEntry),
        new Check("headless-rules", HeadlessRules),
    ];

    /// <summary>
    /// CB-2304: a Claude agent whose folder has no command rules is refused every command in a headless run, so it can't
    /// run commands; the finding says so, and the agent is not shown as free until the rules are written.
    /// </summary>
    public static IEnumerable<DoctorFinding> HeadlessRules(DoctorContext c)
    {
        foreach (var (handle, agent) in c.Config.Agents)
        {
            if (agent.App != "claude-code" || string.IsNullOrEmpty(agent.WorkDir)) continue;
            // CB-2304 (review round 2): the same answer as the hold on claims and the agent report.
            var (allowed, why) = Setup.HeadlessPermissions.Assess(agent.WorkDir, Agents.Claude.ClaudeStartArgs.RunArgs(DefaultAdapters.Resolve(c.Config, agent.App).FreshArgs,
                c.StartsInBypass?.Invoke(handle) ?? c.Agents.Any(a => a.Handle == handle && a.StartMode == Server.StartModeAnswer.Bypass))); // CB-3615
            if (allowed) continue;

            yield return new("headless-rules:" + handle, "headless-rules", handle, Severities.Medium,
                $"{handle}: {why}",
                $"The rules a headless run in {agent.WorkDir} reads refuse it: {why}. Every edit and command in such a run is refused, and the agent gets no work.",
                $"Read the standard command rules and say yes to them once for this device: run {Setup.WorkRules.ApproveCommand} in a terminal here. They are then written for this agent.",
                FixKinds.Manual, "CB-2304");
        }
    }

    private sealed class Check(string name, Func<DoctorContext, IEnumerable<DoctorFinding>> run) : IDoctorCheck
    {
        public string Name => name;

        public IEnumerable<DoctorFinding> Run(DoctorContext context) => run(context);
    }

    private static string Pid(int pid) => pid.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The coordboard-client processes of this client: same config file, or a config for the same port (another file for
    /// the same device counts; a client of another board on another port does not).
    /// </summary>
    private static IReadOnlyList<ClientProcess> Clients(DoctorContext c) =>
        [.. c.System.Processes.Select(ClientProcess.From).OfType<ClientProcess>().Where(p => IsMine(c, p))];

    /// <summary>
    /// CB-3503: those of them that run for an agent of the project this doctor looks at, with the agent's plain handle. An agent
    /// of another project the client serves is that project's doctor's. One of a project the client does not serve at all is
    /// nobody's, so the first project's doctor names it, as it was written.
    /// </summary>
    private static List<ClientProcess> AgentClients(DoctorContext c) =>
        [.. Clients(c).Select(p => p.Address is not { } a ? null
            : a.Means(a.Handle, c.Config) ? p with { Handle = a.Handle }
            : c.Config.EnrolmentKey is null && !c.Config.Projects.Exists(e => string.Equals(e.Project, a.Project, StringComparison.OrdinalIgnoreCase)) ? p
            : null).OfType<ClientProcess>()];

    private static bool IsMine(DoctorContext c, ClientProcess p) => ConfigIsMine(p.ConfigPath, c.ConfigPath, c.Config.Port, c.ReadFile);

    /// <summary>
    /// A launcher's <c>--config</c> (null: the default client.json) is this client's: the same file, or a config for the
    /// same port. Public for the CB-697 fix, which must judge Antigravity entries exactly as the check does.
    /// </summary>
    public static bool ConfigIsMine(string? configPath, string? myConfigPath, int myPort, Func<string, string?> readFile)
    {
        ArgumentNullException.ThrowIfNull(readFile);
        var path = configPath ?? Config.ConfigStore.DefaultPath();
        if (myConfigPath is { } mine && string.Equals(Full(path), Full(mine), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return PortOf(readFile, path) == myPort;
    }

    private static string Full(string path)
    {
        try
        {
            return PortablePath.FullPath(Environment.ExpandEnvironmentVariables(path));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static int? PortOf(Func<string, string?> readFile, string path)
    {
        if (readFile(Full(path)) is not { } text)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("port", out var v) && v.TryGetInt32(out var port) ? port : 7788;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The id of "board events are not arriving".</summary>
    internal const string PushFinding = "connection:push";

    /// <summary>The client can't reach the board or the device isn't approved: nothing else works.</summary>
    public static IEnumerable<DoctorFinding> Connection(DoctorContext c)
    {
        if (c.DeviceStatus != Hosting.DeviceStatuses.Approved)
        {
            yield return new("connection:device", "connection", null, Severities.Critical,
                $"This device is {c.DeviceStatus}",
                $"device status '{c.DeviceStatus}' for {c.Config.Server} project {c.Config.Project}",
                c.DeviceStatus switch
                {
                    Hosting.DeviceStatuses.Unreachable => "The board is not reachable: the client retries by itself. Check the API is up.",
                    Hosting.DeviceStatuses.Error => "The board refused the status check (the device token may need a re-enrol): the client retries by itself. See the client log.",
                    Hosting.DeviceStatuses.Pending => "A project admin approves this device on the board (Devices).",
                    _ => "Sign in and enrol the device in the local page.",
                },
                c.DeviceStatus is Hosting.DeviceStatuses.Unreachable or Hosting.DeviceStatuses.Error ? FixKinds.Auto : FixKinds.Manual);
        }
        else if (c.PushState != "live")
        {
            yield return new(PushFinding, "connection", null, Severities.High,
                "Board events are not arriving (push is " + c.PushState + ")",
                $"push state '{c.PushState}' while the device is approved",
                "The client reconnects by itself; if it stays down, restart the client.", FixKinds.Auto, "CB-351");
        }
    }

    /// <summary>An app is started as an agent this device doesn't host (claude-qa-ux, board-monitor on 2026-11-27).</summary>
    public static IEnumerable<DoctorFinding> NotHomed(DoctorContext c)
    {
        if (c.DeviceStatus != Hosting.DeviceStatuses.Approved)
        {
            yield break; // the homed list is only known once the device is approved and synced
        }

        var homed = new HashSet<string>(c.HomedAgents, StringComparer.OrdinalIgnoreCase);
        foreach (var g in AgentClients(c).Where(p => !homed.Contains(p.Handle!)).GroupBy(p => p.Handle!))
        {
            yield return new($"not-homed:{g.Key}", "not-homed", g.Key, Severities.High,
                $"{g.Key} is started on this device but not homed here",
                string.Join("; ", g.Select(p => $"{p.Mode} {g.Key} (pid {Pid(p.Process.Pid)})")) + $"; homed here: {string.Join(", ", homed.Order(StringComparer.Ordinal))}",
                "A project admin homes the agent on this device (Team > agent > Home device), or start it on its own device.",
                FixKinds.Manual, "CB-347");
        }

        foreach (var handle in c.Config.Agents.Keys.Where(h => !homed.Contains(h)).Order(StringComparer.Ordinal))
        {
            if (AgentClients(c).Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase)))
            {
                continue; // reported above
            }

            yield return new($"not-homed-config:{handle}", "not-homed", handle, Severities.Low,
                $"{handle} is configured here but not homed on this device",
                $"agents.{handle} in {c.ConfigPath ?? "client.json"}; the board's homed list for this device does not have it",
                "Remove it from client.json, or have a project admin home it here.", FixKinds.Manual, "CB-322");
        }
    }

    public static IEnumerable<DoctorFinding> PackagedAppData(DoctorContext c)
    {
        var paths = new[]
        {
            c.ConfigPath,
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        };
        var hit = paths.FirstOrDefault(Config.ConfigStore.IsPackagedAppData);
        if (hit is not null)
        {
            yield return new("packaged-appdata", "packaged-appdata", null, Severities.High,
                "Client config or data is inside a packaged app's private AppData copy",
                $"Detected packaged LocalCache path: {hit}; processes outside the package (such as Antigravity) cannot see it.",
                "Start coordboard-client from a normal terminal, or pass --config pointing to a shared folder outside AppData\\Local\\Packages.",
                FixKinds.Manual, "CB-458");
        }
    }

    /// <summary>
    /// CB-697: Antigravity's MCP config is global to the machine (every agy window and run starts its servers), so a
    /// <c>coordboard-&lt;handle&gt;</c> entry there for an agent that is not an Antigravity agent homed on this device
    /// starts that agent's board server from every Antigravity window, which then takes the agent's session over
    /// (kilo-dev-3/-4 on 2026-12-04).
    /// </summary>
    public static IEnumerable<DoctorFinding> StrayAntigravityEntry(DoctorContext c)
    {
        if (c.DeviceStatus != Hosting.DeviceStatuses.Approved || c.AntigravityHomes is not { Count: > 0 } homes)
        {
            yield break; // the agents and their board apps are only known once the device is approved and synced
        }

        var homed = new HashSet<string>(c.HomedAgents, StringComparer.OrdinalIgnoreCase);
        var found = new List<(string Handle, string Entry, string File)>();
        foreach (var file in homes.Select(h => Path.Combine(h, "mcp_config.json")))
        {
            foreach (var e in StrayAntigravity.Entries(c.ReadFile(file)))
            {
                if (ConfigIsMine(e.ConfigPath, c.ConfigPath, c.Config.Port, c.ReadFile) && !StrayAntigravity.Belongs(e.Handle, homed, c.Agents))
                {
                    found.Add((e.Handle, e.Name, file));
                }
            }
        }

        foreach (var g in found.GroupBy(f => f.Handle, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var agent = c.Agents.FirstOrDefault(a => string.Equals(a.Handle, g.Key, StringComparison.OrdinalIgnoreCase));
            var what = !homed.Contains(g.Key)
                ? "not homed on this device"
                : agent?.App is { Length: > 0 } app ? $"a {LauncherApps.DisplayName(app)} agent on the board" : "an agent whose app the board doesn't name";
            yield return new($"stray-antigravity-entry:{g.Key.ToLowerInvariant()}", "stray-antigravity-entry", g.Key, Severities.High,
                $"Antigravity starts {g.Key}'s board server, but {g.Key} is not an Antigravity agent here",
                string.Join("; ", g.Select(f => $"{f.Entry} in {f.File}")) + $": {g.Key} is {what}. Antigravity's MCP config is global to the machine, "
                + "so every Antigravity window starts this server and it takes the agent's session over",
                "coordboard-client doctor --fix --yes removes only these entries (a .bak copy of each file is kept); every other server stays.",
                FixKinds.Confirm, "CB-697");
        }
    }

    /// <summary>More than one launcher attaches the same agent (kilo-dev: run wrapper + kilo.json mcp).</summary>
    public static IEnumerable<DoctorFinding> TwoLaunchers(DoctorContext c)
    {
        foreach (var g in AgentClients(c).GroupBy(p => p.Handle!).Where(g => g.Count() > 1))
        {
            yield return new($"two-launchers:{g.Key}", "two-launchers", g.Key, Severities.Medium,
                $"{g.Key} is launched {g.Count()} times on this device",
                // CB-697: each mcp server names the app that started it, so a stray app is visible in the incident.
                string.Join("; ", g.Select(p => $"{p.Mode} (pid {Pid(p.Process.Pid)}, {p.Install}{StartedBy(c, p)})")),
                "Only one launcher may hold the agent: the newest mcp session takes it over (CB-331). Start the app one way only "
                + "(either the app's own MCP setting, or `run`, not both).",
                FixKinds.Manual, "CB-331");
        }
    }

    /// <summary>
    /// The app runs under a <c>run</c> wrapper, its folder's MCP setting starts <c>coordboard-client mcp</c>, but no such
    /// server runs under the app: it has no board tools (kilo-dev 2026-11-27, kilo.exe pid 36848).
    /// </summary>
    public static IEnumerable<DoctorFinding> AppWithoutBoardTools(DoctorContext c)
    {
        foreach (var wrapper in AgentClients(c).Where(p => p.Mode == "run"))
        {
            var handle = wrapper.Handle!;
            if (!c.Config.Agents.TryGetValue(handle, out var local) || local.WorkDir is not { } dir || !UsesMcpServer(c, dir, handle))
            {
                continue;
            }

            var address = Agents.FolderOwner.Address(handle, c.Config);

            // CB-396: the wrapper's child can be the board bridge itself (`run <agent> -- python bridge.py <port>`): that is
            // the board connection, not an agent app, and never has an mcp child.
            foreach (var app in c.System.ChildrenOf(wrapper.Process.Pid).Where(p => !IsBoardHelper(p)))
            {
                var hasServer = c.System.DescendantsOf(app.Pid).Select(ClientProcess.From)
                    .Any(p => p is { Mode: "mcp" } && p.Address?.Means(handle, c.Config) == true);
                if (!hasServer)
                {
                    yield return new($"app-without-board-tools:{handle}:{Pid(app.Pid)}", "app-without-board-tools", handle, Severities.High,
                        $"{handle}'s app ({app.Name}, pid {Pid(app.Pid)}) has no board tools",
                        $"started by `run {address}` (pid {Pid(wrapper.Process.Pid)}); the MCP setting in {dir} starts `coordboard-client mcp {address}`, "
                        + "but no such server runs under the app (it was refused or exited)",
                        $"Restart the app on its last conversation: coordboard-client doctor restart {address} --yes (CB-370); start it without the run wrapper.",
                        FixKinds.Confirm, "CB-370");
                }
            }
        }
    }

    /// <summary>
    /// CB-397: one agent runs in several app sessions on this device, and only one of them holds the board connection
    /// (claude-newcard 2026-11-27: the idle 'board loop' session held the attach through its mcp server, the 'retry'
    /// session the PO typed in had no board tools). The finding names every session and the one that owns the connection.
    /// </summary>
    public static IEnumerable<DoctorFinding> AppSessions(DoctorContext c)
    {
        var clients = AgentClients(c);
        foreach (var g in clients.GroupBy(p => p.Handle!, StringComparer.OrdinalIgnoreCase))
        {
            var handle = g.Key;
            // Each launcher belongs to one app: an `mcp` server to the app that started it, a `run` wrapper to the app it
            // runs. One app can have several launchers (a refused server and the one after an /mcp reload): keep them all.
            var pairs = g.Select(l => (App: l.Mode == "mcp" ? AppAbove(c, l.Process) : AppBelow(c, l.Process), Launcher: l))
                .Where(x => x.App is not null).Select(x => (App: x.App!, x.Launcher)).ToList();
            var apps = pairs.GroupBy(x => x.App.Pid).Select(x => (App: x.First().App, Launchers: x.Select(y => y.Launcher).ToList())).ToList();
            if (apps.Count < 2)
            {
                continue;
            }

            var run = c.AttachedRuns.Where(r => string.Equals(r.Handle, handle, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.StartedAt).FirstOrDefault();
            // Review r1: the holder is matched against every launcher of an app, not only the first one seen.
            var owner = run?.OwnerPid is not { } ownerPid ? null : apps
                .Where(a => a.App.Pid == ownerPid || a.Launchers.Exists(l => l.Process.Pid == ownerPid))
                .Select(a => (int?)a.App.Pid).FirstOrDefault();
            var newest = apps.OrderByDescending(a => a.App.StartedAt ?? DateTimeOffset.MinValue).ThenByDescending(a => a.App.Pid).First().App;
            var sessions = string.Join("; ", apps.OrderBy(a => a.App.StartedAt ?? DateTimeOffset.MinValue).Select(a =>
                $"{a.App.Name} pid {Pid(a.App.Pid)}{(LauncherApps.FromProcessName(a.App.Name) is { } key ? $" ({LauncherApps.DisplayName(key)})" : "")}{(a.App.StartedAt is { } s ? $" (started {s:u})" : "")} via "
                + string.Join(", ", a.Launchers.Select(l => $"`{l.Mode} {handle}` pid {Pid(l.Process.Pid)} ({l.Install})"))));
            var last = run?.LastCallAt is { } at
                ? $"last board call {at:u} ({(int)(c.Now - at).TotalMinutes} min ago; a waiting board_wait counts from its start)"
                : "no board call since it attached";
            var holder = (owner, run) switch
            {
                ({ } o, { } r) => $"the board connection belongs to {apps.First(a => a.App.Pid == o).App.Name} pid {Pid(o)}, attached {r.StartedAt:u}, {last}",
                (null, { OwnerPid: null } r) => $"the board connection is a client-hosted MCP session (HTTP, CB-334), attached {r.StartedAt:u}, {last}",
                _ => "no session holds the board connection",
            };
            var fix = owner is { } held && held != newest.Pid
                ? $"End the session you don't use (pid {Pid(held)} holds the connection), or move the connection to the newest one (pid {Pid(newest.Pid)}): "
                  + "in that session reload its MCP servers (Claude Code: /mcp) and it takes the agent over (CB-331). No button does this; Restart ends the app."
                : "Close the sessions you don't use; one app session per agent keeps its board tools in the session you type in. "
                  + "A session without the board tools gets them when you reload its MCP servers in the app (Claude Code: /mcp); no button does this.";
            yield return new($"app-sessions:{handle}", "app-sessions", handle, Severities.Medium,
                $"{handle} has {apps.Count} app sessions on this device",
                $"{sessions}; {holder}", fix, FixKinds.Confirm, "CB-397");
        }
    }

    private static ProcessInfo? AppAbove(DoctorContext c, ProcessInfo server) => ProcessTree.AppAbove(c.System, server);

    /// <summary>CB-697: ", started by agy.exe (Antigravity)" for an mcp server whose app is known, else empty.</summary>
    private static string StartedBy(DoctorContext c, ClientProcess p) =>
        p.Mode == "mcp" && AppAbove(c, p.Process) is { } app ? $", started by {LauncherApps.Describe(app)} pid {Pid(app.Pid)}" : "";

    private static ProcessInfo? AppBelow(DoctorContext c, ProcessInfo wrapper) => ProcessTree.AppBelow(c.System, wrapper);

    /// <summary>A process that is part of the board connection (bridge, cbagent helper, another coordboard-client), not an agent app.</summary>
    public static bool IsBoardHelper(ProcessInfo p) => ProcessTree.IsBoardHelper(p);

    /// <summary>True when an MCP setting in the folder starts <c>coordboard-client mcp &lt;handle&gt;</c> for this project's agent (<see cref="AgentAddress.Means"/>).</summary>
    public static bool UsesMcpServer(DoctorContext c, string dir, string handle)
    {
        List<string> names = [new AgentAddress(c.Config.Project, handle).ToString()];
        if (c.Config.EnrolmentKey is null)
        {
            names.Add(handle);
        }

        foreach (var file in new[] { "kilo.json", ".mcp.json", Path.Combine(".kilocode", "mcp.json") })
        {
            if (c.ReadFile(Path.Combine(dir, file)) is not { } text)
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var raw = doc.RootElement.GetRawText();
                if (raw.Contains("coordboard-client", StringComparison.OrdinalIgnoreCase)
                    && raw.Contains("\"mcp\"", StringComparison.Ordinal)
                    && names.Exists(n => raw.Contains($"\"{n}\"", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // an unreadable setting starts nothing
            }
        }

        return false;
    }

    /// <summary>
    /// A bridge whose wrapper is gone keeps its port with a revoked token, or two bridges share one port: calls get 401
    /// (cb-monitor's bridge on 7806, 2026-11-27).
    /// </summary>
    public static IEnumerable<DoctorFinding> OrphanedBridge(DoctorContext c)
    {
        var bridges = c.System.Processes
            .Where(p => p.Name.StartsWith("python", StringComparison.OrdinalIgnoreCase) && p.CommandLine is not null)
            .Select(p => (Process: p, Args: CommandLine.Split(p.CommandLine!)))
            .Where(b => b.Args.Any(a => a.EndsWith("bridge.py", StringComparison.OrdinalIgnoreCase)))
            .Select(b => (b.Process, Port: b.Args[^1].All(char.IsAsciiDigit) ? b.Args[^1] : null))
            .ToList();
        foreach (var b in bridges.Where(b => !c.System.IsAlive(b.Process.ParentPid)))
        {
            yield return new($"orphaned-bridge:{Pid(b.Process.Pid)}", "orphaned-bridge", null, Severities.Medium,
                $"A bridge (pid {Pid(b.Process.Pid)}, port {b.Port}) outlived its wrapper",
                $"parent pid {Pid(b.Process.ParentPid)} is gone; its local token was revoked, so calls through it get 401",
                "End the orphaned bridge (it is not in the client's job object, so the doctor never ends it by itself: CB-369).", FixKinds.Confirm, "CB-370");
        }

        foreach (var g in bridges.Where(b => b.Port is not null).GroupBy(b => b.Port!).Where(g => g.Count() > 1))
        {
            yield return new($"shared-bridge-port:{g.Key}", "orphaned-bridge", null, Severities.High,
                $"{g.Count()} bridges run for port {g.Key}",
                string.Join("; ", g.Select(b => $"pid {Pid(b.Process.Pid)} (parent {Pid(b.Process.ParentPid)}{(c.System.IsAlive(b.Process.ParentPid) ? "" : ", gone")})")),
                "End the bridge whose wrapper is gone; keep the newest (inferred from the process list: never ended by the doctor itself, CB-369).", FixKinds.Confirm, "CB-370");
        }
    }

    /// <summary>A hand-started run whose owner process is gone (the client releases it on its 30 s sweep).</summary>
    public static IEnumerable<DoctorFinding> LostRun(DoctorContext c)
    {
        if (c.System.Processes.Count == 0)
        {
            yield break; // no process list: can't tell
        }

        foreach (var r in c.AttachedRuns.Where(r => r.OwnerPid is { } pid && !c.System.IsAlive(pid)))
        {
            yield return new($"lost-run:{r.RunId}", "lost-run", r.Handle, Severities.Low,
                $"{r.Handle}'s attached session ended without detaching",
                $"run {r.RunId} attached {r.StartedAt:u} by pid {Pid(r.OwnerPid!.Value)}, which is gone",
                "Released on the next sweep (30 s), or now by doctor --fix.", FixKinds.Auto);
        }
    }

    /// <summary>The loop detector stopped a session (cb-monitor 2026-11-27: periodic reads counted as a loop).</summary>
    public static IEnumerable<DoctorFinding> LoopStopped(DoctorContext c)
    {
        foreach (var r in c.AttachedRuns.Where(r => r.Looping))
        {
            yield return new($"loop-stopped:{r.RunId}", "loop-stopped", r.Handle, Severities.Medium,
                $"{r.Handle}'s session was stopped by the loop detector",
                $"run {r.RunId} attached {r.StartedAt:u}: every board call now answers 'Loop detected'",
                "doctor --fix resets the session's loop counters; if it loops again, re-attach the session (restart its bridge or app) (CB-365).", FixKinds.Auto, "CB-365");
        }
    }

    /// <summary>An attached-only agent has had messages waiting with no session for 10 minutes (CB-330).</summary>
    public static IEnumerable<DoctorFinding> WaitingForSession(DoctorContext c)
    {
        foreach (var a in c.Agents)
        {
            // CB-721: the fallback-failed incident already names what was tried — don't also raise the generic one.
            if (a.FallbackFailedAt is not null)
            {
                continue;
            }

            if (a.WaitingForSessionSince is { } since && c.Now - since >= TimeSpan.FromMinutes(10))
            {
                yield return new($"waiting-for-session:{a.Handle}", "waiting-for-session", a.Handle, Severities.Medium,
                    $"{a.Handle} has work waiting and no session",
                    $"wakes waiting since {since:u} ({(int)(c.Now - since).TotalMinutes} min); nothing was claimed",
                    $"Start {a.Handle}'s app on its last conversation: coordboard-client doctor restart {Agents.FolderOwner.Address(a.Handle, c.Config)} --yes.", FixKinds.Confirm, "CB-370");
            }
        }
    }

    /// <summary>
    /// CB-721 slice 3: the client gave up starting this agent — it asked a connected agent how to run it, waited an
    /// hour, and got no usable answer, or the answer's recipe failed to start serve. One incident naming what was
    /// tried, instead of the repeated waiting-for-session one.
    /// </summary>
    public static IEnumerable<DoctorFinding> FallbackFailed(DoctorContext c)
    {
        foreach (var a in c.Agents)
        {
            if (a.FallbackFailedAt is { } failedAt && a.FallbackFailureDetail is { } detail)
            {
                yield return new($"fallback-failed:{a.Handle}", "fallback-failed", a.Handle, Severities.Medium,
                    $"{a.Handle} cannot start: the client gave up",
                    $"gave up {failedAt:u}: {detail}",
                    $"Fix how {a.Handle} runs — a run recipe on the agent's page, or its app CLI installed — then start it: coordboard-client doctor restart {Agents.FolderOwner.Address(a.Handle, c.Config)} --yes.",
                    FixKinds.Manual, "CB-721");
            }
        }
    }

    /// <summary>Several client installs (builds) or several configs for one device run at once (CB-338).</summary>
    public static IEnumerable<DoctorFinding> MixedInstalls(DoctorContext c)
    {
        var clients = Clients(c);
        // CB-2879: a window that was open during a client update keeps the old build until it is closed; nothing is mixed up.
        var working = clients.Where(p => !p.IsWindow).ToList();
        var installs = working.Select(p => p.Install).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        if (installs.Count > 1)
        {
            yield return new("mixed-installs:builds", "mixed-installs", null, Severities.Low,
                $"{installs.Count} client builds run at once",
                string.Join("; ", installs.Select(i => $"{i}: {string.Join(", ", working.Where(p => p.Install.Equals(i, StringComparison.OrdinalIgnoreCase)).Select(p => p.Handle ?? p.Mode))}")),
                "Install one build and restart the wrappers and app MCP settings on it.", FixKinds.Confirm, "CB-338");
        }

        var configs = clients.Select(p => p.ConfigPath).OfType<string>().Select(PortablePath.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var mine = c.ConfigPath is null ? null : PortablePath.FullPath(c.ConfigPath);
        var sameDevice = configs.Where(p => !string.Equals(p, mine, StringComparison.OrdinalIgnoreCase) && DeviceOf(c, p) == c.Config.DeviceId).ToList();
        if (sameDevice.Count > 0 && c.Config.DeviceId is { } id)
        {
            yield return new("mixed-installs:configs", "mixed-installs", null, Severities.Medium,
                "Another client.json claims this device",
                $"{string.Join(", ", sameDevice)} has device {id} like {mine ?? "this client's config"}: agents started with it read different settings and state",
                "Point every launcher at one client.json.", FixKinds.Confirm, "CB-338");
        }
    }

    private static Guid? DeviceOf(DoctorContext c, string path)
    {
        if (c.ReadFile(path) is not { } text)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("deviceId", out var d) && d.TryGetGuid(out var g) ? g : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// CB-1676: an agent's configured workDir must be a git worktree (or repository) of its own, not a plain folder another
    /// agent or the trunk shares. Checked from the filesystem, without spawning git.
    /// </summary>
    public static IEnumerable<DoctorFinding> WorkFolders(DoctorContext c)
    {
        foreach (var (handle, local) in c.Config.Agents.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(local.WorkDir))
            {
                continue;
            }

            var dir = local.WorkDir;
            string? reason = null;
            if (!Directory.Exists(dir))
            {
                reason = "the folder does not exist";
            }
            else if (!Directory.Exists(Path.Combine(dir, ".git")) && !File.Exists(Path.Combine(dir, ".git")))
            {
                reason = "it is not a git repository or worktree (no .git file or folder)";
            }

            if (reason is null)
            {
                continue;
            }

            yield return new($"work-folder:{handle}", "work-folder", handle, Severities.High,
                $"{handle}'s work folder is not a git worktree",
                $"{dir}: {reason}",
                $"Give {handle} its own git worktree: run coordboard-client link {Agents.FolderOwner.Address(handle, c.Config)} --app <app> --folder <worktree>, or set it up on this computer's local page.",
                FixKinds.Manual, "CB-1676");
        }
    }

    /// <summary>
    /// CB-3461: an agent's folder is linked to the board for another agent (it was taken over from that one): an app opened there
    /// by hand joins the board under the other name. The client's own starts link it again, or are refused while the other works here.
    /// </summary>
    public static IEnumerable<DoctorFinding> FolderLinks(DoctorContext c)
    {
        var homed = new HashSet<string>(c.HomedAgents, StringComparer.OrdinalIgnoreCase);
        foreach (var (handle, local) in c.Config.Agents.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!homed.Contains(handle) || local.WorkDir is not { Length: > 0 } dir || !Directory.Exists(dir))
            {
                continue;
            }

            var app = local.App is { Length: > 0 } configured && configured != AgentLocalConfig.AttachedSessionApp
                ? configured
                : c.Agents.FirstOrDefault(a => string.Equals(a.Handle, handle, StringComparison.OrdinalIgnoreCase))?.App;
            if (Agents.FolderOwner.Other(handle, app, dir, c.Config.Project, c.ConfigPath) is not { } other)
            {
                continue;
            }

            yield return new($"folder-link:{handle}", "folder-link", handle, Severities.Medium,
                $"{handle}'s work folder is linked to the board for {other}",
                $"{dir}: an app opened there by hand joins the board as {other}, not as {handle}; " + (homed.Contains(other)
                    ? $"{other} still works on this computer, so the client starts nothing for {handle} there"
                    : $"{other} no longer works on this computer, so the client links the folder again before it starts {handle} there"),
                $"Link it for {handle}: coordboard-client link {Agents.FolderOwner.Address(handle, c.Config)} --app {Agents.AgentFolders.LinkApp(app)} --folder \"{dir}\". Or give {handle} a folder of its own.",
                FixKinds.Manual, "CB-3461");
        }
    }

    /// <summary>
    /// CB-1583: a homed Kilo agent's folder needs the board MCP server in <c>kilo.json</c>: when the client wrote only
    /// the model (or the folder was never linked) the Kilo session starts with zero board tools.
    /// </summary>
    public static IEnumerable<DoctorFinding> KiloBoardTools(DoctorContext c)
    {
        var homed = new HashSet<string>(c.HomedAgents, StringComparer.OrdinalIgnoreCase);
        foreach (var (handle, local) in c.Config.Agents.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!homed.Contains(handle) || string.IsNullOrWhiteSpace(local.WorkDir))
            {
                continue;
            }

            var app = local.App is { Length: > 0 } configured && configured != Config.AgentLocalConfig.AttachedSessionApp
                ? configured
                : c.Agents.FirstOrDefault(a => string.Equals(a.Handle, handle, StringComparison.OrdinalIgnoreCase))?.App;
            var isKilo = local.KiloSessionPort is not null || Config.DefaultAdapters.NormalizeApp(app ?? "") == "kilo-code";
            if (!isKilo)
            {
                continue;
            }

            var path = Path.Combine(local.WorkDir, "kilo.json");
            var text = c.ReadFile(path);
            if (Setup.AgentLink.KiloJsonHasServer(text))
            {
                continue;
            }

            yield return new($"kilo-board-tools:{handle}", "kilo-board-tools", handle, Severities.High,
                $"{handle}'s kilo.json has no coordboard MCP server",
                text is null
                    ? $"{path} is missing: starting Kilo there gives no board tools"
                    : $"{path} has no mcp.coordboard server: a Kilo session started there has no board tools",
                $"Run coordboard-client link {Agents.FolderOwner.Address(handle, c.Config)} --app kilo --folder {local.WorkDir} to write the server, or restart the Kilo session (the client adds it before starting).",
                FixKinds.Manual, "CB-1583");
        }
    }

    /// <summary>An agent the client starts itself uses an adapter whose command can't be found (pinned paths, CB-337).</summary>
    public static IEnumerable<DoctorFinding> AdapterMissing(DoctorContext c)
    {
        foreach (var a in c.Agents.Where(a => !a.Retired))
        {
            c.Config.Agents.TryGetValue(a.Handle, out var local);
            if (local?.IsAttachedOnly == true)
            {
                continue;
            }

            var app = local?.App ?? a.App ?? "generic";
            var adapter = c.Config.Adapters.ContainsKey(app) || Config.DefaultAdapters.All.ContainsKey(app) ? Config.DefaultAdapters.Resolve(c.Config, app) : null;
            if (adapter?.Command is not { Length: > 0 } command)
            {
                continue;
            }

            if (Agents.CommandResolver.IsBundledClaude(command))
            {
                yield return new($"pinned-adapter:{a.Handle}", "pinned-adapter", a.Handle, Severities.Low,
                    $"{a.Handle} pins a versioned Claude Code path in client.json",
                    $"adapter '{app}' command '{command}' is a versioned Claude Desktop path",
                    "Set adapters.claude-code.command to \"claude\" in client.json so it resolves from PATH or the newest installed version.",
                    FixKinds.Manual, "CB-337");
            }

            if (c.ResolveCommand(command) is not null)
            {
                continue;
            }

            yield return new($"adapter-missing:{a.Handle}", "adapter-missing", a.Handle, Severities.High,
                $"{a.Handle} can't be started: '{command}' is not installed",
                $"adapter '{app}' command '{command}' was not found on PATH or at that path",
                "Install the app, or set the adapter's command in client.json (or mark the agent attachedOnly if you start it yourself).",
                FixKinds.Manual, "CB-337");
        }
    }

    /// <summary>
    /// CB-2205: a Claude Code agent whose ACP check uses claude-agent-acp, when the adapter is not installed. Its live
    /// console and ACP wakes fall back to MCP-only until the adapter is installed. CB-2286: the client installs it by itself
    /// (unless <c>autoInstallClaudeAcp</c> is off), so the finding names why that failed; the Install button stays.
    /// </summary>
    public static IEnumerable<DoctorFinding> AcpAdapterMissing(DoctorContext c)
    {
        foreach (var a in c.Agents.Where(a => !a.Retired))
        {
            c.Config.Agents.TryGetValue(a.Handle, out var local);
            var configuredApp = local?.App is { Length: > 0 } la && la != AgentLocalConfig.AttachedSessionApp ? la : a.App;
            if (!string.Equals(DefaultAdapters.NormalizeApp(configuredApp ?? ""), "claude-code", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var acpLine = local?.Acp;
            if (!string.IsNullOrWhiteSpace(acpLine) && acpLine.Trim().Equals(AcpRegistry.None, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var command = !string.IsNullOrWhiteSpace(acpLine)
                ? AcpAgentCommand.Parse(acpLine)
                : AcpRegistry.For("claude-code", null).Command;
            if (command is null || !AcpRegistry.IsClaudeAdapter(command.Executable) || c.ResolveCommand(command.Executable) is not null)
            {
                continue;
            }

            var automatic = !c.Config.AutoInstallClaudeAcp ? "; automatic install is off on this device"
                : c.AcpInstallFailure is { } failure ? $"; the automatic install failed: {failure.Reason} It is tried again at {failure.NextAttemptAt:yyyy-MM-dd HH:mm} UTC"
                : "; the client installs it automatically";
            yield return new($"acp-adapter-missing:{a.Handle}", "acp-adapter", a.Handle, Severities.Medium,
                "Claude ACP adapter not installed",
                $"{a.Handle} runs Claude Code and its ACP command '{command.Executable}' was not found on PATH or at a saved path; "
                + "the live console and ACP wakes fall back to MCP-only" + automatic,
                $"Install the Claude ACP adapter from this page or Devices and builds (Install), or run "
                + $"`coordboard-client cli install {AcpRegistry.ClaudeAdapter}`; the board asks for the PO's approval first.",
                FixKinds.Manual, "CB-2205", InstallCli: AcpRegistry.ClaudeAdapter);
        }
    }
}
