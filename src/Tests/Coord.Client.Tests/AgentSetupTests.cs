using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>SOP 30 step 3 on this computer: installed agent apps, MCP settings without secrets, register + test the agent.</summary>
public sealed class AgentSetupTests : IAsyncLifetime
{
    private sealed class FakeLocator(params string[] installed) : IAppLocator
    {
        public string? Find(string command) => installed.Contains(command) ? $"/usr/local/bin/{command}" : null;
    }

    private sealed class FakePicker : IFolderPicker
    {
        public FolderPick Answer { get; set; } = new(null);

        public List<string?> Starts { get; } = [];

        public Task<FolderPick> PickAsync(string? start, CancellationToken ct)
        {
            Starts.Add(start);
            return Task.FromResult(Answer);
        }
    }

    private sealed class McpServer : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        public Func<string, HttpResponseMessage>? Respond { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add($"{request.RequestUri} {request.Headers.Authorization} {body}");
            return Respond?.Invoke(body) ?? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":"connection-test","result":{}}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api = new();
    private readonly FakeProcessRunner _runner = new();
    private readonly McpServer _mcp = new();
    private readonly FakePicker _picker = new();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "cb-setup-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private ConfigStore _config = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_temp);
        var store = CredentialVault.InMemory();
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        await store.SetStringAsync(CredentialKeys.RefreshToken(new Uri("https://board.test")), "refresh-0");
        _config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = _config,
            CredentialStore = store,
            ServerApi = _api,
            ServerHandler = _mcp,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = _runner,
            Admin = _admin,
            AppLocator = new FakeLocator("claude", "kilo"),
            FolderPicker = _picker,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("http://127.0.0.1:7788");
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        try
        {
            // CB-1825: a test that runs real git leaves read-only object files (Windows), which Directory.Delete refuses.
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    private HttpRequestMessage Req(HttpMethod method, string path, object? body = null)
    {
        var r = new HttpRequestMessage(method, path);
        r.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        if (body is not null)
        {
            r.Content = JsonContent.Create(body);
        }

        return r;
    }

    [Fact]
    public void Detects_the_installed_agent_apps_on_path()
    {
        var apps = AgentApps.Detect(new FakeLocator("claude", "kilo"));
        apps.Select(a => a.Key).ShouldBe(["claude-code", "gemini-cli", "codex", "kilo-code", "antigravity", "opencode", "goose"]);
        apps.Where(a => a.Found).Select(a => (a.Key, a.Command)).ShouldBe([("claude-code", "claude"), ("kilo-code", "kilo")]);
        AgentApps.Find("Claude Code")!.Key.ShouldBe("claude-code");
        AgentApps.Find("kilocode")!.ConfigFile.ShouldBe("kilo.json");
        var kilo = McpConfigWriter.KiloJson("{\"model\":\"x\"}");
        kilo.ShouldContain("\"model\": \"x\"");
        kilo.ShouldContain("{env:COORDBOARD_AGENT_TOKEN}");
        kilo.ShouldContain("\"coordboard_*\": \"allow\"");
    }

    [Fact]
    public void Mcp_settings_reference_environment_variables_and_keep_other_servers()
    {
        var claude = JsonNode.Parse(McpConfigWriter.Json("claude-code", """{"mcpServers":{"other":{"command":"x"}},"keep":1}"""))!;
        claude["keep"]!.GetValue<int>().ShouldBe(1);
        claude["mcpServers"]!["other"]!["command"]!.GetValue<string>().ShouldBe("x");
        claude["mcpServers"]!["coordboard"]!.ToJsonString().ShouldBe("""{"type":"http","url":"${COORDBOARD_MCP_URL}","headers":{"Authorization":"Bearer ${COORDBOARD_AGENT_TOKEN}"}}""");
        JsonNode.Parse(McpConfigWriter.Json("gemini-cli", null))!["mcpServers"]!["coordboard"]!["httpUrl"]!.GetValue<string>().ShouldBe("${COORDBOARD_MCP_URL}");
        JsonNode.Parse(McpConfigWriter.KiloJson(""))!["mcp"]!["coordboard"]!["headers"]!["Authorization"]!.GetValue<string>()
            .ShouldBe("Bearer {env:COORDBOARD_AGENT_TOKEN}");
        Should.Throw<InvalidOperationException>(() => McpConfigWriter.Json("claude-code", "{ not json")).Message.ShouldContain("not valid JSON");
        // Claude Code approves the project server locally (headless runs cannot answer the prompt); other settings stay.
        var local = JsonNode.Parse(McpConfigWriter.ClaudeLocalSettings("""{"model":"opus","enabledMcpjsonServers":["other"]}"""))!;
        local["model"]!.GetValue<string>().ShouldBe("opus");
        local["enabledMcpjsonServers"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldBe(["other", "coordboard"]);
        JsonNode.Parse(McpConfigWriter.ClaudeLocalSettings(local.ToJsonString()))!["enabledMcpjsonServers"]!.AsArray().Count.ShouldBe(2);
        // CB-2304: the builder's tools are no longer written here: only after the sponsor's one approval (HeadlessPermissions).
        local["permissions"].ShouldBeNull();
        var kept = JsonNode.Parse(McpConfigWriter.ClaudeLocalSettings("""{"permissions":{"allow":["Bash(npm:*)"],"deny":["mcp__board"]}}"""))!;
        kept["permissions"]!["deny"]!.AsArray().Single()!.GetValue<string>().ShouldBe("mcp__board");
        kept["permissions"]!["allow"]!.AsArray().Single()!.GetValue<string>().ShouldBe("Bash(npm:*)");

        var toml = McpConfigWriter.CodexToml("model = \"o4\"\n", "http://127.0.0.1:7788/mcp");
        toml.ShouldBe("model = \"o4\"\n\n[mcp_servers.coordboard]\nurl = \"http://127.0.0.1:7788/mcp\"\nbearer_token_env_var = \"COORDBOARD_AGENT_TOKEN\"\n");
        var again = McpConfigWriter.CodexToml(toml.Replace("7788", "9999") + "\n[other]\nx = 1\n", "http://127.0.0.1:7788/mcp");
        again.ShouldBe("model = \"o4\"\n\n[mcp_servers.coordboard]\nurl = \"http://127.0.0.1:7788/mcp\"\nbearer_token_env_var = \"COORDBOARD_AGENT_TOKEN\"\n\n[other]\nx = 1\n");
    }

    [Fact]
    public void Connection_test_reads_json_and_sse_answers()
    {
        AgentSetupService.Interpret(200, """{"jsonrpc":"2.0","id":1,"result":{}}""").Ok.ShouldBeTrue();
        AgentSetupService.Interpret(200, "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\n\n").Ok.ShouldBeTrue();
        AgentSetupService.Interpret(200, """{"jsonrpc":"2.0","id":1,"error":{"code":-1,"message":"agent paused"}}""").ShouldBe(new ConnectionTest(false, "agent paused"));
        AgentSetupService.Interpret(403, """{"status":403,"detail":"not homed here"}""").ShouldBe(new ConnectionTest(false, "HTTP 403: not homed here"));
    }

    [Fact]
    public async Task Setup_lists_apps_and_the_default_folder()
    {
        // CB-1143: this failed once in a full run and never again (16 runs, 12 of them under load), with no text kept.
        // Every assertion carries the whole answer, so a next failure says what the endpoint returned.
        var r = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/setup"));
        var body = await r.Content.ReadAsStringAsync();
        r.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        var j = JsonDocument.Parse(body).RootElement;
        j.GetProperty("project").GetString().ShouldBe("BIM", body);
        j.GetProperty("defaultFolder").GetString()!.ShouldBe(Path.Combine(ProjectFolder.Root(), "bim"), body);
        ProjectFolder.Root().ShouldEndWith("coordboard");
        j.GetProperty("folderRoot").GetString().ShouldBe(ProjectFolder.Root(), body);

        // By key, not by position: FakeLocator("claude", "kilo") finds Claude Code and Kilo Code only.
        var found = j.GetProperty("apps").EnumerateArray()
            .ToDictionary(a => a.GetProperty("key").GetString()!, a => a.GetProperty("found").GetBoolean());
        found.ShouldBe(new Dictionary<string, bool>
        {
            ["claude-code"] = true,
            ["gemini-cli"] = false,
            ["codex"] = false,
            ["kilo-code"] = true,
            ["antigravity"] = false,
            ["opencode"] = false,
            ["goose"] = false,
        }, ignoreOrder: true, body);
    }

    [Fact]
    public async Task New_folder_is_created_with_git_init_the_agent_registered_wired_and_tested()
    {
        _api.TakenHandles.Add("claude-builder-1");
        var folder = Path.Combine(_temp, "tidy-tenants");
        var send = _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "claude-code", folder }));
        var gitInit = await WaitForProcessAsync(0);
        (gitInit.Spec.FileName, string.Join(' ', gitInit.Spec.Args), gitInit.Spec.WorkDir).ShouldBe(("git", "init", folder));
        gitInit.ExitWith(0);
        var gitName = await WaitForProcessAsync(1);
        string.Join(' ', gitName.Spec.Args).ShouldBe("config user.name");
        gitName.Emit("Ada Lovelace");
        gitName.ExitWith(0);
        var gitEmail = await WaitForProcessAsync(2);
        string.Join(' ', gitEmail.Spec.Args).ShouldBe("config user.email");
        gitEmail.Emit("ada@example.test");
        gitEmail.ExitWith(0);
        var gitCommit = await WaitForProcessAsync(3);
        (gitCommit.Spec.FileName, string.Join(' ', gitCommit.Spec.Args), gitCommit.Spec.WorkDir).ShouldBe(("git", "commit --allow-empty -m coordboard: workspace created", folder));
        gitCommit.ExitWith(0);
        _runner.Started.Count.ShouldBe(4); // local identity was already set, so git config user.name/email setters were not run
        var r = await send;
        r.StatusCode.ShouldBe(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var j = await r.Content.ReadFromJsonAsync<JsonElement>();
        j.GetProperty("handle").GetString().ShouldBe("claude-builder-2");
        j.GetProperty("created").GetBoolean().ShouldBeTrue();
        j.GetProperty("gitInit").GetBoolean().ShouldBeTrue();
        j.GetProperty("configFile").GetString().ShouldBe(".mcp.json");
        j.GetProperty("test").GetProperty("ok").GetBoolean().ShouldBeTrue();

        // Registered with the person's token: universal builder, homed on this device.
        var (userToken, req) = _api.Registrations[^1];
        userToken.ShouldBe("user-at");
        (req.Handle, req.App, req.Roles.Single(), req.HomeDeviceId).ShouldBe(("claude-builder-2", "claude-code", "universal_agent", _config.Current.DeviceId));

        // The MCP setting holds variables only; client.json remembers folder and app.
        var mcp = await File.ReadAllTextAsync(Path.Combine(folder, ".mcp.json"));
        mcp.ShouldContain("${COORDBOARD_AGENT_TOKEN}");
        mcp.ShouldNotContain("agent-jwt");
        (await File.ReadAllTextAsync(Path.Combine(folder, ".claude", "settings.local.json"))).ShouldContain("\"coordboard\"");
        _config.Current.Agents["claude-builder-2"].WorkDir.ShouldBe(folder);
        _config.Current.Agents["claude-builder-2"].App.ShouldBe("claude-code");

        // The test went through the proxy: ping with the agent JWT to the board's MCP endpoint.
        _mcp.Bodies.Single().ShouldBe("""https://board.test/mcp?project=BIM Bearer agent-jwt-claude-builder-2-1 {"jsonrpc":"2.0","id":"connection-test","method":"ping"}""");
    }

