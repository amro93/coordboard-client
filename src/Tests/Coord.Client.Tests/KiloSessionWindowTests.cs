using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Security;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1582: on Linux/Xubuntu and macOS, Kilo's attach tab needs a visible terminal emulator via
/// <see cref="VisibleConsole"/>; a plain child process with no TTY opens no window.
/// </summary>
public sealed class KiloSessionWindowTests
{
    private const string WorkDir = "/home/me/my repo";
    private const string ClientExe = "/home/me/.dotnet/tools/coordboard-client";
    private const string KiloExe = "/home/me/.kilo/bin/kilo";

    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    private static readonly Func<string, string?> X11 = Env(("DISPLAY", ":0"));

    private static Func<string, string?> Installed(params string[] names) =>
        name => names.Contains(name) ? $"/usr/bin/{name}" : null;

    [Fact]
    public void Linux_StartAttachTab_uses_x_terminal_emulator_and_preserves_args_and_spaces()
    {
        var started = new List<ProcessStartInfo>();
        var launcher = new RealKiloProcessLauncher(
            ConsoleHost.Linux,
            X11,
            name => name == "x-terminal-emulator" ? "/cb-test/x-terminal-emulator" : null, // no link: not this computer's own default
            psi => { started.Add(psi); return 4101; },
            path => path == ClientExe);

        launcher.StartAttachTab("kilo-1", 47800, WorkDir, "ses_abc 123", ClientExe, KiloExe, "pw").ShouldBe(4101);

        var psi = started.ShouldHaveSingleItem();
        psi.FileName.ShouldBe("/cb-test/x-terminal-emulator");
        psi.WorkingDirectory.ShouldBe(WorkDir);
        psi.UseShellExecute.ShouldBeFalse();
        psi.ArgumentList.ShouldBe([
            "-T", "kilo-1", "-e", "/usr/bin/env", "KILO_DISABLE_TERMINAL_TITLE=1", "CLAUDE_CODE_DISABLE_TERMINAL_TITLE=1",
            ClientExe, "kilo-session", "kilo-1", "--attach", "47800", "--session", "ses_abc 123",
        ]);
    }

    [Fact]
    public void Linux_StartAttachTab_falls_back_to_xfce4_terminal_and_honors_TERMINAL()
    {
        var started = new List<ProcessStartInfo>();
        var xfce = new RealKiloProcessLauncher(
            ConsoleHost.Linux,
            X11,
            Installed("xfce4-terminal"),
            psi => { started.Add(psi); return 4102; },
            path => path == ClientExe);

        xfce.StartAttachTab("kilo-1", 47800, WorkDir, "ses_1", ClientExe, KiloExe, "pw").ShouldBe(4102);

        var xfcePsi = started.ShouldHaveSingleItem();
        xfcePsi.FileName.ShouldBe("/usr/bin/xfce4-terminal");
        xfcePsi.ArgumentList.ShouldBe([
            "--title=kilo-1", "--working-directory", WorkDir, "-x", ClientExe, "kilo-session", "kilo-1", "--attach", "47800", "--session", "ses_1",
        ]);

        started.Clear();
        var kitty = new RealKiloProcessLauncher(
            ConsoleHost.Linux,
            Env(("DISPLAY", ":0"), ("TERMINAL", "kitty")),
            Installed("x-terminal-emulator", "kitty"),
            psi => { started.Add(psi); return 4103; },
            path => path == ClientExe);

        kitty.StartAttachTab("kilo-1", 47800, WorkDir, null, ClientExe, KiloExe, "pw").ShouldBe(4103);

        var kittyPsi = started.ShouldHaveSingleItem();
        kittyPsi.FileName.ShouldBe("/usr/bin/kitty");
        kittyPsi.ArgumentList.ShouldBe(["--title", "kilo-1", "--directory", WorkDir, ClientExe, "kilo-session", "kilo-1", "--attach", "47800"]);
    }

