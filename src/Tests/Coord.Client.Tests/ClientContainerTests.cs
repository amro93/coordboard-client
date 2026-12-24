using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1493: what the running client gets from its own container. The other tests build these classes by hand, so they
/// stayed green while the container handed out an app catalog with no app in it.
/// </summary>
public sealed class ClientContainerTests
{
    private static WebApplication Build(FakeServerApi api, Action<IServiceCollection>? services = null) => ClientApp.Build([], new ClientOverrides
    {
        Config = new ConfigStore(null, new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            DeviceId = Guid.NewGuid(),
            Projects = [new EnrolmentConfig { Server = "https://board2.test", Tenant = "acme", Project = "CB2", DeviceId = Guid.NewGuid() }],
        }),
        CredentialStore = new InMemoryCredentialStore(),
        ServerApi = api,
        EnrolmentServerApi = _ => new FakeServerApi(),
        StateStore = AgentStateStore.InMemory(),
        ProcessRunner = new FakeProcessRunner(),
        Admin = new LocalAdmin("admin-secret", "cli-secret"),
        RunWorker = false,
        ConfigureWebHost = w =>
        {
            w.UseTestServer();
            if (services is not null) w.ConfigureServices(services);
        },
    });

    [Fact]
    public async Task The_running_client_knows_every_app_in_each_project()
    {
        await using var app = Build(new FakeServerApi());
        await app.StartAsync();
        var enrolments = app.Services.GetRequiredService<Enrolments>();
        await enrolments.SyncAsync();

        foreach (var services in new[] { app.Services, enrolments.ServicesOf("CB2")! })
        {
            var keys = services.GetRequiredService<IAgentAppCatalog>().All.Select(p => p.Key).ToList();
            keys.ShouldBe(AgentAppCatalog.Default.All.Select(p => p.Key));
            keys.ShouldContain("claude-code");
            keys.ShouldContain("codex");
            keys.ShouldContain("goose");
        }
    }

    [Fact]
    public async Task Open_window_of_the_running_client_does_not_say_Claude_Code_has_no_window()
    {
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "claude-web-1", "Web", "claude-code", null, ["web"], false, false, null));
        await using var app = Build(api);
        await app.StartAsync();
        app.Services.GetRequiredService<AgentHost>().SyncAgents(api.AgentList);

        // The agent has no folder (and Claude Code may not be installed here): refused before anything starts, for that reason.
        var result = await app.Services.GetRequiredService<AgentWindowOpener>().OpenAsync("claude-web-1");

        result.Status.ShouldBe(AgentWindowOpener.Refused);
        result.Detail.ShouldNotContain("has no window to open");
    }

    [Fact]
    public async Task No_class_the_container_builds_asks_for_a_list_that_nobody_registers()
    {
        // .NET's container fills an IEnumerable<T> nobody registered with an empty list, and prefers the longest
        // constructor it can fill: a class with a list in a second constructor silently gets nothing. Register an instance
        // or a factory instead.
        IServiceCollection? all = null;
        await using var app = Build(new FakeServerApi(), s => all = s);

        var registered = all.ShouldNotBeNull().Select(d => d.ServiceType).ToHashSet();
        var built = all.Where(d => !d.IsKeyedService && d.ImplementationType is { } t && t.Assembly == typeof(ClientApp).Assembly)
            .Select(d => d.ImplementationType!).Distinct().ToList();
        built.Count.ShouldBeGreaterThan(30); // the client's registrations are really in the list

        var traps = from type in built
                    from constructor in type.GetConstructors()
                    from parameter in constructor.GetParameters()
                    let list = parameter.ParameterType
                    where list.IsGenericType && list.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                    let item = list.GetGenericArguments()[0]
                    where !registered.Contains(item)
                    select $"{type.Name}({list.GetGenericArguments()[0].Name} list {parameter.Name})";
        traps.ShouldBeEmpty();
    }
}
