using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1204: a board wake reaches an agent with an <c>acp</c> command over ACP (its run prompt as the turn, the board's MCP
/// with the run's token), and falls back to the headless CLI (MCP) for the same wake when the ACP session can't be opened,
/// telling the board why. An agent without <c>acp</c> runs exactly as before.
/// </summary>
public sealed class AcpWakeTests
{
    private const string Handle = "claude-web-1";

    private static HostHarness Make(FakeAcp acp, string? acpCommand = "claude-agent-acp", string? workDir = null,
        string app = "fake", string? handle = null, string? acpMode = null)
    {
        var dir = workDir ?? Path.GetTempPath();
        var who = handle ?? Handle;
        var h = new HostHarness(cfg => cfg.Agents[who] = new AgentLocalConfig
        {
            WorkDir = dir,
            Acp = acpCommand,
            AcpMode = acpMode,
            AcpEnv = new Dictionary<string, string> { ["CLAUDE_CODE_EXECUTABLE"] = "c:/tools/claude.exe" },
        });
        h.Host.AcpClient = acp;
        h.AddAgent(who, app: app);
        return h;
    }

    [Fact]
    public async Task A_wake_runs_the_turn_over_ACP_with_the_boards_MCP_and_starts_no_CLI()
    {
        var acp = new FakeAcp();
        using var h = Make(acp);

        var wake = await h.Host.WakeAsync(Handle, "test");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        var run = await wake.Run!;

        run.Result.ShouldBe(RunResults.Ok);
        h.Runner.Started.ShouldBeEmpty("the turn went over ACP: no headless CLI");
        var open = acp.Opens.ShouldHaveSingleItem();
        open.Command.Executable.ShouldBe("claude-agent-acp");
        open.Command.Environment!["CLAUDE_CODE_EXECUTABLE"].ShouldBe("c:/tools/claude.exe");
        var board = open.Servers.ShouldHaveSingleItem();
        board.Url.ShouldBe(h.Host.McpUrl);
        board.Headers["Authorization"].ShouldStartWith("Bearer ");
        acp.Session!.Prompts.ShouldHaveSingleItem().ShouldContain(Handle, Case.Insensitive, "the run prompt is the turn");
        acp.Session.Disposed.ShouldBeTrue("the agent's process ends with the turn");
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "board_status");
    }

    [Theory]
    [InlineData(AcpFailure.NotInstalled)]
    [InlineData(AcpFailure.Handshake)]
    [InlineData(AcpFailure.Timeout)]
    public async Task An_ACP_session_that_cannot_open_falls_back_to_the_CLI_for_the_same_wake_and_tells_the_board(AcpFailure failure)
    {
        var acp = new FakeAcp { OpenFailure = AcpDelivery.Failed(failure, "it did not open") };
        using var h = Make(acp);

        var wake = await h.Host.WakeAsync(Handle, "test");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.ExitWith(0);
        var run = await wake.Run!;
        run.Result.ShouldBe(RunResults.Ok);
        var owner = h.Runner.Last.Spec.Owner.ShouldNotBeNull("CB-3303: the CLI's process is written down for a client that starts later");
        (owner.Handle, owner.RunId).ShouldBe((Handle, run.RunId));

        acp.Opens.Count.ShouldBe(1);
        await HostHarness.Eventually(() => StatusTexts(h).Any());
        StatusTexts(h).ShouldHaveSingleItem().ShouldBe($"ACP wake failed ({failure}): it did not open; this wake runs over MCP (headless CLI)");
        h.AgentTokens.TokenCalls.ShouldContain((Handle, run.SessionId));
        h.AgentTokens.TokenCalls.ShouldNotContain(c => c.SessionId == Guid.Empty);
        var statusBearer = BearerFor(h, "board_status");
        statusBearer.ShouldStartWith($"agent-jwt-{Handle}-");
        statusBearer.ShouldNotStartWith("cbl_");
    }

    [Fact]
    public async Task A_turn_that_fails_over_ACP_ends_the_run_as_an_error_and_is_reported()
    {
        var acp = new FakeAcp { PromptResult = AcpDelivery.Failed(AcpFailure.Eof, "the agent exited", "fake/1.0") };
        using var h = Make(acp);

        var wake = await h.Host.WakeAsync(Handle, "test");
        var run = await wake.Run!;

        run.Result.ShouldBe(RunResults.Error);
        h.Runner.Started.ShouldBeEmpty();
        await HostHarness.Eventually(() => StatusTexts(h).Any());
        StatusTexts(h).ShouldHaveSingleItem().ShouldStartWith("ACP turn failed (Eof): the agent exited");
        h.AgentTokens.TokenCalls.ShouldContain((Handle, run.SessionId));
        h.AgentTokens.TokenCalls.ShouldNotContain(c => c.SessionId == Guid.Empty);
        var statusBearer = BearerFor(h, "board_status");
        statusBearer.ShouldStartWith($"agent-jwt-{Handle}-");
        statusBearer.ShouldNotStartWith("cbl_");
    }

    [Fact]
    public async Task Stopping_an_ACP_run_cancels_the_session()
    {
        var acp = new FakeAcp { PromptWaitsForCancel = true };
        using var h = Make(acp);

        var wake = await h.Host.WakeAsync(Handle, "test");
        await HostHarness.Eventually(() => acp.Session?.Prompts.Count == 1);
        h.Host.StopAll("test stop");
        var run = await wake.Run!;

        run.Result.ShouldBe(RunResults.Killed);
        acp.Session!.Cancelled.ShouldBeTrue("the polite stop is session/cancel");
        acp.Session.Disposed.ShouldBeTrue();
        h.Api.ToolCalls.ShouldNotContain(c => c.Tool == "board_status", "a stop is not an ACP failure");
    }

    [Theory]
    [InlineData("{\"behavior\":\"allow\",\"updatedInput\":{}}", true)]
    [InlineData("{\"behavior\":\"deny\",\"message\":\"refused by the PO\"}", false)]
    [InlineData("approval_request: ok", false)]
    public async Task A_permission_request_in_a_wake_turn_asks_the_boards_acp_permission_tool_as_the_agent(string answer, bool allowed)
    {
        var acp = new FakeAcp();
        using var h = Make(acp);
        h.Api.ToolAnswer = (tool, _) => tool == "acp_permission_request" ? answer : $"{tool}: ok";
        var wake = await h.Host.WakeAsync(Handle, "test");
        var run = await wake.Run!;

        var result = await acp.Permissions!(new AcpPermissionRequest("Edit", "Edit README.md", """{"toolCallId":"t1","kind":"edit","content":"secret"}"""), CancellationToken.None);

        result.ShouldBe(allowed);
        h.AgentTokens.TokenCalls.ShouldContain((Handle, run.SessionId));
        h.AgentTokens.TokenCalls.ShouldNotContain(c => c.SessionId == Guid.Empty);
        var approvalBearer = BearerFor(h, "acp_permission_request");
        approvalBearer.ShouldStartWith($"agent-jwt-{Handle}-");
        approvalBearer.ShouldNotStartWith("cbl_");
        (string Tool, object Args) call;
        lock (h.Api.ToolCalls) call = h.Api.ToolCalls.Single(c => c.Tool == "acp_permission_request");
        var args = JsonSerializer.SerializeToElement(call.Args);
        args.GetProperty("tool_name").GetString().ShouldBe("Edit");
        args.GetProperty("title").GetString().ShouldBe("Edit README.md");
        args.GetProperty("tool_kind").GetString().ShouldBe("edit");
        args.GetProperty("risk").GetString().ShouldBe("medium");
        args.TryGetProperty("allow_session", out _).ShouldBeFalse("a wake turn has no console session to scope Allow for session to");
        args.GetProperty("input_preview").GetString()!.ShouldContain("\"kind\": \"edit\"");
        args.TryGetProperty("input_length", out _).ShouldBeFalse("a board from before CB-3631 refuses an argument it doesn't know");
    }

    [Fact]
    public async Task CB3631_a_wake_turn_sends_no_secret_in_the_title()
    {
        var acp = new FakeAcp();
        using var h = Make(acp);
        h.Api.ToolAnswer = (tool, _) => $"{tool}: ok";
        var wake = await h.Host.WakeAsync(Handle, "test");
        await wake.Run!;
        const string command = "export MY_PASSWORD=quokka-7 && echo done";

        await acp.Permissions!(new AcpPermissionRequest(null, command, JsonSerializer.Serialize(new { kind = "execute", title = command, rawInput = new { command } })), CancellationToken.None);

        (string Tool, object Args) call;
        lock (h.Api.ToolCalls) call = h.Api.ToolCalls.Single(c => c.Tool == "acp_permission_request");
        var args = JsonSerializer.SerializeToElement(call.Args);
        args.GetProperty("title").GetString().ShouldBe("export MY_PASSWORD=[REDACTED] && echo done");
        args.GetRawText().ShouldNotContain("quokka");
    }

    [Fact]
    public async Task CB3631_a_wake_turn_tells_the_board_the_length_of_a_long_command()
    {
        var acp = new FakeAcp();
        using var h = Make(acp);
        h.Api.ToolAnswer = (tool, _) => $"{tool}: ok";
        var wake = await h.Host.WakeAsync(Handle, "test");
        await wake.Run!;

        await acp.Permissions!(new AcpPermissionRequest("Bash", "Run it", new string('a', ConsoleSessionManager.PermissionPreviewMax + 5)), CancellationToken.None);

        (string Tool, object Args) call;
        lock (h.Api.ToolCalls) call = h.Api.ToolCalls.Single(c => c.Tool == "acp_permission_request");
        var args = JsonSerializer.SerializeToElement(call.Args);
        args.GetProperty("input_preview").GetString()!.Length.ShouldBe(ConsoleSessionManager.PermissionPreviewMax);
        args.GetProperty("input_length").GetInt32().ShouldBe(ConsoleSessionManager.PermissionPreviewMax + 5);
    }

    [Fact]
    public async Task An_agent_without_an_ACP_command_runs_the_CLI_as_before()
    {
        var acp = new FakeAcp();
        using var h = Make(acp, acpCommand: null);

        var (wake, process) = await h.StartRunAsync(Handle);
        process.ExitWith(0);
        (await wake.Run!).Result.ShouldBe(RunResults.Ok);

        acp.Opens.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_Goose_agent_without_an_acp_setting_opens_goose_acp_with_mode_approve()
    {
        var acp = new FakeAcp();
        using var h = Make(acp, acpCommand: null, app: "goose");

        var wake = await h.Host.WakeAsync(Handle, "test");
        var run = await wake.Run!;

        run.Result.ShouldBe(RunResults.Ok);
        h.Runner.Started.ShouldBeEmpty();
        var open = acp.Opens.ShouldHaveSingleItem();
        open.Command.Executable.ShouldBe("goose");
        open.Command.Arguments.ShouldBe(["acp"]);
        open.Mode.ShouldBe("approve");
    }

    [Fact]
    public async Task An_explicit_Acp_and_AcpMode_win_over_the_Goose_defaults()
    {
        var acp = new FakeAcp();
        using var h = Make(acp, acpCommand: "custom-acp --flag", app: "goose", acpMode: "auto");

        var wake = await h.Host.WakeAsync(Handle, "test");
        (await wake.Run!).Result.ShouldBe(RunResults.Ok);

        var open = acp.Opens.ShouldHaveSingleItem();
        open.Command.Executable.ShouldBe("custom-acp");
        open.Command.Arguments.ShouldBe(["--flag"]);
        open.Mode.ShouldBe("auto");
    }

    [Fact]
    public async Task An_app_without_a_default_ACP_command_runs_the_CLI()
    {
        var acp = new FakeAcp();
        using var h = Make(acp, acpCommand: null, app: "claude-code");

        var (wake, process) = await h.StartRunAsync(Handle);
        process.ExitWith(0);
        (await wake.Run!).Result.ShouldBe(RunResults.Ok);

        acp.Opens.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_required_ACP_mode_that_cannot_be_set_fails_the_wake_instead_of_running_the_unsupervised_CLI()
    {
        var acp = new FakeAcp { OpenFailure = AcpDelivery.Failed(AcpFailure.Handshake, "session/set_mode(approve) refused") };
        using var h = Make(acp, app: "goose", acpMode: "approve");

        var wake = await h.Host.WakeAsync(Handle, "test");
        if (wake.Run is { } run)
        {
            try
            {
                await run;
            }
            catch (InvalidOperationException)
            {
                // the start failure surfaces as the run's exception in some paths; either way no CLI may have started
            }
        }

        h.Runner.Started.ShouldBeEmpty("the headless CLI has no approval routing, so it must not replace an approve-mode turn");
        await HostHarness.Eventually(() => StatusTexts(h).Any());
        StatusTexts(h).ShouldContain(t => t.Contains("ACP mode approve is required", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_next_wake_resumes_the_ACP_session_the_last_one_used_and_a_fresh_wake_does_not()
    {
        var acp = new FakeAcp();
        using var h = Make(acp, app: "goose");

        (await (await h.Host.WakeAsync(Handle, "first")).Run!).Result.ShouldBe(RunResults.Ok);
        (await (await h.Host.WakeAsync(Handle, "second")).Run!).Result.ShouldBe(RunResults.Ok);

        acp.Resumes.Count.ShouldBe(2);
        acp.Resumes[1].ShouldBe("s1", "the first turn's session id is resumed with session/load");
    }

    private static List<string> StatusTexts(HostHarness h)
    {
        lock (h.Api.ToolCalls)
        {
            return [.. h.Api.ToolCalls.Where(c => c.Tool == "board_status")
                .Select(c => JsonSerializer.SerializeToElement(c.Args).GetProperty("text").GetString()!)];
        }
    }

    private static string BearerFor(HostHarness h, string tool)
    {
        lock (h.Api.ToolCalls)
        {
            return h.Api.ToolCallsWithAuth.Single(c => c.Tool == tool).Bearer;
        }
    }

    private sealed class FakeAcp : IAcpSessionClient
    {
        public List<(AcpAgentCommand Command, string Folder, IReadOnlyList<AcpMcpServer> Servers, string? Mode)> Opens { get; } = [];

        public List<string?> Resumes { get; } = [];

        public Func<AcpPermissionRequest, CancellationToken, Task<bool>>? Permissions { get; private set; }

        public AcpDelivery? OpenFailure { get; init; }

        public AcpDelivery PromptResult { get; init; } = AcpDelivery.Delivered("end_turn", "fake/1.0");

        public bool PromptWaitsForCancel { get; init; }

        public FakeSession? Session { get; private set; }

        public Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default, IReadOnlyList<AcpMcpServer>? mcpServers = null,
            Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null, string? resumeSessionId = null)
        {
            lock (Opens) Opens.Add((agent, folder, mcpServers ?? [], mode));
            lock (Resumes) Resumes.Add(resumeSessionId);
            Permissions = permissions;
            if (OpenFailure is not null) return Task.FromResult(new AcpOpenResult(null, OpenFailure));
            Session = new FakeSession(this);
            return Task.FromResult(new AcpOpenResult(Session, null));
        }

        public Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default) =>
            throw new NotSupportedException("a wake opens a session");

        public sealed class FakeSession(FakeAcp owner) : IAcpSession
        {
            private readonly TaskCompletionSource<AcpDelivery> _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public event Action<AcpSessionEvent>? TurnEvent;

            public void Raise(AcpSessionEvent ev) => TurnEvent?.Invoke(ev);

            public List<string> Prompts { get; } = [];

            public bool Cancelled { get; private set; }

            public bool Disposed { get; private set; }

            public string SessionId => "s1";

            public string? Agent => "fake/1.0";

            public bool McpPassed => true;

            public async Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null)
            {
                lock (Prompts) Prompts.Add(text);
                if (!owner.PromptWaitsForCancel) return owner.PromptResult;
                using var reg = ct.Register(() => _cancelled.TrySetResult(AcpDelivery.Failed(AcpFailure.Cancelled, "cancelled")));
                return await _cancelled.Task;
            }

            public Task CancelAsync(CancellationToken ct = default)
            {
                Cancelled = true;
                _cancelled.TrySetResult(AcpDelivery.Delivered("cancelled", "fake/1.0"));
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }
}
