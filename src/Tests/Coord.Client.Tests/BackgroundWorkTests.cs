using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2351: a run whose turn has ended while its background command (a queued test run) goes on only waits. The run limit
/// does not count that time, the board's messages reach the run at once, and what a stop ends is named afterwards.
/// </summary>
public class BackgroundWorkTests
{
    private const string Agent = "claude-web-1";
    private const string Ended = """{"type":"result","subtype":"success","result":"waiting"}""";
    private const string Working = """{"type":"assistant","message":{"content":[{"type":"text","text":"on it"}]}}""";
    private const string NoTasks = """{"type":"system","subtype":"background_tasks_changed","tasks":[]}""";

    private static string Tasks(params string[] names) =>
        System.Text.Json.JsonSerializer.Serialize(new { type = "system", subtype = "background_tasks_changed", tasks = names.Select(n => new { task_id = "b1", task_type = "local_bash", description = n }) });

    private static HostHarness Harness(int minutes = 60)
    {
        var h = new HostHarness(c => c.MaxRunMinutes = minutes);
        h.Api.ClaimFactory = r => r.Max == 0 ? Open("none", 0) : FakeServerApi.Batch("fp-start", "BIM-1", 1);
        h.AddAgent();
        return h;
    }

    /// <summary>What a peek at the board answers: open items without claiming them.</summary>
    private static ClaimResponse Open(string fingerprint, int count, bool stop = false) =>
        new([], null, count == 0 ? AgentHost.EmptyFingerprint : fingerprint, new CurrentCard("BIM-1", "Card", "doing", null), false,
            PeekItems: [.. Enumerable.Range(0, count).Select(_ => new PeekItem("message", "normal", "ann", "BIM-1", "Card"))], PeekCount: count, Stop: stop);