    [Fact]
    public void Linux_StartAttachTab_fallback_to_kilo_attach_also_uses_VisibleConsole_and_sets_env()
    {
        var started = new List<ProcessStartInfo>();
        var launcher = new RealKiloProcessLauncher(
            ConsoleHost.Linux,
            X11,
            Installed("xfce4-terminal"),
            psi => { started.Add(psi); return 4104; },
            _ => false);

        launcher.StartAttachTab("kilo-1", 47800, WorkDir, "ses_9", null, KiloExe, "secret-pw").ShouldBe(4104);

        var psi = started.ShouldHaveSingleItem();
        psi.FileName.ShouldBe("/usr/bin/xfce4-terminal");
        psi.WorkingDirectory.ShouldBe(WorkDir);
        psi.UseShellExecute.ShouldBeFalse();
        psi.ArgumentList.ShouldBe([
            "--title=kilo-1", "--working-directory", WorkDir, "-x", KiloExe, "attach", "http://127.0.0.1:47800", "--dir", WorkDir, "--session", "ses_9",
        ]);
        psi.Environment["KILO_SERVER_PASSWORD"].ShouldBe("secret-pw");
        psi.Environment["KILO_SERVER_USERNAME"].ShouldBe("kilo");
    }

    [Fact]
    public void Linux_without_desktop_session_or_terminal_throws_and_starts_nothing()
    {
        var started = 0;
        var noDisplay = new RealKiloProcessLauncher(
            ConsoleHost.Linux,
            Env(),
            Installed("xfce4-terminal"),
            _ => ++started,
            path => path == ClientExe);

        Should.Throw<VisibleConsoleUnavailableException>(() =>
            noDisplay.StartAttachTab("kilo-1", 47800, WorkDir, "ses_1", ClientExe, KiloExe, "pw"))
            .Message.ShouldContain("no desktop session");
        noDisplay.CheckVisibleConsole(WorkDir).ShouldNotBeNull().ShouldContain("no desktop session");
        started.ShouldBe(0);

        var noTerminal = new RealKiloProcessLauncher(
            ConsoleHost.Linux,
            X11,
            Installed(),
            _ => ++started,
            path => path == ClientExe);

        Should.Throw<VisibleConsoleUnavailableException>(() =>
            noTerminal.StartAttachTab("kilo-1", 47800, WorkDir, "ses_1", ClientExe, KiloExe, "pw"))
            .Message.ShouldContain("no terminal emulator");
        noTerminal.CheckVisibleConsole(WorkDir).ShouldNotBeNull().ShouldContain("no terminal emulator");
        started.ShouldBe(0);
    }

    [Fact]
    public void MacOS_StartAttachTab_uses_osascript_with_quoted_paths()
    {
        var started = new List<ProcessStartInfo>();
        var launcher = new RealKiloProcessLauncher(
            ConsoleHost.MacOS,
            Env(),
            Installed(),
            psi => { started.Add(psi); return 4105; },
            path => path == ClientExe);

        launcher.StartAttachTab("kilo-1", 47800, "/Users/me/my repo", "ses_1", ClientExe, KiloExe, "pw").ShouldBe(4105);

        var psi = started.ShouldHaveSingleItem();
        psi.FileName.ShouldBe("osascript");
        psi.ArgumentList.ShouldContain(a => a.Contains("'/Users/me/my repo'", StringComparison.Ordinal) && a.Contains("'--attach' '47800'", StringComparison.Ordinal));
    }

    [Fact]
    public void Windows_StartAttachTab_keeps_wt_and_shell_execute_behavior()
    {
        var started = new List<ProcessStartInfo>();
        var withWt = new RealKiloProcessLauncher(
            ConsoleHost.Windows,
            Env(),
            name => name == "wt" ? @"C:\Windows\wt.exe" : null,
            psi => { started.Add(psi); return 4106; },
            _ => true);

        withWt.StartAttachTab("kilo-1", 47800, @"D:\Repos\cb", "ses_1", @"C:\client\coordboard-client.exe", @"C:\tools\kilo.exe", "pw").ShouldBe(4106);

        var wtPsi = started.ShouldHaveSingleItem();
        wtPsi.FileName.ShouldBe(@"C:\Windows\wt.exe");
        wtPsi.ArgumentList.ShouldBe([
            "-w", "coordboard", "new-tab", "--title", "kilo-1", "--suppressApplicationTitle", "-d", @"D:\Repos\cb",
            @"C:\client\coordboard-client.exe", "kilo-session", "kilo-1", "--attach", "47800", "--session", "ses_1",
        ]);

        started.Clear();
        var withoutWt = new RealKiloProcessLauncher(
            ConsoleHost.Windows,
            Env(),
            _ => null,
            psi => { started.Add(psi); return 4107; },
            _ => true);

        withoutWt.StartAttachTab("kilo-1", 47800, @"D:\Repos\cb", "ses_1", @"C:\client\coordboard-client.exe", @"C:\tools\kilo.exe", "pw").ShouldBe(4107);

        // CB-2008: without wt the window runs this client's kilo-session, which names its own console; the start is as before.
        var shellPsi = started.ShouldHaveSingleItem();
        shellPsi.FileName.ShouldBe(@"C:\client\coordboard-client.exe");
        shellPsi.UseShellExecute.ShouldBeTrue();
        shellPsi.WindowStyle.ShouldBe(ProcessWindowStyle.Normal);
    }