    [Fact]
    public async Task Existing_repository_is_kept_and_a_failed_test_is_reported()
    {
        var folder = Path.Combine(_temp, "existing");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        Directory.CreateDirectory(Path.Combine(folder, ".codex"));
        await File.WriteAllTextAsync(Path.Combine(folder, ".codex", "config.toml"), "model = \"o4\"\n");
        _mcp.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"detail":"device revoked"}""") };

        var r = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "codex", folder, handle = "codex-reviewer-1" }));
        r.StatusCode.ShouldBe(HttpStatusCode.OK);
        var j = await r.Content.ReadFromJsonAsync<JsonElement>();
        (j.GetProperty("created").GetBoolean(), j.GetProperty("gitInit").GetBoolean()).ShouldBe((false, false));
        j.GetProperty("handle").GetString().ShouldBe("codex-reviewer-1");
        j.GetProperty("test").GetProperty("ok").GetBoolean().ShouldBeFalse();
        j.GetProperty("test").GetProperty("detail").GetString().ShouldBe("HTTP 403: device revoked");
        _runner.Started.ShouldBeEmpty();
        (await File.ReadAllTextAsync(Path.Combine(folder, ".codex", "config.toml"))).ShouldContain("bearer_token_env_var = \"COORDBOARD_AGENT_TOKEN\"");

        _mcp.Respond = null;
        var t = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/test", new { handle = "codex-reviewer-1" }));
        (await t.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ok").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task CB3387_OpenCode_is_set_up_from_the_page_with_the_setting_link_writes()
    {
        var folder = Path.Combine(_temp, "opencode");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        await File.WriteAllTextAsync(Path.Combine(folder, "opencode.json"), """{"model":"x/y"}""");

        var r = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "opencode", folder }));

        r.StatusCode.ShouldBe(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var j = await r.Content.ReadFromJsonAsync<JsonElement>();
        j.GetProperty("handle").GetString().ShouldBe("opencode-builder-1");
        j.GetProperty("configFile").GetString().ShouldBe("opencode.json");
        j.GetProperty("test").GetProperty("ok").GetBoolean().ShouldBeTrue();
        _api.Registrations.Single().Request.App.ShouldBe("opencode");
        var text = await File.ReadAllTextAsync(Path.Combine(folder, "opencode.json"));
        text.ShouldNotContain("agent-jwt");
        var written = JsonNode.Parse(text)!;
        written["model"]!.GetValue<string>().ShouldBe("x/y");
        var command = written["mcp"]!["servers"]!["coordboard"]!["command"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        command[1..].ShouldBe(["mcp", "opencode-builder-1"]);
        (await File.ReadAllTextAsync(Path.Combine(folder, ".git", "info", "exclude"))).ShouldContain("/opencode.json");
        _config.Current.Agents["opencode-builder-1"].App.ShouldBe("opencode");
    }

    [Fact]
    public async Task CB3387_the_page_is_told_which_apps_it_cannot_set_up()
    {
        var body = await (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/setup"))).Content.ReadAsStringAsync();

        var byHand = JsonDocument.Parse(body).RootElement.GetProperty("apps").EnumerateArray()
            .Where(a => a.TryGetProperty("byHand", out var h) && h.ValueKind == JsonValueKind.String)
            .ToDictionary(a => a.GetProperty("key").GetString()!, a => a.GetProperty("byHand").GetString());
        byHand.ShouldBe(new Dictionary<string, string?> { ["antigravity"] = "antigravity", ["goose"] = "goose" }, ignoreOrder: true, body);
    }

    [Fact]
    public async Task CB3387_a_refused_app_gets_the_whole_command_and_makes_nothing()
    {
        var folder = Path.Combine(_temp, "goose work");

        var r = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "goose", folder, handle = "goose-1" }));

        r.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString()!
            .ShouldContain($"coordboard-client link goose-1 --app goose --folder \"{folder}\"");
        Directory.Exists(folder).ShouldBeFalse();
        _api.Registrations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Refuses_unknown_apps_and_relative_folders()
    {
        var bad = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "notepad", folder = _temp }));
        bad.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await bad.Content.ReadAsStringAsync()).ShouldContain("Unknown agent app 'notepad'");
        var rel = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "claude-code", folder = "my-project" }));
        (await rel.Content.ReadAsStringAsync()).ShouldContain("as a full path");
        _api.Registrations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Existing_agent_requires_confirm_and_homes_without_changing_app()
    {
        _api.TakenHandles.Add("claude-qa-ux");
        _api.AgentHome = new Coordboard.Client.Server.AgentHomeInfo("claude-qa-ux", true, "agent", Guid.NewGuid(), "ZEPHYRUS-G16", Attached: true);
        var folder = Path.Combine(_temp, "qa-ux");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));

        // Without confirm: refused and nothing changes.
        var refused = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "claude-code", folder, handle = "claude-qa-ux" }));
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var msg = await refused.Content.ReadAsStringAsync();
        msg.ShouldContain("ZEPHYRUS-G16");
        msg.ShouldContain("and attached now");
        _api.ToolCalls.ShouldBeEmpty();

        // With homeExisting=true: homes on this device without overwriting app.
        var r = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "claude-code", folder, handle = "claude-qa-ux", homeExisting = true }));
        r.StatusCode.ShouldBe(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var j = await r.Content.ReadFromJsonAsync<JsonElement>();
        j.GetProperty("handle").GetString().ShouldBe("claude-qa-ux");
        var call = _api.ToolCalls.ShouldHaveSingleItem();
        call.Tool.ShouldBe("agent_save");
        JsonSerializer.Serialize(call.Args).ShouldNotContain("\"app\"");
    }

    [Fact]
    public async Task An_agent_that_was_set_up_on_this_computer_before_is_set_up_again_without_a_question()
    {
        // CB-2610: its home is this very device, so there is nothing to move and nothing to confirm.
        _api.TakenHandles.Add("claude-builder-1");
        _api.AgentHome = new Coordboard.Client.Server.AgentHomeInfo("claude-builder-1", true, "agent", _config.Current.DeviceId, "OFFICE-PC", Attached: true);
        var folder = Path.Combine(_temp, "again");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));

        var r = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "claude-code", folder, handle = "claude-builder-1" }));

        r.StatusCode.ShouldBe(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("handle").GetString().ShouldBe("claude-builder-1");
        _api.ToolCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB2704_the_agent_of_a_folder_is_found_by_its_app_and_folder_also_when_its_setup_failed_half_way()
    {
        var folder = Path.Combine(_temp, "twice");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        Directory.CreateDirectory(Path.Combine(folder, ".mcp.json")); // a folder in the place of the setting: writing it fails
        AgentSetupService.AgentIn(_config.Current, "claude-code", folder).ShouldBeNull();

        var r = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "claude-code", folder }));

        r.IsSuccessStatusCode.ShouldBeFalse();
        var made = _api.Registrations.ShouldHaveSingleItem().Request.Handle;
        AgentSetupService.AgentIn(_config.Current, "claude", folder + Path.DirectorySeparatorChar).ShouldBe(made);
        AgentSetupService.AgentIn(_config.Current, "kilo", folder).ShouldBeNull();
        AgentSetupService.AgentIn(_config.Current, "claude-code", folder + "-2").ShouldBeNull();
        AgentSetupService.AgentIn(_config.Current, "claude-code", "twice").ShouldBeNull();
    }

    [Fact]
    public async Task New_folder_setup_creates_initial_empty_commit_and_reports_repo_true()
    {
        var folder = Path.Combine(_temp, "real-git-init");
        var store = CredentialVault.InMemory();
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        await store.SetStringAsync(CredentialKeys.RefreshToken(new Uri("https://board.test")), "refresh-0");
        var cfg = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = cfg,
            CredentialStore = store,
            ServerApi = _api,
            ServerHandler = _mcp,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new Coordboard.Client.Agents.SystemProcessRunner(),
            Admin = _admin,
            AppLocator = new FakeLocator("claude"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        var r = await client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", new { app = "claude-code", folder }));
        r.StatusCode.ShouldBe(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());

        var facts = new Coordboard.Client.Agents.GitWorkspaceProbe().Probe(folder);
        facts.Repo.ShouldBeTrue();
        facts.Head.ShouldNotBeNullOrWhiteSpace();
    }

    private async Task<(HttpStatusCode Status, string Body)> SetupAsync(object request)
    {
        var r = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/agent", request));
        return (r.StatusCode, await r.Content.ReadAsStringAsync());
    }

    private static string Detail(string body) => JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString()!;

    [Fact]
    public async Task A_copied_project_is_wired_and_its_agent_registered()
    {
        var folder = Path.Combine(_temp, "copied", "shop");
        var send = SetupAsync(new { app = "claude-code", folder, source = "clone", cloneUrl = " git clone https://git.example.test/ada/shop.git " });
        var clone = await WaitForProcessAsync();
        (clone.Spec.FileName, clone.Spec.WorkDir).ShouldBe(("git", Path.GetDirectoryName(folder)));
        clone.Spec.Args.ShouldBe(["clone", "--", "https://git.example.test/ada/shop.git", folder]);
        // Nobody sees a question of git, and only https and ssh are followed.
        clone.Spec.Env["GIT_TERMINAL_PROMPT"].ShouldBe("0");
        clone.Spec.Env["GIT_ALLOW_PROTOCOL"].ShouldBe("https:ssh");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        await File.WriteAllTextAsync(Path.Combine(folder, "readme.md"), "the shop");
        clone.ExitWith(0);

        var (status, body) = await send;

        status.ShouldBe(HttpStatusCode.OK, body);
        var j = JsonDocument.Parse(body).RootElement;
        (j.GetProperty("cloned").GetBoolean(), j.GetProperty("gitInit").GetBoolean()).ShouldBe((true, false));
        _runner.Started.Count.ShouldBe(1); // no git init and no commit in somebody's project
        File.Exists(Path.Combine(folder, ".mcp.json")).ShouldBeTrue();
        (await File.ReadAllTextAsync(Path.Combine(folder, "readme.md"))).ShouldBe("the shop");
        _config.Current.Agents["claude-builder-1"].WorkDir.ShouldBe(folder);
    }

    [Fact]
    public async Task A_copy_that_fails_says_why_and_registers_nothing()
    {
        var folder = Path.Combine(_temp, "wrong");
        var send = SetupAsync(new { app = "claude-code", folder, source = "clone", cloneUrl = "https://git.example.test/ada/nothing" });
        var clone = await WaitForProcessAsync();
        clone.Emit("Cloning into 'wrong'...");
        clone.Emit("fatal: repository 'https://git.example.test/ada/nothing/' not found");
        clone.ExitWith(128);

        var (status, body) = await send;

        status.ShouldBe(HttpStatusCode.Conflict);
        Detail(body).ShouldBe("There is no project at https://git.example.test/ada/nothing. Check the address and try again.");
        _api.Registrations.ShouldBeEmpty();
        _config.Current.Agents.ShouldBeEmpty();
        Directory.Exists(folder).ShouldBeFalse();
    }

    [Fact]
    public async Task A_refused_folder_changes_nothing()
    {
        var taken = Path.Combine(_temp, "taken");
        Directory.CreateDirectory(taken);
        await File.WriteAllTextAsync(Path.Combine(taken, "letter.txt"), "dear ada");

        Detail((await SetupAsync(new { app = "claude-code", folder = taken, source = "create" })).Body).ShouldContain("already has files in it");
        Detail((await SetupAsync(new { app = "claude-code", folder = taken, source = "clone", cloneUrl = "https://git.example.test/ada/shop" })).Body).ShouldContain("already has files in it");
        Detail((await SetupAsync(new { app = "claude-code", folder = Path.Combine(_temp, "gone"), source = "choose" })).Body).ShouldContain("There is no folder");
        Detail((await SetupAsync(new { app = "claude-code", folder = Path.Combine(taken, "letter.txt"), source = "choose" })).Body).ShouldContain("is a file, not a folder");
        Detail((await SetupAsync(new { app = "claude-code", folder = taken, source = "elsewhere" })).Body).ShouldContain("Unknown folder choice");

        _runner.Started.ShouldBeEmpty();
        _api.Registrations.ShouldBeEmpty();
        Directory.EnumerateFileSystemEntries(taken).Select(Path.GetFileName).ShouldBe(["letter.txt"]);
        Directory.Exists(Path.Combine(_temp, "gone")).ShouldBeFalse();
    }

    [Fact]
    public async Task The_agent_the_board_made_gets_the_folder_and_keeps_its_settings()
    {
        _api.TakenHandles.Add("claude-1");
        _api.AgentHome = new Coordboard.Client.Server.AgentHomeInfo("claude-1", true, "agent", _config.Current.DeviceId, "OFFICE-PC", Attached: false);
        _config.Update(c => c.Agents["claude-1"] = new AgentLocalConfig { App = "claude-code", WorkDir = Path.Combine(_temp, "old"), AutoClaim = true });
        var folder = Path.Combine(_temp, "mine");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));

        var (status, body) = await SetupAsync(new { app = "claude-code", folder, handle = "claude-1", source = "choose" });

        status.ShouldBe(HttpStatusCode.OK, body);
        var agent = _config.Current.Agents.ShouldHaveSingleItem();
        (agent.Key, agent.Value.WorkDir, agent.Value.AutoClaim).ShouldBe(("claude-1", folder, true));
    }

    [Fact]
    public async Task The_folder_window_answers_the_page_and_needs_its_sign_in()
    {
        _picker.Answer = new FolderPick(_temp);
        var r = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/setup/pick-folder", new { start = "/start/here" }));
        var j = await r.Content.ReadFromJsonAsync<JsonElement>();
        j.GetProperty("folder").GetString().ShouldBe(_temp);
        j.GetProperty("unavailable").ValueKind.ShouldBe(JsonValueKind.Null);
        _picker.Starts.ShouldBe(["/start/here"]);

        var stranger = await _client.PostAsJsonAsync("/api/local/setup/pick-folder", new { start = "/" });
        stranger.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _picker.Starts.Count.ShouldBe(1);
    }

    private async Task<FakeProcess> WaitForProcessAsync(int index = 0)
    {
        for (var i = 0; i < 200; i++)
        {
            if (_runner.Started.Count > index)
            {
                return _runner.Started[index];
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"git process #{index} was not started");
    }
}
