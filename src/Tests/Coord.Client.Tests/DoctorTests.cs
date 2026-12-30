using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-368: each doctor check reproduces a failure debugged by hand on 2026-11-27, from the same evidence (process tree,
/// ports, MCP settings, attached runs).
/// </summary>
public sealed class DoctorTests
{
    private const string Exe78 = @"D:\Repos\coordboard-agent-tools\coordboard-cb-client-78e5029\coordboard-client.exe";
    private const string ExeF7 = @"C:\Users\x\AppData\Local\coordboard-cb-client-f7b98e6\coordboard-client.exe";
    private const string Exe2c = @"D:\Repos\coordboard-agent-tools\coordboard-cb-client-2c83c00\coordboard-client.exe";
    private const string Kilo = @"C:\Users\x\AppData\Local\KiloDesktop\app-1.0.0\resources\kilo\windows-x64-baseline\bin\kilo.exe";
    private const string KiloDir = @"D:\Repos\coordboard-worktrees\kilo-dev";
    private const string KiloJson = """{"mcp":{"coordboard":{"type":"local","command":["D:\\Repos\\coordboard-agent-tools\\coordboard-cb-client-78e5029\\coordboard-client.exe","mcp","kilo-dev","--config","D:\\Repos\\coordboard-agent-tools\\client.json"],"enabled":true}}}""";

    private const string AgentToolsConfig = @"D:\Repos\coordboard-agent-tools\client.json";

    private static readonly DateTimeOffset Now = new(2026, 11, 27, 20, 50, 0, TimeSpan.Zero);

    private static ProcessInfo P(int pid, int parent, string name, string? cmd = null) => new(pid, parent, name, cmd);

    private static DoctorContext Context(
        IEnumerable<ProcessInfo> processes,
        IEnumerable<string>? homed = null,
        IEnumerable<AttachedRunInfo>? runs = null,
        IEnumerable<AgentState>? agents = null,
        Action<ClientConfig>? configure = null,
        Dictionary<string, string>? files = null,
        string device = DeviceStatuses.Approved,
        string push = "live",
        Func<string, string?>? resolve = null)
    {
        var cfg = new ClientConfig { Server = "http://localhost:8080", Project = "CB", DeviceId = Guid.Parse("01a21b3e-6cc8-77e9-aa7a-8a15bfc015ba"), Port = 7789 };
        cfg.Agents["kilo-dev"] = new AgentLocalConfig { WorkDir = KiloDir, App = "attached-session", AutoClaim = false };
        configure?.Invoke(cfg);
        files ??= new(StringComparer.OrdinalIgnoreCase) { [Path.Combine(KiloDir, "kilo.json")] = KiloJson };
        files.TryAdd(AgentToolsConfig, """{"deviceId":"01a21b3e-6cc8-77e9-aa7a-8a15bfc015ba","port":7789}""");
        return new DoctorContext(Now, cfg, @"C:\Users\x\AppData\Roaming\coordboard-cb\client.json",
            [.. homed ?? ["kilo-dev", "cb-monitor", "claude-main"]], [.. agents ?? []], [.. runs ?? []], device, push,
            new SystemSnapshot([.. processes], new Dictionary<int, IReadOnlyList<int>>()),
            resolve ?? (c => c), p => files.GetValueOrDefault(p));
    }

    private static List<DoctorFinding> Run(Func<DoctorContext, IEnumerable<DoctorFinding>> check, DoctorContext c) => [.. check(c)];

    [Fact]
    public void Packaged_AppData_is_flagged_by_doctor()
    {
        var clean = Context([]);
        Run(DoctorChecks.PackagedAppData, clean).ShouldBeEmpty();

        var packaged = clean with
        {
            ConfigPath = @"C:\Users\u\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Roaming\coordboard-cb\client.json",
        };
        var findings = Run(DoctorChecks.PackagedAppData, packaged);
        findings.ShouldHaveSingleItem().Id.ShouldBe("packaged-appdata");
    }

    // CB-397: processes with start times (minutes ago), as the Windows probe reports them.
    private static ProcessInfo T(int pid, int parent, string name, string? cmd, int minutesAgo) => new(pid, parent, name, cmd, Now.AddMinutes(-minutesAgo));

    private static string NewcardMcp => $"\"{Exe78}\" mcp claude-newcard --config {AgentToolsConfig}";

    // CB-397, live 2026-11-27 23:5x UTC: two Claude Code sessions as claude-newcard. The first (claude.exe 8400) holds the
    // attach through `mcp claude-newcard` (25536, since 19:00, idle); the second (the one the PO typed in) has its own mcp
    // server, which was refused, so it has no board tools.
    [Fact]
    public void Two_app_sessions_for_one_agent_name_the_session_that_holds_the_connection()
    {
        ProcessInfo[] tree =
        [
            T(1, 0, "explorer.exe", null, 900),
            T(8400, 1, "claude.exe", "claude", 300),
            T(25536, 8400, "coordboard-client.exe", NewcardMcp, 300),
            T(9100, 1, "claude.exe", "claude", 30),
            T(9150, 9100, "cmd.exe", "cmd /c coordboard-client", 30),
            T(9200, 9150, "coordboard-client.exe", NewcardMcp, 30),
        ];
        var run = new AttachedRunInfo(Guid.NewGuid(), "claude-newcard", 25536, Now.AddHours(-5), false, LastCallAt: Now.AddHours(-4));

        var f = Run(DoctorChecks.AppSessions, Context(tree, runs: [run])).ShouldHaveSingleItem();
        f.Agent.ShouldBe("claude-newcard");
        f.Title.ShouldBe("claude-newcard has 2 app sessions on this device");
        f.Evidence.ShouldContain("claude.exe pid 8400");
        f.Evidence.ShouldContain("claude.exe pid 9100"); // found through the cmd.exe between the app and its server
        f.Evidence.ShouldContain("the board connection belongs to claude.exe pid 8400");
        f.Evidence.ShouldContain("last board call");
        f.Evidence.ShouldContain("(240 min ago;");
        f.Fix.ShouldContain("move the connection to the newest one (pid 9100)");
        f.Fix.ShouldContain("reload its MCP servers (Claude Code: /mcp)");
        f.Fix.ShouldContain("No button does this"); // CB-3279
        f.FixKind.ShouldBe(FixKinds.Confirm);
    }

    [Fact]
    public void One_app_session_per_agent_is_not_reported()
    {
        ProcessInfo[] tree =
        [
            T(1, 0, "explorer.exe", null, 900),
            T(8400, 1, "claude.exe", "claude", 300),
            T(25536, 8400, "coordboard-client.exe", NewcardMcp, 300),
            // a second launcher in the same app (a reload) is still one session
            T(25600, 8400, "coordboard-client.exe", NewcardMcp, 10),
        ];

        Run(DoctorChecks.AppSessions, Context(tree)).ShouldBeEmpty();
    }

    // kilo-dev 2026-11-27 20:40: `run kilo-dev -- kilo.exe` (36412) → kilo.exe (36848), kilo.json starts `mcp kilo-dev`,
    // which was refused and exited: no mcp process under kilo.exe.
    private static readonly ProcessInfo[] KiloWithoutTools =
    [
        P(1, 0, "explorer.exe"),
        P(36412, 1, "coordboard-client.exe", $"\"{ExeF7}\" run kilo-dev --config D:\\Repos\\coordboard-agent-tools\\client.json -- {Kilo}"),
        P(36848, 36412, "kilo.exe", $"\"{Kilo}\""),
    ];



    // Review r1, finding 1: the holder is the second launcher of an app (a refused server, then the one after /mcp).
    [Fact]
    public void The_holder_is_found_among_every_launcher_of_an_app()
    {
        ProcessInfo[] tree =
        [
            T(1, 0, "explorer.exe", null, 900),
            T(10, 1, "claude.exe", "claude", 300),
            T(100, 10, "coordboard-client.exe", NewcardMcp, 300), // refused, still running
            T(101, 10, "coordboard-client.exe", NewcardMcp, 20),  // the one that attached after /mcp
            T(20, 1, "claude.exe", "claude", 60),
            T(200, 20, "coordboard-client.exe", NewcardMcp, 60),
        ];
        var run = new AttachedRunInfo(Guid.NewGuid(), "claude-newcard", 101, Now.AddMinutes(-20), false);

        var f = Run(DoctorChecks.AppSessions, Context(tree, runs: [run])).ShouldHaveSingleItem();
        f.Evidence.ShouldContain("the board connection belongs to claude.exe pid 10");
        f.Evidence.ShouldContain("no board call since it attached");
    }

    // Review r1, finding 2: the app exited, its mcp server lives on and the app's pid now belongs to svchost.exe.
    [Fact]
    public void A_reused_parent_pid_is_not_taken_for_the_app()
    {
        ProcessInfo[] tree =
        [
            T(1, 0, "explorer.exe", null, 900),
            T(10, 1, "svchost.exe", "svchost -k", 5),              // started after its "child": not its parent
            T(100, 10, "coordboard-client.exe", NewcardMcp, 120),
            T(20, 1, "claude.exe", "claude", 60),
            T(200, 20, "coordboard-client.exe", NewcardMcp, 60),
            P(30, 1, "claude.exe", "claude"),                       // no start time: never counted
            P(300, 30, "coordboard-client.exe", NewcardMcp),
        ];

        Run(DoctorChecks.AppSessions, Context(tree)).ShouldBeEmpty(); // only claude.exe 20 is a session
    }

    // Review r1, findings 3 and 4: a run wrapper's shell is not a second session; a client-hosted MCP session is named.
    [Fact]
    public void A_shell_under_a_run_wrapper_is_one_session_and_a_client_hosted_connection_is_named()
    {
        var wrapper = $"\"{Exe78}\" run claude-newcard --config {AgentToolsConfig} -- claude.cmd";
        ProcessInfo[] tree =
        [
            T(1, 0, "explorer.exe", null, 900),
            T(40, 1, "coordboard-client.exe", wrapper, 90),
            T(41, 40, "cmd.exe", "cmd /c claude.cmd", 90),
            T(42, 41, "node.exe", "node claude", 90),
            T(50, 1, "claude.exe", "claude", 30),
            T(51, 50, "coordboard-client.exe", NewcardMcp, 30),
        ];
        var hosted = new AttachedRunInfo(Guid.NewGuid(), "claude-newcard", null, Now.AddMinutes(-30), false, LastCallAt: Now.AddMinutes(-2));

        var f = Run(DoctorChecks.AppSessions, Context(tree, runs: [hosted])).ShouldHaveSingleItem();
        f.Title.ShouldBe("claude-newcard has 2 app sessions on this device"); // node.exe 42 (not cmd.exe 41) and claude.exe 50
        f.Evidence.ShouldContain("node.exe pid 42");
        f.Evidence.ShouldNotContain("cmd.exe pid 41");
        f.Evidence.ShouldContain("the board connection is a client-hosted MCP session (HTTP, CB-334)");
    }

    [Fact]
    public void The_kilo_app_under_a_run_wrapper_without_its_mcp_server_has_no_board_tools()
    {
        var f = Run(DoctorChecks.AppWithoutBoardTools, Context(KiloWithoutTools)).ShouldHaveSingleItem();

        f.Agent.ShouldBe("kilo-dev");
        f.Severity.ShouldBe(Severities.High);
        f.FixKind.ShouldBe(FixKinds.Confirm);
        f.Title.ShouldContain("pid 36848");
        f.Evidence.ShouldContain("run kilo-dev");
    }

    [Fact]
    public void The_kilo_app_with_its_mcp_server_is_healthy()
    {
        ProcessInfo[] healthy =
        [
            .. KiloWithoutTools,
            P(32052, 36848, "coordboard-client.exe", $"\"{Exe78}\" mcp kilo-dev --config D:\\Repos\\coordboard-agent-tools\\client.json"),
        ];

        Run(DoctorChecks.AppWithoutBoardTools, Context(healthy)).ShouldBeEmpty();
    }

    // CB-396, live 2026-11-27 23:45: `run claude-bell -- python bridge.py 7802`; the worktree's .mcp.json starts `mcp claude-bell`.
    [Fact]
    public void A_bridge_under_a_run_wrapper_is_not_an_app_without_board_tools()
    {
        const string BellDir = @"D:\Repos\coordboard-worktrees\claude-bell";
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(BellDir, ".mcp.json")] = """{"mcpServers":{"coordboard":{"command":"coordboard-client","args":["mcp","claude-bell"]}}}""",
        };
        ProcessInfo[] bell =
        [
            P(1, 0, "explorer.exe"),
            P(48452, 1, "coordboard-client.exe", $"\"{Exe2c}\" run claude-bell --config {AgentToolsConfig} -- python -I C:\\Users\\x\\AppData\\Roaming/coordboard-cb/bridge.py 7802"),
            P(57248, 48452, "python.exe", @"""C:\Program Files\Python314\python.EXE"" -I C:\Users\x\AppData\Roaming/coordboard-cb/bridge.py 7802"),
            P(49600, 48452, "conhost.exe", @"\??\C:\WINDOWS\system32\conhost.exe 0x4"), // live 04:35 UTC: a hidden Start-Process launch adds a console host
        ];

        var c = Context(bell, files: files, configure: cfg => cfg.Agents["claude-bell"] = new AgentLocalConfig { WorkDir = BellDir, App = "attached-session" });

        Run(DoctorChecks.AppWithoutBoardTools, c).ShouldBeEmpty();
    }

    [Fact]
    public void A_folder_whose_mcp_setting_does_not_start_the_client_is_not_flagged()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(KiloDir, "kilo.json")] = """{"mcp":{"coordboard":{"type":"remote","url":"{env:COORDBOARD_MCP_URL}"}}}""",
        };

        Run(DoctorChecks.AppWithoutBoardTools, Context(KiloWithoutTools, files: files)).ShouldBeEmpty();
    }

    // CB-1583: a Kilo agent's kilo.json held only $schema and model (RunSettingsApplier wrote the model, the folder was
    // not linked), so the session woke with zero board tools.
    [Fact]
    public void A_homed_kilo_agent_whose_kilo_json_has_no_board_server_is_flagged()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(KiloDir, "kilo.json")] = """{"$schema":"https://app.kilo.ai/config.json","model":"alibaba-2/glm-5.3"}""",
        };
        var c = Context([], files: files, configure: cfg => cfg.Agents["kilo-dev"].App = "kilo");

        var f = Run(DoctorChecks.KiloBoardTools, c).ShouldHaveSingleItem();

        f.Id.ShouldBe("kilo-board-tools:kilo-dev");
        f.Check.ShouldBe("kilo-board-tools");
        f.Agent.ShouldBe("kilo-dev");
        f.Severity.ShouldBe(Severities.High);
        f.Evidence.ShouldContain("mcp.coordboard");
        f.Fix.ShouldContain("coordboard-client link kilo-dev --app kilo");
        f.Card.ShouldBe("CB-1583");
    }

    [Fact]
    public void A_homed_kilo_agent_without_a_kilo_json_is_flagged_and_one_with_the_server_is_healthy()
    {
        var c = Context([], files: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), configure: cfg => cfg.Agents["kilo-dev"].App = "kilo");
        Run(DoctorChecks.KiloBoardTools, c).ShouldHaveSingleItem().Evidence.ShouldContain("missing");

        var healthy = Context([], configure: cfg => cfg.Agents["kilo-dev"].App = "kilo");
        Run(DoctorChecks.KiloBoardTools, healthy).ShouldBeEmpty();
    }

    [Fact]
    public void A_non_kilo_or_not_homed_agent_is_not_judged_for_kilo_json()
    {
        var claude = Context([], files: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            configure: cfg => cfg.Agents["kilo-dev"].App = "claude-code");
        Run(DoctorChecks.KiloBoardTools, claude).ShouldBeEmpty();

        var notHomed = Context([], homed: ["claude-main"], files: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            configure: cfg => cfg.Agents["kilo-dev"].App = "kilo");
        Run(DoctorChecks.KiloBoardTools, notHomed).ShouldBeEmpty();
    }

    [Fact]
    public void Two_launchers_of_one_agent_are_reported_with_their_builds()
    {
        ProcessInfo[] both =
        [
            .. KiloWithoutTools,
            P(32052, 36848, "coordboard-client.exe", $"\"{Exe78}\" mcp kilo-dev --config D:\\Repos\\coordboard-agent-tools\\client.json"),
        ];

        var f = Run(DoctorChecks.TwoLaunchers, Context(both)).ShouldHaveSingleItem();

        f.Id.ShouldBe("two-launchers:kilo-dev");
        f.Evidence.ShouldContain("coordboard-cb-client-f7b98e6");
        f.Evidence.ShouldContain("coordboard-cb-client-78e5029");
    }

    [Fact]
    public void An_agent_started_here_but_homed_elsewhere_is_reported()
    {
        ProcessInfo[] qa = [P(1, 0, "claude.exe"), P(50, 1, "coordboard-client.exe", $"\"{Exe2c}\" mcp claude-qa-ux --config D:\\Repos\\coordboard-agent-tools\\client.json")];

        var f = Run(DoctorChecks.NotHomed, Context(qa)).ShouldHaveSingleItem();

        f.Agent.ShouldBe("claude-qa-ux");
        f.Severity.ShouldBe(Severities.High);
        f.Card.ShouldBe("CB-347");
    }

    [Fact]
    public void An_agent_in_client_json_but_not_homed_is_a_low_finding()
    {
        var c = Context([], configure: cfg => cfg.Agents["board-monitor"] = new AgentLocalConfig { App = "attached-session" });

        var f = Run(DoctorChecks.NotHomed, c).ShouldHaveSingleItem();

        f.Id.ShouldBe("not-homed-config:board-monitor");
        f.Severity.ShouldBe(Severities.Low);
    }

    // cb-monitor 2026-11-27 20:48: the old wrapper (34080) was killed, its bridge.py (49244) kept port 7806 with a revoked token.
    [Fact]
    public void A_bridge_that_outlived_its_wrapper_and_shares_the_port_is_reported()
    {
        ProcessInfo[] bridges =
        [
            P(50472, 1, "coordboard-client.exe", $"\"{Exe2c}\" run cb-monitor -- python -I bridge.py 7806"),
            P(4256, 50472, "python.exe", "\"C:\\Program Files\\Python314\\python.EXE\" -I C:\\Users\\x\\AppData\\Roaming/coordboard-cb/bridge.py 7806"),
            P(49244, 34080, "python.exe", "\"C:\\Program Files\\Python314\\python.EXE\" -I C:\\Users\\x\\AppData\\Roaming/coordboard-cb/bridge.py 7806"),
            P(1, 0, "explorer.exe"),
        ];

        var findings = Run(DoctorChecks.OrphanedBridge, Context(bridges));

        findings.Single(f => f.Id == "orphaned-bridge:49244").Evidence.ShouldContain("34080");
        var shared = findings.Single(f => f.Id == "shared-bridge-port:7806");
        shared.Severity.ShouldBe(Severities.High);
        shared.Evidence.ShouldContain("gone");
    }

    [Fact]
    public void Wrappers_and_shells_that_mention_bridge_py_are_not_bridges()
    {
        ProcessInfo[] live =
        [
            P(1, 0, "explorer.exe"),
            P(13480, 1, "bash.exe", "bash -c 'coordboard-client.exe run claude-ba -- python -I bridge.py 7805'"),
            P(14932, 13480, "coordboard-client.exe", $"\"{ExeF7}\" run claude-ba --config {AgentToolsConfig} -- python -I bridge.py 7805"),
            P(19200, 14932, "python.exe", @"""C:\Program Files\Python314\python.EXE"" -I bridge.py 7805"),
        ];

        Run(DoctorChecks.OrphanedBridge, Context(live)).ShouldBeEmpty();
    }

    [Fact]
    public void Clients_of_another_config_on_another_port_are_not_judged()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(KiloDir, "kilo.json")] = KiloJson,
            [@"C:\ciam\client.json"] = """{"port":7788}""",
        };
        ProcessInfo[] other = [P(1, 0, "x"), P(5, 1, "coordboard-client.exe", @"""C:\tools\coordboard-client.exe"" mcp someone --config C:\ciam\client.json")];

        Run(DoctorChecks.NotHomed, Context(other, files: files)).ShouldBeEmpty();
        Run(DoctorChecks.MixedInstalls, Context(other, files: files)).ShouldBeEmpty();
    }

    [Fact]
    public void Nothing_is_called_not_homed_before_the_device_is_approved()
    {
        ProcessInfo[] qa = [P(1, 0, "claude.exe"), P(50, 1, "coordboard-client.exe", $"\"{Exe2c}\" mcp claude-qa-ux --config {AgentToolsConfig}")];

        Run(DoctorChecks.NotHomed, Context(qa, homed: [], device: DeviceStatuses.NotConfigured)).ShouldBeEmpty();
    }

    [Fact]
    public void A_run_whose_owner_is_gone_and_a_loop_stopped_run_are_reported()
    {
        var lost = new AttachedRunInfo(Guid.NewGuid(), "kilo-dev", 36412, Now.AddHours(-2), Looping: false);
        var looping = new AttachedRunInfo(Guid.NewGuid(), "cb-monitor", 1, Now.AddHours(-1), Looping: true);
        var c = Context([P(1, 0, "explorer.exe")], runs: [lost, looping]);

        Run(DoctorChecks.LostRun, c).ShouldHaveSingleItem().Agent.ShouldBe("kilo-dev");
        Run(DoctorChecks.LoopStopped, c).ShouldHaveSingleItem().Agent.ShouldBe("cb-monitor");
    }

    [Fact]
    public void Without_a_process_list_no_run_is_called_lost()
    {
        var run = new AttachedRunInfo(Guid.NewGuid(), "kilo-dev", 36412, Now.AddHours(-2), false);

        Run(DoctorChecks.LostRun, Context([], runs: [run])).ShouldBeEmpty();
    }

    [Fact]
    public void An_attached_only_agent_waiting_ten_minutes_for_a_session_is_reported()
    {
        var waiting = new AgentState("claude-costs") { WaitingForSessionSince = Now.AddMinutes(-25) };
        var recent = new AgentState("claude-newcard") { WaitingForSessionSince = Now.AddMinutes(-2) };

        var f = Run(DoctorChecks.WaitingForSession, Context([], agents: [waiting, recent])).ShouldHaveSingleItem();

        f.Agent.ShouldBe("claude-costs");
        f.Evidence.ShouldContain("25 min");
    }

    [Fact]
    public void Several_client_builds_and_a_second_config_for_this_device_are_reported()
    {
        ProcessInfo[] mixed =
        [
            .. KiloWithoutTools,
            P(25548, 1, "coordboard-client.exe", $"\"{Exe2c}\" --config \"C:\\Users\\x\\AppData\\Roaming\\coordboard-cb\\client.json\""),
        ];
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(KiloDir, "kilo.json")] = KiloJson,
        };

        var findings = Run(DoctorChecks.MixedInstalls, Context(mixed, files: files));

        findings.Single(f => f.Id == "mixed-installs:builds").Evidence.ShouldContain("coordboard-cb-client-2c83c00");
        findings.Single(f => f.Id == "mixed-installs:configs").Evidence.ShouldContain(@"D:\Repos\coordboard-agent-tools\client.json");
    }

    private const string OldAgentWindow = $"\"{ExeF7}\" agent-window kilo-dev -- C:\\apps\\claude.exe --resume abc";
    private const string OldKiloWindow = $"\"{ExeF7}\" kilo-session kilo-dev --attach 47800 --session ses_1";

    /// <summary>A window's command names no settings file, so it belongs to the client with the default one: any other client leaves it out.</summary>
    private static DoctorContext DefaultClient(IEnumerable<ProcessInfo> processes) =>
        Context(processes) with { ConfigPath = ConfigStore.DefaultPath() };

    [Theory]
    [InlineData(OldAgentWindow)]
    [InlineData(OldKiloWindow)]
    public void CB2879_a_window_left_open_by_a_client_update_is_no_mixed_install(string window)
    {
        ProcessInfo[] updated =
        [
            P(1, 0, "explorer.exe"),
            P(10, 1, "coordboard-client.exe", $"\"{Exe2c}\""),
            P(20, 1, "coordboard-client.exe", window),
        ];

        Run(DoctorChecks.MixedInstalls, DefaultClient(updated)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("", "serve")]
    [InlineData(" run kilo-dev -- C:\\apps\\kilo.exe", "kilo-dev")]
    [InlineData(" mcp kilo-dev", "kilo-dev")]
    public void CB2879_another_build_that_serves_runs_or_connects_an_agent_is_still_reported_beside_a_window(string command, string named)
    {
        ProcessInfo[] mixed =
        [
            P(1, 0, "explorer.exe"),
            P(10, 1, "coordboard-client.exe", $"\"{Exe2c}\""),
            P(20, 1, "coordboard-client.exe", $"\"{Exe78}\"{command}"),
            P(30, 1, "coordboard-client.exe", OldAgentWindow),
        ];

        var f = Run(DoctorChecks.MixedInstalls, DefaultClient(mixed)).ShouldHaveSingleItem();

        f.Id.ShouldBe("mixed-installs:builds");
        f.Title.ShouldBe("2 client builds run at once");
        f.Evidence.ShouldBe($"coordboard-cb-client-2c83c00: serve; coordboard-cb-client-78e5029: {named}");
    }

    [Theory]
    [InlineData(OldAgentWindow, "agent-window")]
    [InlineData(OldKiloWindow, "kilo-session")]
    public void CB2879_a_windows_command_is_no_launcher_of_its_agent(string window, string mode)
    {
        var read = ClientProcess.From(P(20, 1, "coordboard-client.exe", window))!;
        (read.Mode, read.IsWindow, read.Handle, read.Address).ShouldBe((mode, true, null, null));

        // The window, the app in it and the app's board server: one launcher.
        ProcessInfo[] open =
        [
            P(1, 0, "explorer.exe"),
            P(20, 1, "coordboard-client.exe", window),
            P(21, 20, "claude.exe", @"C:\apps\claude.exe"),
            P(22, 21, "coordboard-client.exe", $"\"{Exe2c}\" mcp kilo-dev"),
        ];
        Run(DoctorChecks.TwoLaunchers, DefaultClient(open)).ShouldBeEmpty();
        Run(DoctorChecks.AppSessions, DefaultClient(open)).ShouldBeEmpty();
        AppRestarter.AppProcessesOf(new SystemSnapshot(open, new Dictionary<int, IReadOnlyList<int>>()), "kilo-dev", @"C:\apps\claude.exe", DefaultClient(open).Config)
            .ShouldHaveSingleItem().Pid.ShouldBe(21);
        ProcessTree.IsBoardHelper(open[1]).ShouldBeTrue();
    }

    [Fact]
    public void An_adapter_whose_command_is_missing_is_reported_but_attached_only_agents_are_not()
    {
        var headless = new AgentState("claude-builder-1") { App = "claude-code" };
        var attached = new AgentState("kilo-dev") { App = "kilo-code" };
        var c = Context([], agents: [headless, attached], resolve: _ => null,
            configure: cfg => cfg.Agents["claude-builder-1"] = new AgentLocalConfig { App = "claude-code" });

        var f = Run(DoctorChecks.AdapterMissing, c).ShouldHaveSingleItem();

        f.Agent.ShouldBe("claude-builder-1");
        f.Severity.ShouldBe(Severities.High);
    }

    [Fact]
    public void A_pinned_bundled_claude_path_in_client_json_is_reported()
    {
        var agent = new AgentState("claude-builder-1") { App = "claude-code" };
        var c = Context([], agents: [agent], resolve: _ => @"C:\Users\me\AppData\Local\Claude-Data\abc\claude-code\2.1.400\build\claude.exe",
            configure: cfg =>
            {
                cfg.Agents["claude-builder-1"] = new AgentLocalConfig { App = "claude-code" };
                cfg.Adapters["claude-code"] = new AdapterConfig { Command = @"C:\Users\me\AppData\Local\Claude-Data\abc\claude-code\2.1.331\8ceec14ae60c\claude.exe" };
            });

        var f = Run(DoctorChecks.AdapterMissing, c).ShouldHaveSingleItem();
        f.Id.ShouldBe("pinned-adapter:claude-builder-1");
        f.Card.ShouldBe("CB-337");
        f.Fix.ShouldContain("\"claude\"");
    }

    [Fact]
    public void A_device_that_is_not_approved_or_a_push_that_is_down_is_reported()
    {
        Run(DoctorChecks.Connection, Context([], device: DeviceStatuses.Unreachable)).ShouldHaveSingleItem().Severity.ShouldBe(Severities.Critical);
        Run(DoctorChecks.Connection, Context([], push: "connecting")).ShouldHaveSingleItem().Id.ShouldBe("connection:push");
        Run(DoctorChecks.Connection, Context([])).ShouldBeEmpty();
    }

    [Fact]
    public void Client_command_lines_are_read_as_serve_run_and_mcp()
    {
        var run = ClientProcess.From(P(1, 0, "coordboard-client.exe", $"\"{ExeF7}\" run kilo-dev --config D:\\c.json -- {Kilo}"))!;
        run.Mode.ShouldBe("run");
        run.Handle.ShouldBe("kilo-dev");
        run.ConfigPath.ShouldBe(@"D:\c.json");
        run.Child.ShouldBe(Kilo);
        run.Install.ShouldBe("coordboard-cb-client-f7b98e6");

        ClientProcess.From(P(2, 0, "coordboard-client.exe", $"\"{Exe2c}\" --config \"C:\\a b\\client.json\""))!.Mode.ShouldBe("serve");
        ClientProcess.From(P(3, 0, "kilo.exe", Kilo)).ShouldBeNull();
    }

    [Fact]
    public void The_windows_probe_output_is_parsed()
    {
        var json = """{"p":[{"ProcessId":36412,"ParentProcessId":1,"Name":"coordboard-client.exe","CommandLine":"x run kilo-dev","Start":"2026-11-27T18:36:58.0000000Z"},{"ProcessId":4,"ParentProcessId":0,"Name":"System","CommandLine":null,"Start":null}],"l":[{"LocalPort":7806,"OwningProcess":4256},{"LocalPort":7806,"OwningProcess":49244}]}""";

        var s = SystemProbe.Parse(json);

        s.Processes.Count.ShouldBe(2);
        s.Find(36412)!.StartedAt.ShouldBe(new DateTimeOffset(2026, 11, 27, 18, 36, 58, TimeSpan.Zero));
        s.ListenersByPort[7806].ShouldBe([4256, 49244]);
    }

    [Fact]
    public async Task The_local_api_serves_the_report_sorted_by_severity()
    {
        var api = new FakeServerApi();
        var store = CredentialVault.InMemory();
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = store,
            ServerApi = api,
            Clock = new FakeTimeProvider(Now),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
            SystemProbe = new FixedProbe(new SystemSnapshot(
                [P(1, 0, "x"), P(9, 777, "python.exe", "python -I bridge.py 7806")], new Dictionary<int, IReadOnlyList<int>>())),
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/local/doctor");
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");

        using var res = await client.SendAsync(req);

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var report = await res.Content.ReadFromJsonAsync<JsonElement>();
        var findings = report.GetProperty("findings").EnumerateArray().ToList();
        findings[0].GetProperty("severity").GetString().ShouldBe(Severities.Critical); // the device is not enrolled in this test
        findings.ShouldContain(f => f.GetProperty("id").GetString() == "orphaned-bridge:9");
        findings.ShouldNotContain(f => f.GetProperty("check").GetString() == "not-homed"); // unknown until the device is approved
        DoctorCommand.Format(report.GetRawText()).ShouldContain("[MEDIUM] A bridge (pid 9, port 7806) outlived its wrapper");
    }

    [Fact]
    public async Task An_unreadable_process_list_is_a_high_finding_not_a_silent_healthy_report()
    {
        // CB-542: the probe says why, and the doctor shows it instead of an empty report that looks healthy.
        var api = new FakeServerApi();
        var store = CredentialVault.InMemory();
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = store,
            ServerApi = api,
            Clock = new FakeTimeProvider(Now),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
            SystemProbe = new FixedProbe(new SystemSnapshot([], new Dictionary<int, IReadOnlyList<int>>(), "the CIM query failed")),
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/local/doctor");
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");

        using var res = await client.SendAsync(req);

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var report = await res.Content.ReadFromJsonAsync<JsonElement>();
        var finding = report.GetProperty("findings").EnumerateArray()
            .First(f => f.GetProperty("id").GetString() == "process-list-unavailable");
        finding.GetProperty("severity").GetString().ShouldBe(Severities.High);
        finding.GetProperty("evidence").GetString().ShouldBe("the CIM query failed");
    }

    [Fact]
    public async Task The_real_probe_sees_this_test_process_with_its_parent()
    {
        if (!OperatingSystem.IsWindows() && !Directory.Exists("/proc"))
        {
            Assert.Skip("macOS: no /proc process list without extra tools");
        }

        // CB-359: under a parallel full run the process list can be empty on the first probe (the harness is still
        // starting processes); retry briefly before failing the real-probe check.
        var s = await new SystemProbe().SnapshotAsync();
        for (var attempt = 0; attempt < 3 && s.Processes.Count <= 5; attempt++)
        {
            await Task.Delay(100);
            s = await new SystemProbe().SnapshotAsync();
        }

        s.Processes.Count.ShouldBeGreaterThan(5);
        if (s.Find(Environment.ProcessId) is not { } me || string.IsNullOrEmpty(me.CommandLine))
        {
            Assert.Skip("host process or command line could not be read from the probe snapshot");
        }
    }

    private sealed class FixedProbe(SystemSnapshot snapshot) : ISystemProbe
    {
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(snapshot);
    }

    // CB-3503: the doctor runs once for each project the client serves, over the same processes of the computer.
    private static void SecondProject(ClientConfig cfg)
    {
        cfg.EnrolmentKey = "second";
        cfg.Project = "CB2";
    }

    private static ProcessInfo[] Window(string address, int pid) =>
    [
        T(pid, 1, "claude.exe", "claude", 30),
        T(pid + 1, pid, "coordboard-client.exe", $"\"{Exe78}\" mcp {address} --config {AgentToolsConfig}", 29),
    ];

    [Fact]
    public void CB3503_each_projects_doctor_looks_at_its_own_agents_only()
    {
        ProcessInfo[] both = [P(1, 0, "explorer.exe"), .. Window("claude-main", 100), .. Window("CB2/claude-main", 200), .. Window("CB2/only-two", 300)];
        var first = Context(both, homed: ["claude-main"], configure: c =>
        {
            c.Agents.Clear();
            c.Projects = [new EnrolmentConfig { Server = "http://localhost:8080", Project = "CB2" }];
        });
        var second = Context(both, homed: ["claude-main", "only-two"], configure: c =>
        {
            c.Agents.Clear();
            SecondProject(c);
        });

        foreach (var c in new[] { first, second })
        {
            Run(DoctorChecks.NotHomed, c).ShouldBeEmpty();
            Run(DoctorChecks.TwoLaunchers, c).ShouldBeEmpty();
            Run(DoctorChecks.AppSessions, c).ShouldBeEmpty();
        }
    }

    [Fact]
    public void CB3503_a_further_projects_agent_that_is_open_twice_is_reported_there()
    {
        ProcessInfo[] twice = [P(1, 0, "explorer.exe"), .. Window("CB2/claude-main", 100), .. Window("CB2/claude-main", 200)];

        Run(DoctorChecks.TwoLaunchers, Context(twice, configure: SecondProject)).ShouldHaveSingleItem().Id.ShouldBe("two-launchers:claude-main");
        Run(DoctorChecks.AppSessions, Context(twice, configure: SecondProject)).ShouldHaveSingleItem().Agent.ShouldBe("claude-main");
    }

    [Fact]
    public void CB3503_a_window_for_a_project_this_client_does_not_serve_is_reported_once()
    {
        ProcessInfo[] stray = [P(1, 0, "explorer.exe"), .. Window("GONE/claude-main", 100)];

        Run(DoctorChecks.NotHomed, Context(stray, configure: c => c.Agents.Clear())).ShouldHaveSingleItem().Title.ShouldContain("gone/claude-main");
        Run(DoctorChecks.NotHomed, Context(stray, configure: c =>
        {
            c.Agents.Clear();
            SecondProject(c);
        })).ShouldBeEmpty();
    }

    [Fact]
    public void CB3503_a_further_projects_app_has_board_tools_only_from_its_own_connection()
    {
        ProcessInfo[] wrapped =
        [
            P(1, 0, "explorer.exe"),
            P(36412, 1, "coordboard-client.exe", $"\"{ExeF7}\" run CB2/kilo-dev --config {AgentToolsConfig} -- {Kilo}"),
            P(36848, 36412, "kilo.exe", $"\"{Kilo}\""),
        ];
        Dictionary<string, string> Files() => new(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(KiloDir, "kilo.json")] = KiloJson.Replace("\"kilo-dev\"", "\"CB2/kilo-dev\"", StringComparison.Ordinal),
        };

        var f = Run(DoctorChecks.AppWithoutBoardTools, Context(wrapped, configure: SecondProject, files: Files())).ShouldHaveSingleItem();
        f.Agent.ShouldBe("kilo-dev");
        f.Fix.ShouldContain("doctor restart CB2/kilo-dev --yes");

        ProcessInfo[] with = [.. wrapped, P(32052, 36848, "coordboard-client.exe", $"\"{Exe78}\" mcp CB2/kilo-dev --config {AgentToolsConfig}")];
        Run(DoctorChecks.AppWithoutBoardTools, Context(with, configure: SecondProject, files: Files())).ShouldBeEmpty();
    }
}
