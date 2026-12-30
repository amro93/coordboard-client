using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3067: a supervised card's commands come from the board, written by anybody who may edit cards. The supervisor on a
/// computer starts them only after that computer's owner allowed their exact text there. A card with a command that is not
/// allowed gets no agent run: it is blocked and says which command, on which computer, and what the owner types.
/// </summary>
public sealed class CardCommandsSupervisorTests
{
    private const string Handle = "claude-web-1";
    private const string Card = "BIM-1";
    private const long Fence = 4;
    private const string Build = "dotnet build";
    private const string Test = "dotnet test";
    private const string ToolCall = """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Read","input":{"file_path":"a.cs"}}]}}""";

    private static string Spec(string? build, string? test, params (string Name, string Command)[] acceptance) => JsonSerializer.Serialize(new
    {
        allowedPaths = new[] { "src/" },
        forbiddenPaths = Array.Empty<string>(),
        verify = new { build, test },
        acceptance = acceptance.Select(a => new { name = a.Name, command = a.Command }),
    });

    /// <summary>The card as the board keeps it. Its commands are whatever a member wrote on it last.</summary>
    private sealed class BoardCard
    {
        public string Step { get; set; } = "claimed";
        public string? Spec { get; set; }
        public AgentReportDto? Report { get; set; }
        public bool Claimed { get; set; } = true;
    }

