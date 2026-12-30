using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

public sealed class KiloSessionManagerTests
{
    private sealed class FakeLauncher : IKiloProcessLauncher
    {
        public HashSet<int> UsedPorts { get; } = [];
        public string? KiloPath { get; set; } = @"C:\tools\kilo.exe";
        public string? ClientExe { get; set; }
        public List<(int Port, string WorkDir, string Password, string? ClientBinDir)> ServesStarted { get; } = [];
        public List<string> ServesExe { get; } = [];
        public List<(string Handle, int Port, string WorkDir, string? Conv, string? ClientExe)> TabsStarted { get; } = [];
        private int _nextPid = 5000;

        /// <summary>CB-721 slice 2: false makes serve never answer (the recipe-serve failure path).</summary>
        public bool ServeReady { get; set; } = true;

        public bool IsPortInUse(int port) => UsedPorts.Contains(port);
        public string? FindExe(string command) => command == "kilo" ? KiloPath : null;

        public int StartServe(string kiloExe, int port, string workDir, string password, string? clientBinDir)
        {
            ServesExe.Add(kiloExe);
            ServesStarted.Add((port, workDir, password, clientBinDir));
            return _nextPid++;
        }

        public Task<bool> WaitServeReadyAsync(int port, CancellationToken ct) => Task.FromResult(ServeReady);

        public int StartAttachTab(string handle, int port, string workDir, string? conversationId, string? clientExe, string kiloExe, string password,
            string? configPath = null, string? reportFile = null, string? project = null)
        {
            TabsStarted.Add((handle, port, workDir, conversationId, clientExe));
            return _nextPid++;
        }
    }

    private sealed class FakeProcesses : IAppProcesses
    {
        public SystemSnapshot Snapshot { get; set; } = SystemSnapshot.Empty;
        public List<int> KilledPids { get; } = [];
        public List<int> SingleKilledPids { get; } = [];
        public HashSet<int> UnconfirmableKills { get; } = [];

        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
        public void KillTree(int pid)
        {
            if (UnconfirmableKills.Contains(pid)) throw new PlatformNotSupportedException("On Unix, it's impossible to obtain the exit status of a non-child process.");
            KilledPids.Add(pid);
        }

        public void Kill(int pid)
        {
            if (UnconfirmableKills.Contains(pid)) throw new PlatformNotSupportedException("On Unix, it's impossible to obtain the exit status of a non-child process.");
            SingleKilledPids.Add(pid);
        }
        public int StartVisible(string fileName, IReadOnlyList<string> args, string workDir) => 9001;
        public int StartDetached(string fileName, IReadOnlyList<string> args, string workDir) => 9001;
    }

    private sealed class FakeKiloHttp(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class NoWorkspaceProbe : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(false, null, null);
        public bool HasCommit(string dir, string hash) => false;
        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;
        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;
    }

    private static (HostHarness Harness, KiloSessionManager Manager, CredentialVault Creds, FakeLauncher Launcher, FakeProcesses Procs) Create(
        FakeKiloHttp http,
        Action<ClientConfig>? configure = null,
        string? workDir = null)
    {
        var dir = workDir ?? Path.Combine(Path.GetTempPath(), "cb-kilo-mgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var h = new HostHarness(c =>
        {
            c.Agents["kilo-1"] = new AgentLocalConfig { App = "kilo", WorkDir = dir };
            configure?.Invoke(c);
        });
        h.AddAgent("kilo-1", app: "kilo");
        var creds = CredentialVault.InMemory();
        var pusher = new KiloSessionPusher(creds, h.Log, h.Clock, http);
        var launcher = new FakeLauncher();
        var procs = new FakeProcesses();
        var clientExe = Path.Combine(dir, OperatingSystem.IsWindows() ? "coordboard-client.exe" : "coordboard-client");
        launcher.ClientExe = clientExe;
        var mgr = new KiloSessionManager(h.Config, h.Host, creds, procs, pusher, h.Clock, h.Log, launcher, http, clientExe);
        return (h, mgr, creds, launcher, procs);
    }

