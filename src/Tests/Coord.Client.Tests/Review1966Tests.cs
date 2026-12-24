using System.Net;
using System.Text;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Coord.Client.Tests;

public sealed class Review1966Tests
{
    private sealed class Board : HttpMessageHandler
    {
        public List<(string Host, string? Tenant, string? Bearer)> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Sent) Sent.Add((request.RequestUri!.Host, request.Headers.TryGetValues("tenant", out var v) ? string.Join(",", v) : null, request.Headers.Authorization?.Parameter));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""", Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Two_projects_of_the_running_client_send_their_own_token_and_tenant()
    {
        var (one, two) = (new Uri("https://board.test"), new Uri("https://board2.test"));
        var vault = new CredentialVault(new InMemoryCredentialStore());
        using (var k1 = DeviceKeys.Generate()) await new DeviceKeys(vault).SaveAsync(CredentialKeys.DeviceKey(one, "BIM"), k1);
        using (var k2 = DeviceKeys.Generate()) await new DeviceKeys(vault).SaveAsync(CredentialKeys.DeviceKey(two, "CB2"), k2);
        var board = new Board();
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig
            {
                Server = one.AbsoluteUri, Tenant = "acme", Project = "BIM", DeviceId = Guid.NewGuid(),
                Projects = [new EnrolmentConfig { Server = two.AbsoluteUri, Tenant = "globex", Project = "CB2", DeviceId = Guid.NewGuid() }],
            }),
            CredentialStore = vault,
            ServerApi = new FakeServerApi { DeviceTokenPrefix = "first" },
            EnrolmentServerApi = _ => new FakeServerApi { DeviceTokenPrefix = "second" },
            StateStore = AgentStateStore.InMemory(),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ServerHandler = board,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        var enrolments = app.Services.GetRequiredService<Enrolments>();
        await enrolments.SyncAsync();

        async Task SendAsync(IServiceProvider services, Uri server)
        {
            var c = services.GetRequiredService<IBoardConnection>();
            c.Http.ShouldBeSameAs(services.GetRequiredService<HttpClient>());
            using var send = new HttpMessageInvoker(new AuthHandler(c.Tokens) { InnerHandler = new HttpClientSender(c.Http) });
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server, "/api/x"));
            request.Options.Set(AuthHandler.AuthKey, BoardAuth.Device);
            using (await send.SendAsync(request, default)) { }
        }

        await SendAsync(app.Services, one);
        await SendAsync(enrolments.ServicesOf("CB2")!, two);
        await SendAsync(app.Services, one);
        board.Sent.ShouldBe([("board.test", "acme", "first-1"), ("board2.test", "globex", "second-1"), ("board.test", "acme", "first-1")]);
    }
}
