using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

public sealed class LocalApiTests : IAsyncLifetime
{
    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api = new();
    private readonly FakeGit _git = new();
    private readonly string _root = Directory.CreateTempSubdirectory("cb1304-api-").FullName;
    private readonly ConfigStore _config = new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _api.AgentList.Add(new Coordboard.Client.Server.AgentInfo(Guid.NewGuid(), "claude-web-1", "Claude web", "fake", null, ["web"], false, false, null));
        var store = CredentialVault.InMemory();
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = _config,
            CredentialStore = store,
            ServerApi = _api,
            Git = _git, // CB-1304
            StateStore = new AgentStateStore(Path.Combine(_root, AgentStateStore.FileName)), // CB-1927: remembered runs are only kept in a file
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            // CB-656: no real CLI on this machine is probed by the tests (the fake runner never exits).
            CliFind = _ => null,
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            Admin = _admin,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("http://127.0.0.1:7788");
        _app.Services.GetRequiredService<AgentHost>().SyncAgents(_api.AgentList);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    #region CB-1304: an mcp session in the trunk of the agent's repository is refused for good

    /// <summary>
    /// The agent's recorded work folder is a worktree of <c>coordboard</c> (the trunk, which holds a nested folder and has a
    /// parent folder); returns (trunk, worktree).
    /// </summary>
    private (string Trunk, string Worktree) AgentInWorktree()
    {
        var trunk = Path.Combine(_root, "projects", "coordboard");
        var worktree = Path.Combine(_root, "projects", "coordboard-claude-web-1");
        Directory.CreateDirectory(Path.Combine(trunk, "src"));
        Directory.CreateDirectory(Path.Combine(worktree, "src"));
        _git.AddRepo(trunk, worktree);
        _config.Update(c => c.Agents["claude-web-1"] = new AgentLocalConfig { WorkDir = worktree, App = "claude-code" });
        return (trunk, worktree);
    }

