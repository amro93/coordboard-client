using System.Collections.Concurrent;
using System.Text.Json;
using Coordboard.Client.Agents.Acp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SalmonEgg.Acp.Client;

namespace Coord.Client.Tests;

/// <summary>CB-1207: the ACP v1 seam over SalmonEgg.Acp, driven by an in-memory agent (no process, no tokens).</summary>
public sealed class AcpSessionClientTests
{
    private static readonly AcpAgentCommand Agent = new("fake-agent", ["acp"]);

    private static AcpOptions Fast() => new()
    {
        HandshakeTimeout = TimeSpan.FromSeconds(5),
        SessionTimeout = TimeSpan.FromSeconds(5),
        PromptTimeout = TimeSpan.FromSeconds(5),
    };

    private static (AcpSessionClient Client, FakeAgentTransport Agent) Make(FakeAgentTransport.Mode mode, AcpOptions? options = null, ILogger<AcpSessionClient>? logger = null)
    {
        var agent = new FakeAgentTransport(mode);
        var client = new AcpSessionClient(new FakeFactory(agent), options ?? Fast(), logger ?? NullLogger<AcpSessionClient>.Instance);
        return (client, agent);
    }

    [Fact]
    public async Task A_nudge_is_delivered_over_ACP_v1_initialize_session_new_and_prompt()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.Normal);

        var result = await client.DeliverAsync(Agent, "/work", "You have a new message on the board.");

        result.Ok.ShouldBeTrue(result.Detail);
        result.StopReason.ShouldBe("end_turn");
        result.Agent.ShouldBe("fake/1.0");
        agent.Methods.ShouldBe(["initialize", "session/new", "session/prompt"]);
        agent.ProtocolAsked.ShouldBe(1);
        agent.SessionCwd.ShouldBe("/work");
        agent.Disposed.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, "old", null)]
    [InlineData(true, "gone", AcpFailure.NotResumed)]
    [InlineData(false, "old", AcpFailure.NotResumed)]
    public async Task CB1945_an_earlier_conversation_is_opened_again_or_nothing_is(bool loads, string conversation, AcpFailure? failure)
    {
        var agent = new FakeAgentTransport(FakeAgentTransport.Mode.Normal) { LoadsSessions = loads };
        var client = new AcpSessionClient(new FakeFactory(agent), Fast(), NullLogger<AcpSessionClient>.Instance);

        var opened = await client.ReopenAsync(Agent, "/work", conversation);

        opened.Failure?.Failure.ShouldBe(failure);
        agent.Methods.ShouldNotContain("session/new");
        if (failure is not null)
        {
            opened.Session.ShouldBeNull();
            agent.Disposed.ShouldBeTrue("the agent it started ends with it");
            return;
        }

        await using var session = opened.Session!;
        (session.SessionId, session.Resumed, session.CanReopen).ShouldBe(("old", true, true));
    }

    [Fact]
    public async Task CB1945_after_a_lost_connection_a_conversation_the_agent_no_longer_has_becomes_a_new_one_as_before()
    {
        var agent = new FakeAgentTransport(FakeAgentTransport.Mode.Normal) { LoadsSessions = true };
        var client = new AcpSessionClient(new FakeFactory(agent), Fast(), NullLogger<AcpSessionClient>.Instance);

        await using var session = (await client.OpenAsync(Agent, "/work", resumeSessionId: "gone")).Session!;

        (session.SessionId, session.Resumed).ShouldBe(("s1", false));
    }

    [Fact]
    public async Task CB1758_a_picture_and_a_text_go_as_an_image_block_and_an_embedded_resource()
    {
        var dir = Directory.CreateTempSubdirectory("cb1758-acp-");
        try
        {
            var picture = Path.Combine(dir.FullName, "shot.png");
            var text = Path.Combine(dir.FullName, "notes.txt");
            await File.WriteAllBytesAsync(picture, [1, 0, 2]);
            await File.WriteAllTextAsync(text, "hello");
            var agent = new FakeAgentTransport(FakeAgentTransport.Mode.Normal) { PromptCapabilities = """{"image":true,"embeddedContext":true}""" };
            var client = new AcpSessionClient(new FakeFactory(agent), Fast(), NullLogger<AcpSessionClient>.Instance);
            await using var session = (await client.OpenAsync(Agent, "/work")).Session!;
            (session.TakesImages, session.TakesFiles).ShouldBe((true, true));

            var result = await session.PromptAsync("look", [new(picture, "shot.png", "image/png", true), new(text, "notes.txt", "text/plain", false)]);

            result.Ok.ShouldBeTrue(result.Detail);
            var blocks = agent.Prompted!.Value.EnumerateArray().ToList();
            blocks.Select(b => b.GetProperty("type").GetString()).ShouldBe(["text", "image", "resource"]);
            (blocks[1].GetProperty("mimeType").GetString(), blocks[1].GetProperty("data").GetString()).ShouldBe(("image/png", Convert.ToBase64String([1, 0, 2])));
            blocks[2].GetProperty("resource").GetProperty("text").GetString().ShouldBe("hello");
            blocks[2].GetProperty("resource").GetProperty("uri").GetString().ShouldBe(new Uri(text).AbsoluteUri);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CB1758_an_agent_that_says_it_takes_no_pictures_gets_no_prompt_at_all()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.Normal);
        await using var session = (await client.OpenAsync(Agent, "/work")).Session!;
        (session.TakesImages, session.TakesFiles).ShouldBe((false, false));

        (await session.PromptAsync("look", [new("/work/shot.png", "shot.png", "image/png", true)])).Failure.ShouldBe(AcpFailure.Refused);

        agent.Methods.ShouldNotContain("session/prompt");
    }

    [Fact]
    public async Task The_commands_options_go_with_session_new_and_with_nothing_else()
    {
        var meta = new System.Text.Json.Nodes.JsonObject { ["claudeCode"] = new System.Text.Json.Nodes.JsonObject { ["options"] = new System.Text.Json.Nodes.JsonObject { ["effort"] = "high" } } };
        var (client, agent) = Make(FakeAgentTransport.Mode.Normal);
        (await client.DeliverAsync(Agent with { SessionMeta = meta }, "/work", "say \"session/new\"")).Ok.ShouldBeTrue();
        agent.SessionMeta.ShouldNotBeNull().ShouldContain("\"effort\":\"high\"");
        agent.SessionCwd.ShouldBe("/work");

        var (plain, other) = Make(FakeAgentTransport.Mode.Normal);
        (await plain.DeliverAsync(Agent, "/work", "hi")).Ok.ShouldBeTrue();
        (other.SessionMeta ?? "").ShouldNotContain("claudeCode");
    }

    [Fact]
    public async Task A_prompt_cancelled_with_session_cancel_ends_with_the_cancelled_stop_reason()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.WaitsForCancel);
        var opened = await client.OpenAsync(Agent, "/work");
        opened.Ok.ShouldBeTrue();
        await using var session = opened.Session!;

        var prompt = session.PromptAsync("Count to 50.");
        await agent.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));
        await session.CancelAsync();
        var result = await prompt;

        result.Ok.ShouldBeTrue(result.Detail);
        result.StopReason.ShouldBe("cancelled");
        agent.Methods.ShouldContain("session/cancel");
    }

    [Fact]
    public async Task An_agent_on_another_protocol_version_is_refused_and_stopped()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.Protocol2);

        var result = await client.DeliverAsync(Agent, "/work", "nudge");

        result.Ok.ShouldBeFalse();
        result.Failure.ShouldBe(AcpFailure.ProtocolVersion, result.Detail);
        agent.Methods.ShouldNotContain("session/new");
        agent.Disposed.ShouldBeTrue();
    }

    private static readonly AcpMcpServer Board = new("coordboard", "http://127.0.0.1:7788/mcp?project=BIM",
        new Dictionary<string, string> { ["Authorization"] = "Bearer run-token" });

    [Fact]
    public async Task CB1204_the_boards_MCP_goes_to_session_new_when_the_agent_takes_HTTP_MCP()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.HttpMcp);

        var opened = await client.OpenAsync(Agent, "/work", default, [Board]);

        opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
        await using var session = opened.Session!;
        session.McpPassed.ShouldBeTrue();
        using var servers = JsonDocument.Parse(agent.SessionMcpServers!);
        var server = servers.RootElement.EnumerateArray().ShouldHaveSingleItem();
        server.GetProperty("name").GetString().ShouldBe("coordboard");
        server.GetProperty("url").GetString().ShouldBe(Board.Url);
        server.GetProperty("type").GetString().ShouldBe("http");
        var header = server.GetProperty("headers").EnumerateArray().ShouldHaveSingleItem();
        header.GetProperty("name").GetString().ShouldBe("Authorization");
        header.GetProperty("value").GetString().ShouldBe("Bearer run-token");
    }

    [Fact]
    public async Task CB1204_an_agent_without_HTTP_MCP_gets_no_servers_and_keeps_its_own()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.Normal);

        var opened = await client.OpenAsync(Agent, "/work", default, [Board]);

        opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
        await using var session = opened.Session!;
        session.McpPassed.ShouldBeFalse();
        agent.SessionMcpServers.ShouldBe("[]");
    }

    [Fact]
    public async Task CB1204_a_prompt_timeout_given_for_the_turn_replaces_the_default()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.SilentOnPrompt, new AcpOptions
        {
            HandshakeTimeout = TimeSpan.FromSeconds(5),
            SessionTimeout = TimeSpan.FromSeconds(5),
            PromptTimeout = TimeSpan.FromMinutes(5),
        });
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session!;

        var started = DateTime.UtcNow;
        var result = await session.PromptAsync("work", default, TimeSpan.FromMilliseconds(300));

        result.Failure.ShouldBe(AcpFailure.Timeout);
        (DateTime.UtcNow - started).ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(true, "a1")]
    [InlineData(false, "r1")]
    public async Task CB1204_a_permission_request_is_answered_by_the_handler(bool allow, string option)
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.PermissionOnPrompt);
        AcpPermissionRequest? seen = null;
        var opened = await client.OpenAsync(Agent, "/work", default, null, (r, _) =>
        {
            seen = r;
            return Task.FromResult(allow);
        });
        await using var session = opened.Session!;

        var result = await session.PromptAsync("work");

        result.Ok.ShouldBeTrue(result.Detail);
        seen.ShouldNotBeNull();
        seen.InputJson.ShouldNotBeNull().ShouldContain("Edit README.md");
        agent.PermissionAnswer.ShouldNotBeNull().ShouldContain($"\"{option}\"");
        agent.PermissionAnswer.ShouldContain("selected");
    }

    [Fact]
    public async Task CB1204_without_a_handler_or_when_it_fails_a_permission_request_is_rejected_not_left_open()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.PermissionOnPrompt);
        var opened = await client.OpenAsync(Agent, "/work", default, null, (_, _) => throw new InvalidOperationException("board down"));
        await using var session = opened.Session!;
        (await session.PromptAsync("work")).Ok.ShouldBeTrue();
        agent.PermissionAnswer.ShouldNotBeNull().ShouldContain("\"r1\"");

        var (client2, agent2) = Make(FakeAgentTransport.Mode.PermissionOnPrompt);
        var opened2 = await client2.OpenAsync(Agent, "/work");
        await using var session2 = opened2.Session!;
        (await session2.PromptAsync("work")).Ok.ShouldBeTrue();
        agent2.PermissionAnswer.ShouldNotBeNull().ShouldContain("\"r1\"");
    }

    [Fact]
    public async Task CB1713_session_updates_stream_as_console_events()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.UpdatesOnPrompt);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session!;
        var events = new List<AcpSessionUpdateEvent>();
        session.UpdateReceived += ev => { lock (events) events.Add(ev); };

        var result = await session.PromptAsync("work");

        result.Ok.ShouldBeTrue(result.Detail);
        events.Select(e => e.Kind).ShouldBe(["assistant_message_chunk", "assistant_message_chunk", "tool_call", "plan"]);
        JsonSerializer.Serialize(events[0].Data).ShouldContain("Hel");
        JsonSerializer.Serialize(events[1].Data).ShouldContain("lo");
        JsonSerializer.Serialize(events[2].Data).ShouldContain("Run build");
        JsonSerializer.Serialize(events[3].Data).ShouldContain("step");
    }

    private static async Task<List<(string Kind, string Data)>> ConsoleEventsAsync(params string[] updates)
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.UpdatesOnPrompt);
        agent.PromptUpdates = updates;
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session!;
        var events = new List<(string, string)>();
        session.UpdateReceived += ev => { lock (events) events.Add((ev.Kind, JsonSerializer.Serialize(ev.Data))); };
        var result = await session.PromptAsync("work");
        result.Ok.ShouldBeTrue(result.Detail);
        lock (events) return [.. events];
    }

    [Fact]
    public async Task CB2223_usage_reaches_the_console_with_the_context_window_and_the_cost()
    {
        var events = await ConsoleEventsAsync(
            """{"sessionUpdate":"usage_update","used":45000,"size":100000,"cost":{"amount":1.25,"currency":"USD"}}""");

        events.ShouldBe([("usage", """{"used":45000,"size":100000,"cost":{"amount":1.25,"currency":"USD"}}""")]);
    }

    [Theory]
    [InlineData("""{"sessionUpdate":"usage_update","used":45000,"size":100000}""", """{"used":45000,"size":100000}""")]
    [InlineData("""{"sessionUpdate":"usage_update","used":45000}""", """{"used":45000}""")]
    [InlineData("""{"sessionUpdate":"usage_update","used":45000,"size":100000,"cost":{}}""", """{"used":45000,"size":100000}""")]
    [InlineData("""{"sessionUpdate":"usage_update","used":45000,"size":100000,"cost":{"amount":1.25}}""", """{"used":45000,"size":100000}""")]
    [InlineData("""{"sessionUpdate":"usage_update","used":45000,"size":100000,"cost":{"currency":"USD"}}""", """{"used":45000,"size":100000}""")]
    [InlineData("""{"sessionUpdate":"usage_update"}""", null)]
    public async Task CB2223_usage_the_agent_did_not_report_is_left_out_never_a_zero(string update, string? data)
    {
        var events = await ConsoleEventsAsync(update);

        events.ShouldBe(data is null ? [] : [("usage", data)]);
    }

    [Fact]
    public async Task CB2223_the_same_usage_again_adds_no_event()
    {
        // The board keeps 2,000 events a session; an agent may repeat its usage after every chunk.
        const string First = """{"sessionUpdate":"usage_update","used":10,"size":100}""";
        const string Second = """{"sessionUpdate":"usage_update","used":20,"size":100}""";

        var events = await ConsoleEventsAsync(First, First, Second, Second, First);

        events.Select(e => e.Data).ShouldBe(["""{"used":10,"size":100}""", """{"used":20,"size":100}""", """{"used":10,"size":100}"""]);
    }

    [Fact]
    public async Task CB2223_the_session_title_reaches_the_console_and_an_empty_one_is_ignored()
    {
        var events = await ConsoleEventsAsync(
            """{"sessionUpdate":"session_info_update","title":" Fix the console meter "}""",
            """{"sessionUpdate":"session_info_update"}""",
            """{"sessionUpdate":"session_info_update","title":null}""",
            """{"sessionUpdate":"session_info_update","title":"  "}""");

        events.ShouldBe([("session_info", """{"title":"Fix the console meter"}""")]);
    }

    [Fact]
    public async Task CB1938_the_agents_commands_reach_the_console_once_per_change_and_an_empty_list_clears_them()
    {
        const string Two = """{"sessionUpdate":"available_commands_update","availableCommands":[{"name":"compact","description":"Compact the\n conversation","input":{"hint":"[focus]"}},{"name":"/status","description":"Show status"},{"name":"STATUS","description":"again"},{"name":" "}]}""";
        const string None = """{"sessionUpdate":"available_commands_update","availableCommands":[]}""";

        var events = await ConsoleEventsAsync(Two, Two, None);

        events.ShouldBe([
            ("commands", """{"commands":[{"name":"compact","description":"Compact the conversation","hint":"[focus]"},{"name":"status","description":"Show status","hint":null}]}"""),
            ("commands", """{"commands":[]}"""),
        ]);
    }

    [Fact]
    public async Task CB1938_commands_sent_before_anybody_listens_are_kept_on_the_session()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.UpdatesOnPrompt);
        agent.PromptUpdates = ["""{"sessionUpdate":"available_commands_update","availableCommands":[{"name":"compact"}]}"""];
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session!;
        session.Commands.ShouldBeNull();

        (await session.PromptAsync("work")).Ok.ShouldBeTrue();

        session.Commands.ShouldBe([new AcpCommand("compact")]);
    }

    [Theory]
    [InlineData(40, 2000)]
    [InlineData(300, 2000)]
    [InlineData(2000, 0)]
    public void CB1938_a_long_list_fits_one_board_event_and_keeps_whole_names(int count, int description)
    {
        var offered = Enumerable.Range(0, count).Select(i => new AcpCommand($"skill-{i}", new string('é', description), null)).ToList();

        var shown = AcpCommands.Shown(offered);

        JsonSerializer.SerializeToUtf8Bytes(AcpCommands.Data(shown)).Length.ShouldBeLessThanOrEqualTo(AcpCommands.MaxBytes);
        shown.Select(c => c.Name).ShouldBe(offered.Take(shown.Count).Select(c => c.Name));
        if (count <= 300) shown.Count.ShouldBe(count);
    }

    [Fact]
    public async Task A_requested_mode_is_sent_after_session_new()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.Normal);

        var opened = await client.OpenAsync(Agent, "/work", default, null, null, "approve");

        opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
        await using var session = opened.Session!;
        agent.Methods.ShouldBe(["initialize", "session/new", "session/set_mode"]);
        agent.SessionMode.ShouldBe("approve");
        agent.SessionIdForMode.ShouldBe("s1");
    }

    [Fact]
    public async Task A_mode_the_agent_refuses_fails_the_open_as_a_handshake_failure()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.RefuseMode);

        var opened = await client.OpenAsync(Agent, "/work", default, null, null, "approve");

        opened.Ok.ShouldBeFalse();
        opened.Session.ShouldBeNull();
        opened.Failure!.Failure.ShouldBe(AcpFailure.Handshake);
        opened.Failure.Detail.ShouldNotBeNull().ShouldContain("session/set_mode");
        agent.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Without_a_mode_no_set_mode_is_sent()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.Normal);

        var opened = await client.OpenAsync(Agent, "/work");

        opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
        await using var session = opened.Session!;
        agent.Methods.ShouldBe(["initialize", "session/new"]);
    }

    [Fact]
    public void CB1204_an_ACP_command_line_parses_into_executable_and_arguments()
    {
        AcpAgentCommand.Parse(" agy  acp ")!.ShouldSatisfyAllConditions(
            c => c.Executable.ShouldBe("agy"),
            c => c.Arguments.ShouldBe(["acp"]));
        AcpAgentCommand.Parse("claude-agent-acp", new Dictionary<string, string> { ["CLAUDE_CODE_EXECUTABLE"] = "c:/x/claude.exe" })!
            .Environment!["CLAUDE_CODE_EXECUTABLE"].ShouldBe("c:/x/claude.exe");
        AcpAgentCommand.Parse("  ").ShouldBeNull();
        AcpAgentCommand.Parse(null).ShouldBeNull();
    }

    [Fact]
    public async Task CB1717_the_session_models_block_is_read_and_set_model_switches_it()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.ModelsBlock);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        session.Models.ShouldNotBeNull();
        session.Models!.Via.ShouldBe("set_model");
        session.Models.Current.ShouldBe("sonnet");
        session.Models.Available.Select(m => m.Id).ShouldBe(["sonnet", "opus"]);
        session.Models.Available[1].Name.ShouldBe("Opus");

        var switched = await session.SetModelAsync("opus");

        switched.Ok.ShouldBeTrue(switched.Error);
        switched.Current.ShouldBe("opus");
        session.Models.Current.ShouldBe("opus");
        agent.Methods.ShouldContain("session/set_model");
        using var sent = JsonDocument.Parse(agent.ModelSwitch!);
        sent.RootElement.GetProperty("sessionId").GetString().ShouldBe("s1");
        sent.RootElement.GetProperty("modelId").GetString().ShouldBe("opus");
    }

    [Fact]
    public async Task CB1717_a_refused_set_model_returns_the_agents_reason_and_keeps_the_reported_model()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.ModelsBlockRefuses);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        var switched = await session.SetModelAsync("opus");

        switched.Ok.ShouldBeFalse();
        switched.Error.ShouldNotBeNull().ShouldContain("opus is not available on your plan");
        session.Models!.Current.ShouldBe("sonnet");
        // The session still works after the refused request (its answer never reached the ACP library as a stray frame).
        (await session.PromptAsync("hi")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task CB1717_a_model_config_option_is_switched_with_set_config_option_and_shows_what_the_agent_reports()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.ConfigModel);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        session.Models.ShouldNotBeNull();
        session.Models!.Via.ShouldBe("config");
        session.Models.ConfigId.ShouldBe("model");
        session.Models.Current.ShouldBe("sonnet");

        var switched = await session.SetModelAsync("opus");

        switched.Ok.ShouldBeTrue(switched.Error);
        switched.Current.ShouldBe("opus");
        agent.Methods.ShouldContain("session/set_config_option");
        agent.Methods.ShouldNotContain("session/set_model");
        using var sent = JsonDocument.Parse(agent.ModelSwitch!);
        sent.RootElement.GetProperty("configId").GetString().ShouldBe("model");
        sent.RootElement.GetProperty("value").GetString().ShouldBe("opus");
    }

    [Fact]
    public async Task CB1941_the_models_carry_their_descriptions_and_the_reasoning_effort_is_its_own_choice()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.ConfigModelEffort);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        session.Models.ShouldNotBeNull();
        session.Models!.Available.Single(m => m.Id == "sonnet").Description.ShouldBe("Fast and capable");
        session.Models.Available.Single(m => m.Id == "opus").Description.ShouldBeNull();

        session.Effort.ShouldNotBeNull();
        session.Effort!.ConfigId.ShouldBe("effort");
        session.Effort.Current.ShouldBe("medium");
        session.Effort.Available.Select(v => v.Id).ShouldBe(new[] { "low", "medium", "high" });
        session.Effort.Available.Single(v => v.Id == "medium").Description.ShouldBe("Balanced");
    }

    [Fact]
    public async Task CB1941_the_reasoning_effort_is_switched_with_set_config_option_and_an_unlisted_value_is_refused()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.ConfigModelEffort);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        var refused = await session.SetEffortAsync("turbo");
        refused.Ok.ShouldBeFalse();
        agent.Methods.ShouldNotContain("session/set_config_option");

        var switched = await session.SetEffortAsync("high");
        switched.Ok.ShouldBeTrue(switched.Error);
        switched.Current.ShouldBe("high");
        agent.Methods.ShouldContain("session/set_config_option");
        using var sent = JsonDocument.Parse(agent.ModelSwitch!);
        sent.RootElement.GetProperty("configId").GetString().ShouldBe("effort");
        sent.RootElement.GetProperty("value").GetString().ShouldBe("high");
    }

    [Fact]
    public async Task CB1717_an_agent_without_a_model_choice_has_no_models_and_refuses_a_switch()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.Normal);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        session.Models.ShouldBeNull();
        var switched = await session.SetModelAsync("opus");

        switched.Ok.ShouldBeFalse();
        switched.Error.ShouldNotBeNull().ShouldContain("no model choice");
        agent.Methods.ShouldNotContain("session/set_model");
    }

    [Fact]
    public async Task CB1717_a_model_the_agent_does_not_list_is_refused_without_asking_it()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.ModelsBlock);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        var switched = await session.SetModelAsync("gpt-9");

        switched.Ok.ShouldBeFalse();
        agent.Methods.ShouldNotContain("session/set_model");
        session.Models!.Current.ShouldBe("sonnet");
    }

    [Fact]
    public async Task CB1937_the_session_modes_are_read_and_set_mode_switches_them()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.SessionModes);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        session.Modes.ShouldNotBeNull();
        session.Modes!.Current.ShouldBe("default");
        session.Modes.Available.Select(m => m.Id).ShouldBe(["default", "plan", "bypassPermissions"]);
        session.Modes.Available[1].Name.ShouldBe("Plan");
        session.Modes.Available[1].Description.ShouldBe("Plan before editing");

        var switched = await session.SetModeAsync("plan");

        switched.Ok.ShouldBeTrue(switched.Error);
        switched.Current.ShouldBe("plan");
        session.Modes.Current.ShouldBe("plan");
        agent.Methods.ShouldContain("session/set_mode");
        agent.SessionIdForMode.ShouldBe("s1");
        agent.SessionMode.ShouldBe("plan");
        var calls = agent.Methods.Count(m => m == "session/set_mode");
        var unknown = await session.SetModeAsync("frobnicate");
        unknown.Ok.ShouldBeFalse();
        unknown.Error.ShouldNotBeNull().ShouldContain("does not offer that mode");
        agent.Methods.Count(m => m == "session/set_mode").ShouldBe(calls);
    }

    [Fact]
    public async Task CB1937_a_refused_mode_switch_returns_the_agents_reason_and_keeps_the_reported_mode()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.SessionModesRefuseSet);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        var switched = await session.SetModeAsync("plan");

        switched.Ok.ShouldBeFalse();
        switched.Error.ShouldNotBeNull().ShouldContain("unknown mode");
        session.Modes!.Current.ShouldBe("default");
        (await session.PromptAsync("hi")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task CB1937_a_current_mode_update_is_reported_as_a_modes_event()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.SessionModesUpdateOnPrompt);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();
        var events = new List<AcpSessionUpdateEvent>();
        session.UpdateReceived += events.Add;

        (await session.PromptAsync("hi")).Ok.ShouldBeTrue();

        var modeEvent = events.Where(e => e.Kind == "modes").ShouldHaveSingleItem();
        var data = JsonSerializer.SerializeToElement(modeEvent.Data);
        data.GetProperty("current").GetString().ShouldBe("plan");
        var available = data.GetProperty("available").EnumerateArray().ToList();
        available.Select(m => m.GetProperty("id").GetString()).ShouldBe(["default", "plan", "bypassPermissions"]);
        available[1].GetProperty("description").GetString().ShouldBe("Plan before editing");
        session.Modes!.Current.ShouldBe("plan");
    }

    [Fact]
    public async Task CB1937_an_agent_without_session_modes_has_none_and_refuses_a_switch()
    {
        var (client, agent) = Make(FakeAgentTransport.Mode.Normal);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session.ShouldNotBeNull();

        session.Modes.ShouldBeNull();
        var switched = await session.SetModeAsync("plan");

        switched.Ok.ShouldBeFalse();
        switched.Error.ShouldNotBeNull().ShouldContain("no session modes");
        agent.Methods.ShouldNotContain("session/set_mode");
    }

    [Fact]
    public async Task An_initialize_error_is_a_handshake_failure()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.InitError);

        var result = await client.DeliverAsync(Agent, "/work", "nudge");

        result.Failure.ShouldBe(AcpFailure.Handshake);
    }

    [Fact]
    public async Task A_malformed_frame_from_the_agent_fails_the_prompt_at_once_not_at_the_timeout()
    {
        var options = Fast();
        options.PromptTimeout = TimeSpan.FromSeconds(60);
        var (client, _) = Make(FakeAgentTransport.Mode.MalformedOnPrompt, options);

        var started = DateTime.UtcNow;
        var result = await client.DeliverAsync(Agent, "/work", "nudge");

        result.Failure.ShouldBe(AcpFailure.Malformed);
        (DateTime.UtcNow - started).ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task An_agent_that_never_answers_times_out_within_the_step_limit()
    {
        var options = Fast();
        options.PromptTimeout = TimeSpan.FromMilliseconds(300);
        var (client, agent) = Make(FakeAgentTransport.Mode.SilentOnPrompt, options);

        var result = await client.DeliverAsync(Agent, "/work", "nudge");

        result.Failure.ShouldBe(AcpFailure.Timeout);
        agent.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task An_agent_that_exits_mid_prompt_is_an_end_of_file_failure()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.ExitsOnPrompt);

        var result = await client.DeliverAsync(Agent, "/work", "nudge");

        result.Failure.ShouldBe(AcpFailure.Eof);
    }

    [Fact]
    public async Task An_agent_that_is_not_installed_fails_without_an_exception()
    {
        var client = new AcpSessionClient(
            new StdioAcpTransportFactory(Fast(), NullLogger<StdioAcpTransport>.Instance), Fast(), NullLogger<AcpSessionClient>.Instance);

        var result = await client.DeliverAsync(new AcpAgentCommand("cb1207-no-such-agent-" + Guid.NewGuid().ToString("N"), ["acp"]), Path.GetTempPath(), "nudge");

        result.Ok.ShouldBeFalse();
        result.Failure.ShouldBe(AcpFailure.NotInstalled);
    }

    [Fact]
    public async Task A_caller_cancelling_gets_a_cancelled_failure()
    {
        var options = Fast();
        options.PromptTimeout = TimeSpan.FromSeconds(30);
        var (client, agent) = Make(FakeAgentTransport.Mode.SilentOnPrompt, options);
        using var cts = new CancellationTokenSource();

        var delivery = client.DeliverAsync(Agent, "/work", "nudge", cts.Token);
        await agent.PromptSeen.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        var result = await delivery;

        result.Failure.ShouldBe(AcpFailure.Cancelled);
    }

    [Fact]
    public async Task The_prompt_text_never_reaches_the_log()
    {
        var log = new RecordingLogger<AcpSessionClient>();
        var (client, _) = Make(FakeAgentTransport.Mode.MalformedOnPrompt, logger: log);

        await client.DeliverAsync(Agent, "/work", "SECRET-NUDGE-TEXT");

        log.Lines.ShouldNotBeEmpty();
        log.Lines.ShouldAllBe(l => !l.Contains("SECRET-NUDGE-TEXT"));
    }

    [Theory]
    [InlineData("EndTurn", "end_turn")]
    [InlineData("Cancelled", "cancelled")]
    [InlineData("MaxTokens", "max_tokens")]
    [InlineData("end_turn", "end_turn")]
    public void Stop_reasons_read_as_their_ACP_wire_names(string value, string wire) =>
        AcpSessionClient.WireName(value).ShouldBe(wire);

    private sealed class FakeFactory(FakeAgentTransport agent) : IAcpTransportFactory
    {
        public IAcpProcessTransport Create(AcpAgentCommand agentCommand, string folder) => agent;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + " " + exception?.Message);
    }

    [Fact]
    public async Task A_stray_non_json_line_on_stdout_is_skipped_and_the_turn_still_ends()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.NoiseOnPrompt);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session!;

        var result = await session.PromptAsync("work");

        result.Ok.ShouldBeTrue(result.Detail);
        session.IsAlive.ShouldBeTrue();
    }

    [Fact]
    public async Task Too_much_stdout_noise_fails_the_session_as_malformed()
    {
        var options = Fast();
        options.NoiseLinesTolerated = 0;
        options.PromptTimeout = TimeSpan.FromSeconds(60);
        var (client, _) = Make(FakeAgentTransport.Mode.NoiseOnPrompt, options);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session!;

        await session.PromptAsync("work");

        (await session.Ended.WaitAsync(TimeSpan.FromSeconds(5))).ShouldContain("not JSON-RPC");
        session.IsAlive.ShouldBeFalse();
    }

    [Fact]
    public async Task A_prompt_that_times_out_cancels_the_agent_turn()
    {
        var options = Fast();
        options.PromptTimeout = TimeSpan.FromMilliseconds(300);
        var (client, agent) = Make(FakeAgentTransport.Mode.SilentOnPrompt, options);
        var opened = await client.OpenAsync(Agent, "/work");
        await using var session = opened.Session!;

        var result = await session.PromptAsync("work");

        result.Failure.ShouldBe(AcpFailure.Timeout);
        await HostHarness.Eventually(() => agent.Methods.Contains("session/cancel"));
    }

    [Fact]
    public async Task Ended_reports_an_agent_that_exits_and_a_closed_session()
    {
        var (client, _) = Make(FakeAgentTransport.Mode.ExitsOnPrompt);
        var opened = await client.OpenAsync(Agent, "/work");
        var session = opened.Session!;
        session.IsAlive.ShouldBeTrue();

        (await session.PromptAsync("work")).Failure.ShouldBe(AcpFailure.Eof);

        (await session.Ended.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("the agent exited");
        var again = await session.PromptAsync("still there?");
        again.Failure.ShouldBe(AcpFailure.Eof);
        again.Detail.ShouldBe("session/prompt: the agent exited");
        await session.DisposeAsync();

        var (client2, _) = Make(FakeAgentTransport.Mode.Normal);
        var second = (await client2.OpenAsync(Agent, "/work")).Session!;
        await second.DisposeAsync();
        (await second.Ended.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("the session was closed");
    }

    /// <summary>An in-memory ACP v1 agent: answers JSON-RPC requests the way the mode says.</summary>
    private sealed class FakeAgentTransport(FakeAgentTransport.Mode mode) : IAcpProcessTransport
    {
        public enum Mode { Normal, WaitsForCancel, Protocol2, InitError, MalformedOnPrompt, SilentOnPrompt, ExitsOnPrompt, HttpMcp, PermissionOnPrompt, UpdatesOnPrompt, ModelsBlock, ModelsBlockRefuses, ConfigModel, ConfigModelEffort, RefuseMode, NoiseOnPrompt, SessionModes, SessionModesUpdateOnPrompt, SessionModesRefuseSet }

        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _promptSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private JsonElement? _pendingPromptId;

        /// <summary>CB-1758: the promptCapabilities it answers at initialize (JSON), and the blocks of the last prompt.</summary>
        public string? PromptCapabilities { get; init; }

        /// <summary>CB-1945: it can open an earlier session again (loadSession); it knows the session "old" and refuses any other.</summary>
        public bool LoadsSessions { get; init; }

        public JsonElement? Prompted { get; private set; }

        public event EventHandler<AcpTransportMessageReceivedEventArgs>? MessageReceived;

        public event EventHandler<AcpTransportErrorEventArgs>? ErrorOccurred
        {
            add { }
            remove { }
        }

        public ConcurrentQueue<string> MethodLog { get; } = new();

        public string[] Methods => [.. MethodLog];

        public int? ProtocolAsked { get; private set; }

        public string? SessionCwd { get; private set; }

        /// <summary>CB-3616: the _meta of the last session/new or session/load (raw JSON).</summary>
        public string? SessionMeta { get; private set; }

        /// <summary>CB-1204: the mcpServers session/new was given (raw JSON).</summary>
        public string? SessionMcpServers { get; private set; }

        /// <summary>The mode session/set_mode asked for, when it was called.</summary>
        public string? SessionMode { get; private set; }

        /// <summary>The session session/set_mode was given.</summary>
        public string? SessionIdForMode { get; private set; }

        /// <summary>CB-1204: the client's answer to the agent's session/request_permission (raw JSON result).</summary>
        public string? PermissionAnswer { get; private set; }

        public bool Disposed { get; private set; }

        /// <summary>CB-1717: the params of the last session/set_model or session/set_config_option (raw JSON).</summary>
        public string? ModelSwitch { get; private set; }

        public Task PromptSeen => _promptSeen.Task;

        public bool IsConnected => !Disposed;

        public Task Exited => _exited.Task;

        public void Start()
        {
        }

        /// <summary>CB-2223: the session/update payloads UpdatesOnPrompt sends instead of its usual four.</summary>
        public string[]? PromptUpdates { get; set; }

        public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<bool> DisconnectAsync() => Task.FromResult(true);

        public Task<bool> SendMessageAsync(string message, AcpTransportSendOptions options, CancellationToken ct = default) => SendMessageAsync(message, ct);

        public Task<bool> SendMessageAsync(string message, CancellationToken ct = default)
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
            JsonElement? id = root.TryGetProperty("id", out var i) ? i.Clone() : null;
            if (method is null)
            {
                // CB-1204: the client's answer to our permission request; the prompt turn then ends.
                if (id is { ValueKind: JsonValueKind.String } rid && rid.GetString() == "perm-1")
                {
                    PermissionAnswer = root.TryGetProperty("result", out var res) ? res.GetRawText() : root.GetRawText();
                    if (_pendingPromptId is { } pid) Reply(pid, """{"stopReason":"end_turn"}""");
                }

                return Task.FromResult(true);
            }
            MethodLog.Enqueue(method);
            if (method is "session/new" or "session/load") SessionMeta = root.GetProperty("params").TryGetProperty("_meta", out var meta) ? meta.GetRawText() : null;
            switch (method)
            {
                case "initialize":
                    ProtocolAsked = root.GetProperty("params").GetProperty("protocolVersion").GetInt32();
                    if (mode == Mode.InitError) Reply(id, error: """{"code":-32603,"message":"init refused"}""");
                    else Reply(id, "{\"protocolVersion\":" + (mode == Mode.Protocol2 ? 2 : 1) + ",\"agentCapabilities\":"
                        + (mode == Mode.HttpMcp ? "{\"mcpCapabilities\":{\"http\":true,\"sse\":true}}" : PromptCapabilities is { } can ? "{\"promptCapabilities\":" + can + "}" : LoadsSessions ? "{\"loadSession\":true}" : "{}")
                        + ",\"authMethods\":[],\"agentInfo\":{\"name\":\"fake\",\"version\":\"1.0\"}}");
                    break;
                case "session/load":
                    if (root.GetProperty("params").GetProperty("sessionId").GetString() == "old") Reply(id, "{}");
                    else Reply(id, error: """{"code":-32602,"message":"no such session"}""");
                    break;
                case "session/new":
                    SessionCwd = root.GetProperty("params").GetProperty("cwd").GetString();
                    SessionMcpServers = root.GetProperty("params").TryGetProperty("mcpServers", out var servers) ? servers.GetRawText() : null;
                    Reply(id, mode switch
                    {
                        Mode.ModelsBlock or Mode.ModelsBlockRefuses =>
                            """{"sessionId":"s1","models":{"currentModelId":"sonnet","availableModels":[{"modelId":"sonnet","name":"Sonnet"},{"modelId":"opus","name":"Opus"}]}}""",
                        Mode.ConfigModel => """{"sessionId":"s1","configOptions":[{"id":"model","name":"Model","category":"model","type":"select","currentValue":"sonnet","options":[{"value":"sonnet","name":"Sonnet"},{"value":"opus","name":"Opus"}]}]}""",
                        Mode.ConfigModelEffort => """{"sessionId":"s1","configOptions":[{"id":"model","name":"Model","category":"model","type":"select","currentValue":"sonnet","options":[{"value":"sonnet","name":"Sonnet","description":"Fast and capable"},{"value":"opus","name":"Opus"}]},{"id":"effort","name":"Reasoning effort","category":"thought_level","type":"select","currentValue":"medium","options":[{"value":"low","name":"Low"},{"value":"medium","name":"Medium","description":"Balanced"},{"value":"high","name":"High"}]}]}""",
                        Mode.SessionModes or Mode.SessionModesUpdateOnPrompt or Mode.SessionModesRefuseSet =>
                            """{"sessionId":"s1","modes":{"currentModeId":"default","availableModes":[{"id":"default","name":"Default","description":"Ask before acting"},{"id":"plan","name":"Plan","description":"Plan before editing"},{"id":"bypassPermissions","name":"Bypass permissions","description":"Skip all permission prompts"}]}}""",
                        _ => """{"sessionId":"s1"}""",
                    });
                    break;
                case "session/set_model":
                    ModelSwitch = root.GetProperty("params").GetRawText();
                    if (mode == Mode.ModelsBlockRefuses) Reply(id, error: """{"code":-32602,"message":"opus is not available on your plan"}""");
                    else Reply(id, "{}");
                    break;
                case "session/set_config_option":
                    ModelSwitch = root.GetProperty("params").GetRawText();
                    var asked = root.GetProperty("params").GetProperty("value").GetString();
                    Reply(id, "{\"configOptions\":[{\"id\":\"model\",\"name\":\"Model\",\"category\":\"model\",\"type\":\"select\",\"currentValue\":\"" + asked
                        + "\",\"options\":[{\"value\":\"sonnet\",\"name\":\"Sonnet\"},{\"value\":\"opus\",\"name\":\"Opus\"}]}]}");
                    break;
                case "session/prompt":
                    Prompted = root.GetProperty("params").GetProperty("prompt").Clone();
                    _promptSeen.TrySetResult();
                    switch (mode)
                    {
                        case Mode.WaitsForCancel or Mode.SilentOnPrompt: _pendingPromptId = id; break;
                        case Mode.MalformedOnPrompt: Raw("{not valid json"); break;
                        case Mode.NoiseOnPrompt:
                            // A runtime warning on stdout before the answer (Node's, an npm notice): noise, not a broken frame.
                            MessageReceived?.Invoke(this, new AcpTransportMessageReceivedEventArgs("(node:4242) Warning: something is deprecated"));
                            Reply(id, """{"stopReason":"end_turn"}""");
                            break;
                        case Mode.ExitsOnPrompt: _ = Task.Run(() => _exited.TrySetResult(), CancellationToken.None); break;
                        case Mode.PermissionOnPrompt:
                            _pendingPromptId = id;
                            Raw("""{"jsonrpc":"2.0","id":"perm-1","method":"session/request_permission","params":{"sessionId":"s1","toolCall":{"toolCallId":"t1","title":"Edit README.md","kind":"edit"},"options":[{"optionId":"a1","name":"Allow","kind":"allow_once"},{"optionId":"r1","name":"Reject","kind":"reject_once"}]}}""");
                            break;
                        case Mode.UpdatesOnPrompt when PromptUpdates is { } updates:
                            foreach (var update in updates) Notify(update);
                            Reply(id, """{"stopReason":"end_turn"}""");
                            break;
                        case Mode.UpdatesOnPrompt:
                            Notify("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hel"}}""");
                            Notify("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"lo"}}""");
                            Notify("""{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Run build","kind":"execute","status":"in_progress"}""");
                            Notify("""{"sessionUpdate":"plan","entries":[{"content":"step","status":"pending","priority":"medium"}]}""");
                            Reply(id, """{"stopReason":"end_turn"}""");
                            break;
                        case Mode.SessionModesUpdateOnPrompt:
                            Notify("""{"sessionUpdate":"current_mode_update","currentModeId":"plan"}""");
                            Reply(id, """{"stopReason":"end_turn"}""");
                            break;
                        default: Reply(id, """{"stopReason":"end_turn"}"""); break;
                    }

                    break;
                case "session/set_mode":
                    var modeParams = root.GetProperty("params");
                    SessionIdForMode = modeParams.GetProperty("sessionId").GetString();
                    SessionMode = modeParams.GetProperty("modeId").GetString();
                    if (mode is Mode.RefuseMode or Mode.SessionModesRefuseSet) Reply(id, error: """{"code":-32602,"message":"unknown mode"}""");
                    else Reply(id, "{}");
                    break;
                case "session/cancel":
                    if (mode == Mode.WaitsForCancel && _pendingPromptId is { } pid) Reply(pid, """{"stopReason":"cancelled"}""");
                    break;
            }

            return Task.FromResult(true);
        }

        public void Dispose()
        {
            Disposed = true;
            _exited.TrySetResult();
        }

        private void Reply(JsonElement? id, string? result = null, string? error = null)
        {
            var body = error is not null ? $"\"error\":{error}" : $"\"result\":{result}";
            Raw($"{{\"jsonrpc\":\"2.0\",\"id\":{id?.GetRawText() ?? "null"},{body}}}");
        }

        private void Raw(string line) =>
            _ = Task.Run(() => MessageReceived?.Invoke(this, new AcpTransportMessageReceivedEventArgs(line)), CancellationToken.None);

        private void Notify(string update) =>
            MessageReceived?.Invoke(this, new AcpTransportMessageReceivedEventArgs(
                $"{{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{{\"sessionId\":\"s1\",\"update\":{update}}}}}"));
    }
}
