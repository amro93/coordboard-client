using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3609: the check whether an app speaks ACP starts the app in the agent's folder, and the app starts the board connection that
/// folder names. A real process stands in for that connection: a child of the started app that asks to attach.
/// </summary>
public sealed class AcpCheckRunTests : IDisposable
{
    private const string Handle = "kilo-dev-3";

    private readonly string _dir = Directory.CreateTempSubdirectory("cb3609-").FullName;

    private readonly AcpOptions _options = new() { HandshakeTimeout = TimeSpan.FromSeconds(5) };

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>An app that starts one child, writes its number down and never answers.</summary>
    private AcpAgentCommand App() => new("/bin/sh", ["-c", $"sleep 60 & echo $! > '{_dir}/new'; mv '{_dir}/new' '{_dir}/pid'; cat > /dev/null"]);

    private async Task<int> ChildAsync()
    {
        var file = Path.Combine(_dir, "pid");
        await HostHarness.Eventually(() => File.Exists(file));
        return int.Parse((await File.ReadAllTextAsync(file)).Trim(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task CB3609_the_check_of_an_app_leaves_no_run_although_the_app_starts_the_board_connection()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "uses a /bin/sh script");
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;
        var host = app.Services.GetRequiredService<AgentHost>();
        var acp = new AcpSessionClient(new StdioAcpTransportFactory(_options, NullLogger<StdioAcpTransport>.Instance), _options, NullLogger<AcpSessionClient>.Instance);
        var discovery = new AcpDiscovery(acp, new FakeServerApi(), new FakeDeviceTokens(), new ConfigStore(null, new ClientConfig()), TimeProvider.System, new ActivityLog(TimeProvider.System));

        var checking = discovery.CheckCommandAsync(App(), _dir, CancellationToken.None);
        var child = await ChildAsync();
        using var res = await AttachAsync(client, child);

        res.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe(AttachRefusals.OnlyChecked);
        (await checking).Supported.ShouldBeFalse("it never answered");
        await host.ReleaseLostRunsAsync();
        host.AttachedRuns().ShouldBeEmpty();
        host.Find(Handle)!.Runs.ShouldBeEmpty();
        AcpChecks.Started(child, null).ShouldBeTrue("an attach sent just before the end is refused too");
    }

    [Fact]
    public async Task CB3609_the_same_connection_under_an_app_that_is_not_a_check_attaches_and_its_end_is_a_lost_run()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "uses a /bin/sh script");
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;
        var host = app.Services.GetRequiredService<AgentHost>();
        using var transport = new StdioAcpTransport(App(), _dir, _options, NullLogger.Instance);
        transport.Start();
        var child = await ChildAsync();

        using var res = await AttachAsync(client, child);
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await transport.EndAsync(TimeSpan.Zero)).ShouldBeTrue();
        await host.ReleaseLostRunsAsync();

        host.Find(Handle)!.Runs.ShouldHaveSingleItem().Error.ShouldNotBeNull().ShouldContain($"process {child} is gone", Case.Sensitive, "what the check left behind before");
    }

    private static async Task<HttpResponseMessage> AttachAsync(HttpClient client, int pid)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/local/attach")
        {
            Content = JsonContent.Create(new AttachRequest(Handle, pid, Takeover: true, AttachVia.Mcp, $"coordboard-client mcp {Handle}")),
        };
        req.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        return await client.SendAsync(req);
    }

    private async Task<(WebApplication App, HttpClient Client)> StartAsync()
    {
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Handle, "Kilo 3", "kilo-code", null, ["dev"], false, false, null));
        var store = CredentialVault.InMemory();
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
            AntigravityHomes = () => [_dir],
        });
        await app.StartAsync();
        var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        app.Services.GetRequiredService<AgentHost>().SyncAgents(api.AgentList);
        return (app, client);
    }
}