    private async Task<HttpResponseMessage> McpAttachAsync(string cwd, string? launcherApp = "claude-code")
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/local/attach")
        {
            Content = JsonContent.Create(new AttachRequest("claude-web-1", Environment.ProcessId, Takeover: true, AttachVia.Mcp, "coordboard-client mcp claude-web-1",
                LauncherApp: launcherApp, LauncherProcess: "claude", LauncherPid: 4711, WorkDir: cwd)),
        };
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        return await _client.SendAsync(req);
    }

    [Fact]
    public async Task An_mcp_attach_from_the_trunk_of_the_agents_repository_is_refused_as_the_wrong_folder()
    {
        var (trunk, worktree) = AgentInWorktree();

        using var res = await McpAttachAsync(trunk);

        res.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await res.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().ShouldBe(AttachRefusals.WrongFolder);
        _app.Services.GetRequiredService<AgentHost>().AttachRefusedSince("claude-web-1", DateTimeOffset.MinValue)
            .ShouldBe(problem.GetProperty("detail").GetString()); // CB-3389: Open window and Restart say it
        problem.GetProperty("detail").GetString().ShouldBe(
            $"claude-web-1 works in {worktree} on this device; this session runs in the main checkout {trunk}. " +
            $"Open claude-web-1 from its own worktree, or run coordboard-client link claude-web-1 --app claude --folder {trunk} --force to move it.");
        _app.Services.GetRequiredService<AgentHost>().AttachedRuns().ShouldBeEmpty("nothing is taken over");
    }

    [Theory]
    [InlineData("worktree")]
    [InlineData("worktree/src")]
    [InlineData("parent")]
    [InlineData("unrelated")]
    public async Task An_mcp_attach_from_any_other_folder_attaches(string where)
    {
        var (_, worktree) = AgentInWorktree();
        var unrelated = Path.Combine(_root, "other-repo");
        Directory.CreateDirectory(unrelated);
        _git.AddRepo(unrelated);
        var cwd = where switch
        {
            "worktree" => worktree,
            "worktree/src" => Path.Combine(worktree, "src"),
            "parent" => Path.Combine(_root, "projects"),
            _ => unrelated,
        };

        using var res = await McpAttachAsync(cwd);

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        _app.Services.GetRequiredService<AgentHost>().AttachedRuns().ShouldContain(r => r.Handle == "claude-web-1");
    }

    [Fact]
    public async Task The_antigravity_launcher_is_exempt_from_the_wrong_folder_refusal()
    {
        // CB-412: Antigravity's MCP config is global, so its server starts in whatever folder the window has open.
        var (trunk, _) = AgentInWorktree();

        using var res = await McpAttachAsync(trunk, launcherApp: "antigravity");

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    #endregion

    private HttpRequestMessage Req(HttpMethod method, string path, bool admin = true)
    {
        var r = new HttpRequestMessage(method, path);
        if (admin)
        {
            r.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        }

        return r;
    }

    [Fact]
    public async Task Local_api_needs_the_admin_cookie()
    {
        (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/state", admin: false))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var wrong = Req(HttpMethod.Get, "/api/local/state", admin: false);
        wrong.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=guess");
        (await _client.SendAsync(wrong)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var ok = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/state"));
        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        var state = await ok.Content.ReadFromJsonAsync<JsonElement>();
        state.GetProperty("device").GetProperty("project").GetString().ShouldBe("BIM");
        state.GetProperty("agents")[0].GetProperty("handle").GetString().ShouldBe("claude-web-1");
        state.GetProperty("agents")[0].GetProperty("status").GetString().ShouldBe("idle");
        (await ok.Content.ReadAsStringAsync()).ShouldNotContain("secret");
    }

    [Fact]
    public async Task The_local_page_reads_how_an_agent_runs_and_its_last_runs_without_a_token()
    {
        var host = _app.Services.GetRequiredService<AgentHost>();
        var (token, _, _) = await host.AttachAsync("claude-web-1", via: AttachVia.Run, command: "fake-agent --token=abcdefgh123");

        var ok = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/agents/claude-web-1/report"));
        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        var text = await ok.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(text).RootElement;
        body.GetProperty("report").GetProperty("mode").GetString().ShouldBe("run-attached");
        body.GetProperty("report").GetProperty("wrapperCommand").GetString().ShouldBe("fake-agent --token=[REDACTED]");
        body.GetProperty("runs").GetArrayLength().ShouldBe(1);
        text.ShouldNotContain(token);
        text.ShouldNotContain("abcdefgh123");

        (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/agents/nobody/report"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/agents/claude-web-1/report", admin: false))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Auth_link_sets_an_httponly_strict_cookie()
    {
        var bad = await _client.GetAsync("/auth?t=nope");
        bad.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var r = await _client.GetAsync("/auth?t=admin-secret");
        r.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var cookie = r.Headers.GetValues("Set-Cookie").Single();
        cookie.ShouldContain($"{LocalAdmin.CookieName}=admin-secret");
        cookie.ShouldContain("httponly");
        cookie.ShouldContain("samesite=strict");
    }

    [Fact]
    public async Task Foreign_host_header_is_refused()
    {
        var r = Req(HttpMethod.Get, "/api/local/state");
        r.Headers.Host = "evil.example";
        (await _client.SendAsync(r)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Cross_origin_posts_are_refused()
    {
        var r = Req(HttpMethod.Post, "/api/local/agents/claude-web-1/pause");
        r.Headers.Add("Origin", "https://evil.example");
        (await _client.SendAsync(r)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var same = Req(HttpMethod.Post, "/api/local/agents/claude-web-1/pause");
        same.Headers.Add("Origin", "http://127.0.0.1:7788");
        // CB-89: a successful action answers 200 with its outcome now.
        (await _client.SendAsync(same)).StatusCode.ShouldBe(HttpStatusCode.OK);
        _app.Services.GetRequiredService<AgentHost>().Find("claude-web-1")!.LocalPaused.ShouldBeTrue();
    }

    [Fact]
    public async Task Cli_attach_needs_the_cli_secret_and_gives_a_working_local_token()
    {
        var anon = new HttpRequestMessage(HttpMethod.Post, "/api/local/attach") { Content = JsonContent.Create(new { handle = "claude-web-1" }) };
        (await _client.SendAsync(anon)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/local/attach") { Content = JsonContent.Create(new { handle = "claude-web-1" }) };
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        var r = await _client.SendAsync(req);
        r.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("token").GetString();
        _app.Services.GetRequiredService<Coordboard.Client.Proxy.LocalTokenRegistry>().TryResolve(token, out _).ShouldBeTrue();

        // The CLI secret does not open the rest of the local API (status reads only, CB-559).
        var queue = new HttpRequestMessage(HttpMethod.Get, "/api/local/agents/claude-web-1/queue");
        queue.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        (await _client.SendAsync(queue)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var pause = new HttpRequestMessage(HttpMethod.Post, "/api/local/agents/claude-web-1/pause");
        pause.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        (await _client.SendAsync(pause)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var end = new HttpRequestMessage(HttpMethod.Post, $"/api/local/attach/{body.GetProperty("runId").GetGuid()}/end") { Content = JsonContent.Create(new { exitCode = 0 }) };
        end.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        (await _client.SendAsync(end)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _app.Services.GetRequiredService<Coordboard.Client.Proxy.LocalTokenRegistry>().TryResolve(token, out _).ShouldBeFalse();
        _api.Runs.Single().Report.Result.ShouldBe("ok");
    }

    [Fact]
    public async Task A_run_the_person_closed_is_forgotten_before_the_board_takes_its_report()
    {
        var store = _app.Services.GetRequiredService<AgentStateStore>();
        using var cli = CliClient();
        var attached = await cli.PostAsJsonAsync("/api/local/attach", new { handle = "claude-web-1", via = "run", fileName = "python", args = new[] { "bridge.py" }, workDir = _root });
        attached.StatusCode.ShouldBe(HttpStatusCode.OK);
        var runId = (await attached.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetGuid();
        store.LoadRememberedRuns("BIM").Count.ShouldBe(1);

        // CB-1927: with the agent free and the run still remembered, a reconcile would start it again.
        var rememberedAtReport = -1;
        _api.OnRunReport = _ =>
        {
            rememberedAtReport = store.LoadRememberedRuns("BIM").Count;
            return Task.CompletedTask;
        };
        (await cli.PostAsJsonAsync($"/api/local/attach/{runId}/end", new { exitCode = 0 })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        rememberedAtReport.ShouldBe(0);
    }

    private HttpClient CliClient(string secret = "cli-secret")
    {
        var c = _app.GetTestClient();
        c.BaseAddress = new Uri("http://127.0.0.1:7788");
        c.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, secret);
        return c;
    }

    private static ClientConfig StatusConfig => new() { Server = "https://board.test", Project = "BIM" };

    [Fact]
    public async Task Acp_check_runs_discovery_now_through_the_running_client_and_reports_it_to_the_board()
    {
        // CB-1202: the fake app has no ACP command, so the agent is MCP-only, with the reason, on the board too.
        using var cli = CliClient();
        var output = new StringWriter();
        var error = new StringWriter();

        (await AcpCheckCommand.RunAsync(cli, null, output, error)).ShouldBe(0, error.ToString());

        output.ToString().Trim().ShouldBe("claude-web-1: MCP-only (no ACP command known for fake)");
        var (handle, report) = _api.Acps.ShouldHaveSingleItem();
        handle.ShouldBe("claude-web-1");
        report.Supported.ShouldBeFalse();
        report.Reason.ShouldBe("no ACP command known for fake");

        (await AcpCheckCommand.RunAsync(cli, "nobody", output, error)).ShouldBe(1);
        error.ToString().ShouldContain("nobody: not homed on this device");
    }

    [Fact]
    public async Task Status_with_the_cli_secret_shows_every_homed_agent_through_the_running_client()
    {
        await _app.Services.GetRequiredService<AgentHost>().AttachAsync("claude-web-1", via: AttachVia.Run, command: "fake-agent");
        using var cli = CliClient();
        var output = new StringWriter();
        var error = new StringWriter();

        (await StatusCommand.RunAsync(cli, [], StatusConfig, output, error)).ShouldBe(0, error.ToString());

        var text = output.ToString();
        text.ShouldContain("project BIM on https://board.test");
        text.ShouldContain("claude-web-1: a session attached by hand (coordboard-client run)");
        text.ShouldContain("run now:");
        text.ShouldNotContain("not homed");
    }

    [Fact]
    public async Task Status_of_one_agent_skips_the_config_value_and_says_not_homed_only_for_an_unknown_agent()
    {
        using var cli = CliClient();
        var output = new StringWriter();
        var error = new StringWriter();

        (await StatusCommand.RunAsync(cli, ["claude-web-1", "--config", @"C:\x\client.json"], StatusConfig, output, error)).ShouldBe(0, error.ToString());
        output.ToString().ShouldContain("claude-web-1: run headless by this client");
        output.ToString().ShouldNotContain("client.json");

        var o2 = new StringWriter();
        (await StatusCommand.RunAsync(cli, ["--config", @"C:\x\client.json", "nobody"], StatusConfig, o2, new StringWriter())).ShouldBe(0);
        o2.ToString().ShouldContain("nobody: not homed on this device");

        // --config alone: every agent, not the path as a handle.
        var o3 = new StringWriter();
        (await StatusCommand.RunAsync(cli, ["--config", @"C:\x\client.json"], StatusConfig, o3, new StringWriter())).ShouldBe(0);
        o3.ToString().ShouldContain("claude-web-1:");
        o3.ToString().ShouldNotContain("client.json");
    }

    [Fact]
    public async Task Status_with_a_refused_cli_secret_says_so_instead_of_not_homed()
    {
        using var cli = CliClient("stale-secret");
        var output = new StringWriter();
        var error = new StringWriter();

        (await StatusCommand.RunAsync(cli, ["claude-web-1"], StatusConfig, output, error)).ShouldBe(3);

        error.ToString().ShouldContain("the client refused the CLI secret (401): restart coordboard-client");
        output.ToString().ShouldNotContain("not homed");
    }

    [Theory]
    [InlineData(new[] { "claude-main" }, "claude-main")]
    [InlineData(new[] { "--config", "c.json", "claude-main" }, "claude-main")]
    [InlineData(new[] { "claude-main", "--config", "c.json" }, "claude-main")]
    [InlineData(new[] { "--config=c.json", "claude-main" }, "claude-main")]
    [InlineData(new[] { "--config", "c.json" }, null)]
    [InlineData(new string[0], null)]
    public void Status_handle_is_never_an_option_value(string[] args, string? expected) =>
        StatusCommand.HandleArg(args).ShouldBe(expected);

    [Fact]
    public async Task Mcp_endpoint_without_an_agent_token_is_refused()
    {
        var r = await _client.PostAsync("/mcp", new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        r.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Cli_secret_persists_across_restarts_and_run_token_ends_its_own_run()
    {
        var store = CredentialVault.InMemory();
        var first = await LocalAdmin.LoadOrCreateAsync(store, 7789);
        var second = await LocalAdmin.LoadOrCreateAsync(store, 7789);
        second.Secret.ShouldBe(first.Secret);
        second.CliSecret.ShouldBe(first.CliSecret);

        // Attach and end the run using the run's own bearer token (no CLI secret header).
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/local/attach") { Content = JsonContent.Create(new { handle = "claude-web-1" }) };
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        var r = await _client.SendAsync(req);
        r.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        var runId = body.GetProperty("runId").GetGuid();
        var token = body.GetProperty("token").GetString()!;

        var wrongRun = new HttpRequestMessage(HttpMethod.Post, $"/api/local/attach/{Guid.NewGuid()}/end") { Content = JsonContent.Create(new { exitCode = 0 }) };
        wrongRun.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        (await _client.SendAsync(wrongRun)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var end = new HttpRequestMessage(HttpMethod.Post, $"/api/local/attach/{runId}/end") { Content = JsonContent.Create(new { exitCode = 0 }) };
        end.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        (await _client.SendAsync(end)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task The_inboxes_page_reads_each_agents_receipts_from_the_board()
    {
        // CB-418: the console reads the agent's receipts from the board (unread/read/settle times, escalations, impediments).
        var now = HostHarness.Start;
        _api.Receipts["claude-web-1"] =
        [
            new Coordboard.Client.Server.ReceiptStateDto(12, "Which option?", "PO", "high", "BIM-3", now.AddMinutes(-20), null, null, null, null, null, null, false, false, false, true),
            new Coordboard.Client.Server.ReceiptStateDto(11, "Blocked on review", "claude-ba", "normal", null, now.AddMinutes(-60), now.AddMinutes(-55), now.AddMinutes(-50), null, null, null, "BIM-1:merged", true, false, false, false),
            new Coordboard.Client.Server.ReceiptStateDto(10, "Settled note", "PO", "normal", null, now.AddHours(-2), now.AddHours(-2), now.AddHours(-2), now.AddHours(-2), "done", null, null, false, false, false, false),
        ];

        var res = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/inboxes"));
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        var agent = json.GetProperty("agents")[0];
        agent.GetProperty("handle").GetString().ShouldBe("claude-web-1");
        agent.GetProperty("error").ValueKind.ShouldBe(JsonValueKind.Null);
        var receipts = agent.GetProperty("receipts");
        receipts.GetArrayLength().ShouldBe(3);
        receipts[0].GetProperty("number").GetInt32().ShouldBe(12);
        receipts[0].GetProperty("escalated").GetBoolean().ShouldBeTrue();
        receipts[1].GetProperty("blocked").GetBoolean().ShouldBeTrue();
        receipts[1].GetProperty("waitsOn").GetString().ShouldBe("BIM-1:merged");
        receipts[2].GetProperty("doneAt").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_console_action_is_recorded_with_its_result_for_the_drawer_and_audit()
    {
        // CB-416: the pause action is confirmed in the page, then recorded in the local action log.
        var pause = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/agents/claude-web-1/pause"));
        pause.StatusCode.ShouldBe(HttpStatusCode.OK);
        // CB-89: the drawer shows the action's outcome, so the response carries it.
        var outcome = await pause.Content.ReadFromJsonAsync<JsonElement>();
        outcome.GetProperty("ok").GetBoolean().ShouldBeTrue();
        outcome.GetProperty("result").GetString().ShouldBe("paused");

        var res = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/actions?handle=claude-web-1"));
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        json.GetArrayLength().ShouldBe(1);
        json[0].GetProperty("handle").GetString().ShouldBe("claude-web-1");
        json[0].GetProperty("action").GetString().ShouldBe("pause");
        json[0].GetProperty("result").GetString().ShouldBe("paused");
        json[0].GetProperty("ok").GetBoolean().ShouldBeTrue();
        json[0].GetProperty("at").GetString().ShouldNotBeNullOrWhiteSpace();

        // An unknown action is refused and recorded as a failure (so the page can show it).
        var unknown = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/agents/claude-web-1/foo"));
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var after = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/actions?handle=claude-web-1"));
        var rows = await after.Content.ReadFromJsonAsync<JsonElement>();
        rows.GetArrayLength().ShouldBe(2);
        rows[1].GetProperty("action").GetString().ShouldBe("foo");
        rows[1].GetProperty("ok").GetBoolean().ShouldBeFalse();
        rows[1].GetProperty("result").GetString().ShouldBe("unknown action");
    }

    [Fact]
    public async Task State_lists_antigravity_as_installable_before_its_run_adapter_exists()
    {
        // CB-656: the Devices page must show an Install button for agy even though its adapter (CB-504) is not built yet.
        var res = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/state"));

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        var agy = json.GetProperty("clis").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == "antigravity");
        agy.GetProperty("available").GetBoolean().ShouldBeFalse();
        agy.GetProperty("provider").GetString().ShouldBe("google");
    }

    [Fact]
    public async Task State_lists_the_claude_acp_adapter_recipe_with_its_pin_and_install_flow()
    {
        var res = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/state"));

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        var adapter = json.GetProperty("clis").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == "claude-agent-acp");
        adapter.GetProperty("available").GetBoolean().ShouldBeFalse();
        adapter.GetProperty("provider").GetString().ShouldBe("anthropic");
        adapter.GetProperty("pinnedVersion").GetString().ShouldBe("0.118.1");
        adapter.GetProperty("upgradeAvailable").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task CB3177_the_recheck_needs_the_pages_sign_in()
    {
        (await _client.SendAsync(Req(HttpMethod.Post, "/api/local/clis/recheck", admin: false))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Installing_a_missing_cli_asks_the_board_and_installs_nothing_when_refused()
    {
        // CB-656: the console's Install button asks the PO through the board's approval request; a refusal installs nothing.
        _api.ToolAnswer = (tool, _) => tool == "approval_request"
            ? """{"behavior":"deny","message":"no"}"""
            : "";

        var res = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/clis/claude-code/install"));

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("outcome").GetString().ShouldBe("refused");
        json.GetProperty("path").ValueKind.ShouldBe(JsonValueKind.Null);
        var call = _api.ToolCalls.ShouldHaveSingleItem();
        call.Tool.ShouldBe("approval_request");
        (call.Args?.ToString() ?? "").ShouldContain("claude-code");
    }

    private async Task<HttpResponseMessage> PutSettingsAsync(int? port)
    {
        var req = Req(HttpMethod.Put, "/api/local/settings");
        req.Content = JsonContent.Create(new
        {
            server = _config.Current.Server,
            tenant = _config.Current.Tenant,
            project = _config.Current.Project,
            deviceName = _config.Current.DeviceName,
            contextLimitTokens = _config.Current.ContextLimitTokens,
            maxRunMinutes = _config.Current.MaxRunMinutes,
            boardWebUrl = _config.Current.BoardWebUrl,
            kiloAutoStartMinutes = _config.Current.KiloAutoStartMinutes,
            port,
        });
        return await _client.SendAsync(req);
    }

    [Fact]
    public async Task Settings_return_the_port_and_save_a_new_one()
    {
        var get = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/settings"));
        (await get.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("port").GetInt32().ShouldBe(7788);

        var put = await PutSettingsAsync(9000);

        put.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _config.Current.Port.ShouldBe(9000);
        var after = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/settings"));
        (await after.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("port").GetInt32().ShouldBe(9000);
    }

    [Fact]
    public void The_client_wires_the_automatic_claude_adapter_install()
    {
        _app.Services.GetRequiredService<Coordboard.Client.Agents.ClaudeAcpAutoInstall>().ShouldNotBeNull();
        var worker = _app.Services.GetRequiredService<Coordboard.Client.Hosting.ClientWorker>();
        typeof(Coordboard.Client.Hosting.ClientWorker).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .ShouldContain(f => f.GetValue(worker) is Coordboard.Client.Agents.ClaudeAcpAutoInstall, "the worker's loop runs it");
    }

    [Fact]
    public async Task Settings_turn_the_automatic_claude_adapter_install_off_and_an_older_page_leaves_it_alone()
    {
        var get = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/settings"));
        (await get.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("autoInstallClaudeAcp").GetBoolean().ShouldBeTrue();
        var put = Req(HttpMethod.Put, "/api/local/settings");
        put.Content = JsonContent.Create(new { server = _config.Current.Server, tenant = _config.Current.Tenant, project = _config.Current.Project, autoInstallClaudeAcp = false });

        (await _client.SendAsync(put)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _config.Current.AutoInstallClaudeAcp.ShouldBeFalse();

        (await PutSettingsAsync(7788)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _config.Current.AutoInstallClaudeAcp.ShouldBeFalse();
    }

    [Fact]
    public async Task Settings_refuse_a_port_outside_1024_to_65535_or_not_a_number()
    {
        foreach (var bad in new[] { 0, 1023, 65536, 70000 })
        {
            var res = await PutSettingsAsync(bad);
            res.StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"port {bad}");
            _config.Current.Port.ShouldBe(7788);
        }

        var raw = Req(HttpMethod.Put, "/api/local/settings");
        raw.Content = new StringContent("""{"port":"abc"}""", System.Text.Encoding.UTF8, "application/json");
        (await _client.SendAsync(raw)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        _config.Current.Port.ShouldBe(7788);

        (await PutSettingsAsync(1024)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _config.Current.Port.ShouldBe(1024);
        (await PutSettingsAsync(65535)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _config.Current.Port.ShouldBe(65535);
    }

    [Fact]
    public async Task Interrupt_and_send_message_take_the_text_in_the_body_not_the_url()
    {
        // CB-669: the query string is not read at all (here it is refused because there is no body)...
        var withQuery = new HttpRequestMessage(HttpMethod.Post, "/api/local/agents/claude-web-1/interrupt?message=from-url");
        withQuery.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        (await _client.SendAsync(withQuery)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // ...and the body carries the message; the outcome does not echo it.
        var send = new HttpRequestMessage(HttpMethod.Post, "/api/local/agents/claude-web-1/send-message?message=from-url")
        {
            Content = JsonContent.Create(new { message = "from the body" }),
        };
        send.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        var res = await _client.SendAsync(send);

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var text = await res.Content.ReadAsStringAsync();
        (JsonDocument.Parse(text).RootElement.GetProperty("result").GetString() ?? "").ShouldContain("message kept for the agent's next turn");
        text.ShouldNotContain("from the body");
    }

    [Fact]
    public async Task A_message_longer_than_4000_characters_is_refused_with_a_clear_error_and_not_recorded()
    {
        // CB-669: over the limit is a clear refusal, not a cut; nothing is acted on or audited.
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/local/agents/claude-web-1/send-message")
        {
            Content = JsonContent.Create(new { message = new string('x', 4001) }),
        };
        req.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");

        var res = await _client.SendAsync(req);

        res.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var detail = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString();
        detail.ShouldNotBeNull();
        detail!.ShouldContain("4000");
        var actions = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/actions?handle=claude-web-1"));
        (await actions.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength().ShouldBe(0);    }
}
