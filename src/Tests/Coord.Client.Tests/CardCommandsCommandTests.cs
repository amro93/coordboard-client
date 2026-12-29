using System.Net;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3067: the owner's yes to a card's commands is typed in a terminal on that computer, to the texts shown there. No agent,
/// script or board can give it, and taking it back stops the next run.
/// </summary>
public sealed class CardCommandsCommandTests
{
    private const string Build = "dotnet build";
    private const string Test = "dotnet test";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The running client's answers: what it reads from the board for a card, by local path.</summary>
    private sealed class LocalClient(Func<string, object?> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Asked.Add(path);
            var body = answer(path);
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json") });
        }
    }

    private static ConfigStore Store(params string[] allowed) => new(null, new ClientConfig
    {
        Server = "https://board.test",
        Project = "BIM",
        DeviceName = "Office PC",
        CardCommandsAllowed = [.. allowed],
        Projects = [new EnrolmentConfig { Server = "https://board.test", Project = "OPS" }],
    });

    private static CardCommandsAnswer Card(ConfigStore store, string card, params (string Gate, string Text)[] commands) =>
        new("BIM", "Office PC", card, "board", CardCommandsLocal.Rows(store.Current, commands.Select(c => new CardCommand(c.Gate, c.Text))), null);

    private static async Task<(int Code, string Out, string Err, LocalClient Local)> RunAsync(ConfigStore store, Func<string, object?> answer,
        string? typed, params string[] args)
    {
        var local = new LocalClient(answer);
        using var http = new HttpClient(local) { BaseAddress = new Uri("http://127.0.0.1:7788") };
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await CardCommandsCommand.ExecuteAsync(args, store, output, error, inputRedirected: typed is null,
            typed is null ? TextReader.Null : new StringReader(typed), http);
        return (code, output.ToString(), error.ToString(), local);
    }

    [Fact]
    public async Task Approve_without_a_terminal_is_refused_and_writes_nothing()
    {
        var store = Store();

        var (code, _, err, local) = await RunAsync(store, _ => Card(store, "BIM-1", ("build", Build)), typed: null, "approve", "BIM-1");

        code.ShouldBe(2);
        err.ShouldContain("needs a terminal on this computer");
        err.ShouldContain("No agent or script can give it");
        local.Asked.ShouldBeEmpty();
        store.Current.CardCommandsAllowed.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("no\n")]
    [InlineData("y\n")]
    [InlineData("YES\n")]
    [InlineData("")]
    public async Task Anything_but_a_typed_yes_writes_nothing(string typed)
    {
        var store = Store();

        var (code, output, _, _) = await RunAsync(store, _ => Card(store, "BIM-1", ("build", Build)), typed, "approve", "BIM-1");

        code.ShouldBe(1);
        output.ShouldContain("not approved: nothing was written.");
        store.Current.CardCommandsAllowed.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_typed_yes_allows_the_texts_that_were_shown_each_in_full_with_its_gate()
    {
        var store = Store(Build);
        var longCommand = "./check.sh " + new string('x', 400);

        var (code, output, _, local) = await RunAsync(store,
            _ => Card(store, "BIM-1", ("build", Build), ("test", Test), ("smoke", longCommand)), "yes\n", "approve", "BIM-1");

        code.ShouldBe(0);
        local.Asked.ShouldBe(["/api/local/card-commands/cards/BIM-1"]); // read once: what was printed is what is stored
        output.ShouldContain("  build: dotnet build   (already allowed)");
        output.ShouldContain("  test: dotnet test");
        output.ShouldContain("  smoke: " + longCommand); // never cut: the owner sees all of it
        output.ShouldContain("on Office PC with your rights");
        output.ShouldContain("Type yes to allow these 2 commands: ");
        output.ShouldContain("Move BIM-1 to To do");
        store.Current.CardCommandsAllowed.ShouldBe([Build, Test, longCommand]);
    }

    [Fact]
    public async Task A_command_with_a_sign_that_is_not_shown_cannot_be_allowed()
    {
        var store = Store();
        const string hidden = "dotnet test\u202E";

        var (code, output, err, _) = await RunAsync(store, _ => Card(store, "BIM-1", ("build", Build), ("test", hidden)), "yes\n", "approve", "BIM-1");

        code.ShouldBe(1);
        err.ShouldContain("test can't be allowed, it has a sign that is not shown");
        output.ShouldNotContain(hidden);
        output.ShouldNotContain("Type yes");
        store.Current.CardCommandsAllowed.ShouldBeEmpty(); // not the other command of the card either
    }

    [Fact]
    public async Task The_merge_commands_have_their_own_yes()
    {
        var store = Store();

        var (code, output, _, local) = await RunAsync(store,
            _ => Card(store, CardCommandLedger.MergeKey, ("merge[1]", "dotnet build -c Release")), "yes\n", "approve", "--merge");

        code.ShouldBe(0);
        local.Asked.ShouldBe(["/api/local/card-commands/merge"]);
        output.ShouldContain("Commands of the merge step of BIM");
        store.Current.CardCommandsAllowed.ShouldBe(["dotnet build -c Release"]);
    }

    [Fact]
    public async Task A_card_of_another_project_is_allowed_for_that_project_only()
    {
        var store = Store();

        var (code, _, _, local) = await RunAsync(store,
            _ => new CardCommandsAnswer("OPS", "Office PC", "OPS-7", "board", [new CommandRow("build", Build, false, null)], null), "yes\n", "approve", "OPS-7");

        code.ShouldBe(0);
        local.Asked.ShouldBe(["/projects/OPS/api/local/card-commands/cards/OPS-7"]);
        store.Current.CardCommandsAllowed.ShouldBeEmpty();
        store.Current.Projects.Single().CardCommandsAllowed.ShouldBe([Build]);
    }

    [Fact]
    public async Task A_card_whose_commands_cannot_be_read_allows_nothing()
    {
        var store = Store();

        var (code, _, err, _) = await RunAsync(store,
            _ => new CardCommandsAnswer("BIM", "Office PC", "BIM-9", null, [], "no agent on this computer holds BIM-9"), "yes\n", "approve", "BIM-9");

        code.ShouldBe(1);
        err.ShouldContain("not approved: no agent on this computer holds BIM-9");
        store.Current.CardCommandsAllowed.ShouldBeEmpty();
    }

    [Fact]
    public async Task Revoke_clears_the_projects_list_and_the_next_check_refuses()
    {
        var store = Store(Build, Test);
        CardCommands.Check(store.Current, "BIM-1", [new("build", Build)], null).ShouldBeNull();

        var (code, output, _, _) = await RunAsync(store, _ => null, typed: null, "revoke");

        code.ShouldBe(0);
        output.ShouldContain("revoked: 2 commands taken off the list of BIM");
        store.Current.CardCommandsAllowed.ShouldBeEmpty();
        CardCommands.Check(store.Current, "BIM-1", [new("build", Build)], null).ShouldNotBeNull();
    }

    [Fact]
    public async Task Show_lists_what_is_allowed_and_what_waits_with_the_command_to_type()
    {
        var store = Store(Build);
        var ledger = new CardCommandLedger();
        ledger.Refused("BIM", "BIM-1", [new("build", Build), new("test", Test)], DateTimeOffset.UnixEpoch);

        var (code, output, _, _) = await RunAsync(store, _ => CardCommandsLocal.Overview(store.Current, ledger), typed: null, "show");

        code.ShouldBe(0);
        output.ShouldContain("may run on Office PC for project BIM");
        output.ShouldContain("  dotnet build");
        output.ShouldContain("Waits for your yes: BIM-1");
        output.ShouldContain("  test: dotnet test");
        output.ShouldContain("  to allow: coordboard-client card-commands approve BIM-1");
    }

    [Theory] // CB-3814: the approve line would be refused for these
    [InlineData("dotnet test\nrm x", "it has a line break")]
    [InlineData("dotnet test\u202E", "it has a sign that is not shown")]
    public async Task Show_sends_the_owner_to_the_board_for_a_command_that_can_never_be_allowed(string never, string why)
    {
        var store = Store();
        var ledger = new CardCommandLedger();
        ledger.Refused("BIM", "BIM-1", [new("build", Build), new("test", never)], DateTimeOffset.UnixEpoch);
        ledger.Refused("BIM", "BIM-2", [new("build", Build)], DateTimeOffset.UnixEpoch);

        var (code, output, _, _) = await RunAsync(store, _ => CardCommandsLocal.Overview(store.Current, ledger), typed: null, "show");

        code.ShouldBe(0);
        output.ShouldContain($"  test: (not shown: {why})");
        output.ShouldContain("  test can't be allowed: change it on the board.");
        output.ShouldNotContain("card-commands approve BIM-1");
        output.ShouldContain("  to allow: coordboard-client card-commands approve BIM-2"); // the other card is not touched by it
    }

    [Fact]
    public async Task The_running_client_reads_the_cards_commands_fresh_from_the_board_and_falls_back_to_what_it_refused()
    {
        var config = new ClientConfig { Project = "BIM", DeviceName = "Office PC", CardCommandsAllowed = [Build] };
        config.Agents["claude-web-1"] = new AgentLocalConfig { Supervised = true };
        var ledger = new CardCommandLedger();
        var spec = JsonSerializer.Serialize(new { verify = new { build = Build, test = Test } });
        var api = new FakeServerApi { CardRuns = key => key == "BIM-1" ? new CardRunDto("BIM-1", "blocked", "blocked", 4, null, null, 0, 3, null, spec) : null };

        var fresh = await CardCommandsLocal.ForCardAsync("BIM-1", config, ledger, api, CancellationToken.None);
        fresh.Source.ShouldBe("board");
        fresh.Commands.ShouldBe([new CommandRow("build", Build, true, null), new CommandRow("test", Test, false, null)]);

        ledger.Refused("BIM", "BIM-2", [new("build", "make")], DateTimeOffset.UnixEpoch);
        var remembered = await CardCommandsLocal.ForCardAsync("BIM-2", config, ledger, api, CancellationToken.None);
        remembered.Source.ShouldBe("refused");
        remembered.Commands.ShouldBe([new CommandRow("build", "make", false, null)]);

        (await CardCommandsLocal.ForCardAsync("BIM-3", config, ledger, api, CancellationToken.None)).Problem.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_board_is_told_of_a_yes_a_refusal_and_a_yes_taken_back()
    {
        var store = Store();
        store.Update(c => c.DeviceId = Guid.NewGuid());
        var api = new FakeServerApi();
        var ledger = CardCommandReporter.Attach(new CardCommandLedger(), store, api, new Coordboard.Client.Hosting.ActivityLog(TimeProvider.System));

        ledger.Refused("BIM", "BIM-1", [new("build", Build), new("test", Test)], DateTimeOffset.UnixEpoch);
        await HostHarness.Eventually(() => api.CardCommandReports.Count == 1);
        store.Update(c => c.CardCommandsAllowed = [Build, Test]);
        await HostHarness.Eventually(() => api.CardCommandReports.Count == 2);
        store.Update(c => c.CardCommandsAllowed = [Build]);
        await HostHarness.Eventually(() => api.CardCommandReports.Count == 3);

        api.CardCommandReports.Select(r => $"{r.Action} {r.Card ?? "-"}: {string.Join(" | ", r.Commands)}").ShouldBe([
            "refused BIM-1: dotnet build | dotnet test",
            "allowed -: dotnet build | dotnet test",
            "revoked -: dotnet test",
        ]);
    }
}
