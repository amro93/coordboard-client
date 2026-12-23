using System.Net;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2364: approving a computer created its agent with the app "other", which the board can never wake, and
/// <c>link --app</c> did not repair it. The client now names the app it finds, or the one the person chose.
/// </summary>
public sealed class SignInAgentAppTests
{
    private const string Agent = "coord-client-1";

    private sealed class Locator : IAppLocator
    {
        public HashSet<string> Installed { get; } = [];

        public string? Find(string command) => Installed.Contains(command) ? $"/usr/local/bin/{command}" : null;
    }

    private sealed class Bench : IDisposable
    {
        public Bench(params string[] installed)
        {
            foreach (var i in installed) Locator.Installed.Add(i);
            App = new SignInAgentApp(H.Api, H.DeviceTokens, H.Config, Locator, H.Log);
        }

        public HostHarness H { get; } = new();

        public Locator Locator { get; } = new();

        public SignInAgentApp App { get; }

        public AgentLocalConfig Local => H.Config.Current.Agents[Agent];

        public Task LoopAsync(string? boardApp = "other") => App.EnsureAsync([Info(boardApp)], default);

        public void Dispose() => H.Dispose();
    }

    private static AgentInfo Info(string? app) => new(Guid.NewGuid(), Agent, Agent, app, null, ["universal_agent"], false, false, null);

    [Fact]
    public async Task After_the_approval_the_agent_gets_the_app_found_on_the_computer()
    {
        using var b = new Bench("kilo");

        var said = await b.App.ChooseAsync(Agent, null, default);

        b.H.Api.AppsSet.ShouldBe([(Agent, "kilo-code")]);
        (b.Local.App, b.Local.PendingApp).ShouldBe(("kilo-code", null));
        said.ShouldBe(["Agent app: Kilo Code (found on this computer)."]);
    }

    [Fact]
    public async Task With_several_installed_the_first_of_the_list_is_taken_and_the_others_are_named()
    {
        using var b = new Bench("kilo", "claude");

        var said = await b.App.ChooseAsync(Agent, null, default);

        b.H.Api.AppsSet.ShouldBe([(Agent, "claude-code")]);
        said.Count.ShouldBe(2);
        said[1].ShouldContain("Also found: Kilo Code");
        said[1].ShouldContain($"coordboard-client link {Agent} --app kilo");
    }

    [Theory]
    [InlineData("as you chose).", "claude", "kilo")]
    [InlineData("not installed here yet", "claude")]
    public async Task The_app_the_person_chose_wins_over_the_ones_found(string says, params string[] installed)
    {
        using var b = new Bench(installed);

        var said = await b.App.ChooseAsync(Agent, "kilo", default);

        b.H.Api.AppsSet.ShouldBe([(Agent, "kilo-code")]);
        said.ShouldHaveSingleItem().ShouldContain(says);
    }

    [Fact]
    public async Task With_no_app_installed_the_agent_waits_and_gets_the_app_once_it_is_there()
    {
        using var b = new Bench();

        (await b.App.ChooseAsync(Agent, null, default))[0].ShouldContain("No AI agent app was found");
        await b.LoopAsync();
        b.H.Api.AppsSet.ShouldBeEmpty();

        b.Locator.Installed.Add("claude");
        await b.LoopAsync();
        await b.LoopAsync("claude-code");

        b.H.Api.AppsSet.ShouldBe([(Agent, "claude-code")]);
        b.Local.PendingApp.ShouldBeNull();
    }

    [Fact]
    public async Task An_app_chosen_on_the_board_meanwhile_is_kept()
    {
        using var b = new Bench();
        await b.App.ChooseAsync(Agent, null, default);
        b.Locator.Installed.Add("claude");

        await b.LoopAsync("codex");

        b.H.Api.AppsSet.ShouldBeEmpty();
        b.Local.PendingApp.ShouldBeNull();
    }

    [Fact]
    public async Task An_agent_that_did_not_come_from_a_sign_in_is_never_touched()
    {
        using var b = new Bench("claude");

        await b.LoopAsync();

        b.H.Api.AppsSet.ShouldBeEmpty();
        b.H.Config.Current.Agents.ShouldNotContainKey(Agent);
    }

