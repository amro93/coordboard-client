using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-697: Antigravity reads one global MCP config, so an entry there for a Kilo agent starts that agent's board server
/// from every agy window, which took over (and doubled) kilo-dev-3/-4's sessions. A stray app never takes another
/// agent's session: mcp refuses a launch from the wrong app, link refuses to write one, and the doctor finds and removes
/// the stray entries.
/// </summary>
public sealed class StrayAppTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private const string Exe = @"D:\Repos\coordboard-agent-tools\coordboard-cb-client-2c83c00\coordboard-client.exe";
    private const string MyConfig = @"D:\Repos\coordboard-agent-tools\client.json";

    private readonly string _temp = Directory.CreateTempSubdirectory("cb697-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private static ProcessInfo T(int pid, int parent, string name, string? cmd, int minutesAgo) => new(pid, parent, name, cmd, Now.AddMinutes(-minutesAgo));

    #region Launcher app and the process tree

    [Theory]
    [InlineData("agy.exe", "antigravity")]
    [InlineData("AGY", "antigravity")]
    [InlineData("Antigravity.exe", "antigravity")]
    [InlineData("kilo.exe", "kilo-code")]
    [InlineData("kilo", "kilo-code")]
    [InlineData("claude.exe", "claude-code")]
    [InlineData("node.exe", null)]
    [InlineData("cmd.exe", null)]
    [InlineData("Code.exe", null)]
    [InlineData("", null)]
    public void LauncherApps_Should_MapAProcessNameToItsApp(string name, string? app) =>
        LauncherApps.FromProcessName(name).ShouldBe(app);

    [Fact]
    public void LauncherApps_Should_FindAgyThroughAShell_When_AgyStartsTheMcpServer()
    {
        var system = new SystemSnapshot(
        [
            T(1, 0, "explorer.exe", null, 120),
            T(10, 1, "agy.exe", "agy", 60),
            T(11, 10, "cmd.exe", "cmd /c coordboard-client mcp kilo-dev-3", 5),
            T(12, 11, "coordboard-client.exe", $"\"{Exe}\" mcp kilo-dev-3 --config {MyConfig}", 5),
        ], new Dictionary<int, IReadOnlyList<int>>());

        var above = LauncherApps.Above(system, 12);

        above.ShouldNotBeNull();
        above.Value.Process.Pid.ShouldBe(10);
        above.Value.App.ShouldBe("antigravity");
    }

    [Fact]
    public async Task McpLauncher_Should_BeNull_When_NothingAboveIsAnApp()
    {
        var probe = new FixedProbe(new SystemSnapshot([T(12, 99, "coordboard-client.exe", $"\"{Exe}\" mcp kilo-dev-3", 5)], new Dictionary<int, IReadOnlyList<int>>()));

        (await McpStdioCommand.LauncherAsync(probe, 12)).ShouldBeNull();
    }

    #endregion

    #region /attach refuses a server another app started

    private async Task<(WebApplication App, HttpClient Client)> StartAsync()
    {
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "kilo-dev-3", "Kilo 3", "kilo-code", null, ["dev"], false, false, null));
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "antigravity-dev", "Agy", "antigravity", null, ["dev"], false, false, null));
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "mystery", "Mystery", null, null, ["dev"], false, false, null));
        var store = new InMemoryCredentialStore();
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = store,
            ServerApi = api,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            CliFind = _ => null,
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
            AntigravityHomes = () => [_temp],
        });
        await app.StartAsync();
        var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        app.Services.GetRequiredService<AgentHost>().SyncAgents(api.AgentList);
        return (app, client);
    }

    private static async Task<HttpResponseMessage> AttachAsync(HttpClient client, string handle, string? launcherApp)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/local/attach")
        {
            Content = JsonContent.Create(new AttachRequest(handle, Environment.ProcessId, Takeover: true, AttachVia.Mcp, $"coordboard-client mcp {handle}",
                LauncherApp: launcherApp, LauncherProcess: launcherApp is null ? null : "agy.exe", LauncherPid: 4711)),
        };
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        return await client.SendAsync(req);
    }

    [Fact]
    public async Task Attach_Should_Refuse409AndAttachNothing_When_AntigravityStartsAKiloAgent()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;

        using var res = await AttachAsync(client, "kilo-dev-3", "antigravity");

        res.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await res.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().ShouldBe(AttachRefusals.WrongApp);
        var detail = problem.GetProperty("detail").GetString()!;
        detail.ShouldStartWith("kilo-dev-3 is a Kilo Code agent; this board server was started by Antigravity (agy.exe pid 4711), so it is not attached.");
        detail.ShouldContain("coordboard-kilo-dev-3");
        detail.ShouldContain("doctor --fix --yes");
        var host = app.Services.GetRequiredService<AgentHost>();
        host.AttachedRuns().ShouldBeEmpty();
        host.Find("kilo-dev-3")!.RunId.ShouldBeNull();
    }

    [Theory]
    [InlineData("kilo-dev-3", "kilo-code")] // the same app
    [InlineData("kilo-dev-3", null)] // launcher unknown
    [InlineData("mystery", "antigravity")] // board app unknown
    [InlineData("antigravity-dev", "antigravity")]
    public async Task Attach_Should_Attach_When_TheAppsMatchOrEitherIsUnknown(string handle, string? launcherApp)
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;

        using var res = await AttachAsync(client, handle, launcherApp);

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        app.Services.GetRequiredService<AgentHost>().AttachedRuns().ShouldContain(r => r.Handle == handle);
    }

    [Fact]
    public async Task LocalAttacher_Should_NeverRetry_When_TheClientRefusedTheWrongApp()
    {
        var calls = 0;
        using var handler = new StubHandler(_ =>
        {
            calls++;
            var body = JsonSerializer.Serialize(new { title = AttachRefusals.WrongApp, detail = "kilo-dev-3 is a Kilo Code agent; this board server was started by Antigravity (agy.exe pid 1), so it is not attached." });
            return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(body, Encoding.UTF8, "application/problem+json") };
        });
        var clock = new FakeTimeProvider(Now);
        await using var attacher = new LocalAttacher("kilo-dev-3", TextWriter.Null, _ => Task.FromResult<string?>("secret"),
            new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:7788") }, clock);

        (await attacher.TryAttachAsync(takeover: true, TimeSpan.FromSeconds(20))).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMinutes(1));
        (await attacher.ConnectionAsync(renew: false, CancellationToken.None)).ShouldBeNull();
        (await attacher.ConnectionAsync(renew: true, CancellationToken.None)).ShouldBeNull();

        calls.ShouldBe(1);
        attacher.RefusedForGood.ShouldBeTrue();
        attacher.LastReason.ShouldStartWith("kilo-dev-3 is a Kilo Code agent");

        // Each call is answered with the reason itself, not "try again shortly".
        var output = new StringWriter();
        using var http = new HttpClient();
        await McpStdioCommand.PumpAsync(http, attacher.ConnectionAsync, new StringReader("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""" + "\n"),
            output, TextWriter.Null, CancellationToken.None, () => attacher.LastReason, 7788, () => attacher.RefusedForGood);
        var error = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("error").GetProperty("message").GetString()!;
        error.ShouldStartWith("kilo-dev-3 is a Kilo Code agent");
        error.ShouldNotContain("Try again");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }

    #endregion

    #region link --app antigravity only for Antigravity agents

    private static FakeServerApi Board(string handle, string? app)
    {
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), handle, handle, app, null, ["dev"], false, false, null));
        return api;
    }

    [Fact]
    public async Task Link_Should_RefuseAndWriteNothing_When_AKiloAgentIsLinkedForAntigravity()
    {
        var error = await LinkCommand.CheckAppAsync(Board("kilo-dev-3", "kilo-code"), "token", "CB", Guid.NewGuid(), "kilo-dev-3", "antigravity");

        error.ShouldBe("kilo-dev-3 is a kilo-code agent; Antigravity's MCP config is global (every agy window on this machine starts it), so only Antigravity agents belong there. Use --app kilo.");
        Directory.Exists(Path.Combine(_temp, ".gemini")).ShouldBeFalse(); // nothing written
    }

    [Fact]
    public async Task Link_Should_WriteTheEntry_When_AnAntigravityAgentIsLinkedForAntigravity()
    {
        (await LinkCommand.CheckAppAsync(Board("antigravity-dev", "antigravity"), "token", "CB", Guid.NewGuid(), "antigravity-dev", "antigravity")).ShouldBeNull();
        (await LinkCommand.CheckAppAsync(Board("kilo-dev-3", "kilo-code"), "token", "CB", Guid.NewGuid(), "kilo-dev-3", "kilo")).ShouldBeNull(); // other apps unchanged
        (await LinkCommand.CheckAppAsync(Board("mystery", null), "token", "CB", Guid.NewGuid(), "mystery", "antigravity")).ShouldBeNull(); // board names no app

        var written = AgentLink.Link("antigravity", "antigravity-dev", _temp, Exe, MyConfig, userProfile: _temp);

        var file = written.ShouldHaveSingleItem();
        file.ShouldStartWith(Path.Combine(_temp, ".gemini"));
        File.ReadAllText(file).ShouldContain("coordboard-antigravity-dev");
    }

    #endregion

    #region doctor: stray-antigravity-entry

    private static string Entry(string handle) =>
        $$"""{"command":{{JsonSerializer.Serialize(Exe)}},"args":["mcp","{{handle}}","--config",{{JsonSerializer.Serialize(MyConfig)}},"--workspace","D:\\w"]}""";

    private static string McpConfig() =>
        """{"mcpServers":{"stitch":{"command":"npx","args":["stitch"]},"board_y":{"serverUrl":"http://127.0.0.1:7806/mcp"},"coordboard-antigravity-dev":"""
        + Entry("antigravity-dev") + ""","coordboard-kilo-dev-3":""" + Entry("kilo-dev-3") + ""","coordboard-kilo-dev-4":""" + Entry("kilo-dev-4") + """},"theme":"dark"}""";

    private DoctorContext Context(IEnumerable<ProcessInfo>? processes = null, Dictionary<string, string>? files = null)
    {
        var cfg = new ClientConfig { Server = "http://localhost:8080", Project = "CB", DeviceId = Guid.NewGuid(), Port = 7789 };
        files ??= new(StringComparer.OrdinalIgnoreCase) { [Path.Combine(_temp, "mcp_config.json")] = McpConfig() };
        files.TryAdd(MyConfig, """{"port":7789}""");
        AgentState Agent(string handle, string app) => new(handle) { App = app };
        return new DoctorContext(Now, cfg, MyConfig, ["antigravity-dev", "kilo-dev-3"],
            [Agent("antigravity-dev", "antigravity"), Agent("kilo-dev-3", "kilo-code")], [], DeviceStatuses.Approved, "live",
            new SystemSnapshot([.. processes ?? []], new Dictionary<int, IReadOnlyList<int>>()), c => c, p => files.GetValueOrDefault(p), [_temp]);
    }

    [Fact]
    public void Doctor_Should_FindEachStrayEntry_When_AntigravityListsAgentsThatAreNotItsOwn()
    {
        var findings = DoctorChecks.StrayAntigravityEntry(Context()).ToList();

        findings.Select(f => f.Id).ShouldBe(["stray-antigravity-entry:kilo-dev-3", "stray-antigravity-entry:kilo-dev-4"]);
        var kilo3 = findings[0];
        kilo3.Severity.ShouldBe(Severities.High);
        kilo3.FixKind.ShouldBe(FixKinds.Confirm);
        kilo3.Card.ShouldBe("CB-697");
        kilo3.Evidence.ShouldContain($"coordboard-kilo-dev-3 in {Path.Combine(_temp, "mcp_config.json")}");
        kilo3.Evidence.ShouldContain("a Kilo Code agent on the board");
        findings[1].Evidence.ShouldContain("not homed on this device");
        DoctorChecks.All.ShouldContain(c => c.Name == "stray-antigravity-entry");
    }

    [Fact]
    public void Doctor_Should_FindNothing_When_OnlyAntigravityAgentsAreListed()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(_temp, "mcp_config.json")] = """{"mcpServers":{"coordboard-antigravity-dev":""" + Entry("antigravity-dev") + "}}",
        };

        DoctorChecks.StrayAntigravityEntry(Context(files: files)).ShouldBeEmpty();
    }

    [Fact]
    public async Task DoctorFix_Should_RemoveOnlyTheStrayEntries_When_ThePersonConfirms()
    {
        var file = Path.Combine(_temp, "mcp_config.json");
        var original = McpConfig();
        File.WriteAllText(file, original, new UTF8Encoding(false));
        Task<DoctorReport> Doctor(CancellationToken _)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [file] = File.ReadAllText(file) };
            var c = Context(files: files);
            return Task.FromResult(new DoctorReport(Now, 0, [.. DoctorChecks.StrayAntigravityEntry(c)]));
        }

        var fixer = new DoctorFixer(Doctor, [new StrayAntigravityEntryFix(() => [_temp], () => MyConfig, () => 7789)], new FakeTimeProvider(Now)) { VerifyDelay = TimeSpan.Zero };

        // Without a yes: reported only, the file is untouched.
        var asked = await fixer.FixAsync();
        asked.Results.ShouldAllBe(r => r.Outcome == FixOutcomes.NotAuto);
        File.ReadAllText(file).ShouldBe(original);

        var done = await fixer.FixAsync(confirm: true);

        done.Results.ShouldAllBe(r => r.Outcome == FixOutcomes.Fixed);
        done.After.Findings.ShouldBeEmpty();
        File.ReadAllText(file + ".bak").ShouldBe(original);
        var bytes = File.ReadAllBytes(file);
        bytes.Take(3).ShouldNotBe(new byte[] { 0xEF, 0xBB, 0xBF }); // UTF-8 without a BOM
        using var doc = JsonDocument.Parse(bytes);
        var servers = doc.RootElement.GetProperty("mcpServers");
        servers.EnumerateObject().Select(p => p.Name).ShouldBe(["stitch", "board_y", "coordboard-antigravity-dev"]);
        servers.GetProperty("board_y").GetProperty("serverUrl").GetString().ShouldBe("http://127.0.0.1:7806/mcp");
        doc.RootElement.GetProperty("theme").GetString().ShouldBe("dark");
    }

    [Fact]
    public void TwoLaunchers_Should_NameTheAppThatStartedEachMcpServer()
    {
        var processes = new[]
        {
            T(1, 0, "explorer.exe", null, 300),
            T(10, 1, "agy.exe", "agy", 60),
            T(11, 10, "coordboard-client.exe", $"\"{Exe}\" mcp kilo-dev-3 --config {MyConfig}", 5),
            T(20, 1, "kilo.exe", "kilo", 90),
            T(21, 20, "coordboard-client.exe", $"\"{Exe}\" mcp kilo-dev-3 --config {MyConfig}", 80),
        };

        var c = Context(processes);
        var finding = DoctorChecks.TwoLaunchers(c).ShouldHaveSingleItem();

        finding.Evidence.ShouldContain("started by agy.exe (Antigravity) pid 10");
        finding.Evidence.ShouldContain("started by kilo.exe (Kilo Code) pid 20");
        DoctorChecks.AppSessions(c).ShouldHaveSingleItem().Evidence.ShouldContain("agy.exe pid 10 (Antigravity)");
    }

    #endregion

    private sealed class FixedProbe(SystemSnapshot snapshot) : ISystemProbe
    {
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => Task.FromResult(snapshot);
    }
}
