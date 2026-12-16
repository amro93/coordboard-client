using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Proxy;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-499 (sop-v2/03 §4, 05 §5): supervised runs use the board MCP endpoint with the per-task token
/// (no local proxy listener), the prompt tells the agent to call board_ack, and board-ack / board-context
/// CLI helpers serve CLIs without MCP.
/// </summary>
public sealed class BoardHelpersTests
{
    [Fact]
    public async Task Supervised_claude_code_run_uses_board_mcp_endpoint_and_task_token_with_no_local_listener()
    {
        using var harness = new HostHarness(c => c.Agents["claude-web-1"] = new AgentLocalConfig { App = "claude-code", Supervised = true });
        harness.AddAgent("claude-web-1");
        var session = Guid.NewGuid();
        var device = harness.Config.Current.DeviceId!.Value;
        var taskToken = new TaskToken("task-jwt-bim-cb499", 600, "CB-499", 3);
        harness.Api.ClaimFactory = _ => new ClaimResponse(
            [new ClaimedMessage(1, Guid.NewGuid(), "normal", "ba", "Do CB-499", "Spec", "CB-499", false)],
            null, "fp-499", new CurrentCard("CB-499", "Supervised ack", "doing", "Work on CB-499",
                Fence: 3, RunStep: SupervisedDriver.Running, Supervised: true, SupervisorId: device.ToString()), false,
            CardClaimed: true, TaskToken: taskToken);

        var (_, running) = await harness.StartRunAsync("claude-web-1");
        running.Spec.Env["COORDBOARD_MCP_URL"].ShouldBe("https://board.test/mcp?project=BIM");
        running.Spec.Env["COORDBOARD_AGENT_TOKEN"].ShouldBe("task-jwt-bim-cb499");
        running.Spec.Env["COORDBOARD_MCP_URL"].ShouldNotContain("127.0.0.1");

        var idx = running.Spec.Args.ToList().IndexOf("--mcp-config");
        idx.ShouldBeGreaterThan(-1);
        var mcpJson = JsonNode.Parse(running.Spec.Args[idx + 1])!;
        var server = mcpJson["mcpServers"]!["coordboard"]!;
        server["type"]!.GetValue<string>().ShouldBe("http");
        server["url"]!.GetValue<string>().ShouldBe("https://board.test/mcp?project=BIM");
        server["headers"]!["Authorization"]!.GetValue<string>().ShouldBe("Bearer ${COORDBOARD_AGENT_TOKEN}");

        // ClaudeCodeCli (IAgentCli) also emits --mcp-config when COORDBOARD_MCP_URL is set.
        var cliSpec = new ClaudeCodeCli().Build("C:/repo", "PROMPT", session.ToString(), "opus", running.Spec.Env);
        cliSpec.ArgumentList.ShouldContain("--mcp-config");
        cliSpec.Env["COORDBOARD_MCP_URL"].ShouldBe("https://board.test/mcp?project=BIM");

        running.ExitWith(0);
    }