    private static HttpResponseMessage JsonResp(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Start_starts_serve_resumes_conversation_opens_tab_and_registers_session()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        res.Port.ShouldBe(KiloSessionCommand.DefaultPort);
        res.Conversation.ShouldBe("ses_123");
        launcher.ServesStarted.Count.ShouldBe(1);
        launcher.ServesStarted[0].ClientBinDir.ShouldBe(Path.GetDirectoryName(launcher.ClientExe));
        launcher.TabsStarted.Count.ShouldBe(1);
        launcher.TabsStarted[0].Conv.ShouldBe("ses_123");
        launcher.TabsStarted[0].ClientExe.ShouldBe(launcher.ClientExe);
        h.Config.Current.Agents["kilo-1"].KiloSessionPort.ShouldBe(KiloSessionCommand.DefaultPort);
        h.Host.IsAttachedOnly("kilo-1").ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_linked_for_another_agent_is_linked_again_or_refused_while_that_agent_works_here(bool oldAtHome)
    {
        // CB-3461: the session would join the board as the other agent.
        var dir = Path.Combine(Path.GetTempPath(), "cb-kilo-mgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Coordboard.Client.Setup.AgentLink.Link("kilo-code", "kilo-old", dir, "/opt/coordboard-client", null);
        var before = await File.ReadAllTextAsync(Path.Combine(dir, "kilo.json"));
        var http = new FakeKiloHttp(req => req.RequestUri!.AbsolutePath switch
        {
            "/session/status" => JsonResp(new Dictionary<string, object>()),
            "/session" => JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var (h, mgr, _, launcher, _) = Create(http, workDir: dir);
        using var _ = h;
        if (oldAtHome) h.AddAgent("kilo-old", app: "kilo");

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(oldAtHome ? KiloSessionOutcomes.Refused : KiloSessionOutcomes.Started, res.Detail);
        launcher.ServesStarted.Count.ShouldBe(oldAtHome ? 0 : 1);
        WorkFolderCheck.BoardLink("kilo-code", dir, "BIM").Agent.ShouldBe(oldAtHome ? "kilo-old" : "kilo-1");
        if (oldAtHome)
        {
            res.Detail.ShouldContain("@kilo-old");
            (await File.ReadAllTextAsync(Path.Combine(dir, "kilo.json"))).ShouldBe(before);
        }
    }

    [Fact]
    public async Task Start_adds_the_board_server_to_kilo_json_when_it_is_missing_and_keeps_other_settings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-kilo-mgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "kilo.json"), """
            { "theme": "dark", "permission": { "bash": { "git push*": "deny" } } }
            """);
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http, workDir: dir);
        using var _ = h;

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "kilo.json")));
        var root = doc.RootElement;
        root.GetProperty("theme").GetString().ShouldBe("dark");
        root.GetProperty("permission").GetProperty("bash").GetProperty("git push*").GetString().ShouldBe("deny");
        root.GetProperty("permission").GetProperty("coordboard_*").GetString().ShouldBe("allow");
        root.GetProperty("permission").GetProperty("edit").GetString().ShouldBe("allow");
        root.GetProperty("permission").GetProperty("webfetch").GetString().ShouldBe("allow");
        root.GetProperty("permission").GetProperty("bash").ValueKind.ShouldBe(JsonValueKind.Object, "an explicit bash permission rule (the worktree guard) is kept");
        var server = root.GetProperty("mcp").GetProperty("coordboard");
        server.GetProperty("type").GetString().ShouldBe("local");
        server.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        server.GetProperty("command").EnumerateArray().Select(e => e.GetString())
            .ShouldBe([launcher.ClientExe, "mcp", "kilo-1"]);
    }

    [Fact]
    public async Task Start_turns_kilo_auto_approve_on_by_default_and_honours_a_per_agent_opt_out()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var onDir = Path.Combine(Path.GetTempPath(), "cb-kilo-on-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(onDir);
        var (hOn, mgrOn, _, _, _) = Create(http, workDir: onDir);
        using var _ = hOn;
        (await mgrOn.StartOrRestartAsync("kilo-1", restart: false)).Outcome.ShouldBe(KiloSessionOutcomes.Started);
        var on = JsonNode.Parse(File.ReadAllText(Path.Combine(onDir, "kilo.json")))!;
        foreach (var tool in new[] { "edit", "bash", "webfetch" })
        {
            on["permission"]![tool]!.GetValue<string>().ShouldBe("allow", $"{tool} is allowed so a headless turn never waits on a prompt");
        }

        var offDir = Path.Combine(Path.GetTempPath(), "cb-kilo-off-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(offDir);
        var (hOff, mgrOff, _, _, _) = Create(http, c => c.Agents["kilo-1"].KiloAutoApprove = false, workDir: offDir);
        using var __ = hOff;
        (await mgrOff.StartOrRestartAsync("kilo-1", restart: false)).Outcome.ShouldBe(KiloSessionOutcomes.Started);
        var off = JsonNode.Parse(File.ReadAllText(Path.Combine(offDir, "kilo.json")))!;
        off["permission"]!["edit"].ShouldBeNull("the per-agent opt-out keeps Kilo's own permission prompts");
        off["permission"]!["bash"].ShouldBeNull();
        off["permission"]!["webfetch"].ShouldBeNull();
    }

    [Fact]
    public async Task Restart_kills_whole_process_set_serve_attach_and_mcp_before_starting_again()
    {
        var staleMs = HostHarness.Start.AddMinutes(-10).ToUnixTimeMilliseconds();
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = staleMs } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");
        procs.Snapshot = new SystemSnapshot(
        [
            new ProcessInfo(101, 0, "kilo", "kilo serve --port 47801", null),
            new ProcessInfo(102, 0, "kilo", "kilo attach http://127.0.0.1:47801", null),
            new ProcessInfo(103, 0, "coordboard-client", "coordboard-client mcp kilo-1", null),
            new ProcessInfo(104, 0, "coordboard-client", "coordboard-client mcp kilo-2", null),
            new ProcessInfo(106, 0, "coordboard-client", "coordboard-client mcp BIM/kilo-1", null), // the same agent, with its project
            new ProcessInfo(107, 0, "coordboard-client", "coordboard-client mcp CB2/kilo-1", null), // CB-3503: another project's agent
            new ProcessInfo(108, 0, "node", "node ask.js mcp \n then", null), // no name after the word
        ], new Dictionary<int, IReadOnlyList<int>>());

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
        procs.KilledPids.ShouldContain(106);
        procs.KilledPids.ShouldNotContain(107);
        procs.KilledPids.ShouldContain(101);
        procs.KilledPids.ShouldContain(102);
        procs.KilledPids.ShouldContain(103);
        procs.KilledPids.ShouldNotContain(104);
        launcher.ServesStarted.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Restart_survives_a_kill_that_cannot_be_confirmed_for_one_process()
    {
        var staleMs = HostHarness.Start.AddMinutes(-10).ToUnixTimeMilliseconds();
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = staleMs } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");
        procs.Snapshot = new SystemSnapshot(
        [
            new ProcessInfo(101, 0, "kilo", "kilo serve --port 47801", null),
            new ProcessInfo(102, 0, "kilo", "kilo attach http://127.0.0.1:47801", null),
            new ProcessInfo(103, 0, "coordboard-client", "coordboard-client mcp kilo-1", null),
        ], new Dictionary<int, IReadOnlyList<int>>());
        procs.UnconfirmableKills.Add(101);

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
        procs.KilledPids.ShouldContain(102);
        procs.KilledPids.ShouldContain(103);
        launcher.ServesStarted.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Restart_never_kills_the_CLI_process_that_asked_for_it()
    {
        var staleMs = HostHarness.Start.AddMinutes(-10).ToUnixTimeMilliseconds();
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = staleMs } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");
        procs.Snapshot = new SystemSnapshot(
        [
            new ProcessInfo(101, 0, "kilo", "kilo serve --port 47801", null),
            new ProcessInfo(105, 0, "coordboard-client", "coordboard-client kilo-session kilo-1 --start --new --port 47801", null),
            new ProcessInfo(106, 0, "coordboard-client", "coordboard-client kilo-session kilo-1 --restart --port 47801", null),
        ], new Dictionary<int, IReadOnlyList<int>>());

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true, callerPid: 105);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
        procs.KilledPids.ShouldContain(101); // the old serve is still cleaned up
        procs.KilledPids.ShouldNotContain(105); // the CLI waiting for this answer survives
        procs.KilledPids.ShouldNotContain(106); // another CLI asking the service to start/restart is not a session process
        launcher.ServesStarted.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Restart_started_from_inside_the_tracked_tree_does_not_kill_the_calling_CLI()
    {
        var staleMs = HostHarness.Start.AddMinutes(-10).ToUnixTimeMilliseconds();
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = staleMs } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, procs) = Create(http);
        using var _ = h;
        var started = await mgr.StartOrRestartAsync("kilo-1", restart: false);
        started.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        const int trackedPid = 5000; // FakeLauncher's first serve pid
        procs.Snapshot = new SystemSnapshot(
        [
            new ProcessInfo(trackedPid, 0, "kilo", "kilo serve --port 47800", null),
            new ProcessInfo(200, trackedPid, "bash", "bash -lc 'coordboard-client kilo-session kilo-1 --restart'", null),
            new ProcessInfo(105, 200, "coordboard-client", "coordboard-client kilo-session kilo-1 --restart --port 47800", null),
            new ProcessInfo(103, trackedPid, "coordboard-client", "coordboard-client mcp kilo-1", null),
            new ProcessInfo(104, 0, "coordboard-client", "coordboard-client mcp kilo-2", null),
        ], new Dictionary<int, IReadOnlyList<int>>());

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true, callerPid: 105);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
        procs.KilledPids.ShouldNotContain(105);
        procs.SingleKilledPids.ShouldNotContain(105);
        procs.SingleKilledPids.ShouldContain(trackedPid);
        procs.SingleKilledPids.ShouldContain(200);
        procs.SingleKilledPids.ShouldContain(103);
        procs.KilledPids.ShouldNotContain(104);
        launcher.ServesStarted.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Restart_does_not_reuse_a_port_registered_to_another_agent()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http, c =>
        {
            c.Agents["kilo-2"] = new AgentLocalConfig { App = "kilo", WorkDir = c.Agents["kilo-1"].WorkDir, KiloSessionPort = KiloSessionCommand.DefaultPort };
        });
        using var _ = h;

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        res.Port.ShouldBe(KiloSessionCommand.DefaultPort + 1);
        launcher.ServesStarted.ShouldHaveSingleItem().Port.ShouldBe(KiloSessionCommand.DefaultPort + 1);
    }

    [Fact]
    public async Task Restart_does_not_kill_another_agents_server_when_the_stored_port_was_shared()
    {
        var staleMs = HostHarness.Start.AddMinutes(-10).ToUnixTimeMilliseconds();
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = staleMs } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c =>
        {
            c.Agents["kilo-1"].KiloSessionPort = 47801;
            c.Agents["kilo-2"] = new AgentLocalConfig { App = "kilo", WorkDir = c.Agents["kilo-1"].WorkDir, KiloSessionPort = 47801 };
        });
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");
        procs.Snapshot = new SystemSnapshot(
        [
            new ProcessInfo(201, 0, "kilo", "kilo serve --port 47801", null),
        ], new Dictionary<int, IReadOnlyList<int>>());

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
        procs.KilledPids.ShouldBeEmpty();
        launcher.ServesStarted.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Start_refuses_while_a_direct_CLI_start_is_still_in_flight()
    {
        var http = new FakeKiloHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;

        mgr.TryReserveDirectSession("kilo-1", 47801).ShouldBeTrue();
        mgr.TryReserveDirectSession("kilo-1", 47802).ShouldBeFalse();
        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Refused);
        res.Detail.ShouldContain("already starting");
        launcher.ServesStarted.ShouldBeEmpty();

        mgr.ReleaseDirectSession("kilo-1");
        (await mgr.StartOrRestartAsync("kilo-1", restart: false)).Outcome.ShouldBe(KiloSessionOutcomes.Started);
    }

    [Fact]
    public async Task HasLiveSession_checks_the_registered_port_with_the_stored_password()
    {
        var http = new FakeKiloHttp(req =>
        {
            req.RequestUri!.AbsolutePath.ShouldBe("/session/status");
            req.Headers.Authorization.ShouldNotBeNull().ToString().ShouldStartWith("Basic ");
            return JsonResp(new Dictionary<string, object>());
        });
        var (h, mgr, creds, _, _) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "live_pw");

        (await mgr.HasLiveSessionAsync("kilo-1")).ShouldBeTrue();
    }

    [Fact]
    public async Task Restart_refuses_when_session_is_mid_turn_without_killing_anything()
    {
        var http = new FakeKiloHttp(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/session/status")
            {
                return JsonResp(new Dictionary<string, object> { ["ses_123"] = new { type = "busy" } });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Refused);
        res.Detail.ShouldContain("turn is currently running");
        procs.KilledPids.ShouldBeEmpty();
        launcher.ServesStarted.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB1587_restart_refuses_a_mid_turn_session_and_names_force()
    {
        var http = new FakeKiloHttp(req => req.RequestUri!.AbsolutePath == "/session/status"
            ? JsonResp(new Dictionary<string, object> { ["ses_123"] = new { type = "busy" } })
            : req.RequestUri.AbsolutePath == "/permission" ? JsonResp(Array.Empty<object>())
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Refused);
        res.Detail.ShouldBe("cannot restart kilo-1: a turn is currently running in its Kilo session (add --force to restart anyway: the running turn is lost)");
        procs.KilledPids.ShouldBeEmpty();
        launcher.ServesStarted.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB1587_restart_replaces_a_session_whose_turn_waits_on_a_permission_prompt()
    {
        // The turn never ends by itself (no Kilo window shows the prompt), so the running-turn and recent-activity guards
        // do not protect it: --restart without --force replaces the session.
        var recentMs = HostHarness.Start.AddSeconds(-30).ToUnixTimeMilliseconds();
        var http = new FakeKiloHttp(req => req.RequestUri!.AbsolutePath switch
        {
            "/session/status" => JsonResp(new Dictionary<string, object> { ["ses_123"] = new { type = "busy" } }),
            "/permission" => JsonResp(new[]
            {
                new { id = "per_1", sessionID = "ses_123", permission = "bash", patterns = new[] { "git push" },
                    metadata = new { }, always = Array.Empty<string>() },
            }),
            "/session" => JsonResp(new[] { new { id = "ses_123", time = new { updated = recentMs } } }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");
        procs.Snapshot = new SystemSnapshot([new ProcessInfo(101, 0, "kilo", "kilo serve --port 47801", null)],
            new Dictionary<int, IReadOnlyList<int>>());

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
        procs.KilledPids.ShouldContain(101);
        launcher.ServesStarted.Count.ShouldBe(1);
        h.Log.Snapshot(e => e.Message.Contains("waits on a permission prompt (bash: git push)", StringComparison.Ordinal)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task CB1587_restart_with_force_replaces_a_mid_turn_session_with_recent_activity()
    {
        var recentMs = HostHarness.Start.AddSeconds(-30).ToUnixTimeMilliseconds();
        // Busy, with no permission prompt, and the conversation moved 30 s ago: both guards would refuse without --force.
        var http = new FakeKiloHttp(req => req.RequestUri!.AbsolutePath switch
        {
            "/session/status" => JsonResp(new Dictionary<string, object> { ["ses_123"] = new { type = "busy" } }),
            "/session" => JsonResp(new[] { new { id = "ses_123", time = new { updated = recentMs } } }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");
        procs.Snapshot = new SystemSnapshot([new ProcessInfo(101, 0, "kilo", "kilo serve --port 47801", null)],
            new Dictionary<int, IReadOnlyList<int>>());

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true, force: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
        procs.KilledPids.ShouldContain(101);
        launcher.ServesStarted.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Restart_refuses_when_conversation_moved_within_last_2_minutes()
    {
        var recentMs = HostHarness.Start.AddSeconds(-45).ToUnixTimeMilliseconds();
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = recentMs } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Refused);
        res.Detail.ShouldContain("less than 2 minutes");
        procs.KilledPids.ShouldBeEmpty();
        launcher.ServesStarted.ShouldBeEmpty();
    }

    [Fact]
    public async Task AutoStart_starts_session_when_work_waits_for_configured_minutes()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http, c => c.KiloAutoStartMinutes = 3);
        using var _ = h;

        await mgr.AutoStartDueAsync((_, _) => Task.FromResult(true));
        launcher.ServesStarted.ShouldBeEmpty();

        h.Clock.Advance(TimeSpan.FromMinutes(3));
        await mgr.AutoStartDueAsync((_, _) => Task.FromResult(true));
        launcher.ServesStarted.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Start_when_session_is_already_live_returns_already_running_without_killing()
    {
        var http = new FakeKiloHttp(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/session/status") return JsonResp(new Dictionary<string, object>());
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, creds, launcher, procs) = Create(http, c => c.Agents["kilo-1"].KiloSessionPort = 47801);
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "live_pw");
        procs.Snapshot = new SystemSnapshot(
        [
            new ProcessInfo(201, 0, "kilo", "kilo serve --port 47801", null),
        ], new Dictionary<int, IReadOnlyList<int>>());

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.AlreadyRunning);
        res.Port.ShouldBe(47801);
        procs.KilledPids.ShouldBeEmpty();
        launcher.ServesStarted.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_uses_board_run_recipe_when_configured_kilo_command_not_found()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var dir = h.Config.Current.Agents["kilo-1"].WorkDir!;
        var recipeExe = Path.Combine(dir, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        h.Host.Find("kilo-1")!.RunCommand = recipeExe;

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        res.Detail.ShouldContain("board run recipe");
        launcher.ServesExe.Count.ShouldBe(1);
        launcher.ServesExe[0].ShouldBe(recipeExe);
    }

    [Fact]
    public async Task Start_fails_when_neither_configured_command_nor_recipe_resolves()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("not installed");
        launcher.ServesStarted.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_asks_the_project_manager_when_no_recipe_and_nobody_holds_scrum_master()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("asked a connected agent how to run it");
        launcher.ServesStarted.ShouldBeEmpty();
        var post = h.Api.ToolCalls.Where(c => c.Tool == "board_post").ShouldHaveSingleItem();
        post.Args.ToString()!.ShouldContain("to = role:project_manager");
        post.Args.ToString()!.ShouldContain("kilo-1");
        h.Host.Find("kilo-1")!.FallbackAskedAt.ShouldBe(h.Clock.GetUtcNow());
    }

    [Fact]
    public async Task Start_asks_the_scrum_master_role_when_one_is_known()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        // CB-721 rework round 3: the scrum master is an agent of another device; the board's list names it.
        h.Api.ToolAnswer = (tool, _) => tool == "agents" ? BoardAgents : $"{tool}: ok";

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        h.Api.ToolCalls.Where(c => c.Tool == "board_post").ShouldHaveSingleItem().Args.ToString()!.ShouldContain("to = role:scrum_master");
        AsTheAgent(h, "agents", "board_post");
    }

    [Fact]
    public async Task Start_does_not_ask_twice_within_the_hour()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;

        var first = await mgr.StartOrRestartAsync("kilo-1", restart: false);
        var second = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        first.Detail.ShouldContain("asked a connected agent how to run it");
        second.Detail.ShouldContain("already asked a connected agent");
        h.Api.ToolCalls.Count(c => c.Tool == "board_post").ShouldBe(1);
    }

    [Fact]
    public async Task Start_uses_reply_recipe_from_pending_ask_and_keeps_it()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var dir = h.Config.Current.Agents["kilo-1"].WorkDir!;
        var recipeExe = Path.Combine(dir, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool == "board_thread"
            ? $"""
                Thread #12345 (2 messages)
                #12345 coordboard-client -> role:scrum_master: How to run kilo-1? | The client cannot start kilo-1.
                #12346 admin -> coordboard-client: Re: How to run kilo-1? | command: kilo
                | args: serve --port 47800
                """
            : tool == "agents" ? BoardAgents : $"{tool}: ok";

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        res.Detail.ShouldContain("(recipe from admin)");
        launcher.ServesExe.ShouldHaveSingleItem().ShouldBe(recipeExe);
        h.Api.ToolCalls.ShouldContain(c => c.Tool == "board_thread");
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "agent_save"); // only the person who answers for the computer may (CB-1463)
        agent.FallbackAskMessage.ShouldBeNull();
        agent.FallbackRecipeCommand.ShouldBe("kilo");
        AsTheAgent(h, "board_thread", "agents", "board_reply");
    }

    [Fact]
    public async Task Start_ignores_a_reply_recipe_from_an_unexpected_sender()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        h.AddAgent("kilo-dev", app: "kilo");
        var dir = h.Config.Current.Agents["kilo-1"].WorkDir!;
        var recipeExe = Path.Combine(dir, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool == "board_thread"
            ? $"""
                Thread #12345 (2 messages)
                #12345 coordboard-client -> role:scrum_master: How to run kilo-1? | The client cannot start kilo-1.
                #12346 kilo-dev -> coordboard-client: Re: How to run kilo-1? | command: kilo
                | args: serve --port 47800
                """
            : tool == "agents" ? BoardAgents : $"{tool}: ok";

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("already asked a connected agent");
        launcher.ServesStarted.ShouldBeEmpty();
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "agent_save");
        agent.FallbackAskMessage.ShouldBe(12345);
    }

    /// <summary>CB-4169: these tools were called, each with the agent's own token, and none with the computer's.</summary>
    private static void AsTheAgent(HostHarness h, params string[] tools)
    {
        h.Api.RefusedToolCalls.ShouldBeEmpty();
        var calls = h.Api.ToolCallsWithAuth.Where(c => tools.Contains(c.Tool)).ToList();
        calls.Select(c => c.Tool).Distinct().ShouldBe(tools, ignoreOrder: true);
        calls.ShouldAllBe(c => c.Bearer.StartsWith("agent-jwt-kilo-1-", StringComparison.Ordinal));
    }

    /// <summary>CB-721 rework round 3: the board's <c>agents</c> answer: a person, the scrum master and two builders,
    /// none of them homed on this device (only kilo-1 is, plus kilo-dev where a test adds it).</summary>
    private const string BoardAgents = """
        admin [human] active: Admin (PO); roles -; free
        cb-monitor [agent, claude-code] active: Board monitor (Claude Code); roles scrum_master; free
        claude-costs [agent, claude-code] active: Claude Code costs; roles builder_fullstack, universal_agent; free
        kilo-dev [agent, kilo-code] active: kilo-dev; roles builder_fullstack; free
        """;

    private static string ReplyThread(string sender, string command) => $"""
        Thread #12345 (2 messages)
        #12345 coordboard-client -> role:scrum_master: How to run kilo-1? | The client cannot start kilo-1.
        #12346 {sender} -> coordboard-client: Re: How to run kilo-1? | command: {command}
        """;

    /// <summary>CB-4169: until disposed, <c>kilo</c> is installed at <paramref name="exe"/> for this test only.</summary>
    private static IDisposable Installed(string exe)
    {
        var scope = CommandResolver.Isolate();
        CommandResolver.SetConfigured("kilo", exe);
        return scope;
    }

    [Fact]
    public async Task CB4169_a_reply_names_the_command_when_the_path_in_client_json_is_gone()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var gone = Path.Combine(Path.GetTempPath(), "cb-gone-" + Guid.NewGuid().ToString("N"), "kilo");
        var (h, mgr, _, launcher, _) = Create(http, c => c.Adapters["kilo-code"] = new AdapterConfig { Command = gone });
        using var _ = h;
        var recipeExe = Path.Combine(h.Config.Current.Agents["kilo-1"].WorkDir!, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool switch
        {
            "board_thread" => ReplyThread("cb-monitor", "kilo"), // the asked role may name the command
            "agents" => BoardAgents,
            _ => $"{tool}: ok",
        };

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        launcher.ServesExe.ShouldHaveSingleItem().ShouldBe(recipeExe);
    }

    [Theory]
    [InlineData("admin")] // a person
    [InlineData("cb-monitor")] // the asked role
    public async Task CB4169_a_path_in_a_reply_is_never_started(string sender)
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var recipeExe = Path.Combine(h.Config.Current.Agents["kilo-1"].WorkDir!, "kilo");
        File.WriteAllText(recipeExe, "fake kilo"); // it is there and has the right name: only the path rule stops it
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool switch
        {
            "board_thread" => ReplyThread(sender, recipeExe),
            "agents" => BoardAgents,
            _ => $"{tool}: ok",
        };

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        launcher.ServesStarted.ShouldBeEmpty();
        agent.FallbackAskMessage.ShouldBe(12345);
        agent.FallbackRecipeCommand.ShouldBeNull();
    }

    [Theory]
    [InlineData("claude-costs")] // an agent of another device, not homed here: the old local-list rule took it for a person
    [InlineData("stranger")] // a sender the board does not list at all
    public async Task Start_ignores_a_reply_recipe_from_an_agent_of_another_device_or_an_unknown_sender(string sender)
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var recipeExe = Path.Combine(h.Config.Current.Agents["kilo-1"].WorkDir!, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool switch
        {
            "board_thread" => ReplyThread(sender, "kilo"),
            "agents" => BoardAgents,
            _ => $"{tool}: ok",
        };

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        launcher.ServesStarted.ShouldBeEmpty();
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "agent_save");
        agent.FallbackAskMessage.ShouldBe(12345);
    }

    [Fact]
    public async Task Start_ignores_every_reply_when_the_board_cannot_list_the_agents()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var recipeExe = Path.Combine(h.Config.Current.Agents["kilo-1"].WorkDir!, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool switch
        {
            "board_thread" => ReplyThread("cb-monitor", "kilo"),
            "agents" => throw new InvalidOperationException("agents: unavailable"),
            _ => $"{tool}: ok",
        };

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        launcher.ServesStarted.ShouldBeEmpty();
        agent.FallbackAskMessage.ShouldBe(12345);
    }

    [Fact]
    public async Task Start_takes_a_reply_recipe_from_a_person_and_runs_it_as_serve_on_its_own_port_keeping_the_command_only()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var recipeExe = Path.Combine(h.Config.Current.Agents["kilo-1"].WorkDir!, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool switch
        {
            "board_thread" => ReplyThread("admin", "kilo") + "\n| args: serve --port 47800",
            "agents" => BoardAgents,
            _ => $"{tool}: ok",
        };

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        res.Detail.ShouldContain("(recipe from admin)");
        launcher.ServesExe.ShouldHaveSingleItem().ShouldBe(recipeExe);
        launcher.ServesStarted.ShouldHaveSingleItem().Port.ShouldBe(res.Port!.Value); // its own port, never the reply's --port
        agent.FallbackRecipeCommand.ShouldBe("kilo");
        agent.FallbackRecipeArgs.ShouldBeNull();
    }

    [Fact]
    public async Task Start_ignores_a_reply_recipe_with_bad_args()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var dir = h.Config.Current.Agents["kilo-1"].WorkDir!;
        var recipeExe = Path.Combine(dir, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool == "board_thread"
            ? $"""
                Thread #12345 (2 messages)
                #12345 coordboard-client -> role:scrum_master: How to run kilo-1? | The client cannot start kilo-1.
                #12346 admin -> coordboard-client: Re: How to run kilo-1? | command: kilo
                | args: serve --port 47800; rm -rf /
                """
            : tool == "agents" ? BoardAgents : $"{tool}: ok";

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("already asked a connected agent");
        launcher.ServesStarted.ShouldBeEmpty();
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "agent_save");
        agent.FallbackAskMessage.ShouldBe(12345);
    }

    [Fact]
    public async Task Start_keeps_learned_recipe_and_tells_the_helper_who_can_save_it()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var dir = h.Config.Current.Agents["kilo-1"].WorkDir!;
        var recipeExe = Path.Combine(dir, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool switch
        {
            "board_thread" => $"""
                Thread #12345 (2 messages)
                #12345 coordboard-client -> role:scrum_master: How to run kilo-1? | The client cannot start kilo-1.
                #12346 admin -> coordboard-client: Re: How to run kilo-1? | command: kilo
                | args: serve --port 47800
                """,
            "agents" => BoardAgents,
            _ => $"{tool}: ok",
        };

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        agent.FallbackAskMessage.ShouldBeNull();
        agent.FallbackRecipeCommand.ShouldBe("kilo");
        agent.FallbackRecipeArgs.ShouldBeNull(); // CB-721 rework round 3: a recipe is the command only
        h.Api.ToolCalls.Single(c => c.Tool == "board_reply").Args.ToString()!.ShouldContain("the person who answers for this computer");
    }

    [Fact]
    public async Task Start_asks_the_board_when_the_recipe_serve_never_answers()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        launcher.ServeReady = false;
        var dir = h.Config.Current.Agents["kilo-1"].WorkDir!;
        var recipeExe = Path.Combine(dir, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        h.Host.Find("kilo-1")!.RunCommand = recipeExe;

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("did not answer");
        res.Detail.ShouldContain("asked a connected agent how to run it");
        h.Api.ToolCalls.ShouldContain(c => c.Tool == "board_post");
    }

    [Fact]
    public async Task Start_records_a_fallback_failure_when_the_ask_goes_an_hour_without_an_answer()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool == "board_thread"
            ? """
                Thread #12345 (2 messages)
                #12345 coordboard-client -> role:scrum_master: How to run kilo-1? | The client cannot start kilo-1.
                #12346 cb-monitor -> coordboard-client: Re: How to run kilo-1? | Looking into it.
                """
            : tool == "agents" ? BoardAgents : $"{tool}: ok";
        h.Clock.Advance(TimeSpan.FromMinutes(61));

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("asked a connected agent how to run it");
        agent.FallbackFailedAt.ShouldBe(h.Clock.GetUtcNow());
        agent.FallbackFailureDetail!.ShouldContain("#12345");
        agent.FallbackFailureDetail!.ShouldContain("no usable answer");
        h.Api.ToolCalls.Count(c => c.Tool == "board_post").ShouldBe(1);
    }

    [Fact]
    public async Task Start_does_not_record_a_fallback_failure_while_waiting_inside_the_hour()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool == "board_thread"
            ? """
                Thread #12345 (2 messages)
                #12345 coordboard-client -> role:scrum_master: How to run kilo-1? | The client cannot start kilo-1.
                #12346 cb-monitor -> coordboard-client: Re: How to run kilo-1? | Looking into it.
                """
            : tool == "agents" ? BoardAgents : $"{tool}: ok";
        h.Clock.Advance(TimeSpan.FromMinutes(30));

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("already asked a connected agent");
        agent.FallbackFailedAt.ShouldBeNull();
        agent.FallbackFailureDetail.ShouldBeNull();
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "board_post");
    }

    [Fact]
    public async Task Start_records_a_fallback_failure_when_the_answer_recipe_fails_to_start()
    {
        var http = new FakeKiloHttp(req => new HttpResponseMessage(HttpStatusCode.NotFound));
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        launcher.ServeReady = false;
        var dir = h.Config.Current.Agents["kilo-1"].WorkDir!;
        var recipeExe = Path.Combine(dir, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        using var installed = Installed(recipeExe);
        var agent = h.Host.Find("kilo-1")!;
        agent.FallbackAskedAt = h.Clock.GetUtcNow();
        agent.FallbackAskMessage = 12345;
        agent.FallbackAskRecipient = "scrum_master";
        h.Api.ToolAnswer = (tool, _) => tool == "board_thread"
            ? $"""
                Thread #12345 (2 messages)
                #12345 coordboard-client -> role:scrum_master: How to run kilo-1? | The client cannot start kilo-1.
                #12346 admin -> coordboard-client: Re: How to run kilo-1? | command: kilo
                | args: serve --port 47800
                """
            : tool == "agents" ? BoardAgents : $"{tool}: ok";

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Failed);
        res.Detail.ShouldContain("did not answer");
        res.Detail.ShouldContain("recipe from the answer failed too");
        agent.FallbackFailedAt.ShouldBe(h.Clock.GetUtcNow());
        agent.FallbackFailureDetail!.ShouldContain("command: kilo");
        agent.FallbackFailureDetail!.ShouldContain("did not answer");
        agent.FallbackAskMessage.ShouldBeNull();
        h.Api.ToolCalls.ShouldContain(c => c.Tool == "board_reply");
    }

    [Fact]
    public async Task Start_clears_a_fallback_failure_when_the_agent_starts()
    {
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (h, mgr, _, launcher, _) = Create(http);
        using var _ = h;
        launcher.KiloPath = null;
        var dir = h.Config.Current.Agents["kilo-1"].WorkDir!;
        var recipeExe = Path.Combine(dir, "kilo");
        File.WriteAllText(recipeExe, "fake kilo");
        var agent = h.Host.Find("kilo-1")!;
        agent.RunCommand = recipeExe;
        agent.FallbackFailedAt = h.Clock.GetUtcNow();
        agent.FallbackFailureDetail = "asked #12345, no usable answer within an hour";

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: false);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Started);
        agent.FallbackFailedAt.ShouldBeNull();
        agent.FallbackFailureDetail.ShouldBeNull();
        launcher.ServesExe.ShouldHaveSingleItem().ShouldBe(recipeExe);
    }

    [Fact]
    public async Task Restart_clears_the_stale_push_failure_and_reports_listening_immediately()
    {
        var down = true;
        var http = new FakeKiloHttp(req =>
        {
            if (down) throw new HttpRequestException("Connection refused");
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session")
            {
                return req.Method == HttpMethod.Post
                    ? JsonResp(new { id = "ses_123" })
                    : JsonResp(new[] { new { id = "ses_123", time = new { updated = 1000L } } });
            }
            if (path == "/event") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("", Encoding.UTF8, "text/event-stream") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var dir = Path.Combine(Path.GetTempPath(), "cb-kilo-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var h = new HostHarness(c => c.Agents["kilo-1"] = new AgentLocalConfig { App = "kilo", WorkDir = dir, KiloSessionPort = 47800 });
        h.AddAgent("kilo-1", app: "kilo");
        h.Api.ClaimFactory = _ => new ClaimResponse([], null, null, null, false);
        var creds = CredentialVault.InMemory();
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");
        var pusher = new KiloSessionPusher(creds, h.Log, h.Clock, http);
        h.Host.SessionPusher = pusher;
        var launcher = new FakeLauncher();
        var procs = new FakeProcesses();
        var listening = false;
        var portProbe = new KiloPortProbe(h.Clock, _ => listening);
        portProbe.Stopped("kilo-1", 47800).ShouldBeFalse();
        h.Clock.Advance(KiloPortProbe.Confirm);
        portProbe.Stopped("kilo-1", 47800).ShouldBeTrue();
        var mgr = new KiloSessionManager(h.Config, h.Host, creds, procs, pusher, h.Clock, h.Log, launcher, http, @"C:\client\coordboard-client.exe", portProbe);
        var reports = new AgentReportBuilder(h.Host, h.Config, new NoWorkspaceProbe(), h.Clock, kiloBusy: pusher.IsBusy, kiloPorts: portProbe);
        var target = new KiloSessionTarget("kilo-1", 47800, dir, CredentialKeys.KiloSessionPassword("BIM", "kilo-1"));
        try
        {
            await pusher.NotifyAsync(target, _ => Task.FromResult<WakePeek?>(new WakePeek("fp-1", false, false, [], 0)));
            pusher.LastError("kilo-1").ShouldNotBeNull().ShouldContain("can't be reached");
            reports.Build(h.Host.Find("kilo-1")!).Status.ShouldBe(AgentModes.KiloPushFailed);

            down = false;
            listening = true;
            var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

            res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
            pusher.LastError("kilo-1").ShouldBeNull();
            var report = reports.Build(h.Host.Find("kilo-1")!);
            report.Status.ShouldBe("listening");
            report.StatusReason.ShouldBeNull();
        }
        finally
        {
            pusher.StopWatches();
        }
    }

    [Fact]
    public async Task Restart_does_not_kill_neighbor_attach_window_whose_workDir_shares_prefix()
    {
        var staleMs = HostHarness.Start.AddMinutes(-10).ToUnixTimeMilliseconds();
        var http = new FakeKiloHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/session/status") return JsonResp(new Dictionary<string, object>());
            if (path == "/session") return JsonResp(new[] { new { id = "ses_123", time = new { updated = staleMs } } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var dir = @"D:\Repos\coordboard-worktrees\kilo-dev";
        var (h, mgr, creds, launcher, procs) = Create(http, c =>
        {
            c.Agents["kilo-1"].WorkDir = dir;
            c.Agents["kilo-1"].KiloSessionPort = 47801;
        });
        using var _ = h;
        await creds.SetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-1"), "old_pw");
        procs.Snapshot = new SystemSnapshot(
        [
            new ProcessInfo(301, 0, "kilo", $"kilo attach http://127.0.0.1:47801 --dir \"{dir}\"", null),
            new ProcessInfo(302, 0, "kilo", $"kilo attach http://127.0.0.1:47802 --dir \"{dir}-2\"", null),
            new ProcessInfo(303, 0, "kilo", "kilo serve --port 147801", null),
        ], new Dictionary<int, IReadOnlyList<int>>());

        var res = await mgr.StartOrRestartAsync("kilo-1", restart: true);

        res.Outcome.ShouldBe(KiloSessionOutcomes.Restarted);
        procs.KilledPids.ShouldContain(301);
        procs.KilledPids.ShouldNotContain(302);
        procs.KilledPids.ShouldNotContain(303);
        launcher.ServesStarted.Count.ShouldBe(1);
    }
}