    /// <summary>A run whose turn has ended and that waits for a gate run.</summary>
    private static async Task<(WakeResult Wake, FakeProcess Process)> WaitingAsync(HostHarness h)
    {
        var (wake, process) = await h.StartRunAsync();
        process.TakesMessages = true;
        process.Emit(Working);
        process.Emit(Tasks("Queued gate run"));
        process.Emit(Ended);
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Activity.Waits);
        return (wake, process);
    }

    private static async Task PassAsync(HostHarness h, int minutes, Func<bool>? until = null)
    {
        for (var i = 0; i < minutes * 4 && until?.Invoke() != true; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(15));
            await Task.Delay(3);
        }
    }

    [Fact]
    public async Task Waiting_for_a_background_command_does_not_use_up_the_run_limit()
    {
        using var h = Harness(minutes: 60);
        var (wake, process) = await WaitingAsync(h);

        await PassAsync(h, 150);
        process.Killed.ShouldBeFalse("it has only waited");

        process.Emit(NoTasks);
        process.Emit(Working);
        await HostHarness.Eventually(() => !h.Host.Find(Agent)!.Activity.TurnEnded);
        await PassAsync(h, 90, () => wake.Run!.IsCompleted);
        (await wake.Run!.WaitAsync(TimeSpan.FromSeconds(20))).Result.ShouldBe(RunResults.Timeout, "the limit on work still applies");
    }

    [Fact]
    public async Task A_turn_that_works_next_to_its_background_command_is_still_limited()
    {
        using var h = Harness(minutes: 60);
        var (wake, process) = await h.StartRunAsync();
        process.Emit(Tasks("Dev server"));
        process.Emit(Working);

        await PassAsync(h, 90, () => wake.Run!.IsCompleted);

        (await wake.Run!.WaitAsync(TimeSpan.FromSeconds(20))).Result.ShouldBe(RunResults.Timeout);
    }

    [Fact]
    public async Task Messages_reach_the_waiting_run_once_each_and_its_command_goes_on()
    {
        using var h = Harness();
        var (_, process) = await WaitingAsync(h);

        for (var i = 1; i <= 3; i++)
        {
            var n = i;
            h.Api.ClaimFactory = _ => Open($"fp-{n}", n);
            (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Queued);
            await HostHarness.Eventually(() => process.Sent.Count == n);
            await h.Host.WakeAsync(Agent, "the same push again");
            process.Emit(Working);
            process.Emit(Ended);
            await HostHarness.Eventually(() => h.Host.Find(Agent)!.Activity.Waits && !h.Host.Find(Agent)!.Telling);
        }

        process.Sent.Count.ShouldBe(3);
        process.Sent[0].ShouldContain("\"type\":\"user\"");
        process.Sent[0].ShouldContain("Run board_inbox");
        process.Sent[0].ShouldEndWith("\n");
        process.Killed.ShouldBeFalse();
        h.Runner.Started.Count.ShouldBe(1);
        h.Api.ClaimCalls.Skip(1).ShouldAllBe(c => c.Request.Max == 0, "nothing is claimed for it");
    }

    [Fact]
    public async Task A_message_that_came_during_the_turn_is_handed_over_when_the_turn_ends()
    {
        using var h = Harness();
        var (_, process) = await h.StartRunAsync();
        process.TakesMessages = true;
        process.Emit(Working);
        process.Emit(Tasks("Queued gate run"));
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Activity.Background.Count == 1);
        h.Api.ClaimFactory = _ => Open("fp-1", 1);
        await h.Host.WakeAsync(Agent, "push");
        process.Sent.ShouldBeEmpty("it is working");

        process.Emit(Ended);

        await HostHarness.Eventually(() => process.Sent.Count == 1);
    }

    /// <summary>The lines of Claude Code 2.1.355 and 2.1.357 when it resumes a conversation whose background command was ended.</summary>
    private const string LostCommand = """{"type":"system","subtype":"task_notification","task_id":"b0","status":"stopped"}""";
    private const string Init = """{"type":"system","subtype":"init","mcp_servers":[{"name":"coordboard","status":"connected"}],"tools":["mcp__coordboard__board_inbox"]}""";
    private const string EmptyResult = """{"type":"result","subtype":"success","num_turns":0,"result":"","stop_reason":null,"origin":{"kind":"task-notification"}}""";
    private const string AnsweredPrompt = """{"type":"result","subtype":"success","num_turns":2,"result":"waiting","stop_reason":"end_turn"}""";
    private const string AnsweredCommand = """{"type":"result","subtype":"success","num_turns":1,"result":"done","stop_reason":"end_turn","origin":{"kind":"task-notification","producer":"session-task"}}""";

    [Fact]
    public async Task A_resumed_run_that_first_reports_a_lost_command_still_takes_messages()
    {
        using var h = Harness();
        var (_, process) = await h.StartRunAsync();
        process.TakesMessages = true;
        foreach (var line in new[] { LostCommand, Init, EmptyResult, Init, Working, Tasks("Queued gate run"), AnsweredPrompt }) process.Emit(line);
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Activity.Waits);
        process.InputClosed.ShouldBeFalse("the empty result came before the prompt's own turn");

        h.Api.ClaimFactory = _ => Open("fp-1", 1);
        await h.Host.WakeAsync(Agent, "push");
        await HostHarness.Eventually(() => process.Sent.Count == 1);

        foreach (var line in new[] { Init, Working, AnsweredPrompt, NoTasks, Init, Working, AnsweredCommand }) process.Emit(line);
        await HostHarness.Eventually(() => process.InputClosed); // the last turn answers the command, and nothing runs any more
    }

    [Fact]
    public async Task An_empty_result_after_the_prompts_turn_ends_the_run()
    {
        using var h = Harness();
        var (_, process) = await WaitingAsync(h);

        foreach (var line in new[] { NoTasks, Init, EmptyResult }) process.Emit(line);

        await HostHarness.Eventually(() => process.InputClosed);
    }

    [Fact]
    public async Task A_message_that_can_not_be_handed_over_is_logged()
    {
        using var h = Harness();
        var (_, process) = await WaitingAsync(h);
        process.TakesMessages = false;
        h.Api.ClaimFactory = _ => Open("fp-1", 1);

        await h.Host.WakeAsync(Agent, "push");

        await HostHarness.Eventually(() => h.Log.Snapshot(e => e.Message.Contains("not handed to the waiting run", StringComparison.Ordinal)).Count == 1);
    }

    [Fact]
    public async Task A_run_that_takes_no_messages_reads_them_in_the_next_run()
    {
        using var h = Harness();
        var (wake, process) = await WaitingAsync(h);
        process.TakesMessages = false;
        h.Api.ClaimFactory = r => r.Max == 0 ? Open("fp-1", 1) : FakeServerApi.Batch("fp-1", "BIM-1", 2);

        await h.Host.WakeAsync(Agent, "push");
        process.Killed.ShouldBeFalse();
        process.ExitWith(0);
        (await wake.Run!.WaitAsync(TimeSpan.FromSeconds(20))).Result.ShouldBe(RunResults.Ok);

        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
    }

    [Theory]
    [InlineData("board pause")]
    [InlineData("device pause")]
    [InlineData("STOP")]
    public async Task Stop_and_pause_end_a_waiting_run_at_once(string how)
    {
        using var h = Harness();
        var (wake, process) = await WaitingAsync(h);

        if (how == "board pause")
        {
            h.Host.HandleControl(new PushEvent("control", Json.Parse($$"""{"kind":"pause","participantId":"{{h.Host.Find(Agent)!.ParticipantId}}"}""")));
        }
        else if (how == "device pause")
        {
            h.Host.Pause(Agent);
        }
        else
        {
            h.Api.ClaimFactory = _ => Open("fp-stop", 1, stop: true);
            await h.Host.WakeAsync(Agent, "push");
        }

        (await wake.Run!.WaitAsync(TimeSpan.FromSeconds(5))).Result.ShouldBe(RunResults.Killed);
        process.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_pause_leaves_a_run_in_the_middle_of_its_turn_to_end_it_itself()
    {
        using var h = Harness();
        var (_, process) = await h.StartRunAsync();
        process.Emit(Tasks("Queued gate run"));
        process.Emit(Working);
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Activity.Background.Count == 1);

        h.Host.Pause(Agent);

        await Task.Delay(50);
        process.Killed.ShouldBeFalse();
    }

    [Fact]
    public async Task What_a_stop_ended_is_named_in_the_next_prompt_once_and_on_the_card()
    {
        using var h = Harness();
        h.Config.Current.Adapters["fake"].ResumeAfterStop = true; // as Claude Code: no fresh session that would start a run anyway
        var (wake, _) = await WaitingAsync(h);
        h.Host.Pause(Agent);
        await wake.Run!.WaitAsync(TimeSpan.FromSeconds(20));

        await HostHarness.Eventually(() => { lock (h.Api.ToolCalls) return h.Api.ToolCalls.Exists(c => c.Tool == "task_update"); });
        string note;
        lock (h.Api.ToolCalls) note = System.Text.Json.JsonSerializer.Serialize(h.Api.ToolCalls.Single(c => c.Tool == "task_update").Args);
        note.ShouldContain("BIM-1");
        note.ShouldContain("Queued gate run");
        note.ShouldContain("paused on this device");

        // The board has what it had at the last run: the agent is told all the same, or it waits for a result that never comes.
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-start", "BIM-1");
        h.Host.Resume(Agent);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 2);
        h.Runner.Last.Spec.StdIn!.ShouldContain("- Queued gate run");
        h.Host.Find(Agent)!.LostBackground.ShouldBeNull();
    }

    [Fact]
    public async Task A_command_lost_when_the_client_itself_died_is_named_after_its_start()
    {
        var folder = Directory.CreateTempSubdirectory("cb2351-").FullName;
        AgentStateStore Store() => new(Path.Combine(folder, "agents.json"));
        using (var store = Store())
        using (var before = new HostHarness(store: store))
        {
            before.Api.ClaimFactory = r => r.Max == 0 ? Open("none", 0) : FakeServerApi.Batch("fp-1", "BIM-1", 1);
            before.AddAgent();
            await WaitingAsync(before); // the client dies here: no stop, no run end
        }

        using var store2 = Store();
        using var after = new HostHarness(store: store2);
        after.Api.ClaimFactory = _ => FakeServerApi.Batch("fp-1", "BIM-1");
        after.AddAgent();
        await after.Host.WakeAsync(Agent, "client start");
        await HostHarness.Eventually(() => after.Runner.Started.Count == 1);
        after.Runner.Last.Spec.StdIn!.ShouldContain("- Queued gate run");
    }

    /// <summary>
    /// Spike (costs tokens): <c>COORD_CLI_SPIKE=1 dotnet test --filter BackgroundWorkTests</c>. The real Claude Code CLI waits
    /// for a background command, answers two messages meanwhile, and reports the command's result; also when the run resumes a
    /// conversation whose background command was ended with the run before.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_real_cli_answers_messages_while_its_background_command_goes_on(bool afterALostCommand)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORD_CLI_SPIKE") == "1", "spike: set COORD_CLI_SPIKE=1 to start the real CLI (it costs tokens)");
        Assert.SkipWhen(CommandResolver.TryFind("claude") is null, "claude is not installed on this host");
        var work = Directory.CreateTempSubdirectory("cb2351-spike-").FullName;
        var adapter = new TemplateAdapter("claude-code", new AdapterConfig
        {
            Command = "claude", PromptVia = "stdin", Parser = "claude-stream-json", ResumeArgs = ["-p", "--output-format", "stream-json", "--verbose", "--resume", "{sessionId}", "--allowedTools", "Bash"],
            FreshArgs = ["-p", "--output-format", "stream-json", "--verbose", "--session-id", "{sessionId}", "--allowedTools", "Bash"],
        });
        var session = Guid.NewGuid();
        ProcessSpec Spec(bool fresh, string prompt) => adapter.Build(new RunContext(Agent, "BIM", Environment.GetEnvironmentVariable("COORD_CLI_SPIKE_MODEL") ?? "haiku",
            session, fresh, prompt, work, "spike-token", "http://127.0.0.1:1/mcp"));
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        if (afterALostCommand)
        {
            using var lost = new SystemProcessRunner().Start(Spec(true, "Run this with the Bash tool and run_in_background true: sleep 100. Then end your turn."));
            var before = new RunUsage();
            await foreach (var line in lost.Output.ReadAllAsync(limit.Token))
            {
                adapter.ParseLine(line, before, DateTimeOffset.UtcNow);
                if (before.Activity.Waits) break;
            }

            lost.Kill();
            await lost.Exit.WaitAsync(limit.Token);
        }

        using var process = new SystemProcessRunner().Start(Spec(!afterALostCommand,
            "Run this with the Bash tool and run_in_background true: sleep 60; echo gate-finished > done.txt. Then end your turn. "
            + "Answer every later message with one word. When the command has finished, answer GATE-OK."));
        var usage = new RunUsage();
        var sent = 0;
        var answers = 0;
        var last = "";
        try
        {
            await foreach (var line in process.Output.ReadAllAsync(limit.Token))
            {
                adapter.ParseLine(line, usage, DateTimeOffset.UtcNow);
                if (!line.Contains("\"type\":\"result\"", StringComparison.Ordinal) || !usage.Activity.TurnEnded) continue;
                last = line;
                if (usage.Activity.Waits)
                {
                    File.Exists(Path.Combine(work, "done.txt")).ShouldBeFalse("the command goes on");
                    answers++;
                    if (sent < 2 && process.TrySend(TemplateAdapter.ClaudeMessage($"Message {++sent}: are you there?"))) continue;
                }
                else if (usage.Activity.Background.Count == 0)
                {
                    process.CloseInput();
                }
            }

            (await process.Exit.WaitAsync(limit.Token)).ShouldBe(0);
        }
        finally
        {
            process.Kill();
        }

        sent.ShouldBe(2);
        answers.ShouldBe(3, "the first turn and one for each message");
        File.ReadAllText(Path.Combine(work, "done.txt")).ShouldContain("gate-finished");
        last.ShouldContain("GATE-OK");
    }

    [Fact]
    public async Task A_turn_that_ends_with_nothing_in_the_background_closes_the_input()
    {
        using var h = Harness();
        var (_, process) = await h.StartRunAsync();
        process.TakesMessages = true;
        process.Emit(Working);
        process.Emit(Ended);
        await HostHarness.Eventually(() => process.InputClosed);
    }

    [Fact]
    public async Task A_command_that_ends_without_another_turn_does_not_keep_the_run_open()
    {
        using var h = Harness();
        var (_, process) = await WaitingAsync(h);
        process.Emit(NoTasks);
        await HostHarness.Eventually(() => h.Host.Find(Agent)!.Activity.Background.Count == 0);
        process.InputClosed.ShouldBeFalse("the app may be about to start a turn with the result");

        await PassAsync(h, 1);

        await HostHarness.Eventually(() => process.InputClosed);
    }

    [Fact]
    public void Claude_code_takes_messages_and_gets_a_longer_limit_for_background_commands()
    {
        var own = DefaultAdapters.All["claude-code"];
        var ctx = new RunContext(Agent, "BIM", null, Guid.NewGuid(), true, "say \"hi\"\nnow", Path.Combine(Path.GetTempPath(), "cb2351-none"), "t", "http://127.0.0.1:1/mcp", MaxRunMinutes: 300);
        var spec = new TemplateAdapter("claude-code", own).Build(ctx);
        spec.TakesMessages.ShouldBeTrue();
        string.Join(' ', spec.Args).ShouldEndWith("--input-format stream-json");
        spec.StdIn!.TrimEnd('\n').ShouldNotContain("\n");
        System.Text.Json.JsonDocument.Parse(spec.StdIn!).RootElement.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("say \"hi\"\nnow");
        spec.Env[BackgroundWork.ClaudeVariable].ShouldBe("18000000", "the run limit of 5 hours is longer than 4 hours");
        BackgroundWork.ClaudeLimit(null, 60).ShouldBe("14400000");
        BackgroundWork.ClaudeLimit("20000000", 60).ShouldBe("20000000");

        // A command line without streamed output stays as it is written in client.json.
        var plain = new AdapterConfig { Command = "claude", FreshArgs = ["-p"], ResumeArgs = ["-p"], PromptVia = "stdin", Parser = "claude-stream-json", Env = new() { [BackgroundWork.ClaudeVariable] = "1" } };
        var text = new TemplateAdapter("claude-code", plain).Build(ctx);
        (text.TakesMessages, text.StdIn, text.Env[BackgroundWork.ClaudeVariable]).ShouldBe((false, ctx.Prompt, "1"));
        new TemplateAdapter("kilo-code", DefaultAdapters.All["kilo-code"]).Build(ctx).TakesMessages.ShouldBeFalse();
    }

    [Fact]
    public async Task A_real_process_gets_messages_until_its_input_is_closed()
    {
        if (OperatingSystem.IsWindows()) return; // cat is not there; the Windows path is the same stream
        using var p = new SystemProcessRunner().Start(new ProcessSpec("cat", [], null, new Dictionary<string, string>(), "one\n", TakesMessages: true));
        (await p.Output.ReadAsync()).ShouldBe("one");
        p.TrySend("two\n").ShouldBeTrue();
        (await p.Output.ReadAsync()).ShouldBe("two");
        p.CloseInput();
        (await p.Exit.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(0);
        p.TrySend("three\n").ShouldBeFalse();
    }
}
