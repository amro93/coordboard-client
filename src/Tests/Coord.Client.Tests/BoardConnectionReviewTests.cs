using System.Net;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-1966 review: the running client's shared HttpClient, wired as ClientApp wires it.</summary>
public sealed class BoardConnectionReviewTests
{
    private sealed class Board(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string Host, string? Bearer, string? Tenant)> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.RequestUri!.Host, request.Headers.Authorization?.Parameter,
                request.Headers.TryGetValues("tenant", out var v) ? string.Join(",", v) : null));
            return Task.FromResult(answer(Sent.Count - 1));
        }
    }

    private sealed class Device : IDeviceTokenSource
    {
        public int Invalidations;

        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult($"device-{Invalidations + 1}");

        public void Invalidate() => Invalidations++;
    }

    private static HttpResponseMessage Refused() =>
        new(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"detail":"refused"}""") };

    [Fact]
    public async Task A_second_401_reaches_the_caller_without_a_third_send_over_the_connections_client()
    {
        var board = new Board(_ => Refused());
        var device = new Device();
        var tokens = new FakeTokenProvider(device, new FakeAgentTokens());
        var config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Tenant = "acme", Project = "BIM", DeviceId = Guid.NewGuid() });
        using var connection = new BoardConnection(new Uri("https://board.test"), "BIM", "acme", tokens, board);
        var api = new HttpServerApi(connection.Http, config, TimeSpan.FromMilliseconds(1), tokens: tokens);

        await Should.ThrowAsync<ServerApiException>(() =>
            api.GetAgentTokenAsync(BoardBearer.Device, "BIM", "claude-web-1", Guid.NewGuid(), ["coord.*"], default));

        board.Sent.Count.ShouldBe(2);
        device.Invalidations.ShouldBe(1);
    }

    private static WebApplicationHandle Start(Board board, ClientConfig config)
    {
        var store = new ConfigStore(null, config);
        var app = ClientApp.Build([], new ClientOverrides
        {
            Config = store,
            CredentialStore = new CredentialVault(new InMemoryCredentialStore()),
            ServerApi = new FakeServerApi(),
            StateStore = AgentStateStore.InMemory(),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ServerHandler = board,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        return new WebApplicationHandle(app, app.Services, store);
    }

    private sealed record WebApplicationHandle(IAsyncDisposable App, IServiceProvider Services, ConfigStore Config) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    [Fact]
    public async Task A_download_from_another_host_does_not_carry_the_tenant()
    {
        var board = new Board(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        await using var client = Start(board, new ClientConfig { Server = "https://board.test", Tenant = "acme", Project = "BIM", DeviceId = Guid.NewGuid() });
        var root = Path.Combine(Path.GetTempPath(), "cb1966-" + Guid.NewGuid().ToString("N"));

        try
        {
            await Should.ThrowAsync<PrivateNodeException>(() => client.Services.GetRequiredService<PrivateNodeRuntime>().EnsureAsync(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        board.Sent.ShouldBe([("nodejs.org", null, null)]);
    }

    [Fact]
    public async Task A_tenant_set_while_the_client_runs_is_sent_without_a_restart()
    {
        var board = new Board(_ => new HttpResponseMessage(HttpStatusCode.OK));
        await using var client = Start(board, new ClientConfig());
        var http = client.Services.GetRequiredService<HttpClient>(); // the MCP proxy takes it when the client starts

        client.Config.Update(c =>
        {
            c.Server = "https://board.test";
            c.Tenant = "acme";
            c.Project = "BIM";
        });
        using (await http.GetAsync("https://board.test/mcp")) { }

        board.Sent.ShouldBe([("board.test", null, "acme")]);
    }
}