    private static (HostHarness H, BoardCard Board) Supervised(string? spec, params string[] allowed)
    {
        var h = new HostHarness(c =>
        {
            c.DeviceName = "Office PC";
            c.Agents[Handle] = new AgentLocalConfig { Supervised = true };
            c.CardCommandsAllowed = [.. allowed];
        });
        h.AddAgent();
        var board = new BoardCard { Spec = spec };
        var device = h.Config.Current.DeviceId!.Value.ToString();
        h.Api.ClaimFactory = _ =>
        {
            var claimed = board.Claimed;
            board.Claimed = false;
            return FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), Card) with
            {
                CurrentCard = new CurrentCard(Card, "Card", "In progress", null, Fence, board.Step, true, device),
                CardClaimed = claimed,
            };
        };
        h.Api.RunStepFailure = to =>
        {
            if (to == "running") board.Report = null;
            board.Step = to;
            return null;
        };
        h.Api.CardRuns = key => key == Card ? new CardRunDto(Card, "doing", "active", Fence, board.Step, device, 0, 3, board.Report, board.Spec) : null;
        return (h, board);
    }

    [Fact]
    public async Task A_member_sets_a_build_command_and_a_supervised_agent_on_another_owners_computer_claims_the_card_nothing_is_started()
    {
        var (h, board) = Supervised(Spec("make all", Test)); // the owner of Office PC allowed nothing
        using var _ = h;

        var wake = await h.Host.WakeAsync(Handle, "test");

        wake.Outcome.ShouldBe(WakeOutcome.CommandsNotAllowed);
        h.Runner.Started.ShouldBeEmpty();        // no agent run, and so no check step that could start a command
        board.Step.ShouldBe("claimed");          // the card never went to running here
        var block = h.Api.Blocks.Single();
        block.Card.ShouldBe(Card);
        block.Fence.ShouldBe(Fence);
        block.Reason.ShouldBe("verify build: \"make all\" is not allowed on Office PC. The owner of that computer "
            + "can allow it there, in a terminal: coordboard-client card-commands approve BIM-1. Then move the card to To do.");
        h.Host.Find(Handle)!.Card.ShouldBeNull();
        // The local page and the terminal command show what waits, with every command of the card.
        var waiting = h.Host.Driver.Commands.Waiting(h.Config.Current).Single();
        waiting.Card.ShouldBe(Card);
        waiting.Commands.Select(c => c.Gate).ShouldBe(["build", "test"]);
    }

    [Fact]
    public async Task A_card_with_only_an_acceptance_command_that_is_not_allowed_is_blocked_too()
    {
        var (h, _) = Supervised(Spec(Build, Test, ("smoke", "./smoke.sh")), Build, Test);
        using var __ = h;

        (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.CommandsNotAllowed);

        h.Runner.Started.ShouldBeEmpty();
        h.Api.Blocks.Single().Reason.ShouldStartWith("verify smoke: \"./smoke.sh\" is not allowed on Office PC.");
    }

    [Fact]
    public async Task A_card_whose_commands_the_owner_allowed_runs_as_before()
    {
        var (h, board) = Supervised(Spec(Build, Test), Build, Test);
        using var _ = h;
        h.Api.RunStepFailure = to =>
        {
            board.Step = to;
            if (to == "checking") board.Report = new AgentReportDto("done", "built and tested", Fence, DateTimeOffset.UtcNow);
            return null;
        };

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Handle, ToolCall);

        h.Runner.Started.Count.ShouldBe(1);
        h.Host.Driver.Commands.StartOf("BIM", Card, Fence).ShouldBe(CardCommands.Fingerprint(CardCommands.OfSpec(board.Spec)));
        h.Host.Driver.Commands.Waiting(h.Config.Current).ShouldBeEmpty();
        // CB-3178: the commands are allowed, but this agent has no work folder to run them in, so the card does not pass.
        h.Api.Blocks.Single().Reason.ShouldStartWith("verify work_folder:");
        board.Step.ShouldBe("checking");
    }

    [Fact]
    public async Task Commands_changed_on_the_board_during_the_run_are_not_started_even_when_the_new_ones_are_allowed()
    {
        var (h, board) = Supervised(Spec(Build, Test), Build, Test, "dotnet test --no-build");
        using var _ = h;
        h.Api.RunStepFailure = to =>
        {
            board.Step = to;
            if (to == "checking")
            {
                board.Spec = Spec(Build, "dotnet test --no-build"); // a member edits the card while the agent works
                board.Report = new AgentReportDto("done", "built and tested", Fence, DateTimeOffset.UtcNow);
            }

            return null;
        };

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Handle, ToolCall);

        var block = h.Api.Blocks.Single();
        block.Reason.ShouldStartWith("verify commands: the commands of BIM-1 were changed during the run, so none of them was started on Office PC.");
        board.Step.ShouldBe("checking"); // never verifying
        h.Host.Find(Handle)!.Card.ShouldBeNull();
        h.Host.Driver.Commands.Waiting(h.Config.Current).ShouldBeEmpty(); // no yes is missing
    }

    [Fact]
    public async Task A_yes_taken_back_during_the_run_blocks_the_card_at_its_check()
    {
        var (h, board) = Supervised(Spec(Build, Test), Build, Test);
        using var _ = h;
        h.Api.RunStepFailure = to =>
        {
            board.Step = to;
            if (to == "checking")
            {
                h.Config.Update(c => c.CardCommandsAllowed = []); // card-commands revoke, typed while the agent works
                board.Report = new AgentReportDto("done", "built and tested", Fence, DateTimeOffset.UtcNow);
            }

            return null;
        };

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Handle, ToolCall);

        h.Api.Blocks.Single().Reason.ShouldStartWith($"verify build: \"{Build}\" is not allowed on Office PC.");
        board.Step.ShouldBe("checking");
    }

    [Fact]
    public async Task When_the_board_cannot_be_read_before_the_turn_the_turn_goes_on_and_the_check_before_the_commands_still_refuses()
    {
        var (h, board) = Supervised(Spec(Build, Test)); // nothing is allowed here
        using var _ = h;
        var healthy = h.Api.CardRuns!;
        var reads = 0;
        h.Api.CardRuns = key => ++reads == 1 ? throw new ServerApiException(503, "board busy") : healthy(key);
        h.Api.RunStepFailure = to =>
        {
            board.Step = to;
            if (to == "checking") board.Report = new AgentReportDto("done", "built and tested", Fence, DateTimeOffset.UtcNow);
            return null;
        };

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1), Handle, ToolCall);

        h.Runner.Started.Count.ShouldBe(1); // an outage does not stop the work
        h.Api.Blocks.Single().Reason.ShouldStartWith($"verify build: \"{Build}\" is not allowed on Office PC.");
        board.Step.ShouldBe("checking");    // never verifying
    }

    [Fact]
    public async Task After_a_restart_the_client_still_knows_what_the_run_started_with()
    {
        var dir = Directory.CreateTempSubdirectory("card-commands-").FullName;
        try
        {
            var file = Path.Combine(dir, CardCommandLedger.FileName);
            var first = new CardCommandLedger(file);
            first.Start("BIM", Card, Fence, CardCommands.Fingerprint(CardCommands.OfSpec(Spec(Build, Test))));

            // The client stops and starts again; meanwhile the card's commands were changed to others that are allowed here.
            var restarted = new CardCommandLedger(file);
            var config = new ClientConfig { Project = "BIM", DeviceName = "Office PC", CardCommandsAllowed = [Build, Test, "make all"] };
            var failure = await VerifyGates.RunAsync(Spec("make all", Test), null,
                new CommandCheck(config, Card, restarted.StartOf("BIM", Card, Fence)), CancellationToken.None);

            failure.ShouldNotBeNull().Gate.ShouldBe("commands");
            restarted.StartOf("BIM", Card, Fence + 1).ShouldBeNull(); // a new claim starts with the commands it has then
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_yes_in_one_project_counts_for_no_other_project_on_the_same_computer()
    {
        var machine = new ClientConfig
        {
            Server = "https://board.test",
            Project = "BIM",
            CardCommandsAllowed = [Build],
            Projects = [new EnrolmentConfig { Server = "https://board.test", Project = "OPS" }],
        };
        var store = new ConfigStore(null, machine);
        var ops = store.ForEnrolment(store.Current.Projects[0].Key);

        CardCommands.IsAllowed(store.Current, Build).ShouldBeTrue();
        CardCommands.IsAllowed(ops.Current, Build).ShouldBeFalse();

        ops.Update(c => c.CardCommandsAllowed = [Test]);

        CardCommands.IsAllowed(ops.Current, Test).ShouldBeTrue();
        CardCommands.IsAllowed(store.Current, Test).ShouldBeFalse();
        store.Current.CardCommandsAllowed.ShouldBe([Build]);
    }

    [Fact]
    public void Another_project_or_board_in_the_first_place_starts_without_the_yes()
    {
        var store = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", CardCommandsAllowed = [Build] });

        store.Update(c => c.Server = "https://other.test");

        store.Current.CardCommandsAllowed.ShouldBeEmpty();
    }

    [Fact]
    public void The_claim_says_that_this_client_checks_commands()
    {
        JsonSerializer.Serialize(new ClaimRequest(Guid.Empty, 5, Supervised: true), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .ShouldContain("\"commandCheck\":true");
    }
}
