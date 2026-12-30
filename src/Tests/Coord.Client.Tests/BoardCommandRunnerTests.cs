using System.Text.Json;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Coordboard.Client.Update;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-725: the client runs only its own device's board commands, once each; reports received, working and the result;
/// refuses stop and restart mid-turn unless "stop anyway"; and does not run a command the board says is expired.
/// </summary>
public sealed class BoardCommandRunnerTests
{
    private sealed class FakeActions : IBoardCommandActions
    {
        public bool Busy { get; set; }
        public List<string> Calls { get; } = [];
        public bool InTurn(string handle) => Busy;
        public bool IsKilo(string handle) => handle.StartsWith("kilo", StringComparison.Ordinal);
        public bool IsHandAttached(string handle) => false;
        public bool Knows(string handle) => handle is "kilo-dev" or "claude-main";
        public string? StartThrows { get; set; }
        public TaskCompletionSource? StartGate { get; set; }
        public async Task<string> StartAsync(string handle, CancellationToken ct)
        {
            lock (Calls) Calls.Add("start " + handle);
            if (StartGate is { } gate) await gate.Task.ConfigureAwait(false);
            if (StartThrows is { } why) throw new InvalidOperationException(why);
            return "started";
        }
        public string Stop(string handle) { lock (Calls) Calls.Add("stop " + handle); return "stopped"; }
        public Task<BoardCommandOutcome> RestartAsync(string handle, CancellationToken ct) { Calls.Add("restart " + handle); return Task.FromResult(new BoardCommandOutcome("done", "restarted")); }
        public async Task<BoardCommandOutcome> OpenWindowAsync(string handle, Func<string, Task>? progress, CancellationToken ct) 
        {
            Calls.Add("window " + handle);
            if (WindowWaits is { } waits && progress is not null) await progress(waits);
            return new BoardCommandOutcome("done", "window open");
        }

        public string? WindowWaits { get; set; }
        public string Fresh(string handle) { lock (Calls) Calls.Add("fresh " + handle); return "fresh next wake"; }
        public Task<BoardCommandOutcome> FixAsync(CancellationToken ct) { Calls.Add("fix"); return Task.FromResult(new BoardCommandOutcome("done", "healthy now")); }
        public void RestartClient() => Calls.Add("restart-client");
        public async Task<BoardCommandOutcome> InstallAppAsync(string app, string who, Func<string, Task>? progress, CancellationToken ct)
        {
            lock (Calls) Calls.Add($"install {app} {who}");
            // Like the real service: the step after the approval is reported through progress.
            if (progress is not null) await progress($"installing {app}");
            return new BoardCommandOutcome("done", "installed");
        }
    }

    private static readonly Guid Device = Guid.NewGuid();

    [Fact] // CB-3636
    public async Task What_a_window_waits_for_goes_to_the_board_while_the_command_works()
    {
        var (runner, api, actions) = Make();
        actions.WindowWaits = "a person has to answer there";

        await runner.Handle(Push(Guid.NewGuid(), Device, "agent.open_window", "claude-main"))!;

        api.CommandSteps.Select(r => (r.Item2, r.Item3)).ShouldBe([("received", null), ("working", "opening a window for @claude-main"),
            ("working", "a person has to answer there"), ("done", "window open")]);
    }