    [Fact]
    public void Kilo_cli_build_does_not_include_mcp_config()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["COORDBOARD_MCP_URL"] = "https://board.test/mcp?project=BIM",
            ["COORDBOARD_AGENT_TOKEN"] = "task-jwt",
        };
        var spec = new KiloCli().Build("C:/repo", "PROMPT", Guid.NewGuid().ToString(), "sonnet", env);
        spec.ArgumentList.ShouldNotContain("--mcp-config");
    }

    [Fact]
    public void PromptBuilder_tells_supervised_run_to_call_board_context_and_board_ack()
    {
        var claim = new ClaimResponse(
            [], null, "fp-1",
            new CurrentCard("CB-499", "Title", "doing", null),
            false, CardClaimed: true,
            TaskToken: new TaskToken("jwt", 600, "CB-499", 1));

        var prompt = PromptBuilder.Build("claude-web-1", "BIM", null, null, claim);
        prompt.ShouldContain("board_context");
        prompt.ShouldContain("board_ack");
        prompt.ShouldContain("coordboard-client board-ack");
    }

    [Fact]
    public async Task Board_ack_and_board_context_cli_helpers_call_board_mcp_endpoint_and_handle_errors()
    {
        var calls = new List<(string? Auth, string Url, string Tool, JsonElement Args)>();
        var handler = new StubHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var p = doc.RootElement.GetProperty("params");
            var tool = p.GetProperty("name").GetString()!;
            var args = p.GetProperty("arguments").Clone();
            calls.Add((req.Headers.Authorization?.ToString(), req.RequestUri!.ToString(), tool, args));

            if (tool == "board_context")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    result = new { isError = false, content = new[] { new { type = "text", text = "CB-499 [doing]: Title" } } },
                });
            }

            if (args.TryGetProperty("summary", out var s) && s.GetString() == "fenced")
            {
                return JsonResponse(HttpStatusCode.Conflict, new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    error = new { code = -32009, message = "fenced: fence 1 is stale" },
                });
            }

            return JsonResponse(HttpStatusCode.OK, new
            {
                jsonrpc = "2.0",
                id = 1,
                result = new { isError = false, content = new[] { new { type = "text", text = "acked CB-499 (done): built and tested" } } },
            });
        });

        using var http = new HttpClient(handler);
        var env = new Dictionary<string, string?>
        {
            ["COORDBOARD_MCP_URL"] = "https://board.test/mcp?project=BIM",
            ["COORDBOARD_AGENT_TOKEN"] = "task-jwt-499",
        };

        var ctxOut = new StringWriter();
        var ctxErr = new StringWriter();
        (await BoardHelpersCommand.ExecuteContextAsync([], ctxOut, ctxErr, http, env)).ShouldBe(0);
        ctxOut.ToString().Trim().ShouldBe("CB-499 [doing]: Title");

        var ackOut = new StringWriter();
        var ackErr = new StringWriter();
        (await BoardHelpersCommand.ExecuteAckAsync(["--outcome", "done", "--summary", "built and tested"], ackOut, ackErr, http, env)).ShouldBe(0);
        ackOut.ToString().Trim().ShouldBe("acked CB-499 (done): built and tested");

        // 409 fenced -> non-zero exit with error message
        var fencedOut = new StringWriter();
        var fencedErr = new StringWriter();
        (await BoardHelpersCommand.ExecuteAckAsync(["done", "fenced"], fencedOut, fencedErr, http, env)).ShouldBe(1);
        fencedErr.ToString().ShouldContain("fenced");

        // Invalid outcome -> exit 2
        (await BoardHelpersCommand.ExecuteAckAsync(["--outcome", "bogus", "--summary", "x"], new StringWriter(), new StringWriter(), http, env)).ShouldBe(2);

        calls.Count.ShouldBe(3);
        calls.ShouldAllBe(c => c.Auth == "Bearer task-jwt-499" && c.Url == "https://board.test/mcp?project=BIM");
    }

    [Fact]
    public async Task A_later_turn_of_a_supervised_card_mints_a_fresh_task_token_instead_of_reusing_the_claims()
    {
        // CB-499 review fix (claude-main): the claim's token is cached for 70 min, but a turn that starts later (a nudge,
        // a resume, a recovery) can run up to MaxRunMinutes, past what is left of it. Every turn but the claim's own mints.
        var board = new Uri("https://board.test");
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "claude-web-1", "Web", "claude-code", null, ["web"], false, false, null));
        var store = new InMemoryCredentialStore();
        using (var k = DeviceKeys.Generate()) await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(board, "BIM"), k);
        var runner = new FakeProcessRunner();
        var device = Guid.NewGuid();
        var cfg = new ConfigStore(null, new ClientConfig
        {
            Server = board.AbsoluteUri,
            Project = "BIM",
            DeviceId = device,
            Agents = { ["claude-web-1"] = new AgentLocalConfig { Supervised = true } },
        });

        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = cfg,
            CredentialStore = store,
            ServerApi = api,
            StateStore = AgentStateStore.InMemory(),
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = runner,
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        var host = app.Services.GetRequiredService<AgentHost>();
        host.SyncAgents(api.AgentList);

        CurrentCard Card() => new("BIM-1", "One", "doing", null, Fence: 1, RunStep: SupervisedDriver.Running, Supervised: true, SupervisorId: device.ToString());

        // Turn 1: the claim mints the token, and the run uses it as is.
        api.ClaimFactory = _ => new ClaimResponse([], null, "fp-1", Card(), false, CardClaimed: true, TaskToken: new TaskToken("tok-claim", 4200, "BIM-1", 1));
        var r1 = await host.WakeAsync("claude-web-1", "test");
        r1.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => runner.Started.Count == 1);
        runner.Started[0].Spec.Env["COORDBOARD_AGENT_TOKEN"].ShouldBe("tok-claim");
        runner.Started[0].ExitWith(0);
        await r1.Run!;
        api.TaskTokenCalls.Count.ShouldBe(0);

        // Turn 2: the same card, cut off at running (no new claim): the cached claim token still has an hour left, but
        // the turn gets a freshly minted one.
        api.ClaimFactory = _ => new ClaimResponse([], null, "fp-2", Card(), false);
        var r2 = await host.WakeAsync("claude-web-1", "test");
        r2.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => runner.Started.Count == 2);
        api.TaskTokenCalls.Count.ShouldBe(1);
        runner.Started[1].Spec.Env["COORDBOARD_AGENT_TOKEN"].ShouldNotBe("tok-claim");
        runner.Started[1].Spec.Env["COORDBOARD_AGENT_TOKEN"].ShouldStartWith("task-jwt-");
        runner.Started[1].ExitWith(0);
        await r2.Run!;
    }

    [Fact]
    public async Task Two_enrolments_wire_each_supervised_run_to_its_own_board_mcp_endpoint_and_task_token()
    {
        var board1 = new Uri("https://board.test");
        var board2 = new Uri("https://board2.test");
        var api1 = new FakeServerApi();
        var api2 = new FakeServerApi();
        api1.AgentList.Add(new AgentInfo(Guid.NewGuid(), "claude-web-1", "Web (BIM)", "claude-code", null, ["web"], false, false, null));
        api2.AgentList.Add(new AgentInfo(Guid.NewGuid(), "claude-web-1", "Web (CB2)", "claude-code", null, ["web"], false, false, null));

        var store = new InMemoryCredentialStore();
        using (var k1 = DeviceKeys.Generate()) await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(board1, "BIM"), k1);
        using (var k2 = DeviceKeys.Generate()) await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(board2, "CB2"), k2);

        var runner = new FakeProcessRunner();
        var device1 = Guid.NewGuid();
        var device2 = Guid.NewGuid();
        var cfg = new ConfigStore(null, new ClientConfig
        {
            Server = board1.AbsoluteUri,
            Project = "BIM",
            DeviceId = device1,
            Agents = { ["claude-web-1"] = new AgentLocalConfig { Supervised = true } },
            Projects =
            [
                new EnrolmentConfig
                {
                    Server = board2.AbsoluteUri, Tenant = "acme", Project = "CB2", DeviceId = device2,
                    Agents = { ["claude-web-1"] = new AgentLocalConfig { Supervised = true } },
                },
            ],
        });

        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = cfg,
            CredentialStore = store,
            ServerApi = api1,
            EnrolmentServerApi = _ => api2,
            StateStore = AgentStateStore.InMemory(),
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = runner,
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        var enrolments = app.Services.GetRequiredService<Enrolments>();
        await enrolments.SyncAsync();
        var cb2 = enrolments.ServicesOf("CB2")!;

        var host1 = app.Services.GetRequiredService<AgentHost>();
        var host2 = cb2.GetRequiredService<AgentHost>();
        host1.SyncAgents(api1.AgentList);
        host2.SyncAgents(api2.AgentList);

        api1.ClaimFactory = _ => new ClaimResponse([], null, "fp-1",
            new CurrentCard("BIM-1", "One", "doing", null, Fence: 1, RunStep: SupervisedDriver.Running, Supervised: true, SupervisorId: device1.ToString()), false,
            CardClaimed: true, TaskToken: new TaskToken("tok-bim-1", 600, "BIM-1", 1));
        api2.ClaimFactory = _ => new ClaimResponse([], null, "fp-2",
            new CurrentCard("CB2-2", "Two", "doing", null, Fence: 1, RunStep: SupervisedDriver.Running, Supervised: true, SupervisorId: device2.ToString()), false,
            CardClaimed: true, TaskToken: new TaskToken("tok-cb2-2", 600, "CB2-2", 1));

        var r1 = await host1.WakeAsync("claude-web-1", "test");
        var r2 = await host2.WakeAsync("claude-web-1", "test");
        r1.Outcome.ShouldBe(WakeOutcome.Started);
        r2.Outcome.ShouldBe(WakeOutcome.Started);

        await HostHarness.Eventually(() => runner.Started.Count == 2);
        var p1 = runner.Started.Single(p => p.Spec.Env["COORDBOARD_PROJECT"] == "BIM");
        var p2 = runner.Started.Single(p => p.Spec.Env["COORDBOARD_PROJECT"] == "CB2");

        p1.Spec.Env["COORDBOARD_MCP_URL"].ShouldBe("https://board.test/mcp?project=BIM");
        p1.Spec.Env["COORDBOARD_AGENT_TOKEN"].ShouldBe("tok-bim-1");
        p2.Spec.Env["COORDBOARD_MCP_URL"].ShouldBe("https://board2.test/mcp?project=CB2");
        p2.Spec.Env["COORDBOARD_AGENT_TOKEN"].ShouldBe("tok-cb2-2");

        p1.ExitWith(0);
        p2.ExitWith(0);
        await Task.WhenAll(r1.Run!, r2.Run!);
        await enrolments.DisposeAsync();
    }

    [Fact]
    public async Task Run_started_after_claim_token_expired_mints_a_fresh_task_token()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var api = new FakeServerApi();
        var device = new FakeDeviceTokens();
        var cfg = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        var source = new AgentTokenSource(api, device, cfg, clock);

        // Seed a 10-min token from /claim, then advance past expiry before the turn starts.
        var session = Guid.NewGuid();
        source.SeedTaskToken("BIM", "claude-web-1", new TaskToken("expired-claim-jwt", 600, "CB-499", 1));
        source.CurrentTaskToken("BIM", "claude-web-1", "CB-499").ShouldNotBeNull();

        clock.Advance(TimeSpan.FromMinutes(10));
        source.CurrentTaskToken("BIM", "claude-web-1", "CB-499").ShouldBeNull();

        var fresh = await source.MintForTurnAsync("claude-web-1", session, "CB-499", default);
        fresh.AccessToken.ShouldNotBe("expired-claim-jwt");
        api.TaskTokenCalls.Count.ShouldBe(1);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
