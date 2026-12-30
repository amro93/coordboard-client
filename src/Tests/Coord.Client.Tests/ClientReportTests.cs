using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-357: the client reports how each agent homed on it runs (run by the client headless, attached by hand with
/// <c>run</c>, or connected by board-connect with <c>mcp</c>), its command, session, folder and how to open it. Paths and
/// command lines only: never a token or a secret.
/// </summary>
public sealed class ClientReportTests : IDisposable
{
    private const string Builder = "claude-builder-1";
    private const string Ba = "claude-ba";
    private const string Antigravity = "antigravity-dev";
    private const string Home = @"C:\Users\amr";
    private const string Folder = @"D:\Repos\coordboard-worktrees\claude-builder-1";

    private readonly string _tmp = Directory.CreateTempSubdirectory("cb357-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private sealed class BranchProbe : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(true, null, "abc1234");

        public bool HasCommit(string dir, string hash) => false;

        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;

        public string? Branch(string dir) => "agent/" + Coordboard.Client.Doctor.PortablePath.FileName(dir); // CB-1624: Windows-shaped fixture paths on Linux too
    }

    /// <summary>CB-1708: a probe whose folders are all gone.</summary>
    private sealed class GoneFolderProbe : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(true, null, "abc1234");

        public bool HasCommit(string dir, string hash) => false;

        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;

        public string? Branch(string dir) => null;

        public bool FolderExists(string dir) => false;
    }

    private static HostHarness Harness(params (string Handle, string? WorkDir, bool AttachedOnly)[] agents) =>
        new(cfg =>
        {
            cfg.Port = 7789;
            foreach (var (handle, dir, attachedOnly) in agents)
            {
                cfg.Agents[handle] = new AgentLocalConfig { WorkDir = dir, AttachedOnly = attachedOnly };
            }
        });

    private static AgentReportBuilder Reports(HostHarness h, Func<string, string?>? find = null, string home = Home) =>
        new(h.Host, h.Config, new BranchProbe(), h.Clock, find ?? (c => c == "claude" ? @"C:\Users\amr\AppData\Roaming\npm\claude.cmd" : null), home);

    private static Guid Add(HostHarness h, string handle, string app, bool paused = false)
    {
        var id = Guid.NewGuid();
        h.Host.SyncAgents([.. h.Host.Agents.Select(a => new AgentInfo(a.ParticipantId, a.Handle, a.Name, a.App, a.Model, a.Roles, a.ServerPaused, a.Retired, a.LimitUntil)),
            new AgentInfo(id, handle, handle, app, null, ["builder"], paused, false, null)]);
        return id;
    }

    private static PushEvent Control(string kind, Guid participant) =>
        new("control", JsonSerializer.SerializeToElement(new { kind, participantId = participant }));

    [Fact]
    public async Task An_agent_run_by_the_client_reports_its_headless_command_session_folder_transcript_and_how_to_open_it()
    {
        using var h = Harness((Builder, Folder, false));
        var id = Add(h, Builder, "Claude Code");
        var run = await h.RunOnceAsync(0, TimeSpan.FromMinutes(3), Builder);
        h.Clock.Advance(TimeSpan.FromMinutes(20));
        h.Host.HandleControl(Control("pause", id));
        var pausedAt = h.Clock.GetUtcNow();

        var r = Reports(h).Build(h.Host.Find(Builder)!);

        r.Mode.ShouldBe(AgentModes.ClientRun);
        r.App.ShouldBe("Claude Code");
        var sid = run.SessionId;
        r.SessionId.ShouldBe(sid);
        r.Command.ShouldBe($"claude --permission-mode=manual -p --output-format stream-json --verbose --session-id {sid} --permission-prompt-tool mcp__coordboard__approval_request --allowedTools mcp__coordboard");
        r.ResumeRunCommand.ShouldBe($"claude --permission-mode=manual -p --output-format stream-json --verbose --resume {sid} --permission-prompt-tool mcp__coordboard__approval_request --allowedTools mcp__coordboard");
        r.CliFoundVia.ShouldBe(CliFoundVia.Path);
        r.CliFoundAt.ShouldBe(@"C:\Users\amr\AppData\Roaming\npm\claude.cmd");
        r.WorkDir.ShouldBe(Folder);
        r.Branch.ShouldBe("agent/claude-builder-1");
        r.TranscriptPath.ShouldBe(Path.Combine(Home, ".claude", "projects", "D--Repos-coordboard-worktrees-claude-builder-1", $"{sid}.jsonl"));
        r.ResumeCommand.ShouldBe($"claude --resume {sid}");
        r.Status.ShouldBe("paused");
        r.StatusReason.ShouldBe("paused by the board");
        r.StatusSince.ShouldBe(pausedAt);
        r.WrapperPid.ShouldBeNull();
        r.WrapperCommand.ShouldBeNull();

        // The status keeps its "since" while it does not change.
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var reports = Reports(h);
        reports.Build(h.Host.Find(Builder)!);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        reports.Build(h.Host.Find(Builder)!).StatusSince.ShouldBe(pausedAt.AddMinutes(5));
    }

    [Fact]
    public async Task A_transcript_path_the_run_reported_wins_over_the_computed_one()
    {
        using var h = Harness((Builder, Folder, false));
        Add(h, Builder, "claude-code");
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Builder,
            """{"type":"result","transcript_path":"E:\\elsewhere\\s.jsonl","result":"done"}""");

        Reports(h).Build(h.Host.Find(Builder)!).TranscriptPath.ShouldBe(@"E:\elsewhere\s.jsonl");
    }

    [Fact]
    public void The_claude_desktop_apps_bundled_cli_is_named_with_its_path_and_used_in_the_open_command()
    {
        using var h = Harness((Builder, Folder, false));
        Add(h, Builder, "claude-code");
        var bundled = @"C:\Users\amr\AppData\Local\Claude-Data\acc\claude-code\2.1.3\x64\claude.exe";
        var session = Guid.NewGuid();
        var a = h.Host.Find(Builder)!;
        lock (a.Gate)
        {
            a.SessionId = session;
        }

        var r = Reports(h, find: c => c == "claude" ? bundled : null).Build(a);

        r.CliFoundVia.ShouldBe(CliFoundVia.ClaudeDesktop);
        r.CliFoundAt.ShouldBe(bundled);
        r.ResumeCommand.ShouldBe($"{bundled} --resume {session}");
        r.Status.ShouldBe("idle");
    }

    [Fact]
    public void An_agent_whose_work_folder_is_gone_reports_no_work_folder_unless_it_is_paused()
    {
        // CB-1708: the board's sync view shows this as the cause, with the fix (recreate the folder or relink the agent).
        using var h = Harness((Builder, Folder, false));
        Add(h, Builder, "claude-code");
        var reports = new AgentReportBuilder(h.Host, h.Config, new GoneFolderProbe(), h.Clock, _ => null, Home);

        var r = reports.Build(h.Host.Find(Builder)!);
        r.Status.ShouldBe(AgentReportBuilder.NoWorkFolder);
        r.StatusReason.ShouldBe($"its work folder {Folder} does not exist");

        using var paused = Harness((Builder, Folder, false));
        Add(paused, Builder, "claude-code", paused: true);
        new AgentReportBuilder(paused.Host, paused.Config, new GoneFolderProbe(), paused.Clock, _ => null, Home)
            .Build(paused.Host.Find(Builder)!).Status.ShouldBe("paused");

        // The folder exists (the usual probe): idle as before.
        Reports(h).Build(h.Host.Find(Builder)!).Status.ShouldBe("idle");
    }

    [Fact]
    public void Without_a_session_yet_the_command_shows_where_the_session_id_goes()
    {
        using var h = Harness((Builder, Folder, false));
        Add(h, Builder, "claude-code");

        var r = Reports(h).Build(h.Host.Find(Builder)!);

        r.Command!.ShouldContain("--session-id <session>");
        r.TranscriptPath.ShouldBeNull();
        r.ResumeCommand.ShouldBeNull();
    }

    [Fact]
    public async Task An_agent_attached_by_hand_reports_the_wrapper_its_pid_and_since_when()
    {
        using var h = Harness((Ba, @"D:\Repos\coordboard-worktrees\claude-ba", true));
        Add(h, Ba, "claude-code");
        h.Host.IsOwnerAlive = (_, _) => true;
        var at = h.Clock.GetUtcNow();
        await h.Host.AttachAsync(Ba, 4242, via: AttachVia.Run, command: "claude --model opus");

        var r = Reports(h).Build(h.Host.Find(Ba)!);

        r.Mode.ShouldBe(AgentModes.RunAttached);
        r.App.ShouldBe("Claude Code");
        r.WrapperPid.ShouldBe(4242);
        r.WrapperCommand.ShouldBe("claude --model opus");
        r.AttachedAt.ShouldBe(at);
        r.Status.ShouldBe("working");
        r.Command.ShouldBeNull(); // the client runs nothing for it
        r.ResumeCommand.ShouldBeNull();
        r.WorkDir.ShouldBe(@"D:\Repos\coordboard-worktrees\claude-ba");
        r.Branch.ShouldBe("agent/claude-ba");
    }

    [Fact]
    public async Task An_agent_connected_by_board_connect_reports_the_mcp_settings_file_link_wrote()
    {
        var home = Path.Combine(_tmp, "home");
        var settings = Path.Combine(home, ".gemini", "config", "mcp_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        await File.WriteAllTextAsync(settings, """{"mcpServers":{"coordboard":{"command":"coordboard-client","args":["mcp","antigravity-dev"]}}}""");
        using var h = Harness((Antigravity, Path.Combine(_tmp, "antigravity-dev"), true));
        Add(h, Antigravity, "antigravity");
        h.Host.IsOwnerAlive = (_, _) => true;

        // Before a session attaches, the mode is still known from the settings file.
        var reports = Reports(h, home: home);
        reports.Build(h.Host.Find(Antigravity)!).Mode.ShouldBe(AgentModes.McpAttached);

        await h.Host.AttachAsync(Antigravity, 777, via: AttachVia.Mcp, command: "coordboard-client mcp antigravity-dev");
        var r = reports.Build(h.Host.Find(Antigravity)!);

        r.Mode.ShouldBe(AgentModes.McpAttached);
        r.App.ShouldBe("Antigravity");
        r.McpSettingsFile.ShouldBe(settings);
        r.WrapperCommand.ShouldBe("coordboard-client mcp antigravity-dev");
        r.WrapperPid.ShouldBe(777);
        r.AttachedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task An_agent_the_client_starts_reports_the_settings_file_of_its_folder()
    {
        // CB-1450: the board's setup card turns "Tool permissions written" green by it, before the agent's first run.
        var folder = Path.Combine(_tmp, "claude-dev");
        using var h = Harness(("claude-dev", folder, false));
        Add(h, "claude-dev", "claude-code");
        Reports(h).Build(h.Host.Find("claude-dev")!).McpSettingsFile.ShouldBeNull();
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ".mcp.json"), "{}");

        var r = Reports(h).Build(h.Host.Find("claude-dev")!);

        r.Mode.ShouldBe(AgentModes.ClientRun);
        r.McpSettingsFile.ShouldBe(Path.Combine(folder, ".mcp.json"));
    }

    [Fact]
    public async Task A_goose_agent_reports_its_name_and_its_settings_file()
    {
        var home = Path.Combine(_tmp, "goose-home");
        var settings = Path.Combine(home, ".config", "goose", "config.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        await File.WriteAllTextAsync(settings, "extensions: {}\n");
        using var h = Harness(("goose-dev", Path.Combine(_tmp, "goose-dev"), true));
        Add(h, "goose-dev", "goose");
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync("goose-dev", 778, via: AttachVia.Mcp, command: "coordboard-client mcp goose-dev");

        var r = Reports(h, home: home).Build(h.Host.Find("goose-dev")!);

        r.App.ShouldBe("Goose");
        r.McpSettingsFile.ShouldBe(settings);
    }

    [Fact]
    public async Task A_claude_code_session_on_the_clients_http_mcp_is_mcp_attached()
    {
        var folder = Path.Combine(_tmp, "claude-ui");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ".mcp.json"), "{}");
        using var h = Harness(("claude-ui", folder, false));
        Add(h, "claude-ui", "claude-code");

        await h.Host.EnsureMcpSessionAsync("claude-ui", "mcp-1", isInitialize: true);
        var r = Reports(h).Build(h.Host.Find("claude-ui")!);

        r.Mode.ShouldBe(AgentModes.McpAttached);
        r.McpSettingsFile.ShouldBe(Path.Combine(folder, ".mcp.json"));
        r.WrapperPid.ShouldBeNull();
    }

    [Fact]
    public async Task CB2087_an_acp_bridge_agent_on_the_clients_http_mcp_reports_client_run_not_mcp_attached()
    {
        // Muse's board tools travel over the client's HTTP MCP, so a live MCP session is always attached; with an
        // ACP bridge command configured the console can still spawn/stream it, so the mode must not read hand-attached.
        using var h = Harness(("muse-builder", Folder, false));
        Add(h, "muse-builder", "muse");
        h.Config.Current.Agents["muse-builder"].App = "muse";
        h.Config.Current.Agents["muse-builder"].Acp = "python3 /home/hatch/workspace/muse-acp-bridge/muse_acp_bridge.py";

        await h.Host.EnsureMcpSessionAsync("muse-builder", "mcp-1", isInitialize: true);
        var r = Reports(h).Build(h.Host.Find("muse-builder")!);

        r.Mode.ShouldBe(AgentModes.ClientRun);
        r.AttachedAt.ShouldBeNull("CB-2783: the bridge's own session is no session started by hand");
    }

    [Theory]
    [InlineData(AttachVia.Mcp)]
    [InlineData(AttachVia.Run)]
    public async Task CB2087_an_acp_configured_agent_attached_by_hand_still_reports_hand_attached(string via)
    {
        // #27118: an Acp command in client.json must not turn a hand-started session into client-run — the console
        // would claim control of a session the client did not spawn. Only the client's own HTTP bridge session
        // (Via http, no wrapper) counts; a stdio mcp shim or run wrapper keeps its Via when HTTP calls join it.
        using var h = Harness(("muse-builder", Folder, false));
        Add(h, "muse-builder", "muse");
        h.Config.Current.Agents["muse-builder"].App = "muse";
        h.Config.Current.Agents["muse-builder"].Acp = "python3 /home/hatch/workspace/muse-acp-bridge/muse_acp_bridge.py";
        h.Host.IsOwnerAlive = (_, _) => true;

        await h.Host.AttachAsync("muse-builder", 4242, via: via, command: "coordboard-client mcp muse-builder");
        var r = Reports(h).Build(h.Host.Find("muse-builder")!);

        r.Mode.ShouldBe(via == AttachVia.Mcp ? AgentModes.McpAttached : AgentModes.RunAttached);
    }

    [Fact]
    public async Task CB2087_an_attached_only_acp_agent_on_the_http_mcp_still_reports_mcp_attached()
    {
        // Attached-only means a person drives the session and the client never starts it, even over the HTTP MCP.
        using var h = Harness(("muse-builder", Folder, true));
        Add(h, "muse-builder", "muse");
        h.Config.Current.Agents["muse-builder"].App = "muse";
        h.Config.Current.Agents["muse-builder"].Acp = "python3 /home/hatch/workspace/muse-acp-bridge/muse_acp_bridge.py";

        await h.Host.EnsureMcpSessionAsync("muse-builder", "mcp-1", isInitialize: true);
        var r = Reports(h).Build(h.Host.Find("muse-builder")!);

        r.Mode.ShouldBe(AgentModes.McpAttached);
    }

    [Fact]
    public async Task No_token_or_secret_reaches_the_report()
    {
        using var h = Harness((Ba, @"D:\w\claude-ba", true), (Builder, Folder, false));
        Add(h, Ba, "claude-code");
        Add(h, Builder, "claude-code");
        h.Host.IsOwnerAlive = (_, _) => true;
        var (localToken, _, _) = await h.Host.AttachAsync(Ba, 1, via: AttachVia.Run,
            command: "claude --api-key sk-ant-api03-SECRETSECRET --token=hunter2hunter2 -H \"Authorization: Bearer eyJhbGciOi.eyJzdWIiOi.c2lnbmF0dXJl\" PASSWORD=pw123456 --model opus");
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Builder);

        var report = Reports(h).BuildClient();
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        json.ShouldNotContain(localToken);
        json.ShouldNotContain("cbl_");
        json.ShouldNotContain("SECRETSECRET");
        json.ShouldNotContain("hunter2");
        json.ShouldNotContain("eyJhbGciOi");
        json.ShouldNotContain("pw123456");
        json.ShouldNotContain("COORDBOARD_AGENT_TOKEN");
        json.ShouldNotContain("agent-jwt"); // the cached agent JWT of the builder's run
        json.ShouldContain("--model opus");
        report.Agents.Single(a => a.Handle == Ba).WrapperCommand.ShouldBe(
            "claude --api-key [REDACTED] --token=[REDACTED] -H \"Authorization: Bearer [REDACTED]\" PASSWORD=[REDACTED] --model opus");
    }

    [Theory]
    [InlineData("tool --secret abc123", "tool --secret [REDACTED]")]
    [InlineData("tool --github-token=ghp_abcdefghijkl", "tool --github-token=[REDACTED]")]
    [InlineData("tool ghp_abcdefghijklmnop", "tool [REDACTED]")]
    [InlineData("tool xoxb-1234567890-abc", "tool [REDACTED]")]
    [InlineData("tool cbs_Q2hlY2tUaGlzU2VjcmV0", "tool [REDACTED]")] // CB-357 review: the board's own local MCP secret
    [InlineData("tool cbp_abcdefghijklmnop", "tool [REDACTED]")] // and a personal token
    [InlineData("tool --resume 0199a3c1-1111-7000-8000-000000000001", "tool --resume 0199a3c1-1111-7000-8000-000000000001")]
    [InlineData("tool \"--proxy-password=two words\" --verbose", "tool --proxy-password=[REDACTED] --verbose")] // CB-3617: to the closing quote
    [InlineData("tool \"--name=two words\" --verbose", "tool \"--name=two words\" --verbose")]
    [InlineData("claude -p --output-format stream-json --verbose", "claude -p --output-format stream-json --verbose")]
    public void The_redactor_masks_secrets_and_keeps_ordinary_arguments(string input, string expected) =>
        ReportRedactor.Redact(input).ShouldBe(expected);

    [Fact]
    public async Task The_report_is_sent_once_again_on_a_change_and_after_the_refresh_with_the_clients_version_port_and_root()
    {
        // (a folder with no MCP settings file in it: an attached-only agent never attached counts as run-attached)
        using var h = Harness((Builder, Folder, false), (Ba, @"D:\Repos\coordboard-worktrees\cb357-no-such-folder", true));
        var id = Add(h, Builder, "claude-code");
        Add(h, Ba, "claude-code");
        var reporter = new ClientReporter(h.Api, h.Config, Reports(h), h.Clock, new ActivityLog(h.Clock));

        await reporter.ReportAsync(default);
        await reporter.ReportAsync(default);
        h.Api.ClientReports.Count.ShouldBe(1);
        var first = h.Api.ClientReports[0];
        first.DeviceId.ShouldBe(h.Config.Current.DeviceId!.Value);
        first.Report.Port.ShouldBe(7789);
        first.Report.ClientVersion.ShouldNotBeNullOrWhiteSpace();
        first.Report.WorkRoot.ShouldBe(@"D:\Repos\coordboard-worktrees");
        first.Report.Agents.Select(a => (a.Handle, a.Mode)).ShouldBe([(Ba, AgentModes.RunAttached), (Builder, AgentModes.ClientRun)]);

        h.Host.HandleControl(Control("pause", id));
        await reporter.ReportAsync(default);
        h.Api.ClientReports.Count.ShouldBe(2);
        h.Api.ClientReports[^1].Report.Agents.Single(a => a.Handle == Builder).StatusReason.ShouldBe("paused by the board");

        h.Clock.Advance(ClientReporter.Refresh);
        await reporter.ReportAsync(default);
        h.Api.ClientReports.Count.ShouldBe(3);
    }

    /// <summary>CB-1310: a gate lock in a temp folder: info (what, started_at, dir) and a beat <paramref name="beatAge"/> old.</summary>
    private GateProbe Gate(HostHarness h, string? dir, TimeSpan? beatAge, string what = "coord tests")
    {
        var lockDir = Path.Combine(_tmp, "gate.lock");
        Directory.CreateDirectory(lockDir);
        File.WriteAllLines(Path.Combine(lockDir, "info"),
            ["pid=4242", "who=amro", $"what={what}", "started=1", "started_at=2026-11-26T07:42:00Z", .. dir is null ? Array.Empty<string>() : [$"dir={dir}"]]);
        var beat = Path.Combine(lockDir, "beat");
        if (beatAge is { } age)
        {
            File.WriteAllText(beat, "");
            File.SetLastWriteTimeUtc(beat, (h.Clock.GetUtcNow() - age).UtcDateTime);
        }
        else if (File.Exists(beat))
        {
            File.Delete(beat);
        }
        return new GateProbe(lockDir, h.Clock);
    }

    [Fact]
    public void A_gate_in_an_attached_agents_folder_reports_it_working_with_the_gate_and_others_stay_idle()
    {
        // CB-1310: CB-513's lease lapsed while a hand-attached session ran a 40-min gate: the client now reports the gate.
        using var h = Harness((Builder, Folder, true), (Ba, @"D:\Repos\coordboard-worktrees\claude-ba", true));
        Add(h, Builder, "claude-code");
        Add(h, Ba, "claude-code");
        var gates = Gate(h, "D:/Repos/coordboard-worktrees/claude-builder-1", TimeSpan.FromSeconds(40));
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, gates: gates);

        var builder = reports.Build(h.Host.Find(Builder)!);
        builder.Gate.ShouldBe("coord tests since 07:42 UTC");
        builder.Status.ShouldBe("working");
        builder.StatusReason.ShouldBe("running a gate: coord tests since 07:42 UTC");
        var ba = reports.Build(h.Host.Find(Ba)!);
        ba.Gate.ShouldBeNull();
        ba.Status.ShouldBe("idle");

        // A beat older than 3 min: the holder died, no gate.
        Gate(h, "D:/Repos/coordboard-worktrees/claude-builder-1", TimeSpan.FromMinutes(4));
        reports.Build(h.Host.Find(Builder)!).Gate.ShouldBeNull();
        // No beat (an older gate-lock.sh) or no dir: no gate either.
        Gate(h, "D:/Repos/coordboard-worktrees/claude-builder-1", null);
        reports.Build(h.Host.Find(Builder)!).Gate.ShouldBeNull();
        Gate(h, null, TimeSpan.FromSeconds(10));
        reports.Build(h.Host.Find(Builder)!).Gate.ShouldBeNull();
        new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock).Build(h.Host.Find(Builder)!).Gate.ShouldBeNull();
    }

    /// <summary>CB-3533: the lock folder of one place of the machine (place 1: gate.lock, place 2: gate.lock.2), as gate-lock.sh writes it.</summary>
    private string Place(HostHarness h, int place, string dir, TimeSpan beatAge, string what)
    {
        var lockDir = Path.Combine(_tmp, "gate.lock");
        var folder = Directory.CreateDirectory(place == 1 ? lockDir : $"{lockDir}.{place}").FullName;
        File.WriteAllLines(Path.Combine(folder, "info"),
            ["pid=4242", "who=amro", $"what={what}", "started=1", "started_at=2026-11-26T07:42:00Z", $"dir={dir}", $"place={place}"]);
        var beat = Path.Combine(folder, "beat");
        File.WriteAllText(beat, "");
        File.SetLastWriteTimeUtc(beat, (h.Clock.GetUtcNow() - beatAge).UtcDateTime);
        return lockDir;
    }

    [Fact]
    public void CB3533_a_gate_in_place_2_of_the_machine_counts_like_one_in_place_1()
    {
        // CB-3352 gave a machine up to four places; the probe read place 1 only, so a page test run in place 2 was not seen:
        // the agent stayed idle, and a run longer than the claim lease lost the card.
        using var h = Harness((Builder, Folder, true), (Ba, @"D:\Repos\coordboard-worktrees\claude-ba", true));
        Add(h, Builder, "claude-code");
        Add(h, Ba, "claude-code");
        var lockDir = Path.Combine(_tmp, "gate.lock");
        var gates = new GateProbe(lockDir, h.Clock);
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, gates: gates);
        var before = reports.StatusSignature();
        gates.Running().ShouldBeEmpty("no place exists yet: a machine without a gate");

        Place(h, 2, "D:/Repos/coordboard-worktrees/claude-builder-1", TimeSpan.FromSeconds(40), "page tests");

        gates.Current().ShouldBeNull("place 1 is empty");
        gates.Running().Select(g => g.What).ShouldBe(["page tests"]);
        var builder = reports.Build(h.Host.Find(Builder)!);
        builder.Gate.ShouldBe("page tests since 07:42 UTC");
        builder.Status.ShouldBe("working");
        builder.StatusReason.ShouldBe("running a gate: page tests since 07:42 UTC");
        reports.Build(h.Host.Find(Ba)!).Status.ShouldBe("idle");
        reports.StatusSignature().ShouldNotBe(before, "the board hears of it at the next pulse");

        // Places 3 and 4 are read the same way.
        Directory.Delete(lockDir + ".2", recursive: true);
        reports.Build(h.Host.Find(Builder)!).Gate.ShouldBeNull();
        Place(h, 4, "D:/Repos/coordboard-worktrees/claude-builder-1", TimeSpan.FromSeconds(5), "script tests");
        reports.Build(h.Host.Find(Builder)!).Gate.ShouldBe("script tests since 07:42 UTC");
        // A folder beyond the script's four places is not one.
        Directory.Delete(lockDir + ".4", recursive: true);
        Place(h, 5, "D:/Repos/coordboard-worktrees/claude-builder-1", TimeSpan.FromSeconds(5), "not a place");
        reports.Build(h.Host.Find(Builder)!).Gate.ShouldBeNull();
    }

    [Fact]
    public void CB3533_two_agents_running_gates_in_two_places_each_show_their_own()
    {
        const string Tester = "claude-tester";
        using var h = Harness((Builder, Folder, true), (Ba, @"D:\Repos\coordboard-worktrees\claude-ba", true), (Tester, @"D:\Repos\coordboard-worktrees\claude-tester", true));
        Add(h, Builder, "claude-code");
        Add(h, Ba, "claude-code");
        Add(h, Tester, "claude-code");
        Place(h, 1, @"D:\Repos\coordboard-worktrees\claude-ba", TimeSpan.FromSeconds(20), "coord tests");
        var gates = new GateProbe(Place(h, 2, "D:/Repos/coordboard-worktrees/claude-builder-1/clients/dashboard", TimeSpan.FromSeconds(50), "page tests"), h.Clock);
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, gates: gates);

        gates.Running().Select(g => g.What).ShouldBe(["coord tests", "page tests"]);
        var ba = reports.Build(h.Host.Find(Ba)!);
        ba.Gate.ShouldBe("coord tests since 07:42 UTC");
        ba.Status.ShouldBe("working");
        var builder = reports.Build(h.Host.Find(Builder)!);
        builder.Gate.ShouldBe("page tests since 07:42 UTC", "a folder below the agent's work folder counts, in place 2 as in place 1");
        builder.Status.ShouldBe("working");
        builder.StatusReason.ShouldBe("running a gate: page tests since 07:42 UTC");
        // An agent with a gate in neither place stays as it is.
        var tester = reports.Build(h.Host.Find(Tester)!);
        tester.Gate.ShouldBeNull();
        tester.Status.ShouldBe("idle");
    }

    [Fact]
    public void CB3533_a_place_2_whose_beat_stopped_does_not_count()
    {
        using var h = Harness((Builder, Folder, true), (Ba, @"D:\Repos\coordboard-worktrees\claude-ba", true));
        Add(h, Builder, "claude-code");
        Add(h, Ba, "claude-code");
        // The holder of place 2 died four minutes ago; place 1 runs another agent's gate.
        Place(h, 1, @"D:\Repos\coordboard-worktrees\claude-ba", TimeSpan.FromSeconds(20), "coord tests");
        var gates = new GateProbe(Place(h, 2, "D:/Repos/coordboard-worktrees/claude-builder-1", TimeSpan.FromMinutes(4), "page tests"), h.Clock);
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, gates: gates);

        gates.Running().Select(g => g.What).ShouldBe(["coord tests"]);
        var builder = reports.Build(h.Host.Find(Builder)!);
        builder.Gate.ShouldBeNull();
        builder.Status.ShouldBe("idle");
        reports.Build(h.Host.Find(Ba)!).Gate.ShouldBe("coord tests since 07:42 UTC");

        // No beat file at all (the place is being taken or released), or no dir: no gate either.
        File.Delete(Path.Combine(_tmp, "gate.lock.2", "beat"));
        reports.Build(h.Host.Find(Builder)!).Gate.ShouldBeNull();
        // The beat comes back: it counts again.
        Place(h, 2, "D:/Repos/coordboard-worktrees/claude-builder-1", TimeSpan.FromSeconds(30), "page tests");
        reports.Build(h.Host.Find(Builder)!).Gate.ShouldBe("page tests since 07:42 UTC");
    }

    [Fact]
    public void An_agent_waiting_in_the_gate_queue_reports_waiting_with_its_position_and_eta()
    {
        // CB-1764: the client reads the gate lock's FIFO ticket queue and reports a queued agent as waiting with its place
        // and estimated wait, so the board shows the gate queue with ETAs.
        using var h = Harness((Builder, Folder, true), (Ba, @"D:\Repos\coordboard-worktrees\claude-ba", true));
        Add(h, Builder, "claude-code");
        Add(h, Ba, "claude-code");
        var now = h.Clock.GetUtcNow();
        var lockDir = Path.Combine(_tmp, "gate.lock");
        Directory.CreateDirectory(lockDir);
        File.WriteAllLines(Path.Combine(lockDir, "info"),
            ["pid=4242", "who=amro", "what=ba gate", "started=1", "started_at=2026-11-26T07:57:00Z", @"dir=D:\Repos\coordboard-worktrees\claude-ba"]);
        var beat = Path.Combine(lockDir, "beat");
        File.WriteAllText(beat, "");
        File.SetLastWriteTimeUtc(beat, now.UtcDateTime);
        File.WriteAllText(lockDir + ".history", "300\n");
        var queueDir = lockDir + ".q";
        void Ticket(string name, int pid, string who, string what, string dir, DateTimeOffset started)
        {
            var d = Directory.CreateDirectory(Path.Combine(queueDir, name)).FullName;
            File.WriteAllLines(Path.Combine(d, "info"), [$"pid={pid}", $"who={who}", $"what={what}",
                $"started={started.ToUnixTimeSeconds()}", $"started_at={started.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}", $"dir={dir}"]);
        }

        // A stale ticket (dead process) is ignored and does not take a queue position.
        Ticket("000000", 999999, "gone", "old gate", Folder, now.AddHours(-2));
        var gates = new GateProbe(lockDir, h.Clock);
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, gates: gates);
        var before = reports.StatusSignature();
        gates.Queue().ShouldBeEmpty();

        Ticket("000001", Environment.ProcessId, "kilo-xu-2", "CB-1764 review", Folder, now.AddMinutes(-1));
        Ticket("000002", Environment.ProcessId, "claude-ba", "merge gate", @"D:\Repos\coordboard-worktrees\claude-ba", now.AddSeconds(-10));

        var queue = gates.Queue();
        queue.Select(t => (t.Position, t.What, t.Eta)).ShouldBe([(1, "CB-1764 review", TimeSpan.FromMinutes(2)), (2, "merge gate", TimeSpan.FromMinutes(7))]);
        reports.StatusSignature().ShouldNotBe(before);

        var builder = reports.Build(h.Host.Find(Builder)!);
        builder.Status.ShouldBe("waiting");
        builder.StatusReason.ShouldBe("queued for a gate: CB-1764 review (#1, eta ~2 min)");
        builder.Gate.ShouldBeNull();

        // The agent running the gate stays working with its gate, not queued.
        var ba = reports.Build(h.Host.Find(Ba)!);
        ba.Status.ShouldBe("working");
        ba.StatusReason.ShouldBe("running a gate: ba gate since 07:57 UTC");
        ba.Gate.ShouldBe("ba gate since 07:57 UTC");

        // Once the ticket is gone (the agent got the lock or dropped out) it is no longer waiting in the queue.
        Directory.Delete(Path.Combine(queueDir, "000001"), recursive: true);
        var after = reports.Build(h.Host.Find(Builder)!);
        after.Status.ShouldBe("idle");
        after.StatusReason.ShouldBeNull();
    }

    [Theory]
    // CB-2498: no limit of its own (an older copy of the script): 180 minutes, a release ticket 240.
    [InlineData(61, null, null, true)]
    [InlineData(170, null, null, true)]
    [InlineData(185, null, null, false)]
    [InlineData(200, null, "release", true)]
    [InlineData(245, null, "release", false)]
    // Its own limit counts, whatever its kind; one that is no number is as good as none.
    [InlineData(200, "300", null, true)]
    [InlineData(61, "60", null, false)]
    [InlineData(245, "300", "release", true)]
    [InlineData(170, "soon", null, true)]
    [InlineData(185, "", null, false)]
    public void A_queue_ticket_counts_until_its_own_limit(int ageMinutes, string? limit, string? kind, bool counts)
    {
        using var h = Harness((Builder, Folder, false));
        var now = h.Clock.GetUtcNow();
        var lockDir = Path.Combine(_tmp, "gate.lock");
        void Ticket(string name, int pid, string what, int age, params string[] more)
        {
            var d = Directory.CreateDirectory(Path.Combine(lockDir + ".q", name)).FullName;
            var started = now.AddMinutes(-age);
            File.WriteAllLines(Path.Combine(d, "info"), [$"pid={pid}", "who=amro", $"what={what}",
                $"started={started.ToUnixTimeSeconds()}", $"started_at={started.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}", $"dir={Folder}", .. more]);
        }
        List<string> own = [];
        if (limit is not null) own.Add($"limit={limit}");
        if (kind is not null) own.Add($"kind={kind}");
        // A ticket whose process is gone never counts, however long its limit is.
        Ticket("000001", 999999, "gone", ageMinutes, "limit=9999");
        Ticket("000002", Environment.ProcessId, "old", ageMinutes, [.. own]);
        Ticket("000003", Environment.ProcessId, "new", 1);

        var queue = new GateProbe(lockDir, h.Clock).Queue();

        // The one behind it keeps its right place.
        queue.Select(t => (t.Position, t.What)).ShouldBe(counts ? [(1, "old"), (2, "new")] : [(1, "new")]);
    }

    [Fact]
    public void A_kilo_agent_reports_auto_approve_on_unless_opted_out_and_other_apps_report_none()
    {
        // CB-2176: the PO sees the permission mode a headless Kilo session starts with on the Agents page.
        var kiloDir = Path.Combine(_tmp, "kilo-dev");
        Directory.CreateDirectory(kiloDir);
        using var h = Harness(("kilo-dev", kiloDir, false), (Builder, Folder, false));
        h.Config.Current.Agents["kilo-dev"].KiloSessionPort = 47800;
        Add(h, "kilo-dev", "kilo");
        Add(h, Builder, "claude-code");
        var reports = Reports(h);

        reports.Build(h.Host.Find("kilo-dev")!).AutoApprove.ShouldBe("off", "no kilo.json yet: the tools would still prompt");
        var kiloJson = Path.Combine(kiloDir, KiloAutoApprove.FileName);
        File.WriteAllText(kiloJson, """{"permission":{"edit":"allow","bash":"allow","webfetch":"allow"}}""");
        reports.Build(h.Host.Find("kilo-dev")!).AutoApprove.ShouldBe("on");
        reports.Build(h.Host.Find(Builder)!).AutoApprove.ShouldBeNull();

        // Review r1: an explicit deny/ask left in place by Ensure means the session still prompts, so the report must not say on.
        File.WriteAllText(kiloJson, """{"permission":{"edit":"deny","bash":"allow","webfetch":"allow"}}""");
        reports.Build(h.Host.Find("kilo-dev")!).AutoApprove.ShouldBe("off");

        File.WriteAllText(kiloJson, """{"permission":{"edit":"allow","bash":"allow","webfetch":"allow"}}""");
        h.Config.Current.Agents["kilo-dev"].KiloAutoApprove = false;
        reports.Build(h.Host.Find("kilo-dev")!).AutoApprove.ShouldBe("off");
    }

    [Fact]
    public void A_queued_kilo_session_or_running_agent_reports_waiting_instead_of_working()
    {
        // CB-1764 review r1: a Kilo turn blocked in gate-lock.sh wait is still busy in its live session; a queue ticket
        // must win over the generic busy/working reason while no gate runs in the agent's folder.
        using var h = Harness(("kilo-dev", Folder, false), (Builder, Folder, false));
        h.Config.Current.Agents["kilo-dev"].KiloSessionPort = 47800;
        Add(h, "kilo-dev", "kilo");
        Add(h, Builder, "claude-code");
        var now = h.Clock.GetUtcNow();
        var lockDir = Path.Combine(_tmp, "gate.lock");
        Directory.CreateDirectory(lockDir);
        File.WriteAllLines(Path.Combine(lockDir, "info"),
            ["pid=4242", "who=amro", "what=ba gate", $"started={now.ToUnixTimeSeconds()}",
                $"started_at={now.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}", @"dir=D:\Repos\coordboard-worktrees\claude-ba"]);
        var beat = Path.Combine(lockDir, "beat");
        File.WriteAllText(beat, "");
        File.SetLastWriteTimeUtc(beat, now.UtcDateTime);
        var ticketDir = Directory.CreateDirectory(Path.Combine(lockDir + ".q", "000001")).FullName;
        File.WriteAllLines(Path.Combine(ticketDir, "info"),
            [$"pid={Environment.ProcessId}", "who=kilo-xu-2", "what=CB-1764 review",
                $"started={now.ToUnixTimeSeconds()}", $"started_at={now.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}", $"dir={Folder}"]);
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, kiloBusy: _ => true,
            gates: new GateProbe(lockDir, h.Clock));

        var kilo = reports.Build(h.Host.Find("kilo-dev")!);
        kilo.Mode.ShouldBe(AgentModes.KiloSession);
        kilo.Status.ShouldBe("waiting");
        kilo.StatusReason.ShouldBe("queued for a gate: CB-1764 review (#1, eta ~10 min)");

        var builder = h.Host.Find(Builder)!;
        lock (builder.Gate)
        {
            builder.Running = true;
        }

        var run = reports.Build(builder);
        run.Mode.ShouldBe(AgentModes.ClientRun);
        run.Status.ShouldBe("waiting");
        run.StatusReason.ShouldBe("queued for a gate: CB-1764 review (#1, eta ~10 min)");

        // CB-2816: the ticket has a field of its own too, as a running gate has.
        kilo.QueuedGate.ShouldBe("CB-1764 review (#1, eta ~10 min)");
        run.QueuedGate.ShouldBe(kilo.QueuedGate);

        // Without a ticket the Kilo session and the running client agent show their busy status again.
        Directory.Delete(ticketDir, recursive: true);
        var kiloAfter = reports.Build(h.Host.Find("kilo-dev")!);
        kiloAfter.QueuedGate.ShouldBeNull();
        kiloAfter.Status.ShouldBe("working");
        kiloAfter.StatusReason.ShouldBe("a turn is running in its Kilo session");
        reports.Build(builder).Status.ShouldBe("working");
    }

    [Theory]
    [InlineData("D:/Repos/coordboard-worktrees/claude-builder-1", true)]
    [InlineData("D:/Repos/coordboard-worktrees/claude-builder-1/src/Tests", true)]
    [InlineData("/d/Repos/coordboard-worktrees/claude-builder-1", true)]
    [InlineData("d:\\repos\\COORDBOARD-WORKTREES\\claude-builder-1\\", true)]
    [InlineData("D:/Repos/coordboard-worktrees/claude-builder-10", false)]
    [InlineData("D:/Repos/coordboard-worktrees", false)]
    [InlineData("", false)]
    public void A_gate_folder_counts_for_the_work_folder_and_below(string gateDir, bool inFolder)
    {
        if (!OperatingSystem.IsWindows() && (gateDir.StartsWith("/d/", StringComparison.Ordinal) || gateDir.StartsWith("d:", StringComparison.Ordinal)))
            return; // drive letters and case-insensitive paths are Windows only
        GateProbe.InFolder(gateDir, Folder).ShouldBe(inFolder);
    }

    /// <summary>A ticket of the builder's in the gate queue, behind somebody else's gate; returns the ticket's folder.</summary>
    private string QueuedTicket(HostHarness h)
    {
        var now = h.Clock.GetUtcNow();
        var lockDir = Path.Combine(_tmp, "gate.lock");
        Directory.CreateDirectory(lockDir);
        File.WriteAllLines(Path.Combine(lockDir, "info"),
            ["pid=4242", "who=amro", "what=ba gate", $"started={now.ToUnixTimeSeconds()}",
                $"started_at={now.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}", @"dir=D:\Repos\coordboard-worktrees\claude-ba"]);
        var ticket = Directory.CreateDirectory(Path.Combine(lockDir + ".q", "000001")).FullName;
        File.WriteAllLines(Path.Combine(ticket, "info"),
            [$"pid={Environment.ProcessId}", "who=claude-builder-1", "what=CB-4263 review",
                $"started={now.ToUnixTimeSeconds()}", $"started_at={now.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}", $"dir={Folder}"]);
        Beat(h);
        return ticket;
    }

    /// <summary>The gate in front goes on.</summary>
    private void Beat(HostHarness h)
    {
        var beat = Path.Combine(_tmp, "gate.lock", "beat");
        if (!File.Exists(beat)) File.WriteAllText(beat, "");
        File.SetLastWriteTimeUtc(beat, h.Clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task A_run_that_waits_for_a_gate_is_reported_until_it_ends()
    {
        // CB-4263: "queued for a gate" takes the place of "working on ...", so the run has a field of its own.
        using var h = Harness((Builder, Folder, false));
        Add(h, Builder, "claude-code");
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, gates: new GateProbe(Path.Combine(_tmp, "gate.lock"), h.Clock));
        var agent = h.Host.Find(Builder)!;
        reports.Build(agent).Run.ShouldBeNull("no run has started");

        var (wake, process) = await h.StartRunAsync(Builder);
        lock (agent.Gate)
        {
            agent.Card = new CurrentCard("CB-12", "Orders", "doing", null);
        }

        h.Clock.Advance(TimeSpan.FromSeconds(90));
        QueuedTicket(h);

        var during = reports.Build(agent);
        during.Mode.ShouldBe(AgentModes.ClientRun);
        during.Status.ShouldBe("waiting");
        during.StatusReason.ShouldStartWith("queued for a gate: CB-4263 review (#1");
        during.Run.ShouldNotBeNull();
        during.Run.Seconds.ShouldBe(90);
        during.Run.Card.ShouldBe("CB-12");
        var sent = JsonSerializer.SerializeToElement(during, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("run");
        sent.EnumerateObject().Select(p => p.Name).ShouldBe(["seconds", "card"], "the board gets no time of this computer's clock");

        process.ExitWith(0);
        await wake.Run!;
        var after = reports.Build(agent);
        after.QueuedGate.ShouldNotBeNull("its ticket still waits");
        after.Run.ShouldBeNull();
    }

    [Fact]
    public async Task A_session_a_person_attached_is_not_a_run_of_the_clients()
    {
        // CB-4263: the board would say that the agent works on its own while somebody holds its session.
        using var h = Harness((Builder, Folder, false));
        Add(h, Builder, "claude-code");
        await h.Host.AttachAsync(Builder, ownerPid: Environment.ProcessId);

        h.Host.Find(Builder)!.Running.ShouldBeTrue();
        Reports(h).Build(h.Host.Find(Builder)!).Run.ShouldBeNull();
    }

    [Fact]
    public async Task A_run_that_starts_or_ends_while_a_ticket_waits_changes_the_signature_whatever_the_status_says()
    {
        using var h = Harness((Builder, Folder, false));
        var id = Add(h, Builder, "claude-code");
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, gates: new GateProbe(Path.Combine(_tmp, "gate.lock"), h.Clock));
        QueuedTicket(h);

        var before = reports.StatusSignature();
        var (wake, process) = await h.StartRunAsync(Builder);
        reports.StatusSignature().ShouldNotBe(before);

        // Paused while the run goes on: the status is "paused" before and after its end, only the run tells them apart.
        h.Host.HandleControl(Control("pause", id));
        var paused = reports.StatusSignature();
        process.ExitWith(0);
        await wake.Run!;
        reports.StatusSignature().ShouldNotBe(paused);
    }

    [Fact]
    public async Task A_run_that_goes_on_does_not_send_the_report_again_and_another_run_does()
    {
        // CB-4263: the seconds grow with every sync; that alone is no news.
        using var h = Harness((Builder, Folder, false));
        Add(h, Builder, "claude-code");
        var reports = Reports(h);
        var reporter = new ClientReporter(h.Api, h.Config, reports, h.Clock, new ActivityLog(h.Clock));
        var (wake, process) = await h.StartRunAsync(Builder);
        await reporter.ReportAsync(default);
        var sent = h.Api.ClientReports.Count;

        h.Clock.Advance(TimeSpan.FromMinutes(2));
        await reporter.ReportAsync(default);
        h.Api.ClientReports.Count.ShouldBe(sent);

        process.ExitWith(0);
        await wake.Run!;
        await reporter.ReportAsync(default);
        h.Api.ClientReports.Count.ShouldBe(sent + 1);
    }

    [Fact]
    public async Task While_a_gate_runs_the_report_is_resent_every_five_minutes_and_its_start_changes_the_signature()
    {
        // CB-1310: each report is the agent's activity on the board, a heartbeat per lease/3 (lease 30 min by default).
        using var h = Harness((Builder, Folder, true));
        Add(h, Builder, "claude-code");
        var lockDir = Path.Combine(_tmp, "gate.lock");
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, gates: new GateProbe(lockDir, h.Clock));
        var before = reports.StatusSignature();
        Gate(h, Folder, TimeSpan.Zero);
        reports.StatusSignature().ShouldNotBe(before);

        var reporter = new ClientReporter(h.Api, h.Config, reports, h.Clock, new ActivityLog(h.Clock));
        await reporter.ReportAsync(default);
        h.Clock.Advance(TimeSpan.FromMinutes(4));
        File.SetLastWriteTimeUtc(Path.Combine(lockDir, "beat"), h.Clock.GetUtcNow().UtcDateTime);
        await reporter.ReportAsync(default);
        h.Api.ClientReports.Count.ShouldBe(1);
        h.Clock.Advance(ClientReporter.GateRefresh - TimeSpan.FromMinutes(4));
        File.SetLastWriteTimeUtc(Path.Combine(lockDir, "beat"), h.Clock.GetUtcNow().UtcDateTime);
        await reporter.ReportAsync(default);
        h.Api.ClientReports.Count.ShouldBe(2);
        h.Api.ClientReports[^1].Report.Agents.Single().Gate.ShouldNotBeNull();
    }

    [Fact]
    public void A_kilo_session_reports_working_or_listening_from_its_live_conversation()
    {
        // CB-693: a registered Kilo session knows whether a turn is running; the page must not call an idle session working.
        using var h = Harness(("kilo-dev", Folder, false));
        h.Config.Current.Agents["kilo-dev"].KiloSessionPort = 47800;
        Add(h, "kilo-dev", "kilo");

        bool? busy = true;
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, kiloBusy: _ => busy);
        var agent = h.Host.Find("kilo-dev")!;

        var report = reports.Build(agent);
        report.Mode.ShouldBe(AgentModes.KiloSession);
        report.Status.ShouldBe("working");

        busy = false;
        reports.Build(agent).Status.ShouldBe("listening");

        // Not probed yet (or the server did not answer): a registered session is listening, not working.
        busy = null;
        reports.Build(agent).Status.ShouldBe("listening");
    }

    [Fact]
    public void CB1587_a_kilo_turn_waiting_on_a_permission_prompt_reports_waiting_with_the_prompt()
    {
        using var h = Harness(("kilo-dev", Folder, false));
        h.Config.Current.Agents["kilo-dev"].KiloSessionPort = 47800;
        Add(h, "kilo-dev", "kilo");

        bool? busy = true;
        string? permission = "bash: git push";
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, kiloBusy: _ => busy,
            kiloPermission: _ => permission);
        var agent = h.Host.Find("kilo-dev")!;

        var report = reports.Build(agent);
        report.Mode.ShouldBe(AgentModes.KiloSession);
        report.Status.ShouldBe("waiting");
        report.StatusReason.ShouldBe(
            "waiting for permission (bash: git push): approve it in the Kilo window, or run coordboard-client kilo-session kilo-dev --restart");

        // Answered: the turn runs on, and the status signature changes so the board hears of it on the next pulse.
        var stuck = reports.StatusSignature();
        permission = null;
        reports.Build(agent).Status.ShouldBe("working");
        reports.StatusSignature().ShouldNotBe(stuck);

        // Between turns a stale prompt is not reported.
        busy = false;
        permission = "bash: git push";
        reports.Build(agent).Status.ShouldBe("listening");
    }

    [Fact]
    public void CB1739_a_kilo_session_with_nothing_on_its_port_reports_stopped_after_two_failed_probes_and_back_on_a_good_one()
    {
        using var h = Harness(("kilo-dev", Folder, false));
        h.Config.Current.Agents["kilo-dev"].KiloSessionPort = 47800;
        Add(h, "kilo-dev", "kilo");
        var up = false;
        var probes = new List<int>();
        var ports = new KiloPortProbe(h.Clock, port =>
        {
            probes.Add(port);
            return up;
        });
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, kiloBusy: _ => false, kiloPorts: ports);
        var agent = h.Host.Find("kilo-dev")!;

        // One failed probe (a Kilo restart) is not enough: still listening.
        reports.Build(agent).Status.ShouldBe("listening");
        probes.ShouldBe([47800], "only the configured port is probed");
        // Within 5 s the last probe answers (no second connect).
        h.Clock.Advance(TimeSpan.FromSeconds(2));
        reports.Build(agent).Status.ShouldBe("listening");
        probes.Count.ShouldBe(1);

        // A second failed probe at least 5 s after the first: stopped, without any push having failed.
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        var stopped = reports.Build(agent);
        stopped.Mode.ShouldBe(AgentModes.KiloSession);
        stopped.Status.ShouldBe(AgentModes.KiloPushFailed);
        stopped.StatusReason.ShouldBe("the Kilo session is not running: nothing listens on 127.0.0.1:47800");
        probes.Count.ShouldBe(2);

        // The first good probe brings it back.
        up = true;
        h.Clock.Advance(TimeSpan.FromSeconds(6));
        reports.Build(agent).Status.ShouldBe("listening");
        // And a single failure after that does not flip it again.
        up = false;
        h.Clock.Advance(TimeSpan.FromSeconds(6));
        reports.Build(agent).Status.ShouldBe("listening");
    }

    [Theory]
    [InlineData(AttachVia.Mcp, AgentModes.McpAttached)]
    [InlineData(AttachVia.Run, AgentModes.RunAttached)]
    public async Task CB2816_a_dead_kilo_session_hides_neither_the_waiting_test_nor_the_attached_session(string via, string mode)
    {
        using var h = Harness(("kilo-dev", Folder, false));
        h.Config.Current.Agents["kilo-dev"].KiloSessionPort = 47800;
        Add(h, "kilo-dev", "kilo");
        var lockDir = Path.Combine(_tmp, "gate.lock");
        var ticketDir = Directory.CreateDirectory(Path.Combine(lockDir + ".q", "000001")).FullName;
        File.WriteAllLines(Path.Combine(ticketDir, "info"),
            [$"pid={Environment.ProcessId}", "who=kilo-dev", "what=CB-2732 review", $"started={h.Clock.GetUtcNow().ToUnixTimeSeconds()}", $"dir={Folder}"]);
        var up = false;
        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, kiloBusy: _ => false,
            gates: new GateProbe(lockDir, h.Clock), kiloPorts: new KiloPortProbe(h.Clock, _ => up));
        var agent = h.Host.Find("kilo-dev")!;
        reports.Build(agent);
        h.Clock.Advance(TimeSpan.FromSeconds(6)); // the second failed probe: the session is dead

        // Nobody is attached: the page still says that the session stopped, and the board hears of the ticket all the same.
        var alone = reports.Build(agent);
        (alone.Mode, alone.Status).ShouldBe((AgentModes.KiloSession, AgentModes.KiloPushFailed));
        alone.StatusReason.ShouldBe(KiloPortProbe.Reason(47800));
        alone.QueuedGate.ShouldBe("CB-2732 review (#1, eta ~0 min)");

        await h.Host.AttachAsync("kilo-dev", 4242, via: via, command: "kilo");
        var both = reports.Build(agent);
        (both.Mode, both.Status).ShouldBe((mode, "waiting"));
        both.StatusReason.ShouldBe("queued for a gate: CB-2732 review (#1, eta ~0 min)");
        both.QueuedGate.ShouldBe(alone.QueuedGate);

        // The Kilo session is back: it is the one the client works with again.
        up = true;
        h.Clock.Advance(TimeSpan.FromSeconds(6));
        reports.Build(agent).Mode.ShouldBe(AgentModes.KiloSession);
    }

    [Fact]
    public void CB1739_the_port_probe_connects_to_loopback_and_sees_a_real_listener()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new KiloPortProbe(clock);
        probe.Stopped("kilo-dev", port).ShouldBeFalse();
        listener.Stop();
        clock.Advance(KiloPortProbe.Confirm);
        probe.Stopped("kilo-dev", port).ShouldBeFalse("one failure is not yet stopped");
        clock.Advance(KiloPortProbe.Confirm);
        probe.Stopped("kilo-dev", port).ShouldBeTrue("nothing listens there any more");
    }

    [Fact]
    public void A_kilo_session_reports_the_model_it_really_runs()
    {
        // CB-705: the board shows the session's model (the window's pick) instead of the model given at agent_connect.
        using var h = Harness(("kilo-dev", Folder, false));
        h.Config.Current.Agents["kilo-dev"].KiloSessionPort = 47800;
        Add(h, "kilo-dev", "kilo");

        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock,
            kiloBusy: _ => false, kiloModel: _ => "alibaba-2/glm-5.3");

        var report = reports.Build(h.Host.Find("kilo-dev")!);

        report.Mode.ShouldBe(AgentModes.KiloSession);
        report.Model.ShouldBe("alibaba-2/glm-5.3");
    }

    [Fact]
    public void A_settings_change_from_the_board_is_applied_on_sync_reported_back_and_reads_the_agent_list_at_once()
    {
        // CB-727: the board pushes a 'settings' control; the client re-reads the agent list at once, applies a pending
        // version (the folder into client.json), keeps the run recipe, and reports the version and its model list.
        var folder = Directory.CreateDirectory(Path.Combine(_tmp, "claude-builder-1")).FullName;
        using var h = Harness((Builder, Folder, false));
        // CB-1463: the board's folder must lie under this machine's agent work roots; this machine allows the temp root.
        h.Config.Update(c => c.AgentWorkRoots.Add(_tmp));
        var id = Add(h, Builder, "claude-code");
        var kicked = 0;
        h.Host.SettingsChanged = () => kicked++;

        h.Host.HandleControl(Control("settings", id));
        kicked.ShouldBe(1);

        h.Host.SyncAgents([new AgentInfo(id, Builder, Builder, "claude-code", "sonnet", ["builder"], false, false, null,
            folder, "claude", "--verbose", SettingsVersion: 3, AppliedSettingsVersion: 2)]);

        h.Config.Current.Agents[Builder].WorkDir.ShouldBe(folder);
        var agent = h.Host.Find(Builder)!;
        agent.RunCommand.ShouldBe("claude");
        agent.RunArgs.ShouldBe("--verbose");
        agent.AppliedSettingsVersion.ShouldBe(3);
        var report = Reports(h).Build(agent);
        report.SettingsVersion.ShouldBe(3);
        report.Models.ShouldBe(["opus", "sonnet", "haiku"]);

        // A later sync of the same version applies nothing again (the folder a person changes here stays theirs).
        h.Config.Update(c => c.Agents[Builder].WorkDir = Folder);
        h.Host.SyncAgents([new AgentInfo(id, Builder, Builder, "claude-code", "sonnet", ["builder"], false, false, null,
            folder, "claude", "--verbose", SettingsVersion: 3, AppliedSettingsVersion: 3)]);
        h.Config.Current.Agents[Builder].WorkDir.ShouldBe(Folder);
    }

    [Fact]
    public void A_client_run_agent_does_not_report_a_session_model()
    {
        // CB-705: only a live Kilo session's real model replaces the board's model; a client-run agent keeps the board's.
        using var h = Harness((Builder, Folder, false));
        Add(h, Builder, "claude-code");

        var reports = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, kiloModel: _ => "should/not-appear");

        reports.Build(h.Host.Find(Builder)!).Model.ShouldBeNull();
    }

    [Theory]
    [InlineData(new[] { @"D:\Repos\wt\a", @"D:\Repos\wt\b" }, @"D:\Repos\wt")]
    [InlineData(new[] { @"D:\Repos\wt\a" }, @"D:\Repos\wt")]
    [InlineData(new[] { @"C:\a", @"D:\b" }, null)]
    [InlineData(new[] { @"D:\a", @"D:\b" }, @"D:\")]
    public void The_work_folder_root_is_the_folder_every_agent_folder_sits_in(string[] dirs, string? root) =>
        AgentReportBuilder.CommonRoot(dirs).ShouldBe(root);

    [Fact]
    public async Task Closing_an_attached_agents_window_sends_the_report_on_the_next_status_pulse()
    {
        // CB-724: the board's Devices page shows "Stopped (needs you)" within seconds, not at the next 30 s sync.
        using var h = Harness((Ba, @"D:\Repos\coordboard-worktrees\cb724-no-such-folder", true));
        Add(h, Ba, "claude-code");
        var alive = true;
        h.Host.IsOwnerAlive = (_, _) => alive;
        await h.Host.AttachAsync(Ba, 4242, via: AttachVia.Run, command: "claude --model opus");
        var builder = Reports(h);
        var pulse = new ClientStatusPulse(h.Host, builder, new ClientReporter(h.Api, h.Config, builder, h.Clock, new ActivityLog(h.Clock)),
            h.Clock, new ActivityLog(h.Clock));

        (await pulse.TickAsync(default)).ShouldBeFalse(); // the first pulse only remembers the state
        (await pulse.TickAsync(default)).ShouldBeFalse(); // nothing changed: nothing sent
        h.Api.ClientReports.ShouldBeEmpty();

        alive = false; // the window was closed
        (await pulse.TickAsync(default)).ShouldBeTrue();

        var sent = h.Api.ClientReports.ShouldHaveSingleItem().Report.Agents.Single(a => a.Handle == Ba);
        sent.Mode.ShouldBe(AgentModes.RunAttached);
        sent.AttachedAt.ShouldBeNull();
        sent.WrapperPid.ShouldBeNull();
    }

    [Fact]
    public async Task CB3069_a_report_the_board_did_not_answer_leaves_the_pulse_running()
    {
        using var h = Harness((Ba, @"D:\Repos\coordboard-worktrees\cb3069-no-such-folder", true));
        Add(h, Ba, "claude-code");
        var alive = true;
        h.Host.IsOwnerAlive = (_, _) => alive;
        await h.Host.AttachAsync(Ba, 4242, via: AttachVia.Run, command: "claude");
        var builder = Reports(h);
        var calls = 0;
        h.Api.OnClientReport = _ => Interlocked.Increment(ref calls) == 1 ? throw new TaskCanceledException("no answer") : Task.CompletedTask;
        using var pulse = new ClientStatusPulse(h.Host, builder, new ClientReporter(h.Api, h.Config, builder, h.Clock, h.Log), h.Clock, h.Log);
        (await pulse.TickAsync(default)).ShouldBeFalse(); // the first pulse only remembers the state
        await pulse.StartAsync(CancellationToken.None);
        async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 200 && !done(); i++)
            {
                h.Clock.Advance(ClientStatusPulse.Interval);
                await Task.Delay(20);
            }

            done().ShouldBeTrue();
        }

        alive = false; // the window was closed
        await Until(() => Volatile.Read(ref calls) == 1);
        h.Api.ClientReports.ShouldBeEmpty();

        alive = true;
        await h.Host.AttachAsync(Ba, 4243, via: AttachVia.Run, command: "claude"); // the next change
        await Until(() => h.Api.ClientReports.Count == 1);
        pulse.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await pulse.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB1739_the_status_pulse_sends_a_stopped_kilo_session_on_its_second_failed_probe_and_listening_on_the_first_good_one()
    {
        using var h = Harness(("kilo-dev", Folder, false));
        h.Config.Current.Agents["kilo-dev"].KiloSessionPort = 47800;
        Add(h, "kilo-dev", "kilo");
        var up = true;
        var ports = new KiloPortProbe(h.Clock, _ => up);
        var builder = new AgentReportBuilder(h.Host, h.Config, new BranchProbe(), h.Clock, kiloBusy: _ => false, kiloPorts: ports);
        var pulse = new ClientStatusPulse(h.Host, builder, new ClientReporter(h.Api, h.Config, builder, h.Clock, new ActivityLog(h.Clock)),
            h.Clock, new ActivityLog(h.Clock));

        (await pulse.TickAsync(default)).ShouldBeFalse(); // the first pulse only remembers the state
        up = false; // the machine rebooted: nothing listens on the port any more

        // First failed probe (one pulse later): not yet stopped, nothing sent.
        h.Clock.Advance(ClientStatusPulse.Interval + TimeSpan.FromSeconds(1));
        (await pulse.TickAsync(default)).ShouldBeFalse();
        h.Api.ClientReports.ShouldBeEmpty();

        // Second failed probe at least 5 s later, on the next pulse: the report goes at once with push-failed.
        h.Clock.Advance(ClientStatusPulse.Interval + TimeSpan.FromSeconds(1));
        (await pulse.TickAsync(default)).ShouldBeTrue();
        var stopped = h.Api.ClientReports.ShouldHaveSingleItem().Report.Agents.Single(a => a.Handle == "kilo-dev");
        stopped.Status.ShouldBe(AgentModes.KiloPushFailed);
        stopped.StatusReason.ShouldBe(KiloPortProbe.Reason(47800));

        // The session is started again: the first good probe sends listening on the next pulse.
        up = true;
        h.Clock.Advance(ClientStatusPulse.Interval + TimeSpan.FromSeconds(1));
        (await pulse.TickAsync(default)).ShouldBeTrue();
        h.Api.ClientReports.Count.ShouldBe(2);
        h.Api.ClientReports[^1].Report.Agents.Single(a => a.Handle == "kilo-dev").Status.ShouldBe("listening");
    }

    [Theory]
    [InlineData("10.0.0+5f3c3cdd565e17f3c32f73e46d121192b0f3d9d7", "10.0.0+5f3c3cd")]
    [InlineData("10.0.0+abc", "10.0.0+abc")]
    [InlineData("10.0.0+", "10.0.0")]
    [InlineData("10.0.0", "10.0.0")]
    public void The_client_version_carries_the_short_commit_so_the_board_can_compare_builds(string informational, string expected) =>
        AgentReportBuilder.ShortVersion(informational).ShouldBe(expected);
}
