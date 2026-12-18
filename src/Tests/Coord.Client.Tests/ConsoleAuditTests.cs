using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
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
/// CB-420: the console's Audit page (every console action recorded with who, target and result, kept in the state
/// database and exported), the Logs page's filters and export, and the Policies page's read.
/// </summary>
public sealed class ConsoleAuditTests : IAsyncLifetime
{
    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb420-" + Guid.NewGuid().ToString("N"));
    private AgentStateStore _store = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private Guid _deviceId;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _store = new AgentStateStore(Path.Combine(_dir, AgentStateStore.FileName));
        _api.AgentList.Add(new Coordboard.Client.Server.AgentInfo(Guid.NewGuid(), "claude-web-1", "Claude web", "kilo", "deepseek", ["web"], false, false, null));
        var store = new InMemoryCredentialStore();
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        _deviceId = Guid.NewGuid();
        var cfg = new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = _deviceId, MaxConcurrentTasks = 2 };
        cfg.RunSlots["kilo"] = 3;
        cfg.Agents["claude-web-1"] = new AgentLocalConfig { Supervised = true, WorkDir = "D:/work/web" };
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, cfg),
            CredentialStore = store,
            ServerApi = _api,
            StateStore = _store,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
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
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // the file is still closing; the temp folder is cleaned later
        }
    }

    private static HttpRequestMessage Req(HttpMethod method, string path, string? header = null, string? value = null)
    {
        var r = new HttpRequestMessage(method, path);
        if (header is null)
        {
            r.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        }
        else
        {
            r.Headers.Add(header, value);
        }

        return r;
    }

    private async Task<JsonElement[]> AuditAsync(string query = "")
    {
        var res = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/audit" + query));
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await res.Content.ReadFromJsonAsync<JsonElement[]>())!;
    }

    [Fact]
    public async Task Every_console_action_lands_in_the_one_action_log_with_who_target_and_result()
    {
        // CB-89: the action now answers its outcome as JSON (the console shows it), not a bare 204.
        var pauseRes = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/agents/claude-web-1/pause"));
        pauseRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await pauseRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetString().ShouldBe("paused");
        (await _client.SendAsync(Req(HttpMethod.Post, "/api/local/agents/nobody/resume"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.SendAsync(Req(HttpMethod.Post, "/api/local/drain"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var bad = Req(HttpMethod.Put, "/api/local/settings");
        bad.Content = JsonContent.Create(new { server = "not a url", project = "BIM" });
        (await _client.SendAsync(bad)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var rows = await AuditAsync();
        rows.Select(r => r.GetProperty("action").GetString()).ShouldBe(["settings", "drain", "resume", "pause"], "newest first");
        var pause = rows[3];
        pause.GetProperty("handle").GetString().ShouldBe("claude-web-1");
        pause.GetProperty("ok").GetBoolean().ShouldBeTrue();
        pause.GetProperty("who").GetString().ShouldBe(ConsoleAudit.Person, "CB-416's own records carry the person too");
        rows[2].GetProperty("ok").GetBoolean().ShouldBeFalse();
        rows[1].GetProperty("handle").GetString().ShouldBe(ConsoleAudit.Device);
        rows[1].GetProperty("result").GetString().ShouldBe("done");
        rows[0].GetProperty("ok").GetBoolean().ShouldBeFalse();
        rows[0].GetProperty("result").GetString().ShouldBe("Server must be an absolute URL.");

        // One log: the agent drawer's /actions and the Audit page read the same rows; reads are not actions.
        var drawer = await (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/actions?handle=claude-web-1"))).Content.ReadFromJsonAsync<JsonElement[]>();
        drawer!.Single().GetProperty("action").GetString().ShouldBe("pause");
        (await AuditAsync()).Length.ShouldBe(4);
        _store.Actions("BIM", null, 100).Count.ShouldBe(4);
        _store.Actions("OTHER", null, 100).ShouldBeEmpty();

        // Filters: the target (a homed agent, the device), the result, a text search.
        (await AuditAsync("?target=agents")).Single().GetProperty("action").GetString().ShouldBe("pause");
        (await AuditAsync("?target=device")).Length.ShouldBe(2);
        (await AuditAsync("?target=nobody")).Single().GetProperty("action").GetString().ShouldBe("resume");
        (await AuditAsync("?result=failed")).Length.ShouldBe(2);
        (await AuditAsync("?q=ABSOLUTE")).Single().GetProperty("action").GetString().ShouldBe("settings");
    }

    [Fact]
    public async Task A_console_action_is_reported_to_the_board_for_this_device()
    {
        (await _client.SendAsync(Req(HttpMethod.Post, "/api/local/drain"))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var sent = _api.ClientActions.ShouldHaveSingleItem();
        sent.Project.ShouldBe("BIM");
        sent.Device.ShouldBe(_deviceId);
        sent.Action.Action.ShouldBe("drain");
        sent.Action.Ok.ShouldBeTrue();
        sent.Action.Who.ShouldBe(ConsoleAudit.Person);
    }

    [Fact]
    public async Task The_audit_reads_the_boards_rows_when_online_and_the_local_log_when_offline()
    {
        _api.BoardActions.Add(new Coordboard.Client.Server.ClientActionDto(Guid.NewGuid(), _deviceId, "claude-web-1",
            HostHarness.Start.AddMinutes(-1), "wake", "woken", true, "someone (cli)", null));

        var online = await AuditAsync();
        online.Select(r => r.GetProperty("action").GetString()).ShouldContain("wake");

        _api.BoardAuditFailure = new Exception("offline");
        _store.AddAction("BIM", "claude-web-1", HostHarness.Start, "pause", "paused", true, ConsoleAudit.Person);
        var offline = await AuditAsync();
        offline.Select(r => r.GetProperty("action").GetString()).ShouldBe(["pause"], "the board is unreachable: the local log is the audit");
    }

    [Fact]
    public async Task The_cli_is_recorded_as_the_cli_and_the_audit_exports_as_csv()
    {
        var fix = Req(HttpMethod.Post, "/api/local/doctor/fix", LocalAdmin.CliHeader, "cli-secret");
        (await _client.SendAsync(fix)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await AuditAsync()).Single().GetProperty("who").GetString().ShouldBe(ConsoleAudit.CliPerson);

        var csv = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/audit?format=csv"));
        csv.Content.Headers.ContentType!.MediaType.ShouldBe("text/csv");
        csv.Content.Headers.ContentDisposition!.FileNameStar.ShouldStartWith("coordboard-audit-");
        var lines = (await csv.Content.ReadAsStringAsync()).TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe("at,who,action,target,result,detail");
        lines[1].ShouldEndWith(",doctor-fix,device,ok,done");
    }

    [Fact]
    public async Task The_logs_filter_by_agent_kind_level_and_text_and_export_as_csv()
    {
        var log = _app.Services.GetRequiredService<ActivityLog>();
        log.Write(LogKinds.Error, "claude-web-1", "run failed: exit 1");
        log.Write(LogKinds.Backoff, "claude-web-1", "back-off 30 s");
        log.Write(LogKinds.Info, null, "=HYPERLINK(\"x\") signed in, then out");
        log.Write(LogKinds.Run, "other", "run ok");

        async Task<JsonElement[]> Logs(string q) =>
            (await (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/logs" + q))).Content.ReadFromJsonAsync<JsonElement[]>())!;

        (await Logs("?level=error")).Select(e => e.GetProperty("message").GetString()).ShouldBe(["run failed: exit 1"]);
        (await Logs("?level=warning")).Single().GetProperty("kind").GetString().ShouldBe("backoff");
        (await Logs("?agent=claude-web-1")).Length.ShouldBe(2);
        (await Logs("?kind=run&agent=all")).Single().GetProperty("agent").GetString().ShouldBe("other");
        (await Logs("?q=SIGNED")).Single().GetProperty("level").GetString().ShouldBe("info");

        var csv = await (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/logs?format=csv&q=signed"))).Content.ReadAsStringAsync();
        var lines = csv.TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe("at,level,kind,agent,message");
        lines[1].ShouldEndWith(",info,info,,\"'=HYPERLINK(\"\"x\"\") signed in, then out\"", Case.Sensitive, "a formula cell is defused and quoted");
    }

    [Fact]
    public async Task The_policies_show_the_limits_each_agents_app_model_roles_and_switches_and_the_cli_check()
    {
        var res = await _client.SendAsync(Req(HttpMethod.Get, "/api/local/policies"));
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var p = (await res.Content.ReadFromJsonAsync<JsonElement>())!;
        var limits = p.GetProperty("limits");
        limits.GetProperty("maxConcurrentTasks").GetInt32().ShouldBe(2);
        limits.GetProperty("maxRunMinutes").GetInt32().ShouldBe(60);
        limits.GetProperty("runSlots")[0].GetProperty("app").GetString().ShouldBe("kilo");
        limits.GetProperty("runSlots")[0].GetProperty("slots").GetInt32().ShouldBe(3);

        var agent = p.GetProperty("agents").EnumerateArray().Single();
        agent.GetProperty("handle").GetString().ShouldBe("claude-web-1");
        agent.GetProperty("app").GetString().ShouldBe("kilo");
        agent.GetProperty("model").GetString().ShouldBe("deepseek");
        agent.GetProperty("roles")[0].GetString().ShouldBe("web");
        agent.GetProperty("supervised").GetBoolean().ShouldBeTrue();
        agent.GetProperty("workDir").GetString().ShouldBe("D:/work/web");
        p.GetProperty("clis").ValueKind.ShouldBe(JsonValueKind.Array);

        (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/policies", "Cookie", "x=y"))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void The_database_keeps_the_newest_actions_of_each_project_when_projects_interleave()
    {
        // Review r1: ids are one sequence over every project, so the trim counts a project's own rows.
        using var store = new AgentStateStore(Path.Combine(_dir, "trim", AgentStateStore.FileName), keepActions: 3);
        Directory.CreateDirectory(Path.Combine(_dir, "trim"));
        var at = HostHarness.Start;
        for (var i = 0; i < 6; i++)
        {
            store.AddAction("BIM", "a", at, "wake", $"bim#{i}", true);
            store.AddAction("ACME", "a", at, "wake", $"acme#{i}", true);
        }

        store.Actions("BIM", null, 10).Select(a => a.Result).ShouldBe(["bim#3", "bim#4", "bim#5"]);
        store.Actions("ACME", null, 10).Select(a => a.Result).ShouldBe(["acme#3", "acme#4", "acme#5"]);
    }

    [Fact]
    public async Task A_restart_is_recorded_with_its_own_outcome_and_one_waiting_for_a_yes_is_not()
    {
        var restart = Req(HttpMethod.Post, "/api/local/agents/nobody/restart");
        restart.Content = JsonContent.Create(new { confirm = true });
        var answer = await _client.SendAsync(restart);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, "a restart answers 200 with what it did");
        var outcome = (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString();
        outcome.ShouldNotBe(Coordboard.Client.Doctor.RestartOutcomes.Restarted);

        var row = (await AuditAsync()).Single();
        row.GetProperty("action").GetString().ShouldBe("restart");
        row.GetProperty("handle").GetString().ShouldBe("nobody");
        row.GetProperty("ok").GetBoolean().ShouldBeFalse("a refused restart is not ok, though the endpoint answered 200");
        row.GetProperty("result").GetString()!.ShouldStartWith(outcome + ": ");

        // The mapping: ok only for restarted; a restart waiting for a yes did nothing and is not recorded.
        static Coordboard.Client.Doctor.AppRestartResult R(string o) => new("a", o, "detail");
        ConsoleAudit.RestartOutcome(Microsoft.AspNetCore.Http.Results.Json(R(Coordboard.Client.Doctor.RestartOutcomes.Restarted)))
            .ShouldBe(new AuditOutcome(true, "restarted: detail"));
        ConsoleAudit.RestartOutcome(Microsoft.AspNetCore.Http.Results.Json(R(Coordboard.Client.Doctor.RestartOutcomes.StartFailed)))!.Ok.ShouldBeFalse();
        ConsoleAudit.RestartOutcome(Microsoft.AspNetCore.Http.Results.Json(R(Coordboard.Client.Doctor.RestartOutcomes.NeedsConfirm)))!.Skip.ShouldBeTrue();
        ConsoleAudit.RestartOutcome(Microsoft.AspNetCore.Http.Results.NotFound()).ShouldBeNull("anything else falls back to the status");
    }

    [Fact]
    public void The_store_keeps_who_per_project_trims_to_the_newest_and_adds_the_column_to_an_older_database()
    {
        var at = HostHarness.Start;
        _store.AddAction("BIM", "a", at, "pause", "paused", true, "me (console)");
        _store.AddAction("BIM", "a", at.AddSeconds(1), "resume", "HTTP 404", false);
        _store.AddAction("ACME", ConsoleAudit.Device, at, "drain", "done", true, "me (cli)");

        var bim = _store.Actions("BIM", null, 10);
        bim.Select(r => (r.Action, r.Who)).ShouldBe([("pause", "me (console)"), ("resume", (string?)null)]);
        bim[1].At.ShouldBe(at.AddSeconds(1));
        _store.DeleteProject("BIM");
        _store.Actions("BIM", null, 10).ShouldBeEmpty();
        _store.Actions("ACME", null, 10).Single().Who.ShouldBe("me (cli)");

        // Kept: the newest KeepActions of a project (the in-memory store trims the same way).
        using var memory = AgentStateStore.InMemory();
        for (var i = 0; i < AgentStateStore.KeepActions + 3; i++) memory.AddAction("BIM", "a", at, "wake", $"#{i}", true);
        memory.AddAction("ACME", "a", at, "wake", "other", true);
        var kept = memory.Actions("BIM", null, AgentStateStore.KeepActions + 10);
        kept.Count.ShouldBe(AgentStateStore.KeepActions);
        kept[0].Result.ShouldBe("#3");
        memory.Actions("ACME", null, 10).Count.ShouldBe(1);

        // A database made by CB-416 (no who column) gets it on open and keeps its rows.
        var old = Path.Combine(_dir, "old", AgentStateStore.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={old};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE actions(id INTEGER PRIMARY KEY AUTOINCREMENT, project TEXT NOT NULL, handle TEXT NOT NULL,
                    at TEXT NOT NULL, action TEXT NOT NULL, result TEXT NOT NULL, ok INTEGER NOT NULL);
                INSERT INTO actions(project, handle, at, action, result, ok) VALUES ('BIM', 'a', '2026-12-01T00:00:00.0000000Z', 'pause', 'paused', 1);
                """;
            cmd.ExecuteNonQuery();
        }

        using var upgraded = new AgentStateStore(old);
        upgraded.AddAction("BIM", "a", at, "resume", "resumed", true, "me (console)");
        upgraded.Actions("BIM", null, 10).Select(r => r.Who).ShouldBe([null, "me (console)"]);
    }
}
