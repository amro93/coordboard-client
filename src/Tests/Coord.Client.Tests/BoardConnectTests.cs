using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Coordboard.Client;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>SOP 05 step 5 (board-connect): link writes each app's MCP setting to run `coordboard-client mcp`, and that stdio server forwards MCP to the client.</summary>
public sealed class BoardConnectTests : IDisposable
{
    private const string Exe = @"D:\tools\coordboard-client.exe";
    private const string Cfg = @"D:\tools\client.json";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "coord-link-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Claude_Code_gets_a_stdio_server_in_mcp_json_and_it_is_enabled_other_servers_kept()
    {
        // CB-905: the stdio server (`coordboard-client mcp <handle>`), as for Kilo and Antigravity: Claude Code starts it
        // itself and it re-attaches after a client restart, where an HTTP server was connected once and never retried.
        var json = JsonNode.Parse(AgentLink.ClaudeMcpJson("""{"mcpServers":{"other":{"command":"x"}}}""", Exe, "claude-main", Cfg))!;
        json["mcpServers"]!["other"]!["command"]!.GetValue<string>().ShouldBe("x");
        var s = json["mcpServers"]!["coordboard"]!;
        s["type"]!.GetValue<string>().ShouldBe("stdio");
        s["command"]!.GetValue<string>().ShouldBe(Exe);
        s["args"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["mcp", "claude-main", "--config", Cfg]);

        var settings = JsonNode.Parse(AgentLink.ClaudeEnableServer("""{"enabledMcpjsonServers":["a"],"x":1}"""))!;
        settings["enabledMcpjsonServers"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["a", "coordboard"]);
        settings["x"]!.GetValue<int>().ShouldBe(1);
        JsonNode.Parse(AgentLink.ClaudeEnableServer(settings.ToJsonString()))!["enabledMcpjsonServers"]!.AsArray().Count.ShouldBe(2); // once
    }

    [Fact]
    public void Relinking_Claude_Code_replaces_an_old_http_server_and_leaves_no_secret_in_the_file()
    {
        // CB-905: a .mcp.json written by an older link (CB-334's HTTP form with the agent's local secret) becomes the stdio
        // server, other servers kept, and the Authorization header is gone with the old entry.
        const string Old = """{"mcpServers":{"coordboard":{"type":"http","url":"http://127.0.0.1:7789/agents/claude-main/mcp","headers":{"Authorization":"Bearer cbs_old"}},"other":{"command":"x"}}}""";
        var text = AgentLink.ClaudeMcpJson(Old, Exe, "claude-main", null);
        var s = JsonNode.Parse(text)!["mcpServers"]!["coordboard"]!.AsObject();
        s.Select(p => p.Key).ShouldBe(["type", "command", "args"]);
        s["args"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["mcp", "claude-main"]);
        JsonNode.Parse(text)!["mcpServers"]!["other"]!["command"]!.GetValue<string>().ShouldBe("x");
        text.ShouldNotContain("cbs_old");
        text.ShouldNotContain("Bearer", Case.Insensitive);
        text.ShouldNotContain("http://", Case.Insensitive);
    }