    private static (BoardCommandRunner Runner, FakeServerApi Api, FakeActions Actions) Make()
    {
        var api = new FakeServerApi();
        var actions = new FakeActions();
        var config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Device });
        return (new BoardCommandRunner(api, config, actions, new ActivityLog(new FakeTimeProvider())), api, actions);
    }

    private static PushEvent Push(Guid id, Guid device, string command, string? agent = null, bool force = false) =>
        new("control", JsonSerializer.SerializeToElement(new { kind = "command", id, deviceId = device, command, agent, force }));

    [Theory]
    [InlineData("agent.start", "kilo-dev", "start kilo-dev")]
    [InlineData("agent.stop", "kilo-dev", "stop kilo-dev")]
    [InlineData("agent.restart", "claude-main", "restart claude-main")]
    [InlineData("agent.open_window", "kilo-dev", "window kilo-dev")]
    [InlineData("agent.fresh", "claude-main", "fresh claude-main")]
    [InlineData("client.fix", null, "fix")]
    [InlineData("client.restart", null, "restart-client")]
    public async Task Each_kind_runs_its_action_and_reports_received_then_done(string kind, string? agent, string call)
    {
        var (runner, api, actions) = Make();
        var id = Guid.NewGuid();
        var task = runner.Handle(Push(id, Device, kind, agent)) ?? throw new ShouldAssertException("the command was not taken");
        await task;

        actions.Calls.ShouldBe([call]);
        var steps = api.CommandSteps.Where(s => s.Command == id).Select(s => s.Status).ToList();
        steps[0].ShouldBe("received");
        steps[^1].ShouldBe("done");
    }

    [Fact]
    public void A_command_with_a_null_optional_console_session_id_parses()
    {
        var id = Guid.NewGuid();
        var push = new PushEvent("control", JsonSerializer.SerializeToElement(new
        {
            kind = "command", id, deviceId = Device, command = "console.close", agent = "kilo-dev", force = false,
            consoleSessionId = (Guid?)null, text = (string?)null, choice = (string?)null, requestedBy = (string?)null, expiresAt = DateTimeOffset.UtcNow,
        }));

        var command = BoardCommand.From(push);

        command.ShouldNotBeNull();
        command!.Id.ShouldBe(id);
        command.DeviceId.ShouldBe(Device);
        command.Kind.ShouldBe("console.close");
        command.Agent.ShouldBe("kilo-dev");
        command.ConsoleSessionId.ShouldBeNull();
        command.Text.ShouldBeNull();
        command.Choice.ShouldBeNull();
        command.RequestedBy.ShouldBeNull();
    }

    [Fact]
    public void Malformed_required_guids_are_ignored_instead_of_throwing()
    {
        var nullId = new PushEvent("control", JsonSerializer.SerializeToElement(new
        {
            kind = "command", id = (Guid?)null, deviceId = Device, command = "agent.fresh", agent = "kilo-dev",
        }));
        var nullDevice = new PushEvent("control", JsonSerializer.SerializeToElement(new
        {
            kind = "command", id = Guid.NewGuid(), deviceId = (Guid?)null, command = "agent.fresh", agent = "kilo-dev",
        }));

        BoardCommand.From(nullId).ShouldBeNull();
        BoardCommand.From(nullDevice).ShouldBeNull();
    }

    [Fact]
    public async Task Another_devices_command_and_a_replay_are_ignored()
    {
        var (runner, api, actions) = Make();
        runner.Handle(Push(Guid.NewGuid(), Guid.NewGuid(), "agent.stop", "kilo-dev")).ShouldBeNull();
        var id = Guid.NewGuid();
        await runner.Handle(Push(id, Device, "agent.fresh", "kilo-dev"))!;
        runner.Handle(Push(id, Device, "agent.fresh", "kilo-dev")).ShouldBeNull(); // the push replayed after a reconnect
        actions.Calls.Count.ShouldBe(1);
        runner.Handle(new PushEvent("control", JsonSerializer.SerializeToElement(new { kind = "pause" }))).ShouldBeNull();
    }

    [Fact]
    public async Task Stop_and_restart_are_refused_mid_turn_unless_stop_anyway()
    {
        var (runner, api, actions) = Make();
        actions.Busy = true;
        var stop = Guid.NewGuid();
        await runner.Handle(Push(stop, Device, "agent.stop", "kilo-dev"))!;
        var restart = Guid.NewGuid();
        await runner.Handle(Push(restart, Device, "agent.restart", "claude-main"))!;
        actions.Calls.ShouldBeEmpty();
        var refused = api.CommandSteps.Where(s => s.Command == stop).Last();
        refused.Status.ShouldBe("refused");
        refused.Detail!.ShouldContain("a turn is running");
        api.CommandSteps.Where(s => s.Command == restart).Last().Status.ShouldBe("refused");

        var forced = Guid.NewGuid();
        await runner.Handle(Push(forced, Device, "agent.stop", "kilo-dev", force: true))!;
        actions.Calls.ShouldBe(["stop kilo-dev"]);
        api.CommandSteps.Where(s => s.Command == forced).Last().Status.ShouldBe("done");
    }

    [Fact]
    public async Task An_expired_command_is_not_run_and_an_unknown_agent_is_refused()
    {
        var (runner, api, actions) = Make();
        api.ReceivedAnswer = new DeviceCommandProgressAnswer(false, "expired", "the device picked it up after it expired");
        var id = Guid.NewGuid();
        await runner.Handle(Push(id, Device, "agent.start", "kilo-dev"))!;
        actions.Calls.ShouldBeEmpty();
        api.CommandSteps.Where(s => s.Command == id).Select(s => s.Status).ShouldBe(["received"]);

        api.ReceivedAnswer = new DeviceCommandProgressAnswer(true, "received", null);
        var stranger = Guid.NewGuid();
        await runner.Handle(Push(stranger, Device, "agent.start", "someone-else"))!;
        actions.Calls.ShouldBeEmpty();
        api.CommandSteps.Where(s => s.Command == stranger).Last().Status.ShouldBe("refused");
    }

    [Fact]
    public async Task An_action_that_throws_is_reported_failed_with_its_error()
    {
        var (runner, api, actions) = Make();
        actions.StartThrows = "kilo serve did not answer on port 4096";
        var id = Guid.NewGuid();
        var outcome = await runner.RunAsync(new BoardCommand(id, Device, "agent.start", "kilo-dev", false), CancellationToken.None);

        outcome!.Status.ShouldBe("failed");
        var steps = api.CommandSteps.Where(s => s.Command == id).ToList();
        steps.Select(s => s.Status).ShouldBe(["received", "working", "failed"]);
        steps[^1].Detail.ShouldBe("kilo serve did not answer on port 4096");
    }

    /// <summary>CB-1448: an install request runs only for an app on the client's list; any other name is refused and nothing is installed.</summary>
    [Fact]
    public async Task An_install_request_runs_a_listed_app_only_and_refuses_any_other_name()
    {
        var (runner, api, actions) = Make();
        var id = Guid.NewGuid();
        var ok = await runner.RunAsync(new BoardCommand(id, Device, "client.install", null, false, Text: " Codex ", RequestedBy: "po"), CancellationToken.None);
        ok!.Status.ShouldBe("done");
        actions.Calls.ShouldContain("install codex po");

        foreach (var bad in new[] { "npm install evil", "gemini", "", "../bin/sh" })
        {
            var refused = await runner.RunAsync(new BoardCommand(Guid.NewGuid(), Device, "client.install", null, false, Text: bad), CancellationToken.None);
            refused!.Status.ShouldBe("refused", $"'{bad}' must be refused");
        }
        actions.Calls.Count(c => c.StartsWith("install", StringComparison.Ordinal)).ShouldBe(1);
        api.CommandSteps.Where(s => s.Command == id).Select(s => s.Status).ShouldBe(["received", "working", "working", "done"]);
    }

    /// <summary>CB-1448: before the person's approval the step says it is checking; the install's own step comes only after the approval.</summary>
    [Fact]
    public async Task An_install_reports_checking_before_the_approval_and_installing_after_it()
    {
        var (runner, api, _) = Make();
        var id = Guid.NewGuid();
        await runner.RunAsync(new BoardCommand(id, Device, "client.install", null, false, Text: "codex", RequestedBy: "po"), CancellationToken.None);

        var steps = api.CommandSteps.Where(s => s.Command == id).ToList();
        steps.Select(s => s.Status).ShouldBe(["received", "working", "working", "done"]);
        steps[1].Detail.ShouldBe("checking what codex needs");
        steps[2].Detail.ShouldBe("installing codex");
    }

    [Fact]
    public async Task One_agents_commands_run_in_order_and_other_agents_are_not_held_up()
    {
        var (runner, api, actions) = Make();
        actions.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = runner.Handle(Push(Guid.NewGuid(), Device, "agent.start", "kilo-dev"))!;
        await WaitFor(() => actions.Calls.Contains("start kilo-dev"));
        var stop = runner.Handle(Push(Guid.NewGuid(), Device, "agent.stop", "kilo-dev", force: true))!;
        await runner.Handle(Push(Guid.NewGuid(), Device, "agent.fresh", "claude-main"))!; // another agent runs at once

        await Task.Delay(100);
        stop.IsCompleted.ShouldBeFalse(); // waits for the start of the same agent
        actions.StartGate.SetResult();
        await Task.WhenAll(start, stop);
        actions.Calls.ShouldBe(["start kilo-dev", "fresh claude-main", "stop kilo-dev"]);
    }

    [Fact]
    public async Task CB2945_commands_that_arrive_at_once_run_in_the_order_they_were_sent()
    {
        var (runner, api, actions) = Make();
        actions.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = Enumerable.Range(0, 50).Select(i => (Id: Guid.NewGuid(), Kind: i % 2 == 0 ? "agent.start" : "agent.stop")).ToList();

        // From a pool thread, as the push loop calls it. Work such a thread starts waits in its own queue, which it empties from
        // the end: commands that take their place only in their background task come out of order here. The first start is
        // held, so the others all wait for their turn.
        var running = await Task.Run(() => sent.ConvertAll(c => runner.Handle(Push(c.Id, Device, c.Kind, "kilo-dev", force: true))!));

        // The push loop went on, and another agent's command runs meanwhile.
        await runner.Handle(Push(Guid.NewGuid(), Device, "agent.fresh", "claude-main"))!.WaitAsync(TimeSpan.FromSeconds(10));
        running.ShouldAllBe(t => !t.IsCompleted);

        actions.StartGate.SetResult();
        await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(30));
        var ids = sent.ConvertAll(c => c.Id);
        api.CommandSteps.Where(s => s.Status == "received" && ids.Contains(s.Command)).Select(s => s.Command).ShouldBe(ids);
        actions.Calls.Where(c => c.EndsWith("kilo-dev", StringComparison.Ordinal)).ShouldBe(sent.Select(c => c.Kind["agent.".Length..] + " kilo-dev"));
        runner.Kept.Lanes.ShouldBe(0);
    }

    [Fact]
    public async Task CB2945_a_command_that_gives_up_waiting_does_not_let_the_next_one_run_early()
    {
        var (runner, _, actions) = Make();
        actions.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = runner.Handle(Push(Guid.NewGuid(), Device, "agent.start", "kilo-dev"))!;
        await WaitFor(() => { lock (actions.Calls) return actions.Calls.Contains("start kilo-dev"); });
        using var gaveUp = new CancellationTokenSource();
        var waiting = runner.RunAsync(new BoardCommand(Guid.NewGuid(), Device, "agent.stop", "kilo-dev", true), gaveUp.Token);
        var next = runner.Handle(Push(Guid.NewGuid(), Device, "agent.fresh", "kilo-dev"))!;

        await gaveUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        await Task.Delay(100);
        next.IsCompleted.ShouldBeFalse();

        actions.StartGate.SetResult();
        await Task.WhenAll(start, next).WaitAsync(TimeSpan.FromSeconds(10));
        actions.Calls.ShouldBe(["start kilo-dev", "fresh kilo-dev"]);
        runner.Kept.Lanes.ShouldBe(0);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        condition().ShouldBeTrue();
    }

    [Fact]
    public void The_restart_helper_arguments_round_trip()
    {
        var args = ClientRestarter.HelperArgs(4242, @"D:\work", ["--config", @"D:\tools\client.json"]);
        args[0].ShouldBe(ClientRestarter.HelperCommand);
        var parsed = ClientRestarter.ParseHelperArgs(args.Skip(1).ToList());
        parsed.ShouldNotBeNull();
        parsed.Value.Pid.ShouldBe(4242);
        parsed.Value.WorkDir.ShouldBe(@"D:\work");
        parsed.Value.ClientArgs.ShouldBe(["--config", @"D:\tools\client.json"]);
        ClientRestarter.ParseHelperArgs(["--bogus"]).ShouldBeNull();
    }
}
