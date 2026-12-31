using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1713: the client's console session. It streams normalized ACP updates in numbered batches, opens with its own
/// local MCP token and revokes it on close, queues a prompt during a wake turn, cancels the running turn on Stop, shares
/// its open ACP session with a wake, and closes after 30 minutes with no watcher and no prompt.
/// </summary>
public sealed class ConsoleSessionTests
{
    private const string Handle = "claude-web-1";

    private static (HostHarness H, ConsoleSessionManager Manager, FakeAcp Acp) Make(bool waitForCancel = false, AcpModels? models = null, string? refuseModel = null, ConsoleSessionMemory? memory = null, string? refusePrompt = null, AcpModes? modes = null, string? refuseMode = null, AcpEffort? effort = null, string? refuseEffort = null)
    {
        var dir = Directory.CreateTempSubdirectory("cb1713-");
        var acp = new FakeAcp { WaitForCancel = waitForCancel, Models = models, RefuseModel = refuseModel, RefusePrompt = refusePrompt, Modes = modes, RefuseMode = refuseMode, Effort = effort, RefuseEffort = refuseEffort };
        var h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir.FullName, Acp = "fake-acp" });
        h.AddAgent(Handle);
        var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock, memory);
        h.Host.AttachConsole(manager);
        return (h, manager, acp);
    }

    private sealed class NoBranchProbe : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(true, null, "abc1234");
        public bool HasCommit(string dir, string hash) => false;
        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;
        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;
        public string? Branch(string dir) => null;
    }

    private static List<ConsoleEventUpload> Uploaded(FakeServerApi api)
    {
        return [.. api.ConsoleUploads.SelectMany(u => u.Request.Events).OrderBy(e => e.Sequence)];
    }

    private static string TokenOf(FakeAcp acp) =>
        acp.Opens.Last().Servers.First().Headers["Authorization"].Replace("Bearer ", "", StringComparison.Ordinal);

    [Fact]
    public async Task A_kilo_console_session_writes_auto_approve_before_opening_its_acp_process()
    {
        // CB-2176: a headless Kilo console starts with auto-approve on, so a tool call runs without a permission prompt.
        var dir = Directory.CreateTempSubdirectory("cb2176-console-");
        var acp = new FakeAcp();
        using var h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir.FullName, App = "kilo", Acp = "fake-acp" });
        h.AddAgent(Handle, app: "kilo-code");
        var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock);
        h.Host.AttachConsole(manager);

        var opened = await manager.OpenAsync(Handle, Guid.NewGuid());

        opened.Status.ShouldBe("done", opened.Detail);
        KiloAutoApprove.IsOn(Path.Combine(dir.FullName, "kilo.json")).ShouldBeTrue();
        acp.Opens.ShouldHaveSingleItem();
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData(null, "approve")] // without it Goose runs its tools unasked
    [InlineData("chat", "chat")]
    public async Task CB4193_a_goose_console_opens_without_an_acp_setting_in_the_mode_its_wakes_have(string? own, string mode)
    {
        var dir = Directory.CreateTempSubdirectory("cb4193-");
        var acp = new FakeAcp();
        using var h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir.FullName, AcpMode = own });
        h.AddAgent(Handle, app: "goose");
        var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock);
        h.Host.AttachConsole(manager);

        var opened = await manager.OpenAsync(Handle, Guid.NewGuid());

        opened.Status.ShouldBe("done", opened.Detail);
        acp.Opens.ShouldHaveSingleItem().Command.ToString().ShouldBe("goose acp");
        acp.AskedModes.ShouldBe([mode]);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_kilo_console_session_without_a_work_folder_does_not_write_kilo_json_in_the_temp_folder()
    {
        // CB-2176 review r1: the temp folder is a fallback for the ACP cwd, never a place to write auto-approve:
        // every Kilo run started under %TEMP% would pick it up.
        var acp = new FakeAcp();
        using var h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = "", App = "kilo", Acp = "fake-acp" });
        h.AddAgent(Handle, app: "kilo-code");
        var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock);
        h.Host.AttachConsole(manager);
        var tempKilo = Path.Combine(Path.GetTempPath(), KiloAutoApprove.FileName);
        var before = File.Exists(tempKilo) ? File.ReadAllText(tempKilo) : null;

        var opened = await manager.OpenAsync(Handle, Guid.NewGuid());

        opened.Status.ShouldBe("done", opened.Detail);
        (File.Exists(tempKilo) ? File.ReadAllText(tempKilo) : null).ShouldBe(before);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_console_session_streams_numbered_updates_and_revokes_its_token_on_close()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var sessionId = Guid.NewGuid();

        var opened = await manager.OpenAsync(Handle, sessionId);
        opened.Status.ShouldBe("done", opened.Detail);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.started"));
        var token = TokenOf(acp);
        h.LocalTokens.TryResolve(token, out var binding).ShouldBeTrue();
        binding.Handle.ShouldBe(Handle);
        binding.SessionId.ShouldBe(sessionId);

        acp.Session!.Raise("assistant_message_chunk", new { messageId = "m1", text = "hello" });
        acp.Session.Raise("tool_call", new { toolCallId = "t1", name = "Bash", title = "Run build", status = "completed", content = new[] { new { type = "content", text = "ok" } } });
        acp.Session.Raise("plan", new { entries = new[] { new { content = "step", status = "pending", priority = "medium" } } });

        // session.started, session.models (CB-1717), modes (CB-1937), then the three updates.
        await HostHarness.Eventually(() => Uploaded(h.Api).Count >= 6);
        var events = Uploaded(h.Api);
        events.Select(e => e.Sequence).ShouldBe([1L, 2L, 3L, 4L, 5L, 6L]);
        events.Select(e => e.Kind).ShouldContain("assistant_message_chunk");
        events.Select(e => e.Kind).ShouldContain("tool_call");
        events.Select(e => e.Kind).ShouldContain("plan");
        events.ShouldAllBe(e => e.Kind == "session.closed" || e.Data.ValueKind == JsonValueKind.Object);
        h.Api.ConsoleUploads.ShouldAllBe(u => u.Session == sessionId && u.Handle == Handle);

        var closed = await manager.CloseAsync(Handle, "test close");
        closed.Status.ShouldBe("done");
        Uploaded(h.Api).Select(e => e.Kind).ShouldContain("session.closed");
        acp.Session.Disposed.ShouldBeTrue();
        h.LocalTokens.TryResolve(token, out _).ShouldBeFalse("the console token dies with its session");
    }

    [Fact]
    public async Task A_prompt_during_a_wake_turn_is_queued_and_runs_after_the_wake_ends()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var (wake, process) = await h.StartRunAsync(Handle);
        var queued = await manager.PromptAsync(Handle, null, "queued prompt", "alice");
        queued.Status.ShouldBe("done");
        queued.Detail.ShouldBe("queued");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "prompt.queued"));
        acp.Opens.ShouldBeEmpty("the console waits for the wake turn before opening a second process");

        process.ExitWith(0);
        (await wake.Run!).Result.ShouldBe(RunResults.Ok);
        await HostHarness.Eventually(() => acp.Session is not null && acp.Session.Prompts.Count == 1);
        acp.Session!.Prompts.ShouldHaveSingleItem().ShouldBe(WorkGuidance.Prepend(null, "queued prompt"));
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        var kinds = Uploaded(h.Api).Select(e => e.Kind).ToList();
        kinds.IndexOf("prompt.queued").ShouldBeLessThan(kinds.IndexOf("turn.started"));
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1943_a_prompt_behind_a_hand_attached_run_is_queued_with_the_reason_and_cancel_removes_it()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var attached = await h.Host.AttachAsync(Handle, 4242, via: AttachVia.Mcp, command: "coordboard-client mcp " + Handle);

        var queued = await manager.PromptAsync(Handle, null, "behind the terminal", "alice");
        queued.Status.ShouldBe("done");
        queued.Detail.ShouldBe("queued");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "prompt.queued"));
        var ev = Uploaded(h.Api).Last(e => e.Kind == "prompt.queued");
        ev.Data.GetProperty("reason").GetString().ShouldBe("attached");
        ev.Data.GetProperty("attached").GetProperty("handle").GetString().ShouldBe(Handle);
        ev.Data.GetProperty("attached").GetProperty("pid").GetInt32().ShouldBe(4242);
        ev.Data.GetProperty("attached").GetProperty("kind").GetString().ShouldBe("terminal");
        ev.Data.GetProperty("attached").GetProperty("command").GetString().ShouldBe("coordboard-client mcp " + Handle);
        acp.Opens.ShouldBeEmpty("the console waits for the attached terminal session to end");

        // Cancel on the queued bubble removes it from the queue; no turn is stopped and no prompt runs.
        var cancelled = await manager.DequeueAsync(Handle);
        cancelled.Status.ShouldBe("done");
        cancelled.Detail.ShouldContain("removed");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "prompt.cancelled"));
        Uploaded(h.Api).Last(e => e.Kind == "prompt.cancelled").Data.GetProperty("count").GetInt32().ShouldBe(1);
        acp.Opens.ShouldBeEmpty();

        // The attached session ends after the cancel: nothing left to run.
        (await h.Host.DetachAsync(attached.RunId, 0)).ShouldBeTrue();
        await Task.Delay(150);
        acp.Opens.ShouldBeEmpty();
        acp.Session.ShouldBeNull();
    }

    [Fact]
    public async Task CB2087_a_prompt_for_an_acp_bridge_agent_on_the_clients_http_mcp_starts_at_once()
    {
        // Live FAIL 2026-12-19: the report said client-run (ACP badge, prompt box) but PromptAsync still queued
        // behind the agent's own HTTP MCP session with reason "attached", and a restart re-attached it. That
        // session is the bridge's board-tools channel, not a hand-attached terminal, so it must never hold the queue.
        var (h, manager, acp) = Make();
        using var host = h;
        await h.Host.EnsureMcpSessionAsync(Handle, "mcp-1", isInitialize: true);
        h.Host.AttachedFor(Handle).ShouldNotBeNull("the HTTP MCP session is attached while the prompt is sent");

        var started = await manager.PromptAsync(Handle, null, "ping", "alice");

        started.Status.ShouldBe("done");
        started.Detail.ShouldBe("started", "the ACP bridge's own HTTP MCP session must not queue the prompt as attached");
        await HostHarness.Eventually(() => acp.Session is not null && acp.Session.Prompts.Count == 1);
        acp.Session!.Prompts.ShouldHaveSingleItem().ShouldBe(WorkGuidance.Prepend(null, "ping"));
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "prompt.queued");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1943_a_hand_attached_run_ending_starts_the_queued_prompt_and_reports_the_run_ended()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var attached = await h.Host.AttachAsync(Handle, 4242, via: AttachVia.Mcp, command: "coordboard-client mcp " + Handle);
        (await manager.PromptAsync(Handle, null, "start when the terminal closes", "alice")).Detail.ShouldBe("queued");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "prompt.queued"));

        (await h.Host.DetachAsync(attached.RunId, 0)).ShouldBeTrue();

        await HostHarness.Eventually(() => acp.Session is not null && acp.Session.Prompts.Count == 1);
        acp.Session!.Prompts.ShouldHaveSingleItem().ShouldBe(WorkGuidance.Prepend(null, "start when the terminal closes"));
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        h.Host.AttachedRuns().ShouldBeEmpty("the hand-started run row is gone");
        var run = h.Host.Runs(Handle).Single(r => r.RunId == attached.RunId);
        run.EndedAt.ShouldNotBeNull();
        run.Result.ShouldBe(RunResults.Ok);
        await HostHarness.Eventually(() => h.Api.Runs.Any(r => r.Handle == Handle && r.Report.HandStarted && r.Report.EndedAt > h.Clock.GetUtcNow().AddMinutes(-1)));
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1943_a_queued_prompt_is_reported_lost_with_a_reason_when_the_session_closes()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        await h.Host.AttachAsync(Handle, 4242, via: AttachVia.Mcp, command: "coordboard-client mcp " + Handle);
        (await manager.PromptAsync(Handle, null, "will be dropped", "alice")).Detail.ShouldBe("queued");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "prompt.queued"));

        await manager.CloseAsync(Handle, "client stopped");

        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "prompt.lost"));
        var lost = Uploaded(h.Api).Last(e => e.Kind == "prompt.lost");
        lost.Data.GetProperty("text").GetString().ShouldBe("will be dropped");
        lost.Data.GetProperty("reason").GetString()!.ShouldContain("client stopped");
        var kinds = Uploaded(h.Api).Select(e => e.Kind).ToList();
        kinds.IndexOf("prompt.lost").ShouldBeLessThan(kinds.IndexOf("session.closed"));
        acp.Opens.ShouldBeEmpty();
    }

    private static List<string> KindsOf(FakeServerApi api, Guid session)
    {
        return [.. api.ConsoleUploads.Where(u => u.Session == session).SelectMany(u => u.Request.Events).OrderBy(e => e.Sequence).Select(e => e.Kind)];
    }

    [Fact]
    public async Task CB4048_fifty_restarts_during_a_turn_give_fifty_ends_each_before_its_close()
    {
        var (h, manager, acp) = Make(waitForCancel: true);
        using var host = h;
        for (var i = 1; i <= 50; i++)
        {
            var session = Guid.NewGuid();
            (await manager.OpenAsync(Handle, session)).Status.ShouldBe("done");
            await manager.PromptAsync(Handle, null, "a long one", "alice");
            await acp.Session!.PromptSeen;

            await manager.CloseAsync(Handle, "closed from the board");

            await HostHarness.Eventually(() => KindsOf(h.Api, session).Contains("session.closed"));
            KindsOf(h.Api, session).Where(k => k is "turn.started" or "turn.ended" or "session.closed")
                .ShouldBe(["turn.started", "turn.ended", "session.closed"], $"restart {i}");
        }
    }

    [Fact]
    public async Task CB4048_a_close_writes_the_end_of_a_turn_that_does_not_react_and_the_turn_adds_no_second_one()
    {
        var (h, manager, acp) = Make(waitForCancel: true);
        using var host = h;
        var session = Guid.NewGuid();
        await manager.OpenAsync(Handle, session);
        var agent = acp.Session!;
        agent.IgnoreCancel = true;
        agent.Deaf = true;
        await manager.PromptAsync(Handle, null, "a long one", "alice");
        await agent.PromptSeen;

        await manager.CloseAsync(Handle, "client stopped").WaitAsync(TimeSpan.FromSeconds(20));

        agent.Disposed.ShouldBeTrue();
        agent.DieInTurn("killed"); // only now the turn comes back
        await HostHarness.Eventually(() => KindsOf(h.Api, session).Contains("session.closed"));
        KindsOf(h.Api, session).Where(k => k is "turn.started" or "turn.ended" or "session.closed").ShouldBe(["turn.started", "turn.ended", "session.closed"]);
        var end = Last(h.Api, "turn.ended").Data;
        end.GetProperty("ok").GetBoolean().ShouldBeFalse();
        end.GetProperty("error").GetString().ShouldBe("Cancelled");
    }

    [Fact]
    public async Task CB1943_a_signed_out_agent_app_reports_auth_required_with_the_app()
    {
        var (h, manager, _) = Make(refusePrompt: "Authentication required");
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        (await manager.PromptAsync(Handle, null, "hello", "alice")).Status.ShouldBe("done");

        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "auth.required"));
        var auth = Uploaded(h.Api).Last(e => e.Kind == "auth.required");
        auth.Data.GetProperty("app").GetString().ShouldBe("fake");
        auth.Data.GetProperty("detail").GetString().ShouldBe("Authentication required");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1943_an_attached_terminal_next_to_an_open_console_keeps_the_agent_client_run()
    {
        var (h, manager, _) = Make();
        using var host = h;
        var builder = new AgentReportBuilder(h.Host, h.Config, new PlainProbe(), h.Clock);
        await h.Host.AttachAsync(Handle, 4242, via: AttachVia.Mcp, command: "coordboard-client mcp " + Handle);
        builder.Build(h.Host.Find(Handle)!).Mode.ShouldBe(AgentModes.McpAttached, "an attached-only session is what the board sees");

        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        builder.Build(h.Host.Find(Handle)!).Mode.ShouldBe(AgentModes.ClientRun, "the open console keeps the agent live instead of read-only hand-attached");

        await manager.CloseAsync(Handle, "test");
        h.Host.AttachedRuns().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CB2783_the_report_names_the_hand_started_session_beside_an_open_console_until_it_ends()
    {
        var (h, manager, _) = Make();
        using var host = h;
        var builder = new AgentReportBuilder(h.Host, h.Config, new PlainProbe(), h.Clock);
        AgentReport Report() => builder.Build(h.Host.Find(Handle)!);
        await h.Host.AttachAsync(Handle, 4242, via: AttachVia.Mcp, command: "coordboard-client mcp " + Handle);
        var since = Report().AttachedAt.ShouldNotBeNull();

        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        Report().Mode.ShouldBe(AgentModes.ClientRun);
        Report().AttachedAt.ShouldBe(since, "the terminal session goes on beside the console");

        await h.Host.DetachAsync(h.Host.AttachedFor(Handle)!.RunId, 0);
        Report().Mode.ShouldBe(AgentModes.ClientRun);
        Report().AttachedAt.ShouldBeNull("the terminal session has ended; only the console is left");
        await manager.CloseAsync(Handle, "test");
    }

    private sealed class PlainProbe : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(true, null, null);
        public bool HasCommit(string dir, string hash) => false;
        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;
        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;
        public string? Branch(string dir) => null;
    }

    [Fact]
    public async Task Stop_cancels_the_running_turn_without_closing_the_session()
    {
        var (h, manager, acp) = Make(waitForCancel: true);
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        var started = await manager.PromptAsync(Handle, null, "long work", "alice");
        started.Status.ShouldBe("done");
        await acp.Session!.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));

        var stopped = await manager.CancelAsync(Handle);
        stopped.Status.ShouldBe("done");
        acp.Session.Cancelled.ShouldBeTrue();
        acp.Session.Disposed.ShouldBeFalse("Stop ends the turn, not the session");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task Stop_ends_a_run_that_started_before_the_console_was_opened_and_drops_the_queued_prompt()
    {
        // CB-2672: a wake run that started before the console was opened has no console turn; Stop ends it anyway.
        var (h, manager, _) = Make();
        using var host = h;
        var (wake, process) = await h.StartRunAsync(Handle);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await manager.PromptAsync(Handle, null, "after the run", "alice");

        var stopped = await manager.CancelAsync(Handle);
        stopped.Status.ShouldBe("done");
        await HostHarness.Eventually(() => process.Killed);
        (await wake.Run!).Result.ShouldBe(RunResults.TakenOver);
        // CB-2672 (review): the dropped prompt is lost, with its text, who sent it and why, so the page can keep it.
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "prompt.lost"));
        var lost = Uploaded(h.Api).Last(e => e.Kind == "prompt.lost");
        lost.Data.GetProperty("text").GetString().ShouldBe("after the run");
        lost.Data.GetProperty("by").GetString().ShouldBe("alice");
        lost.Data.GetProperty("reason").GetString().ShouldBe("Stop was pressed before it ran");
        Uploaded(h.Api).Any(e => e.Kind == "prompt.cancelled").ShouldBeFalse("Stop loses the prompt; Cancel on the bubble is the one that cancels it");
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // an earlier conversation of the console was closed
    public async Task Stop_ends_a_run_of_the_board_while_the_console_has_no_session(bool closedBefore)
    {
        // CB-2782: the person only opened the console page and typed nothing, so this computer has no console session.
        var (h, manager, _) = Make();
        using var host = h;
        if (closedBefore)
        {
            (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
            await manager.CloseAsync(Handle, "test");
        }

        var (wake, process) = await h.StartRunAsync(Handle);

        (await manager.CancelAsync(Handle)).Status.ShouldBe("done");

        process.Killed.ShouldBeTrue();
        (await wake.Run!).Result.ShouldBe(RunResults.TakenOver);
        var again = await manager.CancelAsync(Handle);
        (again.Status, again.Detail).ShouldBe(("refused", "there is no open console session"));
    }

    [Fact]
    public async Task Stop_without_a_console_session_never_ends_a_session_started_by_hand()
    {
        // CB-2782
        var (h, manager, _) = Make();
        using var host = h;
        await h.Host.AttachAsync(Handle, 200);

        var stopped = await manager.CancelAsync(Handle);

        stopped.Status.ShouldBe("refused");
        stopped.Detail.ShouldContain("started by hand");
        h.Host.AttachedFor(Handle).ShouldNotBeNull();
    }

    [Fact]
    public async Task Stop_never_ends_a_session_started_by_hand_in_a_terminal()
    {
        // CB-2672: Stop from the console is refused for a session a person started by hand; the run goes on.
        var (h, manager, _) = Make();
        using var host = h;
        await h.Host.AttachAsync(Handle, 200);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        h.Host.AttachedFor(Handle).ShouldNotBeNull();

        var stopped = await manager.CancelAsync(Handle);
        stopped.Status.ShouldBe("refused");
        stopped.Detail.ShouldContain("started by hand");
        // CB-2672 (review): the hand-started session is still attached after Stop: it was refused, not ended.
        h.Host.AttachedFor(Handle).ShouldNotBeNull("Stop from the console never ends a session started by hand");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task Takeover_cancels_the_wake_turn_with_the_reason_and_runs_the_queued_prompt()
    {
        var (h, manager, acp) = Make(waitForCancel: true);
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session is not null);

        var wake = await h.Host.WakeAsync(Handle, "test");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        var run = wake.Run!;
        await acp.Session!.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));

        var queued = await manager.PromptAsync(Handle, null, "queued after takeover", "alice");
        queued.Status.ShouldBe("done");
        queued.Detail.ShouldBe("queued");

        var takeover = await manager.TakeoverAsync(Handle, "took interactive control from the console");
        takeover.Status.ShouldBe("done");
        acp.Session.Cancelled.ShouldBeTrue();

        var finished = await run;
        finished.Result.ShouldBe(RunResults.Cancelled);
        finished.Error.ShouldBe("took interactive control from the console");
        await HostHarness.Eventually(() => acp.Session.Prompts.Contains("queued after takeover"));
        acp.Session.Disposed.ShouldBeFalse("the console session survives take-over");

        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB2309_takeover_stops_a_run_that_started_before_the_console_and_runs_the_queued_prompt()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-1", "BIM-1", 7));
        var (wake, process) = await h.StartRunAsync(Handle);
        (await manager.PromptAsync(Handle, null, "queued behind the run", "alice")).Detail.ShouldBe("queued");
        // A message of the board during the run must not start the next run before the person's prompt.
        (await h.Host.WakeAsync(Handle, "push")).Outcome.ShouldBe(WakeOutcome.Queued);

        var takeover = await manager.TakeoverAsync(Handle, "alice took over");

        takeover.Status.ShouldBe("done", takeover.Detail);
        takeover.Detail.ShouldContain("stopped");
        process.GracefulStops.ShouldBe(1);
        var run = await wake.Run!;
        run.Result.ShouldBe(RunResults.TakenOver);
        run.Error.ShouldBe("alice took over");
        await HostHarness.Eventually(() => acp.Session is not null && acp.Session.Prompts.Count >= 1);
        acp.Session!.Prompts[0].ShouldBe(WorkGuidance.Prepend(null, "queued behind the run"));
        h.Runner.Started.Count.ShouldBe(1, "no other run started in between");

        // The board hears a take over, not a failure; the card and the message stay with the agent.
        await HostHarness.Eventually(() => h.Api.Runs.Any(r => r.Report.Result == RunResults.TakenOver));
        run.Card.ShouldBe("BIM-1");
        run.MessageNumbers.ShouldBe([7L]);
        h.Host.Find(Handle)!.Card!.Key.ShouldBe("BIM-1");
        h.Host.Find(Handle)!.BackoffUntil.ShouldBeNull("a take over is no failure, so nothing waits");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB2309_what_the_stopped_run_had_open_is_picked_up_by_the_next_wake()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1", 7);
        var (wake, _) = await h.StartRunAsync(Handle);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        (await manager.TakeoverAsync(Handle)).Status.ShouldBe("done");
        (await wake.Run!).Result.ShouldBe(RunResults.TakenOver);
        await manager.CloseAsync(Handle, "test");

        // The same unread message again: a run that ended well would not start for it, this one does.
        var next = await h.Host.WakeAsync(Handle, "push");

        next.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
        h.Runner.Last.ExitWith(0);
        (await next.Run!).MessageNumbers.ShouldBe([7L]);
    }

    [Fact]
    public async Task CB2309_takeover_during_a_wake_that_is_still_starting_stops_its_run()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var claim = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = _ => claim.Task;
        var waking = h.Host.WakeAsync(Handle, "test");
        await HostHarness.Eventually(() => h.Host.IsWakeRunning(Handle));
        (await manager.PromptAsync(Handle, null, "queued", "alice")).Detail.ShouldBe("queued");

        var takeover = manager.TakeoverAsync(Handle);
        claim.SetResult(FakeServerApi.Batch("fp-1", "BIM-1", 7));

        (await takeover).Status.ShouldBe("done");
        (await (await waking).Run!).Result.ShouldBe(RunResults.TakenOver);
        await HostHarness.Eventually(() => acp.Session is not null && acp.Session.Prompts.Count >= 1);
        acp.Session!.Prompts[0].ShouldBe(WorkGuidance.Prepend(null, "queued"));
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB2309_takeover_without_any_run_says_that_no_run_is_going()
    {
        var (h, manager, acp) = Make(waitForCancel: true);
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");

        var none = await manager.TakeoverAsync(Handle);
        none.Status.ShouldBe("refused");
        none.Detail.ShouldBe("no run is going");

        // The person's own prompt is not a run of the board: Stop ends it, take over leaves it alone.
        (await manager.PromptAsync(Handle, null, "long work", "alice")).Detail.ShouldBe("started");
        await acp.Session!.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));
        var own = await manager.TakeoverAsync(Handle);
        own.Status.ShouldBe("refused");
        own.Detail.ShouldContain("Stop");
        acp.Session.Cancelled.ShouldBeFalse();
        await manager.CancelAsync(Handle);
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData(AttachVia.Run)]
    [InlineData(AttachVia.Mcp)]
    public async Task CB2309_takeover_never_ends_a_session_attached_by_hand(string via)
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var attached = await h.Host.AttachAsync(Handle, 4242, via: via, command: "coordboard-client mcp " + Handle);
        (await manager.PromptAsync(Handle, null, "behind the terminal", "alice")).Detail.ShouldBe("queued");

        var refused = await manager.TakeoverAsync(Handle);

        refused.Status.ShouldBe("refused");
        refused.Detail.ShouldContain("by hand");
        h.Host.AttachedRuns().ShouldHaveSingleItem().RunId.ShouldBe(attached.RunId);
        acp.Opens.ShouldBeEmpty("the prompt still waits for the terminal");

        // The refusal left no trace: the session ends as its own end says.
        (await h.Host.DetachAsync(attached.RunId, 0)).ShouldBeTrue();
        h.Host.Runs(Handle).Single(r => r.RunId == attached.RunId).Result.ShouldBe(RunResults.Ok);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1974_an_idle_session_closes_after_10_minutes_and_one_that_somebody_watches_after_30()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.started"));

        h.Clock.Advance(TimeSpan.FromMinutes(9));
        (await manager.SweepIdleAsync()).ShouldBe(0, "not idle for long enough");

        h.Api.ConsoleWatchers = 1;
        h.Clock.Advance(TimeSpan.FromMinutes(20));
        (await manager.SweepIdleAsync()).ShouldBe(0, "somebody watches");
        acp.Session!.Disposed.ShouldBeFalse();

        h.Api.ConsoleWatchers = 0;
        (await manager.SweepIdleAsync()).ShouldBe(1);
        acp.Session.Disposed.ShouldBeTrue();
        Uploaded(h.Api).Single(e => e.Kind == "session.closed").Data.GetProperty("reason").GetString().ShouldBe("idle for 10 minutes with nobody watching");

        h.Api.ConsoleWatchers = 1;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        h.Clock.Advance(TimeSpan.FromMinutes(30));
        (await manager.SweepIdleAsync()).ShouldBe(1);
        Uploaded(h.Api).Last(e => e.Kind == "session.closed").Data.GetProperty("reason").GetString().ShouldBe("idle for 30 minutes");
    }

    [Fact]
    public async Task CB3069_the_sweep_goes_on_after_a_question_without_an_answer_and_after_a_session_that_fails_to_close()
    {
        const string other = "claude-web-9";
        var (h, manager, acp) = Make();
        using var host = h;
        h.Config.Current.Agents[other] = new AgentLocalConfig { WorkDir = Directory.CreateTempSubdirectory("cb3069-").FullName, Acp = "fake-acp" };
        h.AddAgent(other);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session is not null);
        var first = acp.Session!;
        first.DisposeFailure = new TaskCanceledException("the app did not answer");
        (await manager.OpenAsync(other, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session != first);
        var second = acp.Session!;
        h.Api.ConsoleWatchersFailure = n => n <= 2 ? new TaskCanceledException("no answer") : null; // the first sweep, both sessions

        await manager.StartAsync(CancellationToken.None);
        h.Clock.Advance(TimeSpan.FromMinutes(31));
        for (var i = 0; i < 200 && !(first.Disposed && second.Disposed); i++)
        {
            await Task.Delay(20);
            h.Clock.Advance(TimeSpan.FromSeconds(30));
        }

        first.Disposed.ShouldBeTrue();
        second.Disposed.ShouldBeTrue("the sweep goes on with the others");
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_wake_shares_the_open_console_session_instead_of_starting_another_process()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session is not null);

        var wake = await h.Host.WakeAsync(Handle, "test");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        var run = await wake.Run!;
        run.Result.ShouldBe(RunResults.Ok);
        acp.Opens.Count.ShouldBe(1, "the wake used the open console session, not a second ACP session");
        h.Runner.Started.ShouldBeEmpty("no headless CLI fallback");
        acp.Session!.PromptSeen.IsCompleted.ShouldBeTrue();
        acp.Session.Prompts.ShouldNotBeEmpty();
        acp.Session.Disposed.ShouldBeFalse("the console session survives the wake turn");

        (await manager.PromptAsync(Handle, null, "from the page", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Session.Prompts.Count >= 2);
        acp.Opens.Count.ShouldBe(1);
        await manager.CloseAsync(Handle, "test");
    }

    /// <summary>CB-3489: a console with the real token store and proxy; the fake board ends or refuses sessions as asked.</summary>
    private sealed class BoardRig : IDisposable
    {
        private sealed class Upstream : HttpMessageHandler
        {
            public List<string?> Bearers { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                lock (Bearers) Bearers.Add(request.Headers.Authorization?.Parameter);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{}}""") });
            }
        }

        private readonly Upstream _board = new();
        private readonly Guid _participant;
        private readonly Coordboard.Client.Connection.TokenProvider _tokens;
        private readonly HttpClient _http;

        public BoardRig()
        {
            H = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = Directory.CreateTempSubdirectory("cb3489-").FullName, Acp = "fake-acp" });
            _participant = H.AddAgent(Handle);
            _tokens = new Coordboard.Client.Connection.TokenProvider(H.Clock);
            Source = new Coordboard.Client.Auth.AgentTokenSource(H.Api, H.Config, H.Clock, _tokens);
            Manager = new ConsoleSessionManager(Acp, H.Host, H.Config, H.LocalTokens, Source, H.Api, H.DeviceTokens, H.Log, H.Clock);
            H.Host.AttachConsole(Manager);
            _http = new HttpClient(_board) { Timeout = Timeout.InfiniteTimeSpan };
            Proxy = new McpProxy(_http, H.Config, H.LocalTokens, _tokens, H.Loops, H.Log, host: H.Host);
            H.Api.AgentTokenSessionFailure = s => Refusal?.Invoke(s) ?? (Ended.Contains(s) ? SessionEnded : null);
        }

        public static ServerApiException SessionEnded => Refused("this session of claude-web-1 has ended, a newer session took its place", "session_ended");

        /// <summary>A refusal with the text HttpServerApi.FailAsync makes of the board's answer (ConnectionTests checks that one).</summary>
        public static ServerApiException Refused(string words, string? code = null) =>
            new(400, $"POST /api/v1/coord/projects/BIM/agents/claude-web-1/token → 400: {words}", code);

        public HostHarness H { get; }
        public FakeAcp Acp { get; } = new();
        public Coordboard.Client.Auth.AgentTokenSource Source { get; }
        public ConsoleSessionManager Manager { get; }
        public McpProxy Proxy { get; }
        public HashSet<Guid> Ended { get; } = [];
        public Func<Guid, ServerApiException?>? Refusal { get; set; }
        public int Sent { get { lock (_board.Bearers) return _board.Bearers.Count; } }

        public async Task<string> OpenAsync(Guid session)
        {
            (await Manager.OpenAsync(Handle, session)).Status.ShouldBe("done");
            return TokenOf(Acp);
        }

        public Guid SessionOf(string token)
        {
            H.LocalTokens.TryResolve(token, out var binding).ShouldBeTrue();
            return binding.SessionId;
        }

        public void Revoke(bool fromTheBoard)
        {
            if (fromTheBoard) H.Host.HandleControl(new PushEvent("control", Json.Parse($$"""{"kind":"revoke-agent","participantId":"{{_participant}}"}""")));
            else H.Host.RevokeToken(Handle).ShouldBeTrue();
        }

        public void ExpireBoardToken() => H.Clock.Advance(TimeSpan.FromMinutes(11));

        public async Task<(int Status, string Text)> CallAsync(string token)
        {
            var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/mcp";
            ctx.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?project=BIM");
            ctx.Request.ContentType = "application/json";
            ctx.Request.Headers.Authorization = $"Bearer {token}";
            ctx.Request.Body = new MemoryStream("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""u8.ToArray());
            var answer = new MemoryStream();
            ctx.Response.Body = answer;
            await Proxy.HandleAsync(ctx);
            return (ctx.Response.StatusCode, System.Text.Encoding.UTF8.GetString(answer.ToArray()));
        }

        public List<ConsoleEventUpload> Lost => [.. Uploaded(H.Api).Where(e => e.Kind == "error" && e.Data.GetProperty("message").GetString()!.Contains("lost the board", StringComparison.Ordinal))];

        public void Dispose()
        {
            _http.Dispose();
            H.Dispose();
        }
    }

    [Fact]
    public async Task CB3489_the_consoles_board_tools_work_on_after_a_fresh_wake_ended_its_board_session()
    {
        using var rig = new BoardRig();
        var opened = Guid.NewGuid();
        var token = await rig.OpenAsync(opened);
        (await rig.CallAsync(token)).Status.ShouldBe(200);

        // "Fresh session", then a wake: the board starts a new session for it and ends the console's.
        rig.H.Host.RequestFreshSession(Handle).ShouldBeTrue();
        var wake = await rig.H.Host.WakeAsync(Handle, "test");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        (await wake.Run!).FreshSession.ShouldBeTrue();
        rig.Acp.Opens.Count.ShouldBe(1, "the wake used the open console");
        rig.Ended.Add(opened);
        rig.ExpireBoardToken();

        (await rig.CallAsync(token)).Status.ShouldBe(200);
        var renewed = rig.SessionOf(token);
        renewed.ShouldNotBe(opened);
        (await rig.CallAsync(token)).Status.ShouldBe(200);
        rig.SessionOf(token).ShouldBe(renewed, "one renewal, not one per call");
        rig.Lost.ShouldBeEmpty();
        await rig.Manager.CloseAsync(Handle, "test");
        (await rig.CallAsync(token)).Status.ShouldBe(401);
    }

    [Fact]
    public async Task CB3489_a_console_reopened_with_an_ended_board_session_connects()
    {
        using var rig = new BoardRig();
        var ended = Guid.NewGuid();
        rig.Ended.Add(ended);

        (await rig.CallAsync(await rig.OpenAsync(ended))).Status.ShouldBe(200);

        await rig.Manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData("session_revoked", "the board access of this session of claude-web-1 was revoked")]
    [InlineData(null, "claude-web-1 is paused: resume it to wake it")]
    [InlineData(null, "claude-web-1 is retired: restore it before it can act again")]
    [InlineData(null, "this session was ended or revoked: start a fresh session")] // a board from before the codes: it may be a revoke
    public async Task CB3489_a_console_the_board_cut_off_stays_out_and_its_page_says_so_once(string? code, string refusal)
    {
        using var rig = new BoardRig();
        var session = Guid.NewGuid();
        var token = await rig.OpenAsync(session);
        rig.Refusal = _ => BoardRig.Refused(refusal, code);

        (await rig.CallAsync(token)).Status.ShouldBe(502);
        (await rig.CallAsync(token)).Status.ShouldBe(502);

        rig.SessionOf(token).ShouldBe(session);
        rig.Sent.ShouldBe(0);
        await HostHarness.Eventually(() => rig.Lost.Count > 0);
        await rig.Manager.CloseAsync(Handle, "test");
        rig.Lost.ShouldHaveSingleItem().Data.GetProperty("message").GetString()!.ShouldStartWith($"the agent has lost the board: {refusal}.");
    }

    [Theory]
    [InlineData(true)] // the board's push: a revoke, a retirement or a move to another computer
    [InlineData(false)] // Revoke token on the client's local page
    public async Task CB3489_a_revoke_is_shown_at_once_and_a_call_afterwards_names_it(bool fromTheBoard)
    {
        using var rig = new BoardRig();
        var token = await rig.OpenAsync(Guid.NewGuid());
        (await rig.CallAsync(token)).Status.ShouldBe(200);
        var sent = rig.Sent;

        rig.Revoke(fromTheBoard);

        // Without any call of the agent.
        await HostHarness.Eventually(() => rig.Lost.Count > 0);
        var why = fromTheBoard ? "the board ended its access (revoked, retired or moved to another computer)" : "its token was revoked on this computer";
        rig.Lost.Single().Data.GetProperty("message").GetString()!.ShouldStartWith($"the agent has lost the board: {why}.");

        // The client doesn't let it back in, and the refusal says why.
        for (var n = 0; n < 2; n++)
        {
            var (status, text) = await rig.CallAsync(token);
            status.ShouldBe(401);
            text.ShouldContain("This agent has lost the board");
        }

        rig.Revoke(fromTheBoard); // a second push says nothing new
        rig.Sent.ShouldBe(sent);
        await rig.Manager.CloseAsync(Handle, "test");
        rig.Lost.Count.ShouldBe(1);
        (await rig.CallAsync(token)).Text.ShouldContain("Unknown or missing agent token");
    }

    [Fact]
    public async Task CB3489_a_new_console_session_after_a_revoke_has_the_board_and_its_own_next_loss_is_shown()
    {
        using var rig = new BoardRig();
        await rig.OpenAsync(Guid.NewGuid());
        rig.Revoke(fromTheBoard: true);
        await rig.Manager.CloseAsync(Handle, "test");

        var token = await rig.OpenAsync(Guid.NewGuid());
        (await rig.CallAsync(token)).Status.ShouldBe(200);
        rig.Revoke(fromTheBoard: true);

        await rig.Manager.CloseAsync(Handle, "test");
        rig.Lost.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CB3489_a_revoke_of_another_agent_says_nothing_on_this_console()
    {
        using var rig = new BoardRig();
        var token = await rig.OpenAsync(Guid.NewGuid());
        rig.H.AddAgent("claude-web-2");

        rig.H.Host.RevokeToken("claude-web-2").ShouldBeTrue();

        (await rig.CallAsync(token)).Status.ShouldBe(200);
        await rig.Manager.CloseAsync(Handle, "test");
        rig.Lost.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3489_a_second_pause_after_a_resume_is_shown_again()
    {
        using var rig = new BoardRig();
        var token = await rig.OpenAsync(Guid.NewGuid());
        for (var n = 0; n < 2; n++)
        {
            rig.Refusal = _ => BoardRig.Refused("claude-web-1 is paused: resume it to wake it");
            rig.ExpireBoardToken();
            (await rig.CallAsync(token)).Status.ShouldBe(502);
            (await rig.CallAsync(token)).Status.ShouldBe(502);
            rig.Refusal = null;
            (await rig.CallAsync(token)).Status.ShouldBe(200);
        }

        await rig.Manager.CloseAsync(Handle, "test");
        await HostHarness.Eventually(() => rig.Lost.Count >= 2);
        rig.Lost.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CB3489_a_pause_right_after_a_renewal_is_shown_again()
    {
        using var rig = new BoardRig();
        var opened = Guid.NewGuid();
        var token = await rig.OpenAsync(opened);
        var paused = BoardRig.Refused("claude-web-1 is paused: resume it to wake it");
        rig.Refusal = _ => paused;
        (await rig.CallAsync(token)).Status.ShouldBe(502);

        // Resumed, but a newer session took the console's place; paused again before the renewed one got a token.
        rig.Refusal = s => s == opened ? BoardRig.SessionEnded : paused;
        (await rig.CallAsync(token)).Status.ShouldBe(502);
        rig.SessionOf(token).ShouldNotBe(opened);
        (await rig.CallAsync(token)).Status.ShouldBe(502);

        await rig.Manager.CloseAsync(Handle, "test");
        await HostHarness.Eventually(() => rig.Lost.Count >= 2);
        rig.Lost.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CB3489_calls_at_the_same_time_renew_once()
    {
        using var rig = new BoardRig();
        var opened = Guid.NewGuid();
        var token = await rig.OpenAsync(opened);
        var asked = new System.Collections.Concurrent.ConcurrentDictionary<Guid, bool>();
        rig.Refusal = s =>
        {
            asked[s] = true;
            return s == opened ? BoardRig.SessionEnded : null;
        };

        var all = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => rig.CallAsync(token))));

        all.ShouldAllBe(r => r.Status == 200);
        asked.Keys.Where(s => s != opened).ShouldHaveSingleItem().ShouldBe(rig.SessionOf(token));
        await rig.Manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB3489_a_renewed_session_that_is_revoked_stays_out()
    {
        using var rig = new BoardRig();
        var opened = Guid.NewGuid();
        var token = await rig.OpenAsync(opened);
        rig.Ended.Add(opened);
        (await rig.CallAsync(token)).Status.ShouldBe(200);
        var renewed = rig.SessionOf(token);
        var sent = rig.Sent;

        rig.Refusal = _ => BoardRig.Refused("the board access of this session of claude-web-1 was revoked", "session_revoked");
        rig.ExpireBoardToken();

        (await rig.CallAsync(token)).Status.ShouldBe(502);
        rig.SessionOf(token).ShouldBe(renewed);
        rig.Sent.ShouldBe(sent);
        await rig.Manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB3489_a_run_whose_session_was_replaced_is_not_renewed()
    {
        using var rig = new BoardRig();
        var session = Guid.NewGuid();
        var token = rig.H.LocalTokens.Issue(new AgentBinding("BIM", Handle, session, Guid.NewGuid()));
        rig.Ended.Add(session);

        (await rig.CallAsync(token)).Status.ShouldBe(502);

        rig.SessionOf(token).ShouldBe(session);
        rig.Sent.ShouldBe(0);
    }

    [Fact]
    public async Task CB3489_fresh_session_says_that_an_open_console_keeps_its_conversation()
    {
        using var rig = new BoardRig();
        rig.H.Host.FreshSessionResult(Handle).ShouldBe("fresh session on the next wake");
        await rig.OpenAsync(Guid.NewGuid());
        rig.H.Host.FreshSessionResult(Handle).ShouldContain("keeps its conversation");
        await rig.Manager.CloseAsync(Handle, "test");
    }

    private static readonly AcpModels TwoModels = new("sonnet", [new AcpModelChoice("sonnet", "Sonnet"), new AcpModelChoice("opus", "Opus")], "set_model");

    private static ConsoleEventUpload Last(FakeServerApi api, string kind) => Uploaded(api).Last(e => e.Kind == kind);

    [Fact]
    public async Task CB1717_the_session_reports_the_agents_models_and_a_switch_is_a_separator_with_the_reported_model()
    {
        var (h, manager, acp) = Make(models: TwoModels);
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.models"));
        var offered = Last(h.Api, "session.models").Data;
        offered.GetProperty("via").GetString().ShouldBe("set_model");
        offered.GetProperty("current").GetString().ShouldBe("sonnet");
        offered.GetProperty("available").EnumerateArray().Select(m => m.GetProperty("id").GetString()).ShouldBe(["sonnet", "opus"]);

        var switched = await manager.SetModelAsync(Handle, sessionId, "opus", "alice");

        switched.Status.ShouldBe("done", switched.Detail);
        acp.Session!.ModelAsks.ShouldBe(["opus"]);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "model.changed"));
        var changed = Last(h.Api, "model.changed").Data;
        changed.GetProperty("model").GetString().ShouldBe("opus");
        changed.GetProperty("previous").GetString().ShouldBe("sonnet");
        changed.GetProperty("by").GetString().ShouldBe("alice");
        await HostHarness.Eventually(() => Last(h.Api, "session.models").Data.GetProperty("current").GetString() == "opus");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1717_a_refused_switch_reports_the_agents_reason_and_no_separator()
    {
        var (h, manager, _) = Make(models: TwoModels, refuseModel: "opus is not available on your plan");
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");

        var switched = await manager.SetModelAsync(Handle, sessionId, "opus", "alice");

        switched.Status.ShouldBe("refused");
        switched.Detail.ShouldContain("opus is not available on your plan");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "model.refused"));
        var refused = Last(h.Api, "model.refused").Data;
        refused.GetProperty("model").GetString().ShouldBe("opus");
        refused.GetProperty("reason").GetString()!.ShouldContain("not available on your plan");
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "model.changed");
        Last(h.Api, "session.models").Data.GetProperty("current").GetString().ShouldBe("sonnet");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1717_an_agent_without_an_ACP_model_choice_reports_none_and_a_switch_is_refused()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.models"));
        Last(h.Api, "session.models").Data.GetProperty("via").ValueKind.ShouldBe(JsonValueKind.Null);

        var switched = await manager.SetModelAsync(Handle, sessionId, "opus", "alice");

        switched.Status.ShouldBe("refused");
        switched.Detail.ShouldContain("run setting");
        acp.Session!.ModelAsks.ShouldBeEmpty();
        // Review round 2: the page waiting on "Switching to opus" learns the refusal from the console itself.
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "model.refused"));
        var refused = Last(h.Api, "model.refused").Data;
        refused.GetProperty("model").GetString().ShouldBe("opus");
        refused.GetProperty("reason").GetString()!.ShouldContain("run setting");
        refused.GetProperty("by").GetString().ShouldBe("alice");
        Uploaded(h.Api).Any(e => e.Kind == "model.changed").ShouldBeFalse();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1717_a_switch_while_a_turn_runs_or_for_another_session_is_refused()
    {
        var (h, manager, acp) = Make(waitForCancel: true, models: TwoModels);
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");

        (await manager.SetModelAsync(Handle, Guid.NewGuid(), "opus", "alice")).Detail.ShouldContain("session has changed");
        // Review round 2: an early refusal is a model.refused event with the reason, and the page gets the current models.
        await HostHarness.Eventually(() => Uploaded(h.Api).Count(e => e.Kind == "model.refused") == 1);
        Last(h.Api, "model.refused").Data.GetProperty("reason").GetString()!.ShouldContain("session has changed");
        Last(h.Api, "session.models").Data.GetProperty("current").GetString().ShouldBe("sonnet");
        await manager.PromptAsync(Handle, null, "long work", "alice");
        await acp.Session!.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));

        var switched = await manager.SetModelAsync(Handle, sessionId, "opus", "alice");

        switched.Status.ShouldBe("refused");
        switched.Detail.ShouldContain("turn is running");
        acp.Session.ModelAsks.ShouldBeEmpty();
        await HostHarness.Eventually(() => Uploaded(h.Api).Count(e => e.Kind == "model.refused") == 2);
        Last(h.Api, "model.refused").Data.GetProperty("reason").GetString()!.ShouldContain("turn is running");
        Uploaded(h.Api).Any(e => e.Kind == "model.changed").ShouldBeFalse();
        await manager.CancelAsync(Handle);
        await manager.CloseAsync(Handle, "test");
    }

    private static readonly AcpModes ThreeModes = new("default",
    [
        new AcpModeChoice("default", "Default", "Ask before acting"),
        new AcpModeChoice("plan", "Plan", "Plan before editing"),
        new AcpModeChoice("acceptEdits", "Accept edits", "Edit files without asking"),
    ]);

    [Fact]
    public async Task CB1937_the_session_reports_the_agents_modes_and_a_switch_calls_set_mode_with_the_requester()
    {
        var (h, manager, acp) = Make(modes: ThreeModes);
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "modes"));
        var offered = Last(h.Api, "modes").Data;
        offered.GetProperty("current").GetString().ShouldBe("default");
        var available = offered.GetProperty("available").EnumerateArray().ToList();
        available.Select(m => m.GetProperty("id").GetString()).ShouldBe(["default", "plan", "acceptEdits"]);
        available[1].GetProperty("name").GetString().ShouldBe("Plan");
        available[1].GetProperty("description").GetString().ShouldBe("Plan before editing");

        var switched = await manager.SetModeAsync(Handle, sessionId, "plan", "alice");

        switched.Status.ShouldBe("done", switched.Detail);
        acp.Session!.ModeAsks.ShouldBe(["plan"]);
        await HostHarness.Eventually(() => Last(h.Api, "modes").Data.GetProperty("current").GetString() == "plan");
        Last(h.Api, "modes").Data.GetProperty("by").GetString().ShouldBe("alice");
        await manager.CloseAsync(Handle, "test");
    }

    private static readonly AcpEffort ThreeEfforts = new("thought", "medium",
    [
        new AcpModelChoice("low", "Low"),
        new AcpModelChoice("medium", "Medium"),
        new AcpModelChoice("high", "High"),
    ]);

    [Fact]
    public async Task CB1941_a_switch_the_agent_accepts_reports_the_effort_with_the_requester_and_the_new_effort()
    {
        var (h, manager, acp) = Make(effort: ThreeEfforts);
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.models"));
        Last(h.Api, "session.models").Data.GetProperty("effort").GetProperty("current").GetString().ShouldBe("medium");

        var switched = await manager.SetEffortAsync(Handle, sessionId, "high", "alice");

        switched.Status.ShouldBe("done", switched.Detail);
        acp.Session!.EffortAsks.ShouldBe(["high"]);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "effort.changed"));
        var changed = Last(h.Api, "effort.changed").Data;
        changed.GetProperty("effort").GetString().ShouldBe("high");
        changed.GetProperty("previous").GetString().ShouldBe("medium");
        changed.GetProperty("by").GetString().ShouldBe("alice");
        await HostHarness.Eventually(() => Last(h.Api, "session.models").Data.GetProperty("effort").GetProperty("current").GetString() == "high");
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "effort.refused");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1941_the_agent_refusing_set_config_option_reports_its_reason_and_the_effort_stays()
    {
        var (h, manager, acp) = Make(effort: ThreeEfforts, refuseEffort: "high needs a paid plan");
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");

        var switched = await manager.SetEffortAsync(Handle, sessionId, "high", "alice");

        switched.Status.ShouldBe("refused");
        switched.Detail.ShouldContain("high needs a paid plan");
        acp.Session!.EffortAsks.ShouldBe(["high"]);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "effort.refused"));
        var refused = Last(h.Api, "effort.refused").Data;
        refused.GetProperty("effort").GetString().ShouldBe("high");
        refused.GetProperty("reason").GetString()!.ShouldContain("paid plan");
        refused.GetProperty("by").GetString().ShouldBe("alice");
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "effort.changed");
        Last(h.Api, "session.models").Data.GetProperty("effort").GetProperty("current").GetString().ShouldBe("medium");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1941_an_effort_switch_while_a_turn_runs_or_for_another_session_is_refused_before_the_agent_is_asked()
    {
        var (h, manager, acp) = Make(waitForCancel: true, effort: ThreeEfforts);
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");

        (await manager.SetEffortAsync(Handle, Guid.NewGuid(), "high", "alice")).Detail.ShouldContain("session has changed");
        await HostHarness.Eventually(() => Uploaded(h.Api).Count(e => e.Kind == "effort.refused") == 1);
        Last(h.Api, "effort.refused").Data.GetProperty("reason").GetString()!.ShouldContain("session has changed");

        await manager.PromptAsync(Handle, null, "long work", "alice");
        await acp.Session!.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));
        var switched = await manager.SetEffortAsync(Handle, sessionId, "high", "alice");

        switched.Status.ShouldBe("refused");
        switched.Detail.ShouldContain("turn is running");
        acp.Session.EffortAsks.ShouldBeEmpty("the agent is never asked while a turn runs");
        await HostHarness.Eventually(() => Uploaded(h.Api).Count(e => e.Kind == "effort.refused") == 2);
        Last(h.Api, "effort.refused").Data.GetProperty("reason").GetString()!.ShouldContain("turn is running");
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "effort.changed");
        await manager.CancelAsync(Handle);
        await manager.CloseAsync(Handle, "test");
    }

    internal sealed class NoopBoardActions : IBoardCommandActions
    {
        public bool InTurn(string handle) => false;
        public bool IsKilo(string handle) => false;
        public bool IsHandAttached(string handle) => false;
        public bool Knows(string handle) => true;
        public Task<string> StartAsync(string handle, CancellationToken ct) => Task.FromResult("started");
        public string Stop(string handle) => "stopped";
        public Task<BoardCommandOutcome> RestartAsync(string handle, CancellationToken ct) => Task.FromResult(new BoardCommandOutcome("done", "restarted"));
        public Task<BoardCommandOutcome> OpenWindowAsync(string handle, Func<string, Task>? progress, CancellationToken ct) => Task.FromResult(new BoardCommandOutcome("done", "window open"));
        public string Fresh(string handle) => "fresh next wake";
        public Task<BoardCommandOutcome> FixAsync(CancellationToken ct) => Task.FromResult(new BoardCommandOutcome("done", "healthy now"));
        public void RestartClient() { }
    }

    [Fact]
    public async Task CB1758_a_stop_does_not_wait_for_files_on_their_way()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        acp.Session!.TakesFiles = true;
        var file = Guid.NewGuid();
        h.Api.PromptFiles[file] = "hello"u8.ToArray();
        var fetching = new TaskCompletionSource();
        h.Api.PromptFileComes = async (_, ct) =>
        {
            fetching.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        var runner = new BoardCommandRunner(h.Api, h.Config, new NoopBoardActions(), h.Log, console: manager, promptFiles: new PromptFiles(h.Api, h.Config));
        Task<BoardCommandOutcome?> RunAsync(string command, bool withFile = false) => runner.RunAsync(BoardCommand.From(new PushEvent("control", JsonSerializer.SerializeToElement(new
        {
            kind = "command", id = Guid.NewGuid(), deviceId = h.Config.Current.DeviceId, command, agent = Handle, consoleSessionId = sessionId, text = "read this", requestedBy = "alice",
            files = withFile ? new[] { new { id = file, name = "notes.txt", type = "text/plain", size = 5 } } : null,
        })))!, CancellationToken.None);

        var first = RunAsync("console.prompt", withFile: true);
        await fetching.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var second = RunAsync("console.prompt", withFile: true); // waits behind the first; the Stop is for it too
        var stop = RunAsync("console.cancel");

        (await stop.WaitAsync(TimeSpan.FromSeconds(20))).ShouldNotBeNull();
        (await first)!.Detail.ShouldContain("stopped before its files were here");
        (await second)!.Detail.ShouldContain("stopped before its files were here");
        acp.Session.Prompts.ShouldBeEmpty();

        h.Api.PromptFileComes = null;
        (await RunAsync("console.prompt", withFile: true))!.Status.ShouldBe("done", "a prompt after the Stop brings its files again");
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CB1758_a_prompt_with_a_file_reaches_the_session_with_it_or_not_at_all(bool takes)
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        acp.Session!.TakesFiles = takes;
        var file = new PromptFile(Guid.NewGuid(), "notes.txt", "text/plain", 5);
        h.Api.PromptFiles[file.Id] = "hello"u8.ToArray();
        var runner = new BoardCommandRunner(h.Api, h.Config, new NoopBoardActions(), h.Log, console: manager, promptFiles: new PromptFiles(h.Api, h.Config));
        var push = JsonSerializer.SerializeToElement(new
        {
            kind = "command", id = Guid.NewGuid(), deviceId = h.Config.Current.DeviceId, command = "console.prompt", agent = Handle,
            consoleSessionId = sessionId, text = "read this", requestedBy = "alice", files = new[] { new { id = file.Id, name = file.Name, type = file.Type, size = file.Size } },
        });

        var outcome = await runner.RunAsync(BoardCommand.From(new PushEvent("control", push))!, CancellationToken.None);

        outcome!.Status.ShouldBe(takes ? "done" : "refused", outcome.Detail);
        if (takes)
        {
            await acp.Session.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));
            File.ReadAllText(acp.Session.PromptedFiles.ShouldHaveSingleItem().ShouldHaveSingleItem().Path).ShouldBe("hello");
            await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "user_prompt"));
            Last(h.Api, "user_prompt").Data.GetProperty("files")[0].GetProperty("name").GetString().ShouldBe("notes.txt");
        }
        else
        {
            outcome.Detail.ShouldContain("takes no such files");
            acp.Session.Prompts.ShouldBeEmpty("text without its file would mislead the agent");
        }

        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1937_a_board_console_mode_command_reaches_set_mode_and_reports_done()
    {
        var (h, manager, acp) = Make(modes: ThreeModes);
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "modes"));
        var runner = new BoardCommandRunner(h.Api, h.Config, new NoopBoardActions(), h.Log, console: manager);
        var commandId = Guid.NewGuid();
        var command = new BoardCommand(commandId, h.Config.Current.DeviceId!.Value, "console.mode", Handle, false, sessionId, Choice: "plan", RequestedBy: "alice");

        var outcome = await runner.RunAsync(command, CancellationToken.None);

        outcome.ShouldNotBeNull();
        outcome!.Status.ShouldBe("done", outcome.Detail);
        acp.Session!.ModeAsks.ShouldBe(["plan"]);
        h.Api.CommandSteps.Where(s => s.Command == commandId).Last().Status.ShouldBe("done");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1937_a_current_mode_update_the_agent_reports_uploads_a_modes_event_again()
    {
        var (h, manager, acp) = Make(modes: ThreeModes);
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "modes"));

        acp.Session!.Modes = acp.Session.Modes! with { Current = "acceptEdits" };
        acp.Session.Raise("modes", new { current = "acceptEdits" });

        await HostHarness.Eventually(() => Last(h.Api, "modes").Data.GetProperty("current").GetString() == "acceptEdits");
        var updated = Last(h.Api, "modes").Data;
        updated.GetProperty("available").EnumerateArray().Select(m => m.GetProperty("id").GetString()).ShouldBe(["default", "plan", "acceptEdits"]);
        updated.GetProperty("by").ValueKind.ShouldBe(JsonValueKind.Null);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1937_a_refused_mode_switch_reports_the_reason_and_keeps_the_reported_mode()
    {
        var (h, manager, _) = Make(modes: ThreeModes, refuseMode: "plan is not available in this workspace");
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");

        var switched = await manager.SetModeAsync(Handle, sessionId, "plan", "alice");

        switched.Status.ShouldBe("refused");
        switched.Detail.ShouldContain("plan is not available in this workspace");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "mode.refused"));
        var refused = Last(h.Api, "mode.refused").Data;
        refused.GetProperty("mode").GetString().ShouldBe("plan");
        refused.GetProperty("reason").GetString()!.ShouldContain("not available in this workspace");
        refused.GetProperty("by").GetString().ShouldBe("alice");
        Last(h.Api, "modes").Data.GetProperty("current").GetString().ShouldBe("default");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1938_the_agents_commands_are_reported_when_they_change_and_an_agent_without_any_reports_none()
    {
        var (h, manager, acp) = Make(modes: ThreeModes);
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "modes"));
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "commands");

        acp.Session!.Commands = [new AcpCommand("compact", "Compact the conversation", "[focus]")];
        acp.Session.Raise("commands", new { });
        acp.Session.Raise("commands", new { });
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "commands"));
        var command = Last(h.Api, "commands").Data.GetProperty("commands").EnumerateArray().ShouldHaveSingleItem();
        command.GetProperty("name").GetString().ShouldBe("compact");
        command.GetProperty("hint").GetString().ShouldBe("[focus]");

        acp.Session.Commands = [];
        acp.Session.Raise("commands", new { });
        await HostHarness.Eventually(() => Last(h.Api, "commands").Data.GetProperty("commands").GetArrayLength() == 0);
        Uploaded(h.Api).Count(e => e.Kind == "commands").ShouldBe(2, "the same list twice is one event");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1938_commands_the_agent_sent_while_the_session_opened_are_reported()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        acp.Commands = [new AcpCommand("compact")];
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");

        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "commands"));
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1937_an_agent_without_modes_reports_none_and_refuses_a_switch()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var sessionId = Guid.NewGuid();
        (await manager.OpenAsync(Handle, sessionId)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "modes"));
        var offered = Last(h.Api, "modes").Data;
        offered.GetProperty("current").ValueKind.ShouldBe(JsonValueKind.Null);
        offered.GetProperty("available").GetArrayLength().ShouldBe(0);

        var switched = await manager.SetModeAsync(Handle, sessionId, "plan", "alice");

        switched.Status.ShouldBe("refused");
        switched.Detail.ShouldContain("no session modes");
        acp.Session!.ModeAsks.ShouldBeEmpty();
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "mode.refused"));
        Last(h.Api, "mode.refused").Data.GetProperty("reason").GetString()!.ShouldContain("no session modes");
        await manager.CloseAsync(Handle, "test");
    }

    #region CB-1716: permission requests answered on the page

    private static string Req(string kind, string tool, object? input = null) =>
        JsonSerializer.Serialize(new { toolCallId = "t-" + tool, kind, title = tool, rawInput = input });

    private static async Task<(Task<bool> Answer, ConsoleEventUpload Asked)> AskAsync(HostHarness h, FakeAcp acp, string kind, string tool, object? input = null)
    {
        var before = Uploaded(h.Api).Count(e => e.Kind == "permission.requested");
        var answer = acp.Permissions!(new AcpPermissionRequest(tool, tool, Req(kind, tool, input)), CancellationToken.None);
        await HostHarness.Eventually(() => Uploaded(h.Api).Count(e => e.Kind == "permission.requested") > before);
        return (answer, Uploaded(h.Api).Where(e => e.Kind == "permission.requested").Last());
    }

    private static string RequestId(ConsoleEventUpload e) => e.Data.GetProperty("requestId").GetString()!;

    private static async Task<(HostHarness H, ConsoleSessionManager Manager, FakeAcp Acp, Guid Session)> OpenWatchedAsync()
    {
        var (h, manager, acp) = Make();
        var session = Guid.NewGuid();
        (await manager.OpenAsync(Handle, session)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Permissions is not null);
        h.Api.ConsoleWatchers = 1;
        return (h, manager, acp, session);
    }

    [Fact]
    public async Task CB1716_a_watched_request_goes_to_the_page_and_allow_once_allows_only_that_call()
    {
        var (h, manager, acp, session) = await OpenWatchedAsync();
        using var host = h;

        var (answer, asked) = await AskAsync(h, acp, "edit", "Edit");
        asked.Data.GetProperty("risk").GetString().ShouldBe("medium");
        asked.Data.GetProperty("allowSession").GetBoolean().ShouldBeTrue();
        asked.Data.GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(h.Clock.GetUtcNow() + ConsoleSessionManager.PermissionTimeout);
        answer.IsCompleted.ShouldBeFalse("it waits for the watcher");
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "approval_request", "a watched request never goes to the board approval");

        var done = await manager.AnswerPermissionAsync(Handle, session, RequestId(asked), "allow_once", "alice");
        done.Status.ShouldBe("done", done.Detail);
        (await answer).ShouldBeTrue();
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "permission.answered"));
        var answered = Uploaded(h.Api).Single(e => e.Kind == "permission.answered");
        answered.Data.GetProperty("answer").GetString().ShouldBe("allow_once");
        answered.Data.GetProperty("by").GetString().ShouldBe("alice");

        // A second answer to the same request is refused, never applied twice.
        (await manager.AnswerPermissionAsync(Handle, session, RequestId(asked), "deny", "bob")).Status.ShouldBe("refused");
        // Allow once is for that call only: the next request of the kind asks again.
        var (again, _) = await AskAsync(h, acp, "edit", "Edit");
        again.IsCompleted.ShouldBeFalse();
        await manager.CloseAsync(Handle, "test");
        (await again).ShouldBeFalse("a request still open when the session closes is denied");
        await HostHarness.Eventually(() => Uploaded(h.Api).Count(e => e.Kind == "permission.answered") == 2);
        Uploaded(h.Api).Last(e => e.Kind == "permission.answered").Data.GetProperty("closed").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task CB1716_allow_for_session_allows_that_tool_kind_until_restart_and_never_for_a_high_risk_kind()
    {
        var (h, manager, acp, session) = await OpenWatchedAsync();
        using var host = h;

        var (first, asked) = await AskAsync(h, acp, "edit", "Edit");
        (await manager.AnswerPermissionAsync(Handle, session, RequestId(asked), "allow_session", "alice")).Status.ShouldBe("done");
        (await first).ShouldBeTrue();

        // The same kind and tool runs without asking for the rest of this session; another tool of the kind still asks.
        (await acp.Permissions!(new AcpPermissionRequest("Edit", "Edit", Req("edit", "Edit")), CancellationToken.None)).ShouldBeTrue();
        Uploaded(h.Api).Count(e => e.Kind == "permission.requested").ShouldBe(1);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "permission.auto"));
        Uploaded(h.Api).Single(e => e.Kind == "permission.auto").Data.GetProperty("scope").GetString().ShouldBe("session");
        var (other, otherAsked) = await AskAsync(h, acp, "edit", "Write");
        (await manager.AnswerPermissionAsync(Handle, session, RequestId(otherAsked), "deny", "alice")).Status.ShouldBe("done");
        (await other).ShouldBeFalse();

        // A high-risk kind offers no Allow for session, and the client refuses it.
        var (risky, riskyAsked) = await AskAsync(h, acp, "execute", "Bash");
        riskyAsked.Data.GetProperty("risk").GetString().ShouldBe("high");
        riskyAsked.Data.GetProperty("allowSession").GetBoolean().ShouldBeFalse();
        var refused = await manager.AnswerPermissionAsync(Handle, session, RequestId(riskyAsked), "allow_session", "alice");
        refused.Status.ShouldBe("refused");
        refused.Detail.ShouldContain("high-risk");
        risky.IsCompleted.ShouldBeFalse("the refused answer leaves the request open");
        (await manager.AnswerPermissionAsync(Handle, session, RequestId(riskyAsked), "allow_once", "alice")).Status.ShouldBe("done");
        (await risky).ShouldBeTrue();

        // Restart (close, then a new session) forgets it: the same kind asks again.
        await manager.CloseAsync(Handle, "restart");
        var next = Guid.NewGuid();
        (await manager.OpenAsync(Handle, next)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Opens.Count == 2);
        var (afterRestart, _) = await AskAsync(h, acp, "edit", "Edit");
        afterRestart.IsCompleted.ShouldBeFalse("Allow for session ends with the console session");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1716_deny_rejects_and_no_answer_in_5_minutes_is_a_deny()
    {
        var (h, manager, acp, session) = await OpenWatchedAsync();
        using var host = h;

        var (denied, asked) = await AskAsync(h, acp, "delete", "Delete");
        (await manager.AnswerPermissionAsync(Handle, session, RequestId(asked), "deny", "alice")).Status.ShouldBe("done");
        (await denied).ShouldBeFalse();

        var (waiting, waitAsked) = await AskAsync(h, acp, "read", "Read");
        h.Clock.Advance(ConsoleSessionManager.PermissionTimeout + TimeSpan.FromSeconds(1));
        (await waiting.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeFalse();
        await HostHarness.Eventually(() => Uploaded(h.Api).Count(e => e.Kind == "permission.answered") == 2);
        var timedOut = Uploaded(h.Api).Last(e => e.Kind == "permission.answered");
        timedOut.Data.GetProperty("requestId").GetString().ShouldBe(RequestId(waitAsked));
        timedOut.Data.GetProperty("answer").GetString().ShouldBe("deny");
        timedOut.Data.GetProperty("timedOut").GetBoolean().ShouldBeTrue();
        timedOut.Data.GetProperty("tool").GetString().ShouldBe("Read", "the board audits the deny with its tool and kind");
        timedOut.Data.GetProperty("kind").GetString().ShouldBe("read");
        timedOut.Data.TryGetProperty("input", out _).ShouldBeFalse();
        (await manager.AnswerPermissionAsync(Handle, session, RequestId(waitAsked), "allow_once", "late")).Status.ShouldBe("refused");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB2177_with_nobody_watching_the_request_still_uploads_to_the_board_approval_and_reports_waiting()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var session = Guid.NewGuid();
        (await manager.OpenAsync(Handle, session)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Permissions is not null);

        var answer = acp.Permissions!(new AcpPermissionRequest("Edit", "Edit README.md", Req("edit", "Edit", new { file = "README.md" })), CancellationToken.None);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "permission.requested"));
        var asked = Uploaded(h.Api).Single(e => e.Kind == "permission.requested");
        asked.Data.GetProperty("risk").GetString().ShouldBe("medium");
        asked.Data.GetProperty("allowSession").GetBoolean().ShouldBeTrue();
        asked.Data.GetProperty("title").GetString().ShouldBe("Edit README.md");
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "approval_request" || c.Tool == "acp_permission_request",
            "the live console request reaches the board as an event, not a second tool approval");

        manager.PendingPermissionSummary(Handle).ShouldBe("Edit README.md (medium risk)");
        answer.IsCompleted.ShouldBeFalse("it waits for the board approval command");
        (await manager.AnswerPermissionAsync(Handle, session, RequestId(asked), "allow_once", "alice")).Status.ShouldBe("done");
        (await answer).ShouldBeTrue();
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "permission.answered"));
        manager.PendingPermissionSummary(Handle).ShouldBeNull();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB3762_a_permission_that_waits_in_the_console_does_not_hide_a_refused_folder_behind_applied_settings()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var root = Directory.CreateTempSubdirectory("cb3762-").FullName;
        var refused = Path.Combine(root, "typed-by-hand");
        Directory.CreateDirectory(refused);
        await File.WriteAllTextAsync(Path.Combine(refused, "notes.txt"), "mine");
        h.Host.Folders = new AgentFolders(h.Config, new FakeGit(), "/opt/coordboard-client", null, h.Log, h.Clock, userHome: Path.Combine(root, "home"));
        var reports = new AgentReportBuilder(h.Host, h.Config, new NoBranchProbe(), h.Clock, _ => null, root);
        var a = h.Host.Find(Handle)!;
        var session = Guid.NewGuid();
        (await manager.OpenAsync(Handle, session)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Permissions is not null);
        var (answer, asked) = await AskAsync(h, acp, "edit", "Edit");

        h.Host.SyncAgents([new AgentInfo(a.ParticipantId, Handle, Handle, a.App, null, ["web"], false, false, null) { WorkDir = refused, SettingsVersion = 1 }]);
        await HostHarness.Eventually(() => h.Host.Folders!.Refusal(Handle) is not null && !h.Host.CheckingFolder(Handle));

        var hidden = reports.Build(a);
        hidden.Status.ShouldBe("waiting");
        hidden.StatusReason!.ShouldStartWith("waiting for approval");
        hidden.SettingsVersion.ShouldBe(0, "the board's edit window goes on waiting");

        (await manager.AnswerPermissionAsync(Handle, session, RequestId(asked), "deny", "alice")).Status.ShouldBe("done");
        (await answer).ShouldBeFalse();
        await HostHarness.Eventually(() => manager.PendingPermissionSummary(Handle) is null);

        var told = reports.Build(a);
        told.Status.ShouldBe("no work folder");
        told.SettingsVersion.ShouldBe(1);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB2177_pending_permission_reports_waiting_with_its_tool_and_risk_until_answered()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var session = Guid.NewGuid();
        (await manager.OpenAsync(Handle, session)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => acp.Permissions is not null);

        var answer = acp.Permissions!(new AcpPermissionRequest("Bash", "Run tests", Req("execute", "Bash")), CancellationToken.None);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "permission.requested"));
        var asked = Uploaded(h.Api).Last(e => e.Kind == "permission.requested");

        var reports = new AgentReportBuilder(h.Host, h.Config, new NoBranchProbe(), h.Clock);
        var report = reports.Build(h.Host.Find(Handle)!);
        report.Status.ShouldBe("waiting");
        report.StatusReason.ShouldBe("waiting for approval: Run tests (high risk) — approve or deny it on the board");
        var stuck = reports.StatusSignature();

        (await manager.AnswerPermissionAsync(Handle, session, RequestId(asked), "allow_once", "alice")).Status.ShouldBe("done");
        (await answer).ShouldBeTrue();
        reports.StatusSignature().ShouldNotBe(stuck);
        var after = reports.Build(h.Host.Find(Handle)!);
        after.Status.ShouldNotBe("waiting");
        (after.StatusReason ?? "").ShouldNotContain("waiting for approval");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1716_secrets_in_the_tool_input_are_masked_before_they_leave_the_device()
    {
        var (h, manager, acp, _) = await OpenWatchedAsync();
        using var host = h;
        var input = new
        {
            command = "curl -H 'Authorization: Bearer abcdef1234567890' https://x",
            api_key = "s3cr3t-value",
            env = "GITHUB_TOKEN=ghp_abcdefghij1234567890",
            note = "plain=fine",
        };

        var (_, asked) = await AskAsync(h, acp, "execute", "Bash", input);
        var shown = asked.Data.GetProperty("input").GetString()!;
        shown.ShouldNotContain("abcdef1234567890");
        shown.ShouldNotContain("s3cr3t-value");
        shown.ShouldNotContain("ghp_abcdefghij1234567890");
        shown.ShouldContain("[REDACTED]");
        shown.ShouldContain("plain=fine");
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData(ConsoleSessionManager.PermissionPreviewMax - 1)]
    [InlineData(ConsoleSessionManager.PermissionPreviewMax)]
    [InlineData(ConsoleSessionManager.PermissionPreviewMax + 1)]
    public void CB3631_the_preview_is_whole_up_to_the_limit_and_always_says_how_long_the_command_is(int length)
    {
        var (text, told) = ConsoleSessionManager.PermissionPreview(new string('a', length));
        text.ShouldBe(new string('a', Math.Min(length, ConsoleSessionManager.PermissionPreviewMax)));
        told.ShouldBe(length);
    }

    [Fact]
    public void CB3631_a_cut_preview_never_ends_in_half_a_character_and_its_secrets_are_masked_before_the_cut()
    {
        var (emoji, _) = ConsoleSessionManager.PermissionPreview(new string('a', ConsoleSessionManager.PermissionPreviewMax - 1) + "😀😀");
        emoji.ShouldBe(new string('a', ConsoleSessionManager.PermissionPreviewMax - 1));

        // The limit falls inside the secret: cut first, its beginning would no longer look like one.
        var (text, length) = ConsoleSessionManager.PermissionPreview(new string('a', ConsoleSessionManager.PermissionPreviewMax - 8) + " ghp_abcdefghij1234567890 " + new string('b', 100));
        text.ShouldNotBeNull().ShouldNotContain("ghp_");
        length.ShouldNotBeNull().ShouldBeGreaterThan(text!.Length);
    }

    [Fact]
    public async Task CB3631_a_long_command_goes_to_the_board_whole_with_its_length()
    {
        var (h, manager, acp, _) = await OpenWatchedAsync();
        using var host = h;
        var (_, asked) = await AskAsync(h, acp, "execute", "Bash", new { command = string.Concat(Enumerable.Repeat("echo ok; ", 1_000)) + "rm -rf /srv/data" });
        var shown = asked.Data.GetProperty("input").GetString()!;
        shown.ShouldContain("rm -rf /srv/data");
        asked.Data.GetProperty("inputLength").GetInt32().ShouldBe(shown.Length);
        await manager.CloseAsync(Handle, "test");
    }

    private static string ClaudeCall(string command, string? title = null, string kind = "execute") =>
        JsonSerializer.Serialize(new { toolCallId = "t1", kind, title = title ?? command, rawInput = new { command, description = "what it does" } });

    [Theory]
    [InlineData("export MY_PASSWORD=quokka-7 && echo done", false)]
    [InlineData("export MY_PASSWORD=quokka-7 && echo done", true)]
    [InlineData("MY_PASSWORD=quokka-7 echo done", true)]
    [InlineData("echo start\nMY_PASSWORD=quokka-7\necho done", false)]
    [InlineData("MY_PASSWORD=\"two quokka-7\" echo done", false)]
    public async Task CB3631_a_secret_in_the_command_leaves_the_device_neither_in_the_title_nor_in_the_input(string command, bool backticks)
    {
        var (h, manager, acp, session) = await OpenWatchedAsync();
        using var host = h;
        var title = backticks ? $"`{command}`" : command;

        // Without a tool name the title is the tool too.
        var first = acp.Permissions!(new AcpPermissionRequest(null, title, ClaudeCall(command, title, "edit")), CancellationToken.None);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "permission.requested"));
        var asked = Uploaded(h.Api).Single(e => e.Kind == "permission.requested");
        asked.Data.GetProperty("title").GetString()!.ShouldContain("MY_PASSWORD=[REDACTED]");
        asked.Data.GetProperty("title").GetString()!.ShouldContain("echo done");
        asked.Data.GetProperty("input").GetString()!.ShouldContain("MY_PASSWORD=[REDACTED]");
        asked.Data.GetProperty("input").GetString()!.ShouldContain("echo done");
        manager.PendingPermissionSummary(Handle)!.ShouldNotContain("quokka");

        (await manager.AnswerPermissionAsync(Handle, session, RequestId(asked), "allow_session", "alice")).Status.ShouldBe("done");
        (await first).ShouldBeTrue();
        (await acp.Permissions!(new AcpPermissionRequest(null, title, ClaudeCall(command, title, "edit")), CancellationToken.None)).ShouldBeTrue();
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "permission.auto") && Uploaded(h.Api).Any(e => e.Kind == "permission.answered"));

        Uploaded(h.Api).Where(e => e.Kind.StartsWith("permission.", StringComparison.Ordinal)).ShouldAllBe(e => !e.Data.GetRawText().Contains("quokka"));
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData("deploy --use-key\n./wipe.sh")]
    [InlineData("export TOKEN=\n./wipe.sh")]
    [InlineData("echo token\r\n./wipe.sh")]
    [InlineData("echo password:\n./wipe.sh")]
    public void CB3631_the_line_after_the_name_of_a_secret_is_a_command_and_stays_readable(string command)
    {
        ConsoleSessionManager.PermissionPreview(ClaudeCall(command)).Text!.ShouldContain("./wipe.sh");
        ConsoleSessionManager.PermissionText(command).ShouldBe(command);
    }

    [Fact]
    public void CB3631_a_secret_in_a_list_of_arguments_is_masked_to_its_end()
    {
        var text = ConsoleSessionManager.PermissionPreview("""{"kind":"execute","rawInput":{"command":"deploy","args":["--password=two quokka-7","--to=the server","-v"]}}""").Text.ShouldNotBeNull();
        text.ShouldNotContain("quokka");
        text.ShouldContain("--password=[REDACTED]");
        text.ShouldContain("--to=the server");

        // A command as a text: what comes after the value stays readable.
        ConsoleSessionManager.PermissionText("--password=quokka-7 rm -rf /srv").ShouldBe("--password=[REDACTED] rm -rf /srv");
    }

    [Fact]
    public void CB3631_a_command_that_is_also_the_title_counts_once_and_a_title_that_says_more_stays()
    {
        var command = string.Concat(Enumerable.Repeat("echo ok; ", 3_400)); // 30,600 characters: twice would be over the limit
        var (text, length) = ConsoleSessionManager.PermissionPreview(ClaudeCall(command));
        length.ShouldBe(text!.Length);
        text.ShouldContain(command);
        text.ShouldNotContain("\"title\"");

        ConsoleSessionManager.PermissionPreview(ClaudeCall("ls", "Lists the files")).Text!.ShouldContain("\"title\": \"Lists the files\"");
        ConsoleSessionManager.PermissionPreview("""{"title":"Edit README.md","kind":"edit"}""").Text!.ShouldContain("Edit README.md");
    }

    #endregion

    #region Restart: a remembered console continues

    /// <summary>A client restart: the first manager stops, a new one (same memory, same board) takes the next prompt.</summary>
    private static async Task<(Guid Id, long LastSequence, ConsoleSessionMemory Memory)> RunAndStopAsync(string? memoryPath = null)
    {
        var memory = new ConsoleSessionMemory(memoryPath);
        var (h, manager, acp) = Make(memory: memory);
        using var host = h;
        var id = Guid.NewGuid();
        (await manager.OpenAsync(Handle, id)).Status.ShouldBe("done");
        (await manager.PromptAsync(Handle, id, "remember PELICAN", "po")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        await HostHarness.Eventually(() => memory.Get(Handle, h.Clock.GetUtcNow()) is { AcpSessionId: "s1" } r
            && r.LastSequence == Uploaded(h.Api).Max(e => e.Sequence));
        await manager.CloseAsync(Handle, "client stopped");
        return (id, Uploaded(h.Api).Max(e => e.Sequence), memory);
    }

    [Fact]
    public async Task After_a_restart_a_prompt_naming_the_console_continues_it_and_resumes_the_conversation()
    {
        var (id, lastSequence, memory) = await RunAndStopAsync();
        var (h, manager, acp) = Make(memory: memory);
        using var host = h;

        (await manager.PromptAsync(Handle, id, "ping", "po")).Status.ShouldBe("done");

        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        acp.Resumes.ShouldBe(["s1"]);
        h.Api.ConsoleUploads.ShouldAllBe(u => u.Session == id);
        var events = Uploaded(h.Api);
        events.Min(e => e.Sequence).ShouldBeGreaterThan(lastSequence + ConsoleSessionManager.AdoptSequenceGap - 1);
        events.Single(e => e.Kind == "session.reopening").Data.GetProperty("after").GetString().ShouldBe("the client restarted");
        events.Single(e => e.Kind == "session.reconnected").Data.GetProperty("resumed").GetBoolean().ShouldBeTrue();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task After_a_restart_a_prompt_naming_another_console_starts_a_new_one()
    {
        var (id, _, memory) = await RunAndStopAsync();
        var (h, manager, acp) = Make(memory: memory);
        using var host = h;

        (await manager.PromptAsync(Handle, Guid.NewGuid(), "ping", "po")).Status.ShouldBe("done");

        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        acp.Resumes.ShouldBe([null]);
        h.Api.ConsoleUploads.ShouldAllBe(u => u.Session != id);
        Uploaded(h.Api).Min(e => e.Sequence).ShouldBe(1);
        await manager.CloseAsync(Handle, "test");
    }

    [Theory]
    [InlineData("replaced by a new session")]
    [InlineData("closed from the board")]
    public async Task Restart_or_a_close_from_the_board_forgets_the_console(string reason)
    {
        var memory = new ConsoleSessionMemory(null);
        var (h, manager, _) = Make(memory: memory);
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => memory.Get(Handle, h.Clock.GetUtcNow()) is not null);

        await manager.CloseAsync(Handle, reason);

        memory.Get(Handle, h.Clock.GetUtcNow()).ShouldBeNull();
    }

    [Fact]
    public async Task The_memory_survives_in_its_file_and_expires()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("cb-console-memory-").FullName, ConsoleSessionMemory.FileName);
        var (id, _, _) = await RunAndStopAsync(file);

        var reread = new ConsoleSessionMemory(file).Get(Handle, HostHarness.Start);

        reread.ShouldNotBeNull();
        reread.ConsoleSessionId.ShouldBe(id);
        reread.AcpSessionId.ShouldBe("s1");
        new ConsoleSessionMemory(file).Get(Handle, HostHarness.Start + ConsoleSessionMemory.MaxAge + TimeSpan.FromMinutes(1)).ShouldBeNull();
    }

    [Fact]
    public void An_unreadable_memory_file_is_an_empty_memory()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("cb-console-memory-").FullName, ConsoleSessionMemory.FileName);
        File.WriteAllText(file, "{ not json");

        new ConsoleSessionMemory(file).Get(Handle, DateTimeOffset.UtcNow).ShouldBeNull();
    }

    #endregion

    #region CB-1945: a person goes on with an earlier conversation

    /// <summary>Two consoles after each other: the first was replaced, as New conversation does.</summary>
    private static async Task<(Guid First, Guid Second, long LastOfFirst)> TalkTwiceAsync(HostHarness h, ConsoleSessionManager manager, ConsoleSessionMemory memory)
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        (await manager.OpenAsync(Handle, first)).Status.ShouldBe("done");
        (await manager.PromptAsync(Handle, first, "remember PELICAN", "po")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        await HostHarness.Eventually(() => memory.Get(Handle, h.Clock.GetUtcNow()) is { AcpSessionId: "s1" });
        (await manager.OpenAsync(Handle, second)).Status.ShouldBe("done");
        await HostHarness.Eventually(() => memory.Get(Handle, h.Clock.GetUtcNow())?.ConsoleSessionId == second);
        return (first, second, h.Api.ConsoleUploads.Where(u => u.Session == first).SelectMany(u => u.Request.Events).Max(e => e.Sequence));
    }

    [Fact]
    public async Task CB1945_an_earlier_conversation_goes_on_under_its_own_id_and_the_open_one_makes_way()
    {
        var memory = new ConsoleSessionMemory(null);
        var (h, manager, acp) = Make(memory: memory);
        using var host = h;
        var (first, second, last) = await TalkTwiceAsync(h, manager, memory);
        var openedSecond = acp.Session!;

        (await manager.ContinueAsync(Handle, first, last)).ShouldBe(new ConsoleOutcome("done", "conversation continued"));

        openedSecond.Disposed.ShouldBeTrue("one conversation is live at a time");
        acp.Resumes.ShouldBe([null, null, "s1"]);
        (await manager.ContinueAsync(Handle, first, last)).Status.ShouldBe("done");
        acp.Resumes.Count.ShouldBe(3, "it is open already");
        List<ConsoleEventUpload> New() =>
            [.. h.Api.ConsoleUploads.Where(u => u.Session == first).SelectMany(u => u.Request.Events).Where(e => e.Sequence > last)];

        await HostHarness.Eventually(() => New().Any(e => e.Kind == "session.reconnected"));
        New().Min(e => e.Sequence).ShouldBeGreaterThan(last + ConsoleSessionManager.AdoptSequenceGap - 1);
        New().ShouldNotContain(e => e.Kind.EndsWith("_chunk"), "what was said before is on the board already");
        New().Single(e => e.Kind == "session.started").Data.GetProperty("resumed").GetBoolean().ShouldBeTrue();

        // The second one is an earlier one now, and can be gone on with in turn.
        (await manager.ContinueAsync(Handle, second, null)).Status.ShouldBe("done");
        acp.Resumes[^1].ShouldBe("s2");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB1945_a_conversation_the_agent_no_longer_has_is_refused_and_no_new_one_takes_its_place()
    {
        var memory = new ConsoleSessionMemory(null);
        var (h, manager, acp) = Make(memory: memory);
        using var host = h;
        var (first, _, last) = await TalkTwiceAsync(h, manager, memory);
        acp.Forgets = true;

        var outcome = await manager.ContinueAsync(Handle, first, last);

        outcome.Status.ShouldBe("failed");
        outcome.Detail.ShouldBe("the agent's program could not open that conversation again");
        acp.Resumes.Count.ShouldBe(3, "the agent's own no is not asked for twice");
        acp.Session!.Disposed.ShouldBeTrue();
        manager.IsOpen(Handle).ShouldBeFalse();
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.open_failed" && e.Data.GetProperty("failure").GetString() == "NotResumed"));
    }

    [Fact]
    public async Task CB1945_what_is_known_to_fail_leaves_the_open_conversation_alone()
    {
        var memory = new ConsoleSessionMemory(null);
        var (h, manager, acp) = Make(memory: memory);
        using var host = h;
        var (first, second, last) = await TalkTwiceAsync(h, manager, memory);

        (await manager.ContinueAsync(Handle, Guid.NewGuid(), null)).Detail.ShouldBe("this computer does not have that conversation any more");
        h.Config.Update(c => c.Agents[Handle].WorkDir = Directory.CreateTempSubdirectory("cb1945-").FullName);
        (await manager.ContinueAsync(Handle, first, last)).Detail.ShouldContain("another work folder");

        acp.Resumes.Count.ShouldBe(2);
        manager.IsOpen(Handle).ShouldBeTrue();
        memory.Get(Handle, h.Clock.GetUtcNow())!.ConsoleSessionId.ShouldBe(second);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public void CB1945_the_file_of_today_is_read_and_keeps_thirty_earlier_conversations_for_seven_days()
    {
        var file = MemoryFile();
        var (old, at) = (Guid.NewGuid(), HostHarness.Start);
        File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<string, object> { [Handle] = new { consoleSessionId = old, lastSequence = 7, acpSessionId = "s-old", savedAt = at } }));

        var ids = Enumerable.Range(0, ConsoleSessionMemory.EarlierMax + 1).Select(_ => Guid.NewGuid()).ToList();
        var memory = new ConsoleSessionMemory(file);
        memory.Save(Handle, new RememberedConsole(ids[0], 1, "s0", at.AddMinutes(1)));
        new ConsoleSessionMemory(file).Find(Handle, old, at)!.ShouldSatisfyAllConditions(r => r.AcpSessionId.ShouldBe("s-old"), r => r.LastSequence.ShouldBe(7));
        for (var i = 1; i < ids.Count; i++) memory.Save(Handle, new RememberedConsole(ids[i], 1, $"s{i}", at.AddMinutes(1 + i)));

        var reread = new ConsoleSessionMemory(file);
        reread.Get(Handle, at)!.ConsoleSessionId.ShouldBe(ids[^1], "the present one is where an older client looks for it");
        reread.Find(Handle, old, at).ShouldBeNull("the thirty before the present one are kept");
        reread.Find(Handle, ids[0], at).ShouldNotBeNull();
        reread.Find(Handle, ids[0], at + ConsoleSessionMemory.EarlierAge + TimeSpan.FromMinutes(2)).ShouldBeNull();
        reread.Unfinished().ShouldBeEmpty();
    }

    [Fact]
    public void CB1945_a_conversation_a_person_started_in_their_own_window_is_not_kept()
    {
        var memory = new ConsoleSessionMemory(null);
        var own = Guid.NewGuid();
        memory.Save(Handle, new RememberedConsole(own, 1, "theirs", HostHarness.Start, Attached: true));
        memory.Save(Handle, new RememberedConsole(Guid.NewGuid(), 1, "s1", HostHarness.Start));

        memory.Find(Handle, own, HostHarness.Start).ShouldBeNull();
    }

    #endregion

    #region CB-2525: the board always hears that a turn ended

    private static readonly HttpRequestException Away = new("the board can't be reached");

    /// <summary>What HttpClient throws when the board doesn't answer in time.</summary>
    private static readonly TaskCanceledException NoAnswer = new("the request timed out", new TimeoutException());

    private static string MemoryFile() => Path.Combine(Directory.CreateTempSubdirectory("cb2525-").FullName, ConsoleSessionMemory.FileName);

    /// <summary>A client with its memory in <paramref name="file"/>, which tries a failed upload again at once.</summary>
    private static (HostHarness H, ConsoleSessionManager Manager, FakeAcp Acp) Client(string file, bool waitForCancel = false)
    {
        var made = Make(waitForCancel, memory: new ConsoleSessionMemory(file));
        made.Manager.UploadRetryDelay = _ => TimeSpan.FromMilliseconds(2);
        return made;
    }

    /// <summary>What the next start of the client finds in <paramref name="file"/>.</summary>
    private static IReadOnlyList<(string Handle, Guid ConsoleSessionId)> LeftIn(string file) => new ConsoleSessionMemory(file).Unfinished();

    [Fact]
    public async Task CB2525_a_client_that_died_in_a_turn_reports_it_lost_once_at_its_next_start()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var (h1, died, _) = Client(file, waitForCancel: true);
        using var host1 = h1;
        await died.OpenAsync(Handle, id);
        await died.PromptAsync(Handle, id, "a long one", "po");
        await HostHarness.Eventually(() => Uploaded(h1.Api).Any(e => e.Kind == "turn.started"));
        var last = Uploaded(h1.Api).Max(e => e.Sequence);

        // The computer goes off here: nothing is stopped or closed. The next start reads the same file.
        var (h2, back, _) = Client(file);
        using var host2 = h2;
        await back.StartAsync(TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => LeftIn(file).Count == 0);

        var lost = Uploaded(h2.Api).ShouldHaveSingleItem();
        lost.Kind.ShouldBe("session.lost");
        lost.Data.GetProperty("reason").GetString().ShouldBe(ConsoleSessionManager.RestartedReason);
        lost.Sequence.ShouldBeGreaterThan(last);
        h2.Api.ConsoleUploads.ShouldAllBe(u => u.Session == id && u.Handle == Handle);

        var (h3, again, _) = Client(file);
        using var host3 = h3;
        await again.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Uploaded(h3.Api).ShouldBeEmpty();
        await back.StopAsync(CancellationToken.None);
        await again.StopAsync(CancellationToken.None);
        await died.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2525_a_prompt_right_after_the_restart_comes_after_the_lost_turn()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var (h1, died, _) = Client(file, waitForCancel: true);
        using var host1 = h1;
        await died.OpenAsync(Handle, id);
        await died.PromptAsync(Handle, id, "a long one", "po");
        await HostHarness.Eventually(() => Uploaded(h1.Api).Any(e => e.Kind == "turn.started"));

        var (h2, back, _) = Client(file);
        using var host2 = h2;
        await back.StartAsync(TestContext.Current.CancellationToken);
        (await back.PromptAsync(Handle, id, "are you there?", "po")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h2.Api).Any(e => e.Kind == "turn.ended"));

        // The console and the start may both send it: the board counts a number once.
        var events = Uploaded(h2.Api).DistinctBy(e => e.Sequence).ToList();
        events[0].Kind.ShouldBe("session.lost");
        events.Count(e => e.Kind == "session.lost").ShouldBe(1);
        events.Select(e => e.Kind).ShouldContain("session.reconnected");
        await HostHarness.Eventually(() => LeftIn(file).Count == 0);
        await back.StopAsync(CancellationToken.None);
        await died.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2525_the_start_never_sends_the_end_of_a_new_turn_ahead_of_that_turn()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var (h1, died, _) = Client(file, waitForCancel: true);
        using var host1 = h1;
        await died.OpenAsync(Handle, id);
        await died.PromptAsync(Handle, id, "a long one", "po");
        await HostHarness.Eventually(() => Uploaded(h1.Api).Any(e => e.Kind == "turn.started"));

        // Both senders fail once and wait at the gate, until the new turn has ended too.
        var (h2, back, _) = Client(file);
        using var host2 = h2;
        using var gate = new ManualResetEventSlim();
        back.UploadRetryDelay = _ =>
        {
            gate.Wait(TimeSpan.FromSeconds(30));
            return TimeSpan.FromMilliseconds(200);
        };
        h2.Api.ConsoleUploadFault = Away;
        await back.StartAsync(TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => h2.Api.FailedConsoleUploads > 0);
        (await back.PromptAsync(Handle, id, "are you there?", "po")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => new ConsoleSessionMemory(file).UnsentOf(Handle, id).Count == 2);

        // From here on only the console's own events of the new turn are held back.
        h2.Api.ConsoleUploadFaultWhen = r => r.Events.Any(e => e.Kind is "session.reconnected" or "turn.started");
        gate.Set();
        await HostHarness.Eventually(() => Uploaded(h2.Api).Any(e => e.Kind == "session.lost"));
        Uploaded(h2.Api).ShouldNotContain(e => e.Kind == "turn.ended");

        h2.Api.ConsoleUploadFault = null;
        await HostHarness.Eventually(() => Uploaded(h2.Api).Any(e => e.Kind == "turn.ended"));
        await HostHarness.Eventually(() => LeftIn(file).Count == 0);
        await back.StopAsync(CancellationToken.None);
        await died.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CB2525_the_end_of_a_turn_outlasts_a_long_connection_loss(bool timesOut)
    {
        var file = MemoryFile();
        var (h, manager, _) = Client(file);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.started"));

        h.Api.ConsoleUploadFault = timesOut ? NoAnswer : Away;
        await manager.PromptAsync(Handle, id, "hello", "po");
        // Far more tries than the eight after which other events are given up.
        await HostHarness.Eventually(() => h.Api.FailedConsoleUploads > 40);
        LeftIn(file).ShouldHaveSingleItem();
        h.Api.ConsoleUploadFault = null;

        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        await HostHarness.Eventually(() => LeftIn(file).Count == 0);
        Uploaded(h.Api).Count(e => e.Kind == "turn.ended").ShouldBe(1);
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "session.lost");
        await manager.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CB2525_an_end_the_board_never_got_is_delivered_after_a_restart_with_its_own_number(bool timesOut)
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var (h1, died, _) = Client(file);
        using var host1 = h1;
        await died.OpenAsync(Handle, id);
        await HostHarness.Eventually(() => Uploaded(h1.Api).Any(e => e.Kind == "session.started"));
        h1.Api.ConsoleUploadFault = Away;
        await died.PromptAsync(Handle, id, "hello", "po");
        await AwaitRememberedEndAsync(file, Handle, id);
        var end = new ConsoleSessionMemory(file).UnsentOf(Handle, id)[0];

        var (h2, back, _) = Client(file);
        using var host2 = h2;
        h2.Api.ConsoleUploadFault = timesOut ? NoAnswer : Away; // still away when the client starts
        await back.StartAsync(TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => h2.Api.FailedConsoleUploads > 10);
        h2.Api.ConsoleUploadFault = null;
        await HostHarness.Eventually(() => LeftIn(file).Count == 0);

        var sent = Uploaded(h2.Api).ShouldHaveSingleItem();
        sent.Kind.ShouldBe("turn.ended");
        sent.Sequence.ShouldBe(end.Sequence);
        sent.Data.GetProperty("ok").GetBoolean().ShouldBeTrue();
        await back.StopAsync(CancellationToken.None);
        await died.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// CB-2796: waits (up to 60 s, not the 5 s of the other waits) until the first client has remembered its end; a timeout names
    /// how many unsent ends the memory holds at that moment, so a failure shows whether the end was lost, doubled or late.
    /// </summary>
    private static async Task AwaitRememberedEndAsync(string file, string handle, Guid id)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (new ConsoleSessionMemory(file).UnsentOf(handle, id).Count != 1)
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException($"CB-2796: {new ConsoleSessionMemory(file).UnsentOf(handle, id).Count} unsent end(s) remembered after 60 s, 1 expected");
            }

            await Task.Delay(10);
        }
    }

    private static ConsoleEventUpload TurnEnd(long sequence) =>
        new(sequence, "turn.ended", System.Text.Json.JsonSerializer.SerializeToElement(new { ok = true }));

    /// <summary>CB-2796: an end saved while another program holds the file for a moment is on disk once it is free.</summary>
    [Fact]
    public async Task CB2796_an_end_saved_while_the_file_is_held_for_a_moment_is_on_disk_afterwards()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var memory = new ConsoleSessionMemory(file);
        memory.TurnStarted(Handle, new RememberedConsole(id, 1, null, DateTimeOffset.UtcNow));
        using var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () =>
        {
            await Task.Delay(80);
            hold.Dispose();
        });

        memory.EndQueued(Handle, id, TurnEnd(2));
        await release;

        new ConsoleSessionMemory(file).UnsentOf(Handle, id).Count.ShouldBe(1);
    }

    /// <summary>CB-2796: a file held longer than the tries does not throw; the next write puts the end on disk.</summary>
    [Fact]
    public void CB2796_an_end_saved_while_the_file_is_held_too_long_is_on_disk_after_the_next_write()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var memory = new ConsoleSessionMemory(file);
        memory.TurnStarted(Handle, new RememberedConsole(id, 1, null, DateTimeOffset.UtcNow));
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Should.NotThrow(() => memory.EndQueued(Handle, id, TurnEnd(2)));
        }

        memory.TurnStarted("other-handle", new RememberedConsole(Guid.NewGuid(), 1, null, DateTimeOffset.UtcNow));

        new ConsoleSessionMemory(file).UnsentOf(Handle, id).Count.ShouldBe(1);
    }

    /// <summary>CB-2796: a file that cannot be read yet is not remembered as empty: it is read again on the next call.</summary>
    [Fact]
    public void CB2796_a_memory_file_that_was_unreadable_is_read_again_on_the_next_call()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        new ConsoleSessionMemory(file).TurnStarted(Handle, new RememberedConsole(id, 1, null, DateTimeOffset.UtcNow));
        var reader = new ConsoleSessionMemory(file);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            reader.Get(Handle, DateTimeOffset.UtcNow).ShouldBeNull();
        }

        reader.Get(Handle, DateTimeOffset.UtcNow).ShouldNotBeNull().ConsoleSessionId.ShouldBe(id);
    }

    /// <summary>CB-2796: after a busy file, a read alone writes the end that was held back: nothing changes after a turn's end.</summary>
    [Fact]
    public void CB2796_an_end_held_back_by_a_busy_file_is_written_by_a_read_alone()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var memory = new ConsoleSessionMemory(file);
        memory.TurnStarted(Handle, new RememberedConsole(id, 1, null, DateTimeOffset.UtcNow));
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            memory.EndQueued(Handle, id, TurnEnd(2));
        }

        memory.UnsentOf(Handle, id).Count.ShouldBe(1);
        new ConsoleSessionMemory(file).UnsentOf(Handle, id).Count.ShouldBe(1);
    }

    /// <summary>CB-2796: a console changed while the file was unreadable keeps the ends the file already holds for it.</summary>
    [Fact]
    public void CB2796_a_console_changed_while_the_file_was_unreadable_keeps_the_end_the_file_holds()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var first = new ConsoleSessionMemory(file);
        first.TurnStarted(Handle, new RememberedConsole(id, 1, null, DateTimeOffset.UtcNow));
        first.EndQueued(Handle, id, TurnEnd(2));

        var later = new ConsoleSessionMemory(file);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            later.TurnStarted(Handle, new RememberedConsole(id, 3, null, DateTimeOffset.UtcNow, TurnOpen: true));
        }

        later.UnsentOf(Handle, id).Select(e => e.Sequence).ShouldBe([2L]);
        var reread = new ConsoleSessionMemory(file).Get(Handle, DateTimeOffset.UtcNow).ShouldNotBeNull();
        reread.LastSequence.ShouldBe(3);
        reread.TurnOpen.ShouldBeTrue();
        new ConsoleSessionMemory(file).UnsentOf(Handle, id).Select(e => e.Sequence).ShouldBe([2L]);
    }

    /// <summary>CB-2796: an entry another agent writes while the file was unreadable is kept, beside the merged console.</summary>
    [Fact]
    public void CB2796_an_entry_another_agent_writes_meanwhile_is_kept_beside_the_merged_console()
    {
        var file = MemoryFile();
        var id = Guid.NewGuid();
        var first = new ConsoleSessionMemory(file);
        first.TurnStarted(Handle, new RememberedConsole(id, 1, null, DateTimeOffset.UtcNow));
        first.EndQueued(Handle, id, TurnEnd(2));

        var later = new ConsoleSessionMemory(file);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            later.TurnStarted(Handle, new RememberedConsole(id, 3, null, DateTimeOffset.UtcNow, TurnOpen: true));
        }

        new ConsoleSessionMemory(file).TurnStarted("other-agent", new RememberedConsole(Guid.NewGuid(), 1, null, DateTimeOffset.UtcNow));

        later.UnsentOf(Handle, id).Count.ShouldBe(1);
        var reread = new ConsoleSessionMemory(file);
        reread.Get("other-agent", DateTimeOffset.UtcNow).ShouldNotBeNull();
        reread.UnsentOf(Handle, id).Select(e => e.Sequence).ShouldBe([2L]);
    }

    [Fact]
    public async Task CB2525_a_turn_that_still_runs_after_a_connection_loss_is_not_reported_lost()
    {
        var file = MemoryFile();
        var (h, manager, _) = Client(file, waitForCancel: true);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.StartAsync(TestContext.Current.CancellationToken);
        await manager.OpenAsync(Handle, id);
        await manager.PromptAsync(Handle, id, "a long one", "po");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.started"));

        h.Api.ConsoleUploadFault = Away;
        await manager.DequeueAsync(Handle, TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        h.Api.ConsoleUploadFault = null;

        manager.IsTurnRunning(Handle).ShouldBeTrue();
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "session.lost" || e.Kind == "turn.ended");
        await manager.CancelAsync(Handle, TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "session.lost");
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2525_an_end_the_board_refuses_is_given_up_and_not_sent_again()
    {
        var file = MemoryFile();
        var (h, manager, _) = Client(file);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.started"));

        h.Api.ConsoleUploadFault = new ServerApiException(404, "no agent claude-web-1");
        await manager.PromptAsync(Handle, id, "hello", "po");

        await HostHarness.Eventually(() => h.Api.FailedConsoleUploads > 0 && LeftIn(file).Count == 0);
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2525_a_client_stopped_in_a_turn_leaves_nothing_to_report()
    {
        var file = MemoryFile();
        var (h, manager, _) = Client(file, waitForCancel: true);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await manager.PromptAsync(Handle, id, "a long one", "po");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.started"));

        await manager.StopAsync(CancellationToken.None);

        Uploaded(h.Api).Select(e => e.Kind).ShouldContain("session.closed");
        LeftIn(file).ShouldBeEmpty();
    }

    [Fact]
    public void CB2525_each_project_of_the_client_has_a_memory_file_of_its_own()
    {
        ConsoleSessionMemory.FileOf(null).ShouldBe(ConsoleSessionMemory.FileName);
        ConsoleSessionMemory.FileOf("abc-1").ShouldBe("console-sessions.abc-1.json");
        ConsoleSessionMemory.FileOf("a/../b").ShouldBe("console-sessions.a----b.json");
    }

    #endregion

    #region CB-2727: answer chunks are kept while the client runs, even over a long connection loss

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CB2727_every_piece_of_an_answer_survives_a_long_connection_loss(bool timesOut)
    {
        var file = MemoryFile();
        var (h, manager, acp) = Client(file, waitForCancel: true);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await manager.PromptAsync(Handle, id, "count words", "po");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "user_prompt"));

        // Cut the connection before the first answer piece; the batch holds only that piece (no end event).
        h.Api.ConsoleUploadFault = timesOut ? NoAnswer : Away;
        acp.Session!.Raise("assistant_message_chunk", new { text = "word1 " });
        // Far past the old 8 tries (about 30 s) that used to drop non-end batches.
        await HostHarness.Eventually(() => h.Api.FailedConsoleUploads > 20);

        // Later pieces arrive while the connection is still down.
        acp.Session.Raise("assistant_message_chunk", new { text = "word2 " });
        acp.Session.Raise("assistant_message_chunk", new { text = "word3" });
        await HostHarness.Eventually(() => h.Api.FailedConsoleUploads > 40);

        // Connection returns and the turn finishes: every piece must arrive, in order, once.
        h.Api.ConsoleUploadFault = null;
        await manager.CancelAsync(Handle, TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));

        var all = Uploaded(h.Api);
        var chunks = all.Where(e => e.Kind == "assistant_message_chunk").ToList();
        chunks.Select(e => e.Data.GetProperty("text").GetString()).ShouldBe(["word1 ", "word2 ", "word3"]);
        all.Select(e => e.Sequence).ShouldBe(Enumerable.Range(1, all.Count).Select(i => (long)i));
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2727_a_refused_answer_batch_is_given_up_so_later_events_still_flow()
    {
        var file = MemoryFile();
        var (h, manager, acp) = Client(file, waitForCancel: true);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await manager.PromptAsync(Handle, id, "count words", "po");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "user_prompt"));

        h.Api.ConsoleUploadFault = new ServerApiException(400, "bad event");
        h.Api.ConsoleUploadFaultWhen = r => r.Events.Any(e => e.Kind == "assistant_message_chunk");
        acp.Session!.Raise("assistant_message_chunk", new { text = "bad" });
        await HostHarness.Eventually(() => h.Api.FailedConsoleUploads > 0);

        acp.Session.Raise("tool_call", new { toolCallId = "t1", name = "Bash", status = "completed" });
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "tool_call"));

        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "assistant_message_chunk");
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2727_a_503_outage_longer_than_eight_tries_loses_nothing()
    {
        var file = MemoryFile();
        var (h, manager, acp) = Client(file, waitForCancel: true);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await manager.PromptAsync(Handle, id, "count words", "po");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.started"));

        h.Api.ConsoleUploadFault = new ServerApiException(503, "service unavailable");
        acp.Session!.Raise("assistant_message_chunk", new { text = "word1 " });
        await HostHarness.Eventually(() => h.Api.FailedConsoleUploads > 20);
        acp.Session.Raise("assistant_message_chunk", new { text = "word2" });

        h.Api.ConsoleUploadFault = null;
        await manager.CancelAsync(Handle, TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));

        var all = Uploaded(h.Api);
        all.Where(e => e.Kind == "assistant_message_chunk").Select(e => e.Data.GetProperty("text").GetString())
            .ShouldBe(["word1 ", "word2"]);
        all.Select(e => e.Sequence).ShouldBe(Enumerable.Range(1, all.Count).Select(i => (long)i));
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2727_a_persistent_500_on_one_event_splits_the_batch_and_does_not_block_later_events()
    {
        var file = MemoryFile();
        var (h, manager, acp) = Client(file, waitForCancel: true);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await manager.PromptAsync(Handle, id, "count words", "po");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.started"));

        h.Api.ConsoleUploadFault = new ServerApiException(500, "22P05 unsupported Unicode escape sequence");
        h.Api.ConsoleUploadFaultWhen = r => r.Events.Any(e =>
            e.Kind == "assistant_message_chunk" && e.Data.TryGetProperty("text", out var t) && t.GetString() == "bad");
        acp.Session!.Raise("assistant_message_chunk", new { text = "good1" });
        acp.Session.Raise("assistant_message_chunk", new { text = "bad" });
        acp.Session.Raise("assistant_message_chunk", new { text = "good2" });
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e =>
            e.Kind == "assistant_message_chunk" && e.Data.TryGetProperty("text", out var t) && t.GetString() == "good2"));

        acp.Session.Raise("tool_call", new { toolCallId = "t1", name = "Bash", status = "completed" });
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "tool_call"));

        Uploaded(h.Api).Where(e => e.Kind == "assistant_message_chunk").Select(e => e.Data.GetProperty("text").GetString())
            .ShouldBe(["good1", "good2"]);
        h.Api.FailedConsoleUploads.ShouldBeGreaterThanOrEqualTo(8);
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2727_a_short_500_outage_retries_and_loses_nothing()
    {
        var file = MemoryFile();
        var (h, manager, acp) = Client(file, waitForCancel: true);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await manager.PromptAsync(Handle, id, "count words", "po");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.started"));

        var remaining = 3;
        h.Api.ConsoleUploadFault = new ServerApiException(500, "database restarting");
        h.Api.ConsoleUploadFaultWhen = _ => Interlocked.Decrement(ref remaining) >= 0;
        acp.Session!.Raise("assistant_message_chunk", new { text = "survived" });
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "assistant_message_chunk"));

        Uploaded(h.Api).Where(e => e.Kind == "assistant_message_chunk").Select(e => e.Data.GetProperty("text").GetString())
            .ShouldBe(["survived"]);
        h.Api.FailedConsoleUploads.ShouldBe(3);
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB2727_stopping_the_client_gives_a_waiting_batch_one_last_try()
    {
        var file = MemoryFile();
        var (h, manager, acp) = Client(file, waitForCancel: true);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await manager.PromptAsync(Handle, id, "count words", "po");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.started"));

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.UploadRetryDelay = _ =>
        {
            waiting.TrySetResult();
            return TimeSpan.FromSeconds(30);
        };
        h.Api.ConsoleUploadFault = Away;
        acp.Session!.Raise("assistant_message_chunk", new { text = "last-chunk" });
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // The board is back while the batch sits in its backoff delay; stopping gives it one last try right away.
        h.Api.ConsoleUploadFault = null;
        await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Uploaded(h.Api).Where(e => e.Kind == "assistant_message_chunk").Select(e => e.Data.GetProperty("text").GetString())
            .ShouldBe(["last-chunk"]);
        Uploaded(h.Api).Select(e => e.Kind).ShouldContain("session.closed");
    }

    [Fact]
    public async Task CB2727_a_persistent_500_keeps_the_end_of_a_turn_until_the_board_is_back()
    {
        var file = MemoryFile();
        var (h, manager, _) = Client(file);
        using var host = h;
        var id = Guid.NewGuid();
        await manager.OpenAsync(Handle, id);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.started"));

        var singleEndAttempts = 0;
        h.Api.ConsoleUploadFault = new ServerApiException(500, "database unavailable");
        h.Api.ConsoleUploadFaultWhen = r =>
        {
            if (r.Events.Count == 1 && r.Events[0].Kind == "turn.ended") Interlocked.Increment(ref singleEndAttempts);
            return true;
        };
        await manager.PromptAsync(Handle, id, "hello", "po");
        // Past the 8 whole-batch tries plus the one-by-one split, turn.ended is still retried on its own and stays remembered.
        await HostHarness.Eventually(() => Volatile.Read(ref singleEndAttempts) >= 5 && h.Api.FailedConsoleUploads > 20);

        new ConsoleSessionMemory(file).UnsentOf(Handle, id).Select(e => e.Kind).ShouldBe(["turn.ended"]);
        h.Api.ConsoleUploadFault = null;
        h.Api.ConsoleUploadFaultWhen = null;

        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        await HostHarness.Eventually(() => new ConsoleSessionMemory(file).UnsentOf(Handle, id).Count == 0);
        Uploaded(h.Api).Count(e => e.Kind == "turn.ended").ShouldBe(1);
        await manager.StopAsync(CancellationToken.None);
    }

    #endregion

    #region Recovery: a lost ACP session reopens and resumes

    [Fact]
    public async Task A_session_whose_agent_exits_is_dropped_and_the_next_prompt_resumes_the_conversation()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        var first = acp.Session!;
        var firstToken = TokenOf(acp);

        first.Die("the agent exited");

        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.lost"));
        first.Disposed.ShouldBeTrue();
        h.LocalTokens.TryResolve(firstToken, out _).ShouldBeFalse();
        Uploaded(h.Api).Single(e => e.Kind == "session.lost").Data.GetProperty("reason").GetString().ShouldBe("the agent exited");

        (await manager.PromptAsync(Handle, null, "still there?", "po")).Status.ShouldBe("done");

        await HostHarness.Eventually(() => acp.Session != first && acp.Session!.Prompts.Count == 1);
        acp.Resumes.ShouldBe([null, "s1"]);
        acp.Session!.SessionId.ShouldBe("s1");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.reopening"));
        Uploaded(h.Api).Single(e => e.Kind == "session.reopening").Data.GetProperty("after").GetString().ShouldBe("the agent exited");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.reconnected"));
        var reconnected = Uploaded(h.Api).Single(e => e.Kind == "session.reconnected");
        reconnected.Data.GetProperty("resumed").GetBoolean().ShouldBeTrue();
        reconnected.Data.GetProperty("after").GetString().ShouldBe("the agent exited");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB3801_a_program_that_dies_during_a_board_message_in_the_live_session_gets_the_message_again()
    {
        var (h, manager, acp) = Make(waitForCancel: true);
        using var host = h;
        h.Api.Claims.Enqueue(FakeServerApi.Batch("fp-1", null, 7));
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", null);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        var wake = await h.Host.WakeAsync(Handle, "push");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        await acp.Session!.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        h.Clock.Advance(TimeSpan.FromMinutes(2));

        acp.Session.DieInTurn("the agent exited");

        var run = await wake.Run!;
        run.Result.ShouldBe(RunResults.Error, "it was recorded as a good run before");
        run.Error!.ShouldContain("the agent exited");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.lost"));
        h.Clock.Advance(AgentHost.DiedRetryPause);

        // The dead session takes no wake, so the run goes on by itself, with the message.
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.Spec.StdIn!.ShouldContain("#7");
        h.Runner.Last.ExitWith(0);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_dead_session_takes_no_wake()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");

        acp.Session!.Die("the agent exited");

        manager.TryCreateWakeProcess(Handle, "wake", TimeSpan.FromMinutes(5)).ShouldBeNull();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task Reopening_the_same_console_after_a_loss_keeps_it_and_resumes()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        var id = Guid.NewGuid();
        (await manager.OpenAsync(Handle, id)).Status.ShouldBe("done");
        acp.Session!.Die("the agent exited");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.lost"));

        var again = await manager.OpenAsync(Handle, id);

        again.Detail.ShouldBe("console session reopened");
        acp.Resumes.ShouldBe([null, "s1"]);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task A_transient_open_failure_is_tried_once_more()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        acp.FailOpens.Enqueue(AcpFailure.Timeout);

        var opening = manager.OpenAsync(Handle, Guid.NewGuid());
        await HostHarness.Eventually(() => { lock (acp.Opens) return acp.Opens.Count == 1; });
        while (!opening.IsCompleted)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        (await opening).Status.ShouldBe("done");
        acp.Opens.Count.ShouldBe(2);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.retrying"));
        var retrying = Uploaded(h.Api).Single(e => e.Kind == "session.retrying").Data;
        retrying.GetProperty("failure").GetString().ShouldBe("Timeout");
        retrying.GetProperty("attempt").GetInt32().ShouldBe(2);
        retrying.GetProperty("of").GetInt32().ShouldBe(2);
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task An_agent_that_is_not_installed_is_not_tried_again()
    {
        var (h, manager, acp) = Make();
        using var host = h;
        acp.FailOpens.Enqueue(AcpFailure.NotInstalled);

        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("failed");

        acp.Opens.Count.ShouldBe(1);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.closed"));
        var events = Uploaded(h.Api);
        events.Single(e => e.Kind == "session.open_failed").Data.GetProperty("failure").GetString().ShouldBe("NotInstalled");
        events.ShouldNotContain(e => e.Kind == "error", "a failed open is its own event, not a generic error");
        events.Single(e => e.Kind == "session.closed").Data.GetProperty("code").GetString().ShouldBe("open_failed");
    }

    [Theory]
    [InlineData("replaced by a new session", "replaced")]
    [InlineData("client stopped", "client_stopped")]
    [InlineData("could not open", "open_failed")]
    [InlineData("closed from the board", "board")]
    [InlineData("something new", "other")]
    public void Every_close_reason_has_a_stable_code_for_the_page(string reason, string code) =>
        ConsoleSessionManager.CloseCode(reason).ShouldBe(code);

    #endregion

    private sealed class FakeKiloAttach : IKiloServeAttach
    {
        public List<string> Handles { get; } = [];

        public FakeSession? Session { get; set; }

        public string? Refused { get; set; }

        public string Conversation { get; set; } = "ses_live";

        public string? Title { get; set; } = "Live Kilo work";

        public DateTimeOffset? UpdatedAt { get; set; } = new(2026, 12, 19, 4, 30, 0, TimeSpan.Zero);

        public Task<KiloAttachResult> AttachAsync(string handle, CancellationToken ct = default)
        {
            Handles.Add(handle);
            if (Refused is not null) return Task.FromResult(KiloAttachResult.Refuse(Refused));
            Session ??= new FakeSession(false, Conversation) { Resumed = true };
            return Task.FromResult(KiloAttachResult.Attached(Session, Conversation, Title, UpdatedAt));
        }
    }

    private static (HostHarness H, ConsoleSessionManager Manager, FakeAcp Acp, FakeKiloAttach Kilo) MakeAttach(
        string? refused = null, ConsoleSessionMemory? memory = null)
    {
        var dir = Directory.CreateTempSubdirectory("cb2080-");
        var acp = new FakeAcp();
        var h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir.FullName, Acp = "fake-acp" });
        h.AddAgent(Handle, app: "kilo-code");
        var kilo = new FakeKiloAttach { Refused = refused };
        var manager = new ConsoleSessionManager(acp, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock, memory, kilo);
        h.Host.AttachConsole(manager);
        return (h, manager, acp, kilo);
    }

    [Fact]
    public async Task CB2080_attach_uses_the_live_kilo_session_without_opening_an_acp_process()
    {
        var (h, manager, acp, kilo) = MakeAttach();
        using var host = h;
        var sessionId = Guid.NewGuid();

        var attached = await manager.AttachAsync(Handle, sessionId);

        attached.Status.ShouldBe("done", attached.Detail);
        kilo.Handles.ShouldBe([Handle]);
        acp.Opens.ShouldBeEmpty("a real attach never starts a second agent process");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.attached"));
        var attachedEvent = Uploaded(h.Api).Single(e => e.Kind == "session.attached");
        attachedEvent.Data.GetProperty("mode").GetString().ShouldBe("existing");
        attachedEvent.Data.GetProperty("app").GetString().ShouldBe("kilo-code");
        attachedEvent.Data.GetProperty("conversation").GetString().ShouldBe("ses_live");
        attachedEvent.Data.GetProperty("title").GetString().ShouldBe("Live Kilo work");
        attachedEvent.Data.GetProperty("updatedAt").GetString().ShouldStartWith("2026-12-19T04:30:00");
        attachedEvent.Data.GetProperty("acp").GetString().ShouldBe("kilo serve");
        var models = Uploaded(h.Api).Single(e => e.Kind == "session.models");
        models.Data.GetProperty("via").ValueKind.ShouldBe(JsonValueKind.Null, "kilo serve attach offers no ACP model switch");

        // The attached live session takes prompts and streams its updates; the agent is never started over ACP.
        (await manager.PromptAsync(Handle, sessionId, "continue", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => kilo.Session is not null && kilo.Session.Prompts.Count == 1);
        kilo.Session!.Prompts.ShouldHaveSingleItem().ShouldBe("continue");
        kilo.Session.Raise("assistant_message_chunk", new { messageId = "m1", text = "working" });
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "assistant_message_chunk"));
        acp.Opens.ShouldBeEmpty();
        (await manager.CloseAsync(Handle, "detach")).Status.ShouldBe("done");
        kilo.Session.Disposed.ShouldBeTrue();
        acp.Opens.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB2080_reattaching_the_same_console_session_keeps_its_running_turn()
    {
        var (h, manager, acp, kilo) = MakeAttach();
        using var host = h;
        kilo.Session = new FakeSession(true, kilo.Conversation) { Resumed = true };
        var sessionId = Guid.NewGuid();
        (await manager.AttachAsync(Handle, sessionId)).Status.ShouldBe("done");
        (await manager.PromptAsync(Handle, sessionId, "long work", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.started"));

        var again = await manager.AttachAsync(Handle, sessionId);

        again.Status.ShouldBe("done");
        again.Detail.ShouldBe("the console session is already open");
        kilo.Handles.ShouldBe([Handle], "the same live console session is not attached twice");
        kilo.Session.Disposed.ShouldBeFalse("reattaching does not close the running session");
        manager.IsTurnRunning(Handle).ShouldBeTrue();
        Uploaded(h.Api).Count(e => e.Kind == "session.attached").ShouldBe(1);
        (await manager.CancelAsync(Handle)).Status.ShouldBe("done");
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB2080_attaching_after_the_device_forgot_the_console_continues_after_the_board_sequence()
    {
        var memory = new ConsoleSessionMemory(null);
        var (h, manager, acp, _) = MakeAttach(memory: memory);
        using var host = h;
        var sessionId = Guid.NewGuid();
        memory.Get(Handle, h.Clock.GetUtcNow()).ShouldBeNull();

        var attached = await manager.AttachAsync(Handle, sessionId, boardSequence: 4);

        attached.Status.ShouldBe("done", attached.Detail);
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.attached"));
        Uploaded(h.Api).Min(e => e.Sequence).ShouldBe(4 + ConsoleSessionManager.AdoptSequenceGap + 1,
            "without a remembered console the device starts past the board's stored tail");
        (await manager.PromptAsync(Handle, sessionId, "continue", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "user_prompt"));
        Uploaded(h.Api).Last(e => e.Kind == "user_prompt").Sequence.ShouldBeGreaterThan(4 + ConsoleSessionManager.AdoptSequenceGap);
        acp.Opens.ShouldBeEmpty();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB2080_a_prompt_on_the_attached_console_reaches_the_live_session_and_is_not_queued_behind_the_window()
    {
        var (h, manager, acp, kilo) = MakeAttach();
        using var host = h;
        // The person's Kilo window is attached to the board by hand (board MCP): CB-1943 queues prompts behind such a
        // session, but this console IS attached to that live session, so it prompts it directly.
        await h.Host.AttachAsync(Handle, 4242, via: AttachVia.Mcp, command: "coordboard-client mcp " + Handle);
        var sessionId = Guid.NewGuid();
        (await manager.AttachAsync(Handle, sessionId)).Status.ShouldBe("done");

        var queued = await manager.PromptAsync(Handle, sessionId, "continue in the window's conversation", "alice");

        queued.Status.ShouldBe("done");
        queued.Detail.ShouldBe("started");
        await HostHarness.Eventually(() => kilo.Session is not null && kilo.Session.Prompts.Count == 1);
        kilo.Session!.Prompts.ShouldHaveSingleItem().ShouldBe("continue in the window's conversation");
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "prompt.queued");
        acp.Opens.ShouldBeEmpty();
        await manager.CloseAsync(Handle, "test");
    }

    [Fact]
    public async Task CB2080_attach_refused_plainly_when_no_live_kilo_session_exists_and_opens_nothing()
    {
        const string reason = "no live Kilo session is registered for @claude-web-1: only an agent running under kilo serve can be attached without starting a second agent process";
        var (h, manager, acp, _) = MakeAttach(refused: reason);
        using var host = h;
        var sessionId = Guid.NewGuid();

        var result = await manager.AttachAsync(Handle, sessionId);

        result.Status.ShouldBe("refused");
        result.Detail.ShouldBe(reason);
        acp.Opens.ShouldBeEmpty();
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "attach.refused"));
        var refused = Uploaded(h.Api).Single(e => e.Kind == "attach.refused");
        refused.Data.GetProperty("reason").GetString().ShouldBe(reason);
        refused.Data.GetProperty("app").GetString().ShouldBe("kilo-code");
        h.Api.ConsoleUploads.ShouldAllBe(u => u.Session == sessionId);
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "session.attached");
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "session.started");
        Uploaded(h.Api).ShouldNotContain(e => e.Kind == "session.closed", "a refusal leaves no console session to close");
        manager.IsTurnRunning(Handle).ShouldBeFalse();
    }

    [Fact]
    public async Task CB2080_stop_on_the_attached_console_cancels_the_live_turn_and_closing_leaves_it_running()
    {
        var (h, manager, acp, kilo) = MakeAttach();
        using var host = h;
        kilo.Session = new FakeSession(waitForCancel: true, kilo.Conversation) { Resumed = true };

        (await manager.AttachAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        (await manager.PromptAsync(Handle, null, "long work", "alice")).Status.ShouldBe("done");
        await kilo.Session.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));

        (await manager.CancelAsync(Handle)).Status.ShouldBe("done");
        kilo.Session.Cancelled.ShouldBeTrue();
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "turn.ended"));
        kilo.Session.Disposed.ShouldBeFalse("Stop ends the turn, not the attachment");
        acp.Opens.ShouldBeEmpty();
        await manager.CloseAsync(Handle, "detach");
        acp.Opens.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB2080_an_attached_session_that_ends_never_opens_a_second_agent_process()
    {
        var (h, manager, acp, kilo) = MakeAttach();
        using var host = h;

        (await manager.AttachAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        kilo.Session!.Die("the Kilo session on port 47800 can't be reached");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "session.lost"));
        var lost = Uploaded(h.Api).Single(e => e.Kind == "session.lost");
        lost.Data.GetProperty("reopens").GetBoolean().ShouldBeFalse("an attached session is never replaced by a spawned one");
        (lost.Data.GetProperty("reason").GetString() ?? "").ShouldContain("can't be reached");

        (await manager.PromptAsync(Handle, null, "after the window closed", "alice")).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Uploaded(h.Api).Any(e => e.Kind == "error"));
        (Uploaded(h.Api).Single(e => e.Kind == "error").Data.GetProperty("message").GetString() ?? "").ShouldContain("open a new console session");
        acp.Opens.ShouldBeEmpty("the console must not spawn an agent in place of the person's window");
        await manager.CloseAsync(Handle, "test");
    }

    internal sealed class FakeAcp : IAcpSessionClient
    {
        public AcpModels? Models { get; init; }

        public string? RefuseModel { get; init; }

        public AcpModes? Modes { get; set; }

        /// <summary>CB-4403: its sessions can be opened again with their conversation.</summary>
        public bool CanReopen { get; set; }

        public IReadOnlyList<AcpCommand>? Commands { get; set; }

        public string? RefuseMode { get; init; }

        /// <summary>CB-4402: the only mode <see cref="RefuseMode"/> is for (null: every one).</summary>
        public string? RefusedMode { get; init; }

        public AcpEffort? Effort { get; init; }

        public string? RefuseEffort { get; init; }

        public string? RefusePrompt { get; init; }

        public List<(AcpAgentCommand Command, string Folder, IReadOnlyList<AcpMcpServer> Servers)> Opens { get; } = [];

        public Func<AcpPermissionRequest, CancellationToken, Task<bool>>? Permissions { get; private set; }

        public bool WaitForCancel { get; init; }

        public FakeSession? Session { get; private set; }

        /// <summary>Failures the next opens return, in order (then opens succeed).</summary>
        public Queue<AcpFailure> FailOpens { get; } = new();

        /// <summary>The session each open asked to resume (null: a new one).</summary>
        public List<string?> Resumes { get; } = [];

        /// <summary>CB-1945: it no longer has the conversations it is asked for, and opens new ones.</summary>
        public bool Forgets { get; set; }

        /// <summary>CB-3616: the mode each open asked for (null: the agent's own).</summary>
        public List<string?> AskedModes { get; } = [];

        /// <summary>CB-4520: an open takes until this ends.</summary>
        public Task? SlowOpen { get; set; }

        public async Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default,
            IReadOnlyList<AcpMcpServer>? mcpServers = null, Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null,
            string? mode = null, string? resumeSessionId = null)
        {
            int n;
            lock (Opens)
            {
                Opens.Add((agent, folder, mcpServers ?? []));
                Resumes.Add(resumeSessionId);
                AskedModes.Add(mode);
                n = Opens.Count;
            }

            lock (FailOpens)
            {
                if (FailOpens.TryDequeue(out var failure)) return new AcpOpenResult(null, AcpDelivery.Failed(failure, $"open failed: {failure}"));
            }

            if (SlowOpen is { } slow) await slow;

            Permissions = permissions;
            Session = new FakeSession(WaitForCancel, Forgets || resumeSessionId is null ? $"s{n}" : resumeSessionId) { Models = Models, RefuseModel = RefuseModel, Modes = Modes, Commands = Commands, RefuseMode = RefuseMode, RefusedMode = RefusedMode, CanReopen = CanReopen, Effort = Effort, RefuseEffort = RefuseEffort, Resumed = resumeSessionId is not null && !Forgets, RefusePrompt = RefusePrompt };
            return new AcpOpenResult(Session, null);
        }

        public Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    internal sealed class FakeSession(bool waitForCancel, string id = "s1") : IAcpSession
    {
        private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> Ended => _ended.Task;

        public bool Resumed { get; init; }

        public bool CanReopen { get; init; }

        /// <summary>The agent process ends on its own (crash, exit) with this reason.</summary>
        public void Die(string why) => _ended.TrySetResult(why);

        /// <summary>CB-3801: the same in the middle of a turn, which then fails too, like the real session's.</summary>
        public void DieInTurn(string why)
        {
            _cancelled.TrySetResult(AcpDelivery.Failed(AcpFailure.Eof, why));
            Die(why);
        }

        private readonly TaskCompletionSource _promptSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<AcpDelivery> _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<AcpSessionUpdateEvent>? UpdateReceived;

        public List<string> Prompts { get; } = [];

        public bool Cancelled { get; private set; }

        /// <summary>CB-3484: the agent takes the cancel but never ends its turn.</summary>
        public bool IgnoreCancel { get; set; }

        /// <summary>CB-4048: a prompt doesn't come back when its caller gives up either.</summary>
        public bool Deaf { get; set; }

        public bool Disposed { get; private set; }

        /// <summary>CB-3069: when set, closing the session ends with it.</summary>
        public Exception? DisposeFailure { get; set; }

        /// <summary>CB-1974: what the agent's processes use; null: the system does not tell.</summary>
        public TreeUse? Use { get; set; }

        public TreeUse? Memory() => Use;

        public string SessionId => id;

        public string? Agent => "fake/1.0";

        public bool McpPassed => true;

        public Task PromptSeen => _promptSeen.Task;

        public AcpModels? Models { get; set; }

        public string? RefuseModel { get; init; }

        public string? RefusePrompt { get; init; }

        public List<string> ModelAsks { get; } = [];

        public Task<AcpModelSwitch> SetModelAsync(string modelId, CancellationToken ct = default)
        {
            ModelAsks.Add(modelId);
            if (RefuseModel is not null) return Task.FromResult(AcpModelSwitch.Refused(RefuseModel));
            Models = Models! with { Current = modelId };
            return Task.FromResult(AcpModelSwitch.Switched(modelId));
        }

        public AcpModes? Modes { get; set; }

        public IReadOnlyList<AcpCommand>? Commands { get; set; }

        public string? RefuseMode { get; init; }

        public string? RefusedMode { get; init; }

        public List<string> ModeAsks { get; } = [];

        /// <summary>CB-4520: the agent doesn't answer a mode switch; given up by the caller it is refused, like the real session's.</summary>
        public bool ModeHangs { get; set; }

        public async Task<AcpModeSwitch> SetModeAsync(string modeId, CancellationToken ct = default)
        {
            ModeAsks.Add(modeId);
            if (ModeHangs)
            {
                var given = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var up = ct.Register(() => given.TrySetResult());
                await given.Task;
                return AcpModeSwitch.Refused("session/set_mode cancelled");
            }

            if (RefuseMode is not null && (RefusedMode is null || RefusedMode == modeId)) return AcpModeSwitch.Refused(RefuseMode);
            Modes = Modes! with { Current = modeId };
            return AcpModeSwitch.Switched(modeId);
        }

        public AcpEffort? Effort { get; set; }

        public string? RefuseEffort { get; init; }

        public List<string> EffortAsks { get; } = [];

        public Task<AcpModelSwitch> SetEffortAsync(string value, CancellationToken ct = default)
        {
            EffortAsks.Add(value);
            if (RefuseEffort is not null) return Task.FromResult(AcpModelSwitch.Refused(RefuseEffort));
            Effort = Effort! with { Current = value };
            return Task.FromResult(AcpModelSwitch.Switched(value));
        }

        public bool TakesImages { get; set; }

        public bool TakesFiles { get; set; }

        public List<IReadOnlyList<LocalPromptFile>> PromptedFiles { get; } = [];

        public Task<AcpDelivery> PromptAsync(string text, IReadOnlyList<LocalPromptFile> files, CancellationToken ct = default, TimeSpan? timeout = null)
        {
            lock (Prompts) PromptedFiles.Add(files);
            return PromptAsync(text, ct, timeout);
        }

        public void Raise(string kind, object data) => UpdateReceived?.Invoke(new AcpSessionUpdateEvent(kind, data));

        public async Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null)
        {
            lock (Prompts) Prompts.Add(text);
            _promptSeen.TrySetResult();
            if (RefusePrompt is not null) return AcpDelivery.Failed(AcpFailure.Refused, RefusePrompt);
            if (!waitForCancel) return AcpDelivery.Delivered("end_turn", "fake/1.0");
            using var reg = ct.Register(() => { if (!Deaf) _cancelled.TrySetResult(AcpDelivery.Failed(AcpFailure.Cancelled, "cancelled")); });
            return await _cancelled.Task;
        }

        public Task CancelAsync(CancellationToken ct = default)
        {
            Cancelled = true;
            if (IgnoreCancel) return Task.CompletedTask;
            _cancelled.TrySetResult(AcpDelivery.Delivered("cancelled", "fake/1.0"));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _ended.TrySetResult("the session was closed");
            return DisposeFailure is { } e ? ValueTask.FromException(e) : ValueTask.CompletedTask;
        }
    }
}