    private sealed class UnavailableConsoleLauncher : IKiloProcessLauncher
    {
        public string? ConsoleError { get; set; }
        public Exception? TabException { get; set; }
        public int ServesStarted { get; private set; }
        public bool IsPortInUse(int port) => false;
        public string? FindExe(string command) => command == "kilo" ? KiloExe : null;
        public string? CheckVisibleConsole(string workDir) => ConsoleError;
        public int StartServe(string kiloExe, int port, string workDir, string password, string? clientBinDir) => 5000 + ++ServesStarted;
        public Task<bool> WaitServeReadyAsync(int port, CancellationToken ct) => Task.FromResult(true);
        public int StartAttachTab(string handle, int port, string workDir, string? conversationId, string? clientExe, string kiloExe, string password,
            string? configPath = null, string? reportFile = null, string? project = null) =>
            throw TabException ?? new VisibleConsoleUnavailableException(ConsoleError ?? "no desktop session");
    }

    private sealed class RecordingProcesses : IAppProcesses
    {
        public SystemSnapshot Snapshot { get; set; } = SystemSnapshot.Empty;
        public List<int> KilledPids { get; } = [];
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
        public void KillTree(int pid) => KilledPids.Add(pid);
        public int StartVisible(string fileName, IReadOnlyList<string> args, string workDir) => 9001;
        public int StartDetached(string fileName, IReadOnlyList<string> args, string workDir) => 9001;
    }

