using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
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
/// CB-342: one client serves several projects. Each project (enrolment) has its own config view, device key, sign-in,
/// agents, tokens and local addresses (/projects/{key}/...); the machine's run slots and provider pauses are shared.
/// </summary>
public sealed class MultiProjectTests : IAsyncLifetime
{
    private static readonly Uri Board1 = new("https://board.test");
    private static readonly Uri Board2 = new("https://board2.test");
    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api1 = new();
    private readonly FakeServerApi _api2 = new();
    private readonly CredentialVault _store = CredentialVault.InMemory();
    private readonly AgentStateStore _state = AgentStateStore.InMemory();
    private ConfigStore _config = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        // The same handle in both projects: handles repeat across projects.
        _api1.AgentList.Add(new AgentInfo(Guid.NewGuid(), "claude-web-1", "Web (BIM)", "fake", null, ["web"], false, false, null));
        _api2.AgentList.Add(new AgentInfo(Guid.NewGuid(), "claude-web-1", "Web (CB2)", "fake", null, ["web"], false, false, null));
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(_store).SaveAsync(CredentialKeys.DeviceKey(Board1, "BIM"), key);
        }

        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(_store).SaveAsync(CredentialKeys.DeviceKey(Board2, "CB2"), key);
        }

        _config = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            DeviceId = Guid.NewGuid(),
            Projects = [new EnrolmentConfig { Server = "https://board2.test", Tenant = "acme", Project = "CB2", DeviceId = Guid.NewGuid() }],
        });
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = _config,
            CredentialStore = _store,
            ServerApi = _api1,
            EnrolmentServerApi = _ => _api2,
            StateStore = _state,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            Admin = _admin,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        await Enrolments.SyncAsync();
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("http://127.0.0.1:7788");
        _app.Services.GetRequiredService<AgentHost>().SyncAgents(_api1.AgentList);
        Cb2.GetRequiredService<AgentHost>().SyncAgents(_api2.AgentList);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await Enrolments.DisposeAsync();
        await _app.DisposeAsync();
    }

    private Enrolments Enrolments => _app.Services.GetRequiredService<Enrolments>();

    private IServiceProvider Cb2 => Enrolments.ServicesOf("CB2") ?? throw new InvalidOperationException("CB2 is not running");

    private HttpRequestMessage Admin(HttpMethod method, string path, object? body = null)
    {
        var r = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        r.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        return r;
    }

    private async Task<JsonElement> AttachAsync(string prefix)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, prefix + "/api/local/attach") { Content = JsonContent.Create(new { handle = "claude-web-1" }) };
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        var r = await _client.SendAsync(req);
        r.StatusCode.ShouldBe(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Each_project_answers_under_its_own_path_and_the_first_also_at_the_old_paths()
    {
        async Task<string?> ProjectAt(string path)
        {
            var r = await _client.SendAsync(Admin(HttpMethod.Get, path));
            r.StatusCode.ShouldBe(HttpStatusCode.OK, path);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("device").GetProperty("project").GetString();
        }

        (await ProjectAt("/api/local/state")).ShouldBe("BIM");
        (await ProjectAt("/projects/BIM/api/local/state")).ShouldBe("BIM");
        (await ProjectAt("/projects/CB2/api/local/state")).ShouldBe("CB2");
        (await ProjectAt("/projects/cb2/api/local/state")).ShouldBe("CB2"); // keys are case-insensitive
        (await _client.SendAsync(Admin(HttpMethod.Get, "/projects/NOPE/api/local/state"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var projects = await (await _client.SendAsync(Admin(HttpMethod.Get, "/api/local/projects"))).Content.ReadFromJsonAsync<JsonElement>();
        projects.GetArrayLength().ShouldBe(2);
        projects[0].GetProperty("project").GetString().ShouldBe("BIM");
        projects[0].GetProperty("first").GetBoolean().ShouldBeTrue();
        projects[1].GetProperty("project").GetString().ShouldBe("CB2");
        projects[1].GetProperty("path").GetString().ShouldBe("/projects/CB2/");
        projects[1].GetProperty("agents")[0].GetProperty("name").GetString().ShouldBe("Web (CB2)");
        // Inside a project the list is not served (it is the client's own).
        (await _client.SendAsync(Admin(HttpMethod.Get, "/projects/CB2/api/local/projects"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public void Two_projects_share_the_machines_agent_cli_registry()
    {
        // CB-557: one registry and one self-check per machine (CB-501), not one per enrolment.
        Cb2.GetRequiredService<Coordboard.Client.Agents.AgentCliRegistry>()
            .ShouldBeSameAs(_app.Services.GetRequiredService<Coordboard.Client.Agents.AgentCliRegistry>());
    }

    [Fact]
    public async Task A_new_agent_of_the_second_project_gets_its_first_check()
    {
        // CB-2493: the second project has a worker of its own and no status pulse.
        var folder = Directory.CreateTempSubdirectory("cb2493-second").FullName;
        try
        {
            foreach (var args in new string[][]
            {
                ["init", "-q", "-b", "main"], ["-c", "user.name=test", "-c", "user.email=test@example.com", "commit", "-q", "--allow-empty", "-m", "start"],
            })
            {
                using var git = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", ["-C", folder, .. args]) { UseShellExecute = false })!;
                await git.WaitForExitAsync(TestContext.Current.CancellationToken);
                git.ExitCode.ShouldBe(0);
            }

            var rules = Cb2.GetRequiredService<WorkRulesService>();
            Cb2.GetRequiredService<ConfigStore>().Update(c => c.Agents["claude-web-1"] = new AgentLocalConfig { App = "claude-code" });
            rules.Approve(rules.Report()!.Fingerprint, "PO").Status.ShouldBe("done");
            await rules.ChecksAfterYes;
            Cb2.GetRequiredService<ConfigStore>().Update(c => c.Agents["claude-web-1"].SetWorkDir(folder)); // added after the yes
            rules.HeldBack("claude-web-1").ShouldBe("waits for its first check");

            var worker = Cb2.GetRequiredService<ClientWorker>();
            var runner = (FakeProcessRunner)_app.Services.GetRequiredService<IProcessRunner>();
            await worker.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                FakeProcess? check = null;
                for (var i = 0; i < 300 && check is null; i++)
                {
                    await Task.Delay(100, TestContext.Current.CancellationToken);
                    check = runner.Started.FirstOrDefault(p => p.Spec.StdIn?.Contains("This is a check of your permissions", StringComparison.Ordinal) == true);
                }

                check.ShouldNotBeNull("the second project's worker starts the first check");
                check.ExitWith(0);
                await rules.StartFirstChecks(); // the one that runs
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
    }

    private HttpClient Cli()
    {
        var http = _app.GetTestClient();
        http.BaseAddress = new Uri("http://127.0.0.1:7788");
        http.DefaultRequestHeaders.Add(LocalAdmin.CliHeader, "cli-secret");
        return http;
    }

    private async Task<(int Code, string Said)> RestartAsync(params string[] args)
    {
        using var http = Cli(); // the command changes its timeout
        var said = new StringWriter();
        var code = await DoctorCommand.RunAsync(http, ["restart", .. args], said, said, TestContext.Current.CancellationToken);
        return (code, said.ToString().Trim());
    }

    /// <summary>CB-4318: only CB2's agent has a work folder here, so a refusal says which of the two agents was asked.</summary>
    private const string Cb2Answered = "(codex) can't be resumed", BimAnswered = "claude-web-1 has no work folder";

    private void GiveCb2sAgentAnApp() =>
        Cb2.GetRequiredService<ConfigStore>().Update(c => c.Agents["claude-web-1"] = new AgentLocalConfig { App = "codex", WorkDir = Path.GetTempPath() });

    [Theory]
    [InlineData("doctor restart CB2/claude-web-1:", Cb2Answered, "CB2/claude-web-1")]
    [InlineData("doctor restart CB2/claude-web-1:", Cb2Answered, "CB2/claude-web-1", "--yes")]
    [InlineData("doctor restart CB2/claude-web-1:", Cb2Answered, "CB2/claude-web-1", "--project", "cb2")]
    [InlineData("doctor restart CB2/claude-web-1:", Cb2Answered, "claude-web-1", "--project", "CB2")]
    [InlineData("doctor restart CB2/claude-web-1:", Cb2Answered, "--project", "CB2", "--pid", "12", "claude-web-1")]
    [InlineData("doctor restart claude-web-1:", BimAnswered, "claude-web-1")]
    [InlineData("doctor restart BIM/claude-web-1:", BimAnswered, "BIM/claude-web-1")]
    [InlineData("doctor restart NOPE/claude-web-1:", "does not serve project NOPE", "NOPE/claude-web-1")]
    [InlineData("name one project", "--project says BIM", "CB2/claude-web-1", "--project", "BIM")]
    public async Task Doctor_restart_reaches_the_agent_of_the_named_project(string named, string answer, params string[] args)
    {
        GiveCb2sAgentAnApp();

        var (code, said) = await RestartAsync(args);

        code.ShouldBe(1);
        said.ShouldContain(named);
        said.ShouldContain(answer);
        said.ShouldNotContain("%2F");
    }

    [Fact]
    public async Task Every_restart_the_second_projects_doctor_advises_works_as_it_stands()
    {
        GiveCb2sAgentAnApp();
        var now = HostHarness.Start;
        var waiting = new AgentState("claude-web-1") { WaitingForSessionSince = now.AddMinutes(-11) };
        var gaveUp = new AgentState("claude-web-1") { FallbackFailedAt = now, FallbackFailureDetail = "no answer" };
        DoctorContext Context(ConfigStore config, AgentState agent) =>
            new(now, config.Current, null, [agent.Handle], [agent], [], "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null);

        foreach (var (config, answer) in new[] { (Cb2.GetRequiredService<ConfigStore>(), Cb2Answered), (_config, BimAnswered) })
        {
            DoctorFinding[] findings = [.. DoctorChecks.WaitingForSession(Context(config, waiting)), .. DoctorChecks.FallbackFailed(Context(config, gaveUp))];
            findings.Length.ShouldBe(2);
            foreach (var f in findings)
            {
                const string command = "coordboard-client doctor restart ";
                var args = f.Fix[(f.Fix.IndexOf(command, StringComparison.Ordinal) + command.Length)..].TrimEnd('.').Split(' ');
                args.ShouldContain("--yes");
                (await RestartAsync(args)).Said.ShouldContain(answer, customMessage: f.Fix);
            }
        }
    }

    [Fact]
    public async Task Status_answers_for_the_agent_of_the_named_project()
    {
        await AttachAsync("/projects/CB2"); // by hand, in CB2 only
        using var http = Cli();
        async Task<(int Code, string Said)> Status(params string[] args)
        {
            var said = new StringWriter();
            return (await StatusCommand.RunAsync(http, args, _config.Current, said, said, TestContext.Current.CancellationToken), said.ToString());
        }

        foreach (var args in new string[][] { ["CB2/claude-web-1"], ["claude-web-1", "--project", "CB2"], ["--project", "CB2"] })
        {
            var (code, said) = await Status(args);
            code.ShouldBe(0, said);
            said.ShouldContain("project CB2 on https://board2.test");
            said.ShouldContain("CB2/claude-web-1: a session attached by hand");
        }

        var first = (await Status("claude-web-1")).Said;
        first.ShouldContain("project BIM on https://board.test");
        first.ShouldContain("claude-web-1: run headless");
        (await Status("CB2/nobody")).Said.ShouldContain("CB2/nobody: not homed on this device");
        var unknown = await Status("NOPE/claude-web-1");
        unknown.Code.ShouldBe(1);
        unknown.Said.ShouldContain("does not serve project NOPE");
    }

    private async Task<HttpResponseMessage> McpAttachAsync(string prefix, string handle, int pid, string? cwd = null, int? launcherPid = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, prefix + "/api/local/attach")
        {
            Content = JsonContent.Create(new AttachRequest(handle, pid, Takeover: false, AttachVia.Mcp, $"coordboard-client mcp {handle}",
                LauncherApp: launcherPid is null ? null : "claude-code", LauncherProcess: launcherPid is null ? null : "claude", LauncherPid: launcherPid, WorkDir: cwd)),
        };
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        return await _client.SendAsync(req);
    }

    [Fact]
    public async Task The_holder_details_of_one_projects_attach_never_reach_another_project()
    {
        // CB-1304 + CB-342: the refusal of a second session names the holder (launcher app and pid, mcp pid, cwd, the agent's
        // worktree), but only to the loopback caller of that project's /api/local/attach. Nothing another project of the same
        // client answers (its attach, a second-session refusal, an unknown handle, its state, report and sessions) holds them.
        // The folders do not exist on disk, so the wrong-folder check stays out of it.
        const string Cwd = "/nowhere/cb1304-bim-trunk-7f3a";
        const string WorkDir = "/nowhere/cb1304-bim-worktree-7f3a";
        const int LauncherPid = 987_654_321;
        const int holderPid = 4242;
        _config.Update(c => c.Agents["claude-web-1"] = new AgentLocalConfig { WorkDir = WorkDir });
        var bim = _app.Services.GetRequiredService<AgentHost>();
        bim.IsOwnerAlive = (_, _) => true; // no session is released as lost
        Cb2.GetRequiredService<AgentHost>().IsOwnerAlive = (_, _) => true;
        bim.SyncAgents([.. _api1.AgentList, new AgentInfo(Guid.NewGuid(), "bim-only", "BIM only", "fake", null, ["web"], false, false, null)]);
        string[] secrets = [Cwd, WorkDir, LauncherPid.ToString(System.Globalization.CultureInfo.InvariantCulture)];

        (await McpAttachAsync("", "claude-web-1", holderPid, Cwd, LauncherPid)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await McpAttachAsync("", "bim-only", holderPid, Cwd, LauncherPid)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Control: BIM's own second session is told who holds the agent.
        using (var own = await McpAttachAsync("", "claude-web-1", holderPid + 1))
        {
            own.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            var detail = (await own.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString()!;
            detail.ShouldContain($"claude-code pid {LauncherPid}");
            detail.ShouldContain($"cwd {Cwd}");
            detail.ShouldContain(WorkDir);
        }

        var seen = new List<string>();
        // The same handle in CB2 is CB2's own agent: free, and its attach answer holds nothing of BIM's session.
        using (var first = await McpAttachAsync("/projects/CB2", "claude-web-1", holderPid + 2))
        {
            first.StatusCode.ShouldBe(HttpStatusCode.OK);
            seen.Add(await first.Content.ReadAsStringAsync());
        }

        // A second CB2 session is refused naming CB2's holder only.
        using (var second = await McpAttachAsync("/projects/CB2", "claude-web-1", holderPid + 3))
        {
            second.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            var body = await second.Content.ReadAsStringAsync();
            body.ShouldContain($"mcp pid {holderPid + 2}");
            seen.Add(body);
        }

        // A handle only BIM has is unknown to CB2.
        using (var unknown = await McpAttachAsync("/projects/CB2", "bim-only", holderPid + 4))
        {
            unknown.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            seen.Add(await unknown.Content.ReadAsStringAsync());
        }

        foreach (var path in new[] { "/projects/CB2/api/local/state", "/projects/CB2/api/local/agents/claude-web-1/report", "/projects/CB2/api/local/sessions" })
        {
            using var r = await _client.SendAsync(Admin(HttpMethod.Get, path));
            r.StatusCode.ShouldBe(HttpStatusCode.OK, path);
            seen.Add(await r.Content.ReadAsStringAsync());
        }

        seen.Add(JsonSerializer.Serialize(new { _api2.ToolCalls, _api2.ClientReports, _api2.HealthReports, _api2.Runs }));
        foreach (var text in seen)
        {
            foreach (var secret in secrets)
            {
                text.ShouldNotContain(secret);
            }
        }
    }

    [Fact]
    public async Task The_same_handle_in_two_projects_gets_two_runs_whose_tokens_never_cross()
    {
        var bim = await AttachAsync("");
        var cb2 = await AttachAsync("/projects/CB2");
        var bimToken = bim.GetProperty("token").GetString();
        var cb2Token = cb2.GetProperty("token").GetString();
        bimToken.ShouldNotBe(cb2Token);
        cb2.GetProperty("mcpUrl").GetString().ShouldBe("http://127.0.0.1:7788/projects/CB2/mcp?project=CB2");
        bim.GetProperty("mcpUrl").GetString().ShouldBe("http://127.0.0.1:7788/mcp?project=BIM");

        var bimTokens = _app.Services.GetRequiredService<LocalTokenRegistry>();
        var cb2Tokens = Cb2.GetRequiredService<LocalTokenRegistry>();
        cb2Tokens.TryResolve(cb2Token, out var binding).ShouldBeTrue();
        binding.Project.ShouldBe("CB2");
        bimTokens.TryResolve(cb2Token, out _).ShouldBeFalse(); // a CB2 token never reaches BIM's proxy
        cb2Tokens.TryResolve(bimToken, out _).ShouldBeFalse();
        bimTokens.TryResolve(bimToken, out var b1).ShouldBeTrue();
        b1.Project.ShouldBe("BIM");

        // Each project's proxy uses its own server, device and project.
        Cb2.GetRequiredService<IServerApi>().ShouldBeSameAs(_api2);
        Cb2.GetRequiredService<ConfigStore>().Current.ServerUri.ShouldBe(Board2);
        _app.Services.GetRequiredService<IServerApi>().ShouldBeSameAs(_api1);
    }

    [Fact]
    public void Another_project_keeps_its_credentials_apart()
    {
        var view = Cb2.GetRequiredService<ConfigStore>().Current;
        view.EnrolmentKey.ShouldNotBeNull();
        view.LocalPrefix.ShouldBe("/projects/CB2");
        CredentialKeys.RefreshToken(Board2, view.EnrolmentKey).ShouldNotBe(CredentialKeys.RefreshToken(Board2));
        CredentialKeys.AgentMcpSecret("claude-web-1", view.EnrolmentKey).ShouldNotBe(CredentialKeys.AgentMcpSecret("claude-web-1"));
        // The first project's keys still find what it always had (no re-enrolment after the upgrade).
        CredentialKeys.RefreshToken(Board1).OldName.ShouldBe("coordboard/board.test/refresh-token");
        CredentialKeys.AgentMcpSecret("claude-web-1").OldName.ShouldBe("coordboard/local/agent-mcp-secret/claude-web-1");
        Cb2.GetRequiredService<Coordboard.Client.Auth.SignInService>().RedirectUri.ShouldBe("http://127.0.0.1:7788/projects/CB2/callback");
    }

    [Fact]
    public async Task Adding_and_removing_a_project_leaves_the_others_running_and_deletes_its_keys()
    {
        var added = await _client.SendAsync(Admin(HttpMethod.Post, "/api/local/projects", new { server = "https://board3.test", project = "OPS" }));
        added.StatusCode.ShouldBe(HttpStatusCode.OK, await added.Content.ReadAsStringAsync());
        Enrolments.ServicesOf("OPS").ShouldNotBeNull();
        (await _client.SendAsync(Admin(HttpMethod.Post, "/api/local/projects", new { server = "https://board3.test", project = "cb2" }))).StatusCode
            .ShouldBe(HttpStatusCode.BadRequest); // already served
        (await _client.SendAsync(Admin(HttpMethod.Delete, "/api/local/projects/BIM"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest); // the first stays

        var key = Cb2.GetRequiredService<ConfigStore>().Current.EnrolmentKey!;
        await _store.SetStringAsync(CredentialKeys.RefreshToken(Board2, key), "refresh");
        await _store.SetStringAsync(CredentialKeys.AgentMcpSecret("claude-web-1", key), "cbs_x");
        Cb2.GetRequiredService<ConfigStore>().Update(c => c.Agents["claude-web-1"] = new AgentLocalConfig { WorkDir = "C:/w" });
        var bimHost = _app.Services.GetRequiredService<AgentHost>();

        (await _client.SendAsync(Admin(HttpMethod.Delete, "/api/local/projects/CB2"))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        Enrolments.ServicesOf("CB2").ShouldBeNull();
        Enrolments.ServicesOf("OPS").ShouldNotBeNull();
        (await _store.GetAsync(CredentialKeys.DeviceKey(Board2, "CB2"))).ShouldBeNull();
        (await _store.GetAsync(CredentialKeys.RefreshToken(Board2, key))).ShouldBeNull();
        (await _store.GetAsync(CredentialKeys.AgentMcpSecret("claude-web-1", key))).ShouldBeNull();
        (await _store.GetAsync(CredentialKeys.DeviceKey(Board1, "BIM"))).ShouldNotBeNull(); // BIM untouched
        bimHost.Find("claude-web-1").ShouldNotBeNull();
        _config.Current.Projects.Select(p => p.Project).ShouldBe(["OPS"]);
    }

    [Fact]
    public async Task Signing_out_of_the_boards_asks_each_project_and_one_refusal_does_not_hold_up_the_other()
    {
        // CB-4428: before coordboard is removed from the computer.
        await _store.SetStringAsync(CredentialKeys.RefreshToken(Board1), "refresh");
        await _store.SetStringAsync(CredentialKeys.RefreshToken(Board2, Cb2.GetRequiredService<ConfigStore>().Current.EnrolmentKey!), "refresh");
        _api1.RevokeFailure = new HttpRequestException("no route to host");

        var r = await _client.SendAsync(Admin(HttpMethod.Post, "/api/local/projects/sign-out"));

        r.StatusCode.ShouldBe(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var answers = await r.Content.ReadFromJsonAsync<JsonElement>();
        answers.GetArrayLength().ShouldBe(2);
        answers[0].GetProperty("project").GetString().ShouldBe("BIM");
        answers[0].GetProperty("done").GetBoolean().ShouldBeFalse();
        answers[0].GetProperty("why").GetString().ShouldBe("the board can't be reached");
        answers[1].GetProperty("project").GetString().ShouldBe("CB2");
        answers[1].GetProperty("done").GetBoolean().ShouldBeTrue();
        _api2.Revoked.ShouldHaveSingleItem().Project.ShouldBe("CB2");
        (await _client.SendAsync(Admin(HttpMethod.Post, "/projects/CB2/api/local/projects/sign-out"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Task_tokens_are_kept_per_enrolment_and_never_sent_to_another_board()
    {
        var tokens1 = _app.Services.GetRequiredService<Coordboard.Client.Auth.IAgentTokenSource>();
        var tokens2 = Cb2.GetRequiredService<Coordboard.Client.Auth.IAgentTokenSource>();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();

        var t1 = await tokens1.MintForTurnAsync("claude-web-1", s1, "BIM-10", default);
        var t2 = await tokens2.MintForTurnAsync("claude-web-1", s2, "CB2-20", default);

        t1.AccessToken.ShouldContain("BIM");
        t2.AccessToken.ShouldContain("CB2");

        // Each enrolment's token source only knows its own project's task tokens.
        tokens1.CurrentTaskToken("BIM", "claude-web-1", "BIM-10").ShouldBe(t1);
        tokens1.CurrentTaskToken("CB2", "claude-web-1", "CB2-20").ShouldBeNull();
        tokens2.CurrentTaskToken("CB2", "claude-web-1", "CB2-20").ShouldBe(t2);
        tokens2.CurrentTaskToken("BIM", "claude-web-1", "BIM-10").ShouldBeNull();

        // Each board API only received mint calls for its own project's card.
        _api1.TaskTokenCalls.ShouldBe([("claude-web-1", "BIM-10", s1)]);
        _api2.TaskTokenCalls.ShouldBe([("claude-web-1", "CB2-20", s2)]);
    }
}

/// <summary>CB-342: client.json with several projects, and the machine's run slots and provider pauses.</summary>
public sealed class MultiProjectConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb342-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void An_old_single_project_config_keeps_working_and_gains_projects_without_changing_its_own_fields()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "client.json");
        var deviceId = Guid.NewGuid();
        File.WriteAllText(path, $$"""{ "server": "https://board.test", "project": "BIM", "deviceId": "{{deviceId}}", "port": 7790, "agents": { "claude-web-1": { "workDir": "D:/w" } } }""");
        var store = new ConfigStore(path);
        store.Current.IsConfigured.ShouldBeTrue();
        store.Current.Projects.ShouldBeEmpty();
        store.Current.EnrolmentKey.ShouldBeNull();
        store.Current.LocalPrefix.ShouldBe("");

        ProjectsApi.Add(store, "https://board2.test", "CB2", "acme", null).ShouldBeNull();
        var view = store.ForEnrolment(store.Current.Projects[0].Key);
        view.Current.Project.ShouldBe("CB2");
        view.Current.Port.ShouldBe(7790); // machine settings come from the top level
        view.Current.Agents.ShouldBeEmpty(); // its own agents
        view.Update(c =>
        {
            c.DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
            c.Agents["claude-web-1"] = new AgentLocalConfig { WorkDir = "E:/cb2" };
        });

        var reread = new ConfigStore(path).Current;
        reread.Project.ShouldBe("BIM");
        reread.DeviceId.ShouldBe(deviceId);
        reread.Agents["claude-web-1"].WorkDir.ShouldBe("D:/w");
        reread.Projects.Single().DeviceId.ShouldBe(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        reread.Projects.Single().Agents["claude-web-1"].WorkDir.ShouldBe("E:/cb2");
    }

    [Fact]
    public void A_project_view_never_changes_which_project_it_is()
    {
        var store = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM" });
        ProjectsApi.Add(store, "https://board2.test", "CB2", null, null).ShouldBeNull();
        var view = store.ForEnrolment(store.Current.Projects[0].Key);
        view.Update(c => c.Project = "OTHER");
        store.Current.Projects.Single().Project.ShouldBe("CB2");
        ProjectsApi.Add(store, "https://board3.test", "bim", null, null).ShouldNotBeNull(); // the first project's key
        ProjectsApi.Add(store, "ftp://x", "X", null, null).ShouldNotBeNull();
    }

    [Fact]
    public void Run_slots_are_counted_per_app_across_projects_and_a_usage_limit_pauses_the_app_here()
    {
        var clock = new FakeTimeProvider(HostHarness.Start);
        var slots = new MachineSlots(new ConfigStore(null, new ClientConfig { RunSlots = { ["claude-code"] = 2 } }), clock);
        slots.TryAcquire("Claude Code", out _, out _).ShouldBeTrue();
        slots.TryAcquire("claude", out _, out _).ShouldBeTrue();
        slots.TryAcquire("claude-code", out var retry, out var why).ShouldBeFalse();
        why.ShouldContain("all 2 claude-code run slots");
        retry.ShouldBe(HostHarness.Start + MachineSlots.Retry);
        slots.TryAcquire("kilo", out _, out _).ShouldBeTrue(); // no cap for an app not listed
        slots.Release("claude-code");
        slots.TryAcquire("claude-code", out _, out _).ShouldBeTrue();

        slots.Pause("kilo-code", HostHarness.Start.AddHours(1));
        slots.TryAcquire("kilo", out retry, out why).ShouldBeFalse();
        retry.ShouldBe(HostHarness.Start.AddHours(1));
        clock.Advance(TimeSpan.FromHours(1));
        slots.TryAcquire("kilo", out _, out _).ShouldBeTrue();

        // CB-3822: the board may end or shorten the pause, never make it longer.
        slots.Pause("kilo-code", clock.GetUtcNow().AddDays(21));
        slots.Shorten("kilo", clock.GetUtcNow().AddHours(2));
        slots.Shorten("kilo", clock.GetUtcNow().AddHours(9));
        slots.PausedUntil("kilo").ShouldBe(clock.GetUtcNow().AddHours(2));
        slots.Shorten("kilo", null);
        slots.TryAcquire("kilo", out _, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task Two_projects_never_run_more_of_an_app_than_its_machine_slots()
    {
        var shared = new MachineSlots(new ConfigStore(null, new ClientConfig { RunSlots = { ["fake"] = 1 } }), new FakeTimeProvider(HostHarness.Start));
        using var bim = new HostHarness(slots: shared);
        using var cb2 = new HostHarness(c => c.Project = "CB2", slots: shared);
        bim.AddAgent();
        cb2.AddAgent();
        bim.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", null, 7);
        cb2.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-2", null, 8);

        var (_, running) = await bim.StartRunAsync();
        (await cb2.Host.WakeAsync("claude-web-1", "test")).Outcome.ShouldBe(WakeOutcome.SlotsBusy);
        cb2.Log.Snapshot(_ => true, 50).ShouldContain(e => e.Message.Contains("run slots of this machine are taken"));

        running.ExitWith(0);
        await HostHarness.Eventually(() => shared.Running().Count == 0);
        (await cb2.StartRunAsync()).Wake.Outcome.ShouldBe(WakeOutcome.Started);
    }

    [Fact]
    public async Task Local_drain_shares_supervisor_state_across_enrolments_so_CB2_sees_it()
    {
        var sharedSupervisor = new SupervisorState();
        using var bim = new HostHarness(c =>
        {
            c.Project = "BIM";
            c.Agents["claude-web-1"] = new() { AutoClaim = true };
        });
        using var cb2 = new HostHarness(c =>
        {
            c.Project = "CB2";
            c.Agents["claude-web-1"] = new() { AutoClaim = true };
        });
        bim.Host.Supervisor = sharedSupervisor;
        cb2.Host.Supervisor = sharedSupervisor;
        bim.AddAgent();
        cb2.AddAgent();

        var claimRequests = new List<ClaimRequest>();
        cb2.Api.ClaimFactory = req =>
        {
            claimRequests.Add(req);
            return new ClaimResponse([], null, "", null, false);
        };

        sharedSupervisor.LocalDraining = true;
        await cb2.Host.WakeAsync("claude-web-1", "test");
        claimRequests.Count.ShouldBe(1);
        claimRequests[0].ClaimCard.ShouldBeFalse();
    }
}
