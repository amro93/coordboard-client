using System.Net;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1966 (slice 4): the running client's two projects each send their own requests. The machine's container and the
/// other project's container get their own HttpClient, and each carries its own tenant header on every request; the
/// second project no longer borrows the first project's client.
/// </summary>
public sealed class ProjectConnectionContainerTests
{
    /// <summary>Records the host and tenant header of every request that reaches the shared primary handler.</summary>
    private sealed class Capture : HttpMessageHandler
    {
        public List<(string Host, string? Tenant)> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.RequestUri!.Host, request.Headers.TryGetValues("tenant", out var v) ? string.Join(",", v) : null));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task Each_project_container_sends_with_its_own_client_and_its_own_tenant_header()
    {
        var capture = new Capture();
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig
            {
                Server = "https://board.test",
                Tenant = "acme",
                Project = "BIM",
                DeviceId = Guid.NewGuid(),
                Projects = [new EnrolmentConfig { Server = "https://board2.test", Tenant = "globex", Project = "CB2", DeviceId = Guid.NewGuid() }],
            }),
            CredentialStore = new CredentialVault(new InMemoryCredentialStore()),
            ServerApi = new FakeServerApi(),
            EnrolmentServerApi = _ => new FakeServerApi(),
            StateStore = AgentStateStore.InMemory(),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ServerHandler = capture,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        var enrolments = app.Services.GetRequiredService<Enrolments>();
        await enrolments.SyncAsync();

        var root = app.Services.GetRequiredService<HttpClient>();
        var other = enrolments.ServicesOf("CB2")!.GetRequiredService<HttpClient>();
        other.ShouldNotBeSameAs(root);

        using (await root.GetAsync("https://board.test/api/v1/ping")) { }
        using (await other.GetAsync("https://board2.test/api/v1/ping")) { }

        capture.Sent.ShouldBe([("board.test", "acme"), ("board2.test", "globex")]);
    }
}
