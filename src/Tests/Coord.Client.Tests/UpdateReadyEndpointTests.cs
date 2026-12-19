using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Update;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>CB-2086: the update helper's one-time readiness handshake, served only when this start was started by it.</summary>
public sealed class UpdateReadyEndpointTests
{
    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(string? token)
    {
        var app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = new InMemoryCredentialStore(),
            ServerApi = new FakeServerApi(),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            UpdateReadyToken = token,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            CliFind = _ => null, // CB-656: no real CLI on this machine is probed by the tests
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        return (app, client);
    }

    [Fact]
    public async Task Update_ready_answers_only_with_the_token_the_helper_issued()
    {
        var (app, client) = await StartAsync("the-nonce");
        try
        {
            using (var noHeader = await client.GetAsync("/api/local/update-ready"))
            {
                noHeader.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            }

            using (var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/local/update-ready"))
            {
                wrong.Headers.Add(UpdateReady.Header, "not-the-nonce");
                using var resp = await client.SendAsync(wrong);
                resp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            }

            using (var right = new HttpRequestMessage(HttpMethod.Get, "/api/local/update-ready"))
            {
                right.Headers.Add(UpdateReady.Header, "the-nonce");
                using var ok = await client.SendAsync(right);
                ok.StatusCode.ShouldBe(HttpStatusCode.OK);
                var doc = await ok.Content.ReadFromJsonAsync<JsonElement>();
                doc.GetProperty("version").GetString().ShouldBe(AgentReportBuilder.ClientVersion);
            }
        }
        finally
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Update_ready_is_closed_when_this_start_was_not_an_update()
    {
        var (app, client) = await StartAsync(null);
        try
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/local/update-ready"))
            {
                req.Headers.Add(UpdateReady.Header, "anything");
                using var resp = await client.SendAsync(req);
                resp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            }

            using (var admin = new HttpRequestMessage(HttpMethod.Get, "/api/local/update-ready"))
            {
                admin.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
                using var resp = await client.SendAsync(admin);
                resp.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            }
        }
        finally
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }
}