    [Fact]
    public void Kilo_gets_a_local_server_with_a_command_array_and_no_token_anywhere()
    {
        var text = AgentLink.KiloJson("""{"$schema":"https://app.kilo.ai/config.json","mcp":{"old":{"type":"remote","url":"u"}}}""", Exe, "kilo-dev", null);
        var json = JsonNode.Parse(text)!;
        json["mcp"]!["old"]!["type"]!.GetValue<string>().ShouldBe("remote");
        var s = json["mcp"]!["coordboard"]!;
        s["type"]!.GetValue<string>().ShouldBe("local");
        s["command"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe([Exe, "mcp", "kilo-dev"]);
        json["permission"]!["coordboard_*"]!.GetValue<string>().ShouldBe("allow");
        text.ShouldNotContain("TOKEN", Case.Insensitive);
        text.ShouldNotContain("Bearer", Case.Insensitive);
    }

    [Fact]
    public void OpenCode_gets_a_local_server_under_mcp_servers_with_a_coordboard_allow_permission()
    {
        const string Existing = """
            {"$schema":"https://opencode.ai/config.json","mcp":{"servers":{"other":{"type":"local","command":["x"]}}},"permissions":[{"action":"shell","resource":"*","effect":"ask"}]}
            """;
        var text = AgentLink.OpenCodeJson(Existing, Exe, "opencode-dev", Cfg);
        var json = JsonNode.Parse(text)!;
        json["mcp"]!["servers"]!["other"]!["command"]!.AsArray().First()!.GetValue<string>().ShouldBe("x");
        var server = json["mcp"]!["servers"]!["coordboard"]!;
        server["type"]!.GetValue<string>().ShouldBe("local");
        server["command"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe([Exe, "mcp", "opencode-dev", "--config", Cfg]);
        var permissions = json["permissions"]!.AsArray();
        permissions.Count.ShouldBe(2);
        permissions[0]!["action"]!.GetValue<string>().ShouldBe("shell");
        permissions[1]!["action"]!.GetValue<string>().ShouldBe("coordboard_*");
        permissions[1]!["resource"]!.GetValue<string>().ShouldBe("*");
        permissions[1]!["effect"]!.GetValue<string>().ShouldBe("allow");

        // Idempotent: a second write does not add a second permission rule.
        var again = JsonNode.Parse(AgentLink.OpenCodeJson(text, Exe, "opencode-dev", Cfg))!;
        again["permissions"]!.AsArray().Count.ShouldBe(2);
        text.ShouldNotContain("TOKEN", Case.Insensitive);
        text.ShouldNotContain("Bearer", Case.Insensitive);
        Should.Throw<InvalidOperationException>(() => AgentLink.OpenCodeJson("{not json", Exe, "a", null))
            .Message.ShouldContain("not valid JSON");
    }

    [Fact]
    public void OpenCode_link_writes_and_excludes_the_file_and_refuses_an_invalid_one()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".git", "info"));
        var written = AgentLink.Link("opencode", "opencode-dev", _dir, Exe, Cfg);
        written.ShouldBe([Path.Combine(_dir, "opencode.json")]);
        File.Exists(Path.Combine(_dir, "opencode.json")).ShouldBeTrue();
        JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "opencode.json")))!["mcp"]!["servers"]!["coordboard"].ShouldNotBeNull();
        var exclude = File.ReadAllLines(Path.Combine(_dir, ".git", "info", "exclude"));
        exclude.ShouldContain("/opencode.json");
        exclude.ShouldContain("/opencode.json*");

        File.WriteAllText(Path.Combine(_dir, "opencode.json"), "{broken");
        Should.Throw<InvalidOperationException>(() => AgentLink.Link("opencode", "opencode-dev", _dir, Exe, Cfg));
    }

    [Fact]
    public void Antigravity_gets_a_named_server_in_its_user_config_other_servers_kept()
    {
        var json = JsonNode.Parse(AgentLink.AntigravityMcpConfig("""{"mcpServers":{"stitch":{"serverUrl":"https://x"}}}""", Exe, "antigravity-dev", Cfg))!;
        json["mcpServers"]!["stitch"]!["serverUrl"]!.GetValue<string>().ShouldBe("https://x");
        json["mcpServers"]!["coordboard-antigravity-dev"]!["args"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["mcp", "antigravity-dev", "--config", Cfg]);
        Should.Throw<InvalidOperationException>(() => AgentLink.AntigravityMcpConfig("{not json", Exe, "a", null));
    }

    [Fact]
    public void Codex_gets_a_stdio_server_in_its_config_toml_keeping_other_settings_and_servers()
    {
        const string Existing = """
            model = "o4"

            [mcp_servers.other]
            command = "other"
            args = ["x"]
            """;
        var user = AgentLink.CodexConfigToml(Existing, Exe, "codex-dev", Cfg);
        user.ShouldContain("model = \"o4\"");
        user.ShouldContain("[mcp_servers.other]");
        user.ShouldContain("[mcp_servers.coordboard-codex-dev]");
        user.ShouldContain(@"command = ""D:\\tools\\coordboard-client.exe""");
        user.ShouldContain(@"args = [""mcp"", ""codex-dev"", ""--config"", ""D:\\tools\\client.json""]");
        // Relinking replaces the section, not duplicates it.
        var again = AgentLink.CodexConfigToml(user, Exe, "codex-dev", Cfg);
        again.Split("[mcp_servers.coordboard-codex-dev]").Length.ShouldBe(2);
        again.ShouldContain("[mcp_servers.other]");

        var project = AgentLink.CodexProjectToml("", Exe, "codex-dev", null);
        project.ShouldContain("[mcp_servers.coordboard]");
        project.ShouldContain(@"args = [""mcp"", ""codex-dev""]");

        var profile = Path.Combine(_dir, "home");
        var written = AgentLink.Link("codex", "codex-dev", Path.Combine(_dir, "repo"), Exe, Cfg, userProfile: profile);
        written.ShouldBe([Path.Combine(profile, ".codex", "config.toml")]);
        File.ReadAllText(Path.Combine(profile, ".codex", "config.toml")).ShouldContain("[mcp_servers.coordboard-codex-dev]");
    }

    [Fact]
    public void Goose_link_refuses_and_gives_the_exact_manual_step()
    {
        var ex = Should.Throw<InvalidOperationException>(() => AgentLink.Link("goose", "goose-dev", _dir, Exe, Cfg));
        ex.Message.ShouldContain("~/.config/goose/config.yaml");
        ex.Message.ShouldContain("goose configure");
        ex.Message.ShouldContain("type: stdio");
        ex.Message.ShouldContain("    timeout: 780\n", Case.Sensitive, "CB-2893: Goose ends a call after it, and the board may take 600 s to answer");
        ex.Message.ShouldContain($"cmd: {Exe}");
        ex.Message.ShouldContain("      - mcp\n      - goose-dev\n      - --config\n");
        ex.Message.ShouldContain(Cfg);
        ex.Message.ShouldNotContain("Bearer");
        if (Directory.Exists(_dir))
        {
            Directory.GetFileSystemEntries(_dir).ShouldBeEmpty("nothing is written for goose");
        }
    }

    [Fact]
    public void Link_writes_the_project_files_and_keeps_them_out_of_git()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".git", "info"));
        var written = AgentLink.Link("kilo", "kilo-dev", _dir, Exe, null);
        written.ShouldBe([Path.Combine(_dir, "kilo.json")]);
        File.ReadAllText(Path.Combine(_dir, ".git", "info", "exclude")).ShouldContain("/kilo.json");
        AgentLink.Link("claude", "claude-main", _dir, Exe, null);
        File.ReadAllText(Path.Combine(_dir, ".mcp.json")).ShouldContain("\"stdio\"");
        File.ReadAllText(Path.Combine(_dir, ".git", "info", "exclude")).ShouldContain("/.mcp.json");
        // CB-453: every backup or copy of the settings is excluded too (an older link's .mcp.json held the agent's secret).
        File.ReadAllLines(Path.Combine(_dir, ".git", "info", "exclude")).ShouldContain("/.mcp.json*");
        File.ReadAllLines(Path.Combine(_dir, ".git", "info", "exclude")).ShouldContain("/kilo.json*");
        Should.Throw<ArgumentException>(() => AgentLink.Link("notepad", "x", _dir, Exe, null));
    }

    [Fact]
    public async Task Link_home_check_warns_when_unhomed_or_on_another_device()
    {
        var api = new FakeServerApi();
        var here = Guid.NewGuid();
        var other = Guid.NewGuid();

        api.AgentHome = new Coordboard.Client.Server.AgentHomeInfo("claude-qa-ux", false, null, null, null);
        (await LinkCommand.CheckHomeAsync(api, "t", "CB", here, "ZEPHYRUS", "claude-qa-ux"))!.ShouldContain("does not exist");

        api.AgentHome = new Coordboard.Client.Server.AgentHomeInfo("claude-qa-ux", true, "agent", null, null);
        (await LinkCommand.CheckHomeAsync(api, "t", "CB", here, "ZEPHYRUS", "claude-qa-ux"))!.ShouldContain("no device (none)");

        api.AgentHome = new Coordboard.Client.Server.AgentHomeInfo("claude-qa-ux", true, "agent", other, "Office PC");
        (await LinkCommand.CheckHomeAsync(api, "t", "CB", here, "ZEPHYRUS", "claude-qa-ux"))!.ShouldContain("Office PC");

        api.AgentHome = new Coordboard.Client.Server.AgentHomeInfo("claude-qa-ux", true, "agent", here, "ZEPHYRUS");
        (await LinkCommand.CheckHomeAsync(api, "t", "CB", here, "ZEPHYRUS", "claude-qa-ux")).ShouldBeNull();
    }

    [Fact]
    public void The_skill_ships_in_the_client_and_installs_for_all_three_apps()
    {
        var files = AgentLink.SkillFiles();
        files.Keys.ShouldContain("board-connect/SKILL.md");
        // CB-1498: the skill that ships is coordboard's only: no file of another team's board, and no local path of anyone's machine.
        files.Keys.ShouldNotContain("board-connect/bim-board.md");
        files.Values.ShouldAllBe(text => !text.Contains("BIM_Portal") && !text.Contains("bim-board")
            && !text.Contains(@"D:\Repos", StringComparison.OrdinalIgnoreCase) && !text.Contains("D:/Repos", StringComparison.OrdinalIgnoreCase));
        files["board-connect/SKILL.md"].ShouldStartWith("---\nname: board-connect");
        files["board-connect/SKILL.md"].ShouldContain("coordboard-client link <handle> --app <app>");
        // CB-1003: the follow waiter runs under Monitor and is restarted on each expiry, so it stays attached while the agent builds.
        files["board-connect/SKILL.md"].ShouldContain("coordboard-client wait <handle> --project <KEY> --follow");
        files["board-connect/SKILL.md"].ShouldContain("start the follow waiter again under Monitor on each expiry");
        files["board-connect/SKILL.md"].ShouldContain("Never run `--follow` as a plain background command");
        // CB-1598: the skill said "Never push", so kilo-xu-1 handed over commits origin never had. It pushes its own branch
        // and checks it with ls-remote before the hand-over.
        files["board-connect/SKILL.md"].ShouldNotContain("Never push");
        files["board-connect/SKILL.md"].ShouldContain("git ls-remote origin agent/<handle>-<card>");
        files.Values.ShouldAllBe(text => !text.Contains("never push)", StringComparison.Ordinal));
        // CB-1599: Backlog cards are not built until planned; work comes from task_claim in the active sprint.
        files["board-connect/SKILL.md"].ShouldContain("Backlog cards are not built until planned");
        files["board-connect/SKILL.md"].ShouldContain("never start, implement or push work for a card in Backlog");

        var written = AgentLink.InstallSkills(_dir);
        File.Exists(Path.Combine(_dir, ".claude", "skills", "board-connect", "SKILL.md")).ShouldBeTrue();
        File.Exists(Path.Combine(_dir, ".kilo", "skills", "board-connect", "SKILL.md")).ShouldBeTrue();
        File.Exists(Path.Combine(_dir, ".kilo", "skills", "board-connect", "bim-board.md")).ShouldBeFalse();
        File.Exists(Path.Combine(_dir, ".gemini", "antigravity", "skills", "board-connect", "SKILL.md")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(_dir, ".gemini", "antigravity", "global_workflows", "board-connect.md")).ShouldContain("/board-connect <handle>");
        written.Count.ShouldBe(4);
    }

    [Fact]
    public async Task The_stdio_server_forwards_json_and_event_stream_answers_and_keeps_the_session()
    {
        var handler = new Fake(req =>
        {
            var body = req.Content!.ReadAsStringAsync().Result;
            if (body.Contains("\"initialize\"", StringComparison.Ordinal))
            {
                var r = Json("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""");
                r.Headers.Add("Mcp-Session-Id", "s-1");
                return r;
            }

            if (body.Contains("notifications/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.Accepted);
            if (body.Contains("\"refuse\"", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("token refused") };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"tools\":[]}}\n\n", Encoding.UTF8, "text/event-stream"),
            };
        });
        using var http = new HttpClient(handler);
        var input = new StringReader(string.Join("\n",
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"refuse"}""") + "\n");
        var output = new StringWriter();

        await McpStdioCommand.PumpAsync(http, "http://127.0.0.1:7789/mcp?project=CB", "cbl_test", input, output, TextWriter.Null);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Length.ShouldBe(3); // the notification gets no answer
        lines[0].ShouldBe("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""");
        lines[1].ShouldBe("""{"jsonrpc":"2.0","id":2,"result":{"tools":[]}}""");
        lines[2].ShouldContain("\"id\":3");
        lines[2].ShouldContain("The board refused the call (401)");
        handler.Requests.Skip(1).ShouldAllBe(r => r.Headers.GetValues("Mcp-Session-Id").Single() == "s-1");
        handler.Requests.ShouldAllBe(r => r.Headers.Authorization!.Parameter == "cbl_test");
    }

    [Fact]
    public async Task Missing_config_flag_returns_explicit_error_and_reason_is_surfaced()
    {
        var missing = Path.Combine(_dir, "missing", "client.json");
        var input = new StringReader("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""" + "\n");
        var output = new StringWriter();
        var log = new StringWriter();

        var code = await McpStdioCommand.ExecuteAsync(["antigravity-2", "--config", missing], new Coordboard.Client.Config.ConfigStore(missing), input, output, log);
        code.ShouldBe(2);
        output.ToString().ShouldContain("client.json not found at");
        log.ToString().ShouldContain("client.json not found at");

        // When attached fails with a reason and port, PumpAsync surfaces both.
        var out2 = new StringWriter();
        using var http = new HttpClient();
        await McpStdioCommand.PumpAsync(
            http,
            (_, _) => Task.FromResult<(string, string)?>(null),
            new StringReader("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""" + "\n"),
            out2,
            TextWriter.Null,
            CancellationToken.None,
            () => "the coordboard client is not reachable (connection refused)",
            7789);
        out2.ToString().ShouldContain("port 7789: the coordboard client is not reachable");

        // A new --config path for connect/serve still writes client.json on Update; IsPackagedAppData avoids repo folders named Packages.
        var fresh = Path.Combine(_dir, "fresh", "client.json");
        var freshStore = new Coordboard.Client.Config.ConfigStore(fresh);
        freshStore.FileExists.ShouldBeFalse();
        freshStore.Update(c => c.Project = "CB");
        File.Exists(fresh).ShouldBeTrue();
        Coordboard.Client.Config.ConfigStore.IsPackagedAppData(@"D:\Repos\Packages\LocalCache\client.json").ShouldBeFalse();
        Coordboard.Client.Config.ConfigStore.IsPackagedAppData(@"C:\Users\u\AppData\Local\Packages\Claude_123\LocalCache\Roaming\client.json").ShouldBeTrue();
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