    [Fact]
    public async Task A_board_that_refuses_or_is_older_does_not_fail_the_sign_in_and_is_tried_again()
    {
        using var b = new Bench("claude");
        b.H.Api.SetAppFailure = new ServerApiException(404, "not found");

        (await b.App.ChooseAsync(Agent, null, default)).ShouldHaveSingleItem().ShouldContain("keeps trying");
        await b.LoopAsync();
        b.Local.App.ShouldBeNull();
        b.H.Log.Snapshot().Count(e => e.Message.Contains("could not set the app", StringComparison.Ordinal)).ShouldBe(1);

        b.H.Api.SetAppFailure = null;
        await b.LoopAsync();
        b.H.Api.AppsSet.ShouldBe([(Agent, "claude-code")]);
        b.Local.App.ShouldBe("claude-code");
    }

    [Theory]
    [InlineData("other")]
    [InlineData("claude-code")]
    public async Task Link_app_changes_the_app_on_the_board_and_here(string before)
    {
        using var b = new Bench();
        b.H.Config.Update(c => c.Agents[Agent] = new AgentLocalConfig { App = before, PendingApp = SignInAgentApp.AnyApp });

        var (line, error) = await LinkCommand.SetAppAsync(b.H.Api, "device-token", "BIM", b.H.Config, Agent, "kilo-code");

        error.ShouldBeNull();
        line.ShouldBe($"{Agent}'s app is now kilo-code on the board");
        b.H.Api.AppsSet.ShouldBe([(Agent, "kilo-code")]);
        (b.Local.App, b.Local.PendingApp).ShouldBe(("kilo-code", null));
    }

    [Fact]
    public async Task Link_app_that_the_board_refuses_changes_nothing_here_and_says_so()
    {
        using var b = new Bench();
        b.H.Config.Update(c => c.Agents[Agent] = new AgentLocalConfig { App = "claude-code" });
        b.H.Api.SetAppFailure = new ServerApiException(403, "homed on Laptop, not this device");

        var (line, error) = await LinkCommand.SetAppAsync(b.H.Api, "device-token", "BIM", b.H.Config, Agent, "kilo-code");

        line.ShouldBeNull();
        error!.ShouldContain("homed on Laptop, not this device");
        b.Local.App.ShouldBe("claude-code");
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, AgentLocalConfig.AttachedSessionApp)]
    public async Task An_agent_set_to_attached_only_stays_attached_only(bool flag, string? marker)
    {
        using var b = new Bench("claude");
        b.H.Config.Update(c => c.Agents[Agent] = new AgentLocalConfig { App = marker, AttachedOnly = flag, PendingApp = SignInAgentApp.AnyApp });

        // The loop leaves it alone; link --app changes the board's app, and the agent is still never started by the client.
        await b.LoopAsync();
        b.H.Api.AppsSet.ShouldBeEmpty();
        await LinkCommand.SetAppAsync(b.H.Api, "device-token", "BIM", b.H.Config, Agent, "kilo-code");

        b.H.Api.AppsSet.ShouldBe([(Agent, "kilo-code")]);
        b.Local.IsAttachedOnly.ShouldBeTrue();
        b.Local.App.ShouldBe(marker ?? "kilo-code");
    }

    [Fact]
    public async Task The_board_is_told_with_the_device_token_on_the_agents_own_address()
    {
        var handler = new Recorder();
        using var http = new HttpClient(handler);
        var api = new HttpServerApi(http, new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM" }));

        (await api.SetAgentAppAsync("device-token", "BIM", Agent, "kilo-code", default)).ShouldBeTrue();

        handler.Seen.ShouldBe($$"""POST https://board.test/api/v1/coord/projects/BIM/agents/{{Agent}}/app Bearer device-token {"app":"kilo-code"}""");
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public string? Seen { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen = $"{request.Method} {request.RequestUri} {request.Headers.Authorization} {await request.Content!.ReadAsStringAsync(cancellationToken)}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"changed":true}""", Encoding.UTF8, "application/json") };
        }
    }
}