    private sealed class StubHttp(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    [Fact]
    public async Task Restart_refuses_before_killing_old_session_when_no_visible_console_is_available()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-kilo-win-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var h = new HostHarness(c =>
        {
            c.Agents["kilo-1"] = new AgentLocalConfig { App = "kilo", WorkDir = dir, KiloSessionPort = 47800 };
        });
        h.AddAgent("kilo-1", app: "kilo");
        var creds = CredentialVault.InMemory();
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword(h.Config.Current.Project!, "kilo-1"), "pw");
        var staleMs = HostHarness.Start.AddMinutes(-10).ToUnixTimeMilliseconds();
        var http = new StubHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return new(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            if (path == "/session") return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new[] { new { id = "ses_old", time = new { updated = staleMs } } }), Encoding.UTF8, "application/json") };
            return new(HttpStatusCode.NotFound);
        });
        var pusher = new KiloSessionPusher(creds, h.Log, h.Clock, http);
        var launcher = new UnavailableConsoleLauncher { ConsoleError = "no desktop session here (neither DISPLAY nor WAYLAND_DISPLAY is set)" };
        var procs = new RecordingProcesses
        {
            Snapshot = new SystemSnapshot(
                [new ProcessInfo(777, 1, "kilo", "kilo serve --port 47800", null)],
                new Dictionary<int, IReadOnlyList<int>>()),
        };
        var mgr = new KiloSessionManager(h.Config, h.Host, creds, procs, pusher, h.Clock, h.Log, launcher, http, ClientExe);

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Refused);
        res.Detail.ShouldContain("no desktop session");
        res.Detail.ShouldContain("coordboard-client kilo-session kilo-1");
        procs.KilledPids.ShouldBeEmpty();
        launcher.ServesStarted.ShouldBe(0);
    }

    [Fact]
    public async Task OpenWindow_on_live_session_names_exact_manual_command_when_console_is_unavailable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-kilo-open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var h = new HostHarness(c =>
        {
            c.Agents["kilo-1"] = new AgentLocalConfig { App = "kilo", WorkDir = dir, KiloSessionPort = 47800 };
        });
        h.AddAgent("kilo-1", app: "kilo");
        var creds = CredentialVault.InMemory();
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword(h.Config.Current.Project!, "kilo-1"), "pw");
        var http = new StubHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return new(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            if (path == "/session") return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new[] { new { id = "ses_123", time = new { updated = 1000L } } }), Encoding.UTF8, "application/json") };
            return new(HttpStatusCode.NotFound);
        });
        var pusher = new KiloSessionPusher(creds, h.Log, h.Clock, http);
        var launcher = new UnavailableConsoleLauncher
        {
            TabException = new VisibleConsoleUnavailableException("no terminal emulator was found"),
        };
        var procs = new RecordingProcesses();
        var mgr = new KiloSessionManager(h.Config, h.Host, creds, procs, pusher, h.Clock, h.Log, launcher, http, ClientExe);

        var res = await mgr.OpenWindowAsync("kilo-1");

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("no terminal emulator");
        res.Detail.ShouldContain("coordboard-client kilo-session kilo-1 --attach 47800 --session ses_123");
    }

    #region CB-2966: the window's command gets this client's settings file and says how it went

    /// <summary>The words behind the client's program, however the terminal takes them.</summary>
    [Theory]
    [InlineData(ConsoleHost.Linux, "/usr/bin/xfce4-terminal", "xfce4-terminal")]
    [InlineData(ConsoleHost.Windows, "/usr/bin/wt", "wt")]
    public void The_windows_command_names_the_settings_file_only_when_it_is_an_own_one(ConsoleHost host, string terminal, string installed)
    {
        var started = new List<ProcessStartInfo>();
        var launcher = new RealKiloProcessLauncher(host, X11, Installed(installed), psi => { started.Add(psi); return 1; }, path => path == ClientExe);

        launcher.StartAttachTab("kilo-1", 47800, WorkDir, "ses_1", ClientExe, KiloExe, "pw");
        launcher.StartAttachTab("kilo-1", 47800, WorkDir, "ses_1", ClientExe, KiloExe, "pw", "/home/me/my c/client.json", "/tmp/w/window.txt", "TWO");

        started.ShouldAllBe(psi => psi.FileName == terminal);
        string[] plain = ["kilo-session", "kilo-1", "--attach", "47800", "--session", "ses_1"];
        started[0].ArgumentList.SkipWhile(a => a != ClientExe).Skip(1).ShouldBe(plain);
        started[1].ArgumentList.SkipWhile(a => a != ClientExe).Skip(1)
            .ShouldBe([.. plain, "--project", "TWO", "--config", "/home/me/my c/client.json", "--window-report", "/tmp/w/window.txt"]);
    }

    [Fact]
    public void Windows_without_wt_quotes_the_settings_file_in_the_one_line_it_starts()
    {
        var started = new List<ProcessStartInfo>();
        var launcher = new RealKiloProcessLauncher(ConsoleHost.Windows, Env(), _ => null, psi => { started.Add(psi); return 1; }, _ => true);

        launcher.StartAttachTab("kilo-1", 47800, @"D:\Repos\cb", null, @"C:\client\coordboard-client.exe", @"C:\tools\kilo.exe", "pw", @"D:\my c\client.json");

        started.ShouldHaveSingleItem().Arguments.ShouldBe("kilo-session kilo-1 --attach 47800 --config \"D:\\my c\\client.json\"");
    }

    [Fact]
    public void A_store_names_its_file_to_other_programs_only_when_they_would_not_find_it()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
        new ConfigStore(Path.Combine(root, "coordboard", "client.json"), new ClientConfig()).OwnFilePath.ShouldBeNull();
        new ConfigStore(null, new ClientConfig()).OwnFilePath.ShouldBeNull();
        var own = Path.Combine(Path.GetTempPath(), "cb-2966", "client.json");
        new ConfigStore(own, new ClientConfig()).OwnFilePath.ShouldBe(Path.GetFullPath(own));
    }

    /// <summary>Opens a window whose command writes <paramref name="says"/> to its report.</summary>
    private sealed class ReportingLauncher(Action<string?> says) : IKiloProcessLauncher
    {
        public List<(string? Config, string? Report, string? Project)> Tabs { get; } = [];
        public bool IsPortInUse(int port) => false;
        public string? FindExe(string command) => command == "kilo" ? KiloExe : null;
        public int StartServe(string kiloExe, int port, string workDir, string password, string? clientBinDir) => 5001;
        public Task<bool> WaitServeReadyAsync(int port, CancellationToken ct) => Task.FromResult(true);
        public int StartAttachTab(string handle, int port, string workDir, string? conversationId, string? clientExe, string kiloExe, string password,
            string? configPath = null, string? reportFile = null, string? project = null)
        {
            Tabs.Add((configPath, reportFile, project));
            says(reportFile);
            return 6001;
        }
    }

    private const string NoProject = "client has no project configured";

    private static async Task<(KiloSessionActionResult Result, ReportingLauncher Launcher, RecordingProcesses Processes, string Config, string Log)> OpenAsync(
        bool live, bool restart, Action<string?> says, bool further = false)
    {
        var dir = Directory.CreateTempSubdirectory("cb-2966-").FullName;
        var exe = Path.Combine(dir, "coordboard-client");
        await File.WriteAllTextAsync(exe, "");
        var workDir = Directory.CreateDirectory(Path.Combine(dir, "work")).FullName;
        using var h = new HostHarness(c => c.Agents["kilo-1"] = new AgentLocalConfig { App = "kilo", WorkDir = workDir, KiloSessionPort = live ? 47800 : null });
        h.AddAgent("kilo-1", app: "kilo");
        var creds = CredentialVault.InMemory();
        if (live) await creds.SetStringAsync(CredentialKeys.KiloSessionPassword(further ? "TWO" : "BIM", "kilo-1"), "pw");
        var staleMs = HostHarness.Start.AddMinutes(-10).ToUnixTimeMilliseconds();
        var http = new StubHttp(req => new(HttpStatusCode.OK)
        {
            Content = new StringContent(req.RequestUri!.AbsolutePath == "/session"
                ? JsonSerializer.Serialize(new[] { new { id = "ses_1", time = new { updated = staleMs } } }) : "{}", Encoding.UTF8, "application/json"),
        });
        var config = Path.Combine(dir, "own.json");
        var launcher = new ReportingLauncher(says);
        var processes = new RecordingProcesses();
        var store = new ConfigStore(config, h.Config.Current);
        if (further)
        {
            // The agent belongs to the client's second project; the first one has none of that name.
            store = new ConfigStore(config, new ClientConfig
            {
                Server = "https://board.test", Project = "ONE",
                Projects = [new EnrolmentConfig { Server = "https://board.test", Project = "TWO", Agents = h.Config.Current.Agents }],
            });
            store = store.ForEnrolment(store.Current.Projects[0].Key);
        }

        var mgr = new KiloSessionManager(store, h.Host, creds, processes, new KiloSessionPusher(creds, h.Log, h.Clock, http), h.Clock, h.Log, launcher, http, exe)
        {
            WindowReportWait = TimeSpan.FromMilliseconds(300),
            WindowStays = TimeSpan.FromMilliseconds(300),
        };
        var result = restart ? await mgr.StartOrRestartAsync("kilo-1", restart: true) : await mgr.OpenWindowAsync("kilo-1");
        return (result, launcher, processes, config, string.Join('\n', h.Log.Snapshot(_ => true, 100).Select(e => e.Message)));
    }

    [Theory]
    [InlineData(true, false)] // one more window on a live session
    [InlineData(false, false)] // Open window starts the session first
    [InlineData(true, true)] // Restart
    public async Task A_window_that_closes_at_once_is_not_done_and_the_log_says_why(bool live, bool restart)
    {
        var (result, launcher, processes, config, log) = await OpenAsync(live, restart, file => KiloWindowReport.Ended(file, NoProject));

        result.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        result.Detail.ShouldContain($"the window closed at once: {NoProject}");
        result.Detail.ShouldContain($"--config \"{config}\""); // the command to run by hand has it too
        log.ShouldContain(NoProject);
        var tab = launcher.Tabs.ShouldHaveSingleItem();
        tab.Config.ShouldBe(config);
        tab.Project.ShouldBeNull("a command means the client's first project without naming it");
        Directory.Exists(Path.GetDirectoryName(tab.Report)).ShouldBeFalse("the report's folder is taken away");
        processes.KilledPids.Contains(5001).ShouldBe(!live || restart, "a session that ran before goes on; one started for this window ends");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task The_window_of_a_further_projects_agent_names_that_project(bool live, bool restart)
    {
        // Without it the command looks for the first project's session password, ends, and takes the session just started with it.
        var (result, launcher, processes, _, _) = await OpenAsync(live, restart, KiloWindowReport.Opened, further: true);

        result.Outcome.ShouldBe(restart ? KiloSessionOutcomes.Restarted : live ? KiloSessionOutcomes.AlreadyRunning : KiloSessionOutcomes.Started, result.Detail);
        launcher.Tabs.ShouldHaveSingleItem().Project.ShouldBe("TWO");
        processes.KilledPids.ShouldNotContain(5001);

        var (failed, _, _, _, _) = await OpenAsync(live, restart, file => KiloWindowReport.Ended(file, "why"), further: true);
        failed.Detail.ShouldContain(" --project TWO --config "); // the command to run by hand
    }

    [Fact]
    public async Task The_windows_command_reads_the_agent_of_the_project_it_is_given()
    {
        // The first project has an agent of the same name with a session of its own; the second one's has none.
        var store = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test", Project = "ONE",
            Agents = { ["kilo-1"] = new AgentLocalConfig { App = "kilo", WorkDir = WorkDir, KiloSessionPort = 47801 } },
            Projects = [new EnrolmentConfig { Server = "https://board.test", Project = "TWO" }],
        });
        var error = new StringWriter();

        (await KiloSessionCommand.ExecuteAsync(["kilo-1", "--attach", "--project", "TWO", "--kilo", "kilo"], store, TextWriter.Null, error)).ShouldBe(2);
        error.ToString().ShouldContain("no Kilo session is registered for kilo-1");

        error = new StringWriter();
        (await KiloSessionCommand.ExecuteAsync(["kilo-1", "--attach", "47800", "--project", "THREE", "--kilo", "kilo"], store, TextWriter.Null, error)).ShouldBe(2);
        error.ToString().ShouldContain("this client does not serve project THREE");
    }

    [Fact]
    public async Task Kilo_that_starts_and_ends_at_once_is_not_done_either()
    {
        var (result, _, _, _, _) = await OpenAsync(live: true, restart: false, file =>
        {
            KiloWindowReport.Opened(file);
            KiloWindowReport.Ended(file, "Kilo ended (exit 1)");
        });

        result.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        result.Detail.ShouldContain("Kilo ended (exit 1)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a slow terminal, or an older client program behind the window: not known to have failed
    public async Task A_window_that_stays_is_done_and_one_that_says_nothing_leaves_a_line_in_the_log(bool speaks)
    {
        var (result, _, _, _, log) = await OpenAsync(live: true, restart: false, file => { if (speaks) KiloWindowReport.Opened(file); });

        result.Outcome.ShouldBe(KiloSessionOutcomes.AlreadyRunning);
        log.Contains("has not said within", StringComparison.Ordinal).ShouldBe(!speaks);
    }

    [Fact]
    public async Task The_windows_command_reports_why_it_ends()
    {
        using var report = KiloWindowReport.Create().ShouldNotBeNull();
        var error = new StringWriter();

        var code = await KiloSessionCommand.ExecuteAsync(["kilo-1", "--attach", "47800", "--kilo", "kilo", "--window-report", report.FilePath],
            new ConfigStore(null, new ClientConfig()), TextWriter.Null, error);

        code.ShouldBe(2);
        error.ToString().ShouldContain(NoProject);
        (await report.WaitAsync(TimeSpan.FromSeconds(5), TimeSpan.Zero, CancellationToken.None)).ShouldBe((NoProject, false));
    }

    #endregion
}
