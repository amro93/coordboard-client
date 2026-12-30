using System.Diagnostics;
using System.Globalization;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1971: a client that crashed leaves no agent behind, and a client that starts ends only what is proven to be an earlier
/// one's. The agents here are real processes (fake-agent). A client that is gone is one whose number no process has.
/// </summary>
public sealed class AcpProcessLedgerTests : IDisposable
{
    private const string GoneClient = "2147483646@1";
    private const int NextClient = 2147483644;

    private readonly string _dir = Directory.CreateTempSubdirectory("cb1971-").FullName;
    private readonly ActivityLog _log = new(TimeProvider.System);
    private readonly AgentStateStore _store;
    private readonly List<Process> _started = [];

    public AcpProcessLedgerTests() => _store = new AgentStateStore(Path.Combine(_dir, AgentStateStore.FileName));

    public void Dispose()
    {
        foreach (var run in _runs)
        {
            run.Kill();
            run.Dispose();
        }

        foreach (var process in _started)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
        }

        _store.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private static string FakeAgent => Path.Combine(AppContext.BaseDirectory, "fake-agent.dll");

    private string PidFile => Path.Combine(_dir, "pids.txt");

    /// <summary>A process of ours that never ends.</summary>
    private Process Endless()
    {
        var process = Process.Start(new ProcessStartInfo("dotnet", [FakeAgent, "acp-child"]) { UseShellExecute = false })!;
        _started.Add(process);
        // CB-4246: Windows does not name a program in the first moment after its start; a row written then would hold no name.
        SpinWait.SpinUntil(() => ProcessIdentity.Of(process.Id) is { Program.Length: > 0 }, TimeSpan.FromSeconds(30)).ShouldBeTrue();
        return process;
    }

    private StdioAcpTransport Agent(AcpProcessLedger ledger, string what, string handle)
    {
        var options = new AcpOptions();
        var command = new AcpAgentCommand("dotnet", [FakeAgent, "acp"], new Dictionary<string, string> { ["FAKE_ACP"] = what, ["FAKE_PIDS"] = PidFile })
        {
            Owner = new AcpProcessOwner("CB", handle, Guid.NewGuid()),
        };
        var transport = new StdioAcpTransport(command, _dir, options, NullLogger.Instance, ledger);
        transport.Start();
        return transport;
    }

    private int[] Pids() => FakeAgentPids.Read(PidFile);

    /// <summary>CB-4271: until the fake agents and their children run. Each is a dotnet start, which a busy machine takes seconds for.</summary>
    private async Task StartedAsync(int processes)
    {
        try
        {
            await HostHarness.Eventually(() => Pids().Length == processes, 30_000);
        }
        catch (Exception e)
        {
            // CB-4246: the count alone did not tell a process that never came from a line that got lost.
            throw new InvalidOperationException($"{processes} processes were awaited; the file holds: {string.Join(", ", Pids().Select(p => $"{p}{(Runs(p) ? "" : " (ended)")}"))}", e);
        }
    }

    private static bool Runs(int pid) => ProcessIdentity.Of(pid) is not null;

    private AcpProcessRow RowOf(Process process)
    {
        var id = ProcessIdentity.Of(process.Id)!;
        return new AcpProcessRow(process.Id, id.Started, id.Program, "CB", "kilo-dev", null, GoneClient);
    }

    /// <summary>The client that runs here: the test process, which starts the agents.</summary>
    private AcpProcessLedger ThisClient() => new(_store, _log);

    /// <summary>
    /// A client that starts later. Not the test process: that is the parent of the agents here, and a client spares what it started
    /// (CB-4053). A real one is never the parent of what an earlier client left, so its number is one that no process has.
    /// </summary>
    private AcpProcessLedger NewClient() => new(_store, _log, $"{NextClient}@1", NextClient);

    [Fact]
    public async Task What_a_client_that_is_gone_left_with_two_sessions_running_is_ended_with_its_children()
    {
        var crashed = new AcpProcessLedger(_store, _log, GoneClient);
        using var first = Agent(crashed, "deaf,child", "kilo-dev");
        using var second = Agent(crashed, "deaf,child", "claude-dev");
        await StartedAsync(4);
        _store.LoadAcpProcesses().Select(r => r.Handle).ShouldBe(["kilo-dev", "claude-dev"], ignoreOrder: true);
        var all = Pids();
        // The first answer writes the program again: not Windows, for the process became another one after its start; Windows, for it
        // may have had no name yet. A busy machine needs a while for two answers.
        await first.SendMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
        await second.SendMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
        await HostHarness.Eventually(() => _store.LoadAcpProcesses().All(r => r.Program.Length > 0 && ProcessIdentity.Of(r.Pid)?.Program == r.Program), 30_000);

        await NewClient().ReapAsync();

        all.Where(Runs).ShouldBeEmpty();
        _store.LoadAcpProcesses().ShouldBeEmpty();
        _log.Snapshot(e => e.Message.Contains("an earlier client had left running", StringComparison.Ordinal)).Select(e => e.Agent)
            .ShouldBe(["kilo-dev", "claude-dev"], ignoreOrder: true);
    }

    [Fact]
    public async Task A_process_that_only_has_the_number_is_not_touched()
    {
        var stranger = Endless();
        _store.SaveAcpProcess(RowOf(stranger) with { Started = "1", Program = Path.Combine(_dir, "another-program") });

        await NewClient().ReapAsync();

        Runs(stranger.Id).ShouldBeTrue();
        _store.LoadAcpProcesses().ShouldBeEmpty("the one it was about is gone");
        _log.Snapshot().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_process_with_the_same_program_and_another_number_is_not_touched()
    {
        var stranger = Endless();
        _store.SaveAcpProcess(RowOf(stranger) with { Pid = 2147483645 });

        await NewClient().ReapAsync();

        Runs(stranger.Id).ShouldBeTrue();
        _store.LoadAcpProcesses().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_process_with_the_number_and_the_program_but_another_start_is_not_touched()
    {
        var stranger = Endless();
        _store.SaveAcpProcess(RowOf(stranger) with { Started = "1" });

        await NewClient().ReapAsync();

        Runs(stranger.Id).ShouldBeTrue();
        _store.LoadAcpProcesses().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_process_with_another_program_than_the_one_written_is_not_touched()
    {
        var other = Endless();
        _store.SaveAcpProcess(RowOf(other) with { Program = Path.Combine(_dir, "another-program") });

        await NewClient().ReapAsync();

        Runs(other.Id).ShouldBeTrue();
        _store.LoadAcpProcesses().ShouldBeEmpty();
        var line = _log.Snapshot().ShouldHaveSingleItem(); // CB-4053: a row that goes while its process runs is said
        line.Message.ShouldContain($"process {other.Id}");
        line.Message.ShouldContain("it is left running");
    }

    /// <summary>CB-4246: Windows may not name a program at one moment. Before, one such moment left the agent running for good.</summary>
    [Fact]
    public async Task A_program_that_has_no_name_for_a_moment_is_looked_at_again_and_ended()
    {
        var left = Endless();
        _store.SaveAcpProcess(RowOf(left));
        var looks = 0;

        await new AcpProcessLedger(_store, _log, $"{NextClient}@1", NextClient, Nameless(until: () => ++looks > 3)).ReapAsync();

        Runs(left.Id).ShouldBeFalse();
        looks.ShouldBe(4);
        _store.LoadAcpProcesses().ShouldBeEmpty();
        _log.Snapshot().ShouldHaveSingleItem().Message.ShouldEndWith("which an earlier client had left running");
    }

    [Fact]
    public async Task A_program_that_stays_without_a_name_is_left_running_and_is_ended_by_a_later_client_that_can_name_it()
    {
        var left = Endless();
        _store.SaveAcpProcess(RowOf(left));

        await new AcpProcessLedger(_store, _log, $"{NextClient}@1", NextClient, Nameless(until: () => false)).ReapAsync();

        Runs(left.Id).ShouldBeTrue();
        _store.LoadAcpProcesses().ShouldHaveSingleItem().Pid.ShouldBe(left.Id);
        _log.Snapshot().ShouldHaveSingleItem().Message.ShouldContain("a program this client can't see: it is left running");

        await NewClient().ReapAsync();

        Runs(left.Id).ShouldBeFalse();
        _store.LoadAcpProcesses().ShouldBeEmpty();
    }

    /// <summary>The real process, without the name of its program until then.</summary>
    private static Func<int, ProcessIdentity?> Nameless(Func<bool> until) =>
        pid => until() ? ProcessIdentity.Of(pid) : ProcessIdentity.Of(pid) is { } now ? now with { Program = "" } : null;

    /// <summary>CB-4053: process groups and replaced files are seen on Linux only, and setsid makes the group.</summary>
    private static bool SeesGroups => Directory.Exists("/proc") && GracefulStop.SetSid() is not null;

    private static async Task EndAloneAsync(int pid)
    {
        using var process = Process.GetProcessById(pid);
        process.Kill();
        await HostHarness.Eventually(() => !Runs(pid));
    }

    [Fact]
    public async Task A_child_that_outlived_its_agent_is_ended()
    {
        if (!SeesGroups) return;
        using var agent = Agent(new AcpProcessLedger(_store, _log, GoneClient), "child", "kilo-dev");
        await StartedAsync(2);
        var root = _store.LoadAcpProcesses().ShouldHaveSingleItem().Pid;
        var child = Pids().Single(p => p != root);
        await EndAloneAsync(root);
        Runs(child).ShouldBeTrue();

        await NewClient().ReapAsync();

        Runs(child).ShouldBeFalse();
        _store.LoadAcpProcesses().ShouldBeEmpty();
        var line = _log.Snapshot().ShouldHaveSingleItem();
        line.Agent.ShouldBe("kilo-dev");
        line.Message.ShouldStartWith($"ended process {child}, started by ");
    }

    [Fact]
    public async Task A_group_that_does_not_carry_the_clients_mark_is_named_and_not_touched()
    {
        if (!SeesGroups) return;
        // Another program that got the number: it leads a group of its own, and has ended while its child runs.
        var start = new ProcessStartInfo(GracefulStop.SetSid()!, ["dotnet", FakeAgent, "acp"]) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        start.Environment["FAKE_ACP"] = "child";
        start.Environment["FAKE_PIDS"] = PidFile;
        start.Environment[AcpProcessLedger.StartedBy] = "2147483645@1"; // not the client of the row
        var stranger = Process.Start(start)!;
        _started.Add(stranger);
        await StartedAsync(2);
        var child = Pids().Single(p => p != stranger.Id);
        try
        {
            _store.SaveAcpProcess(RowOf(stranger));
            await EndAloneAsync(stranger.Id);

            await NewClient().ReapAsync();

            Runs(child).ShouldBeTrue();
            _store.LoadAcpProcesses().ShouldBeEmpty();
            _log.Snapshot().ShouldHaveSingleItem().Message.ShouldStartWith($"process {child} may be left from ");
        }
        finally
        {
            await EndAloneAsync(child);
        }
    }

    /// <summary>An agent of a client that is gone, with two programs it started; the second one stands for a client.</summary>
    private async Task<(StdioAcpTransport Agent, int Root, int Other, int Client)> AgentWithAClientAsync()
    {
        var command = new AcpAgentCommand("sh", ["-c", "sleep 600 & sleep 600 & wait"], null) { Owner = new AcpProcessOwner("CB", "kilo-dev", Guid.NewGuid()) };
        var agent = new StdioAcpTransport(command, _dir, new AcpOptions(), NullLogger.Instance, new AcpProcessLedger(_store, _log, GoneClient));
        agent.Start();
        var root = _store.LoadAcpProcesses().ShouldHaveSingleItem().Pid;
        await HostHarness.Eventually(() => AgentTree.GroupOf(root, 0).Count(p => ProcessIdentity.Of(p)?.Program.Contains("sh", StringComparison.Ordinal) == false) == 2);
        // It answers nothing, so what it has become since setsid is written here.
        _store.SaveAcpProcess(_store.LoadAcpProcesses().Single() with { Program = ProcessIdentity.Of(root)!.Program });
        var children = AgentTree.GroupOf(root, 0).Where(p => p != root).ToList();
        return (agent, root, children[0], children[1]);
    }

    [Fact]
    public async Task A_client_that_the_ended_agents_shell_started_does_not_end_itself()
    {
        if (!SeesGroups) return;
        var (agent, root, other, self) = await AgentWithAClientAsync();
        using var ends = agent;
        await EndAloneAsync(root);
        try
        {
            await new AcpProcessLedger(_store, _log, ProcessIdentity.Of(self)!.Key, self).ReapAsync();

            Runs(self).ShouldBeTrue();
            Runs(other).ShouldBeFalse("the rest of the group is the agent's");
            _store.LoadAcpProcesses().ShouldBeEmpty("the next start has nothing to repeat");
            _log.Snapshot().ShouldContain(e => e.Message.StartsWith($"left running: process {self} ", StringComparison.Ordinal));
        }
        finally
        {
            await EndAloneAsync(self);
        }
    }

    [Fact]
    public async Task A_client_does_not_end_the_agent_it_was_started_from()
    {
        if (!SeesGroups) return;
        var (agent, root, other, self) = await AgentWithAClientAsync();
        using var ends = agent;

        await new AcpProcessLedger(_store, _log, ProcessIdentity.Of(self)!.Key, self).ReapAsync();

        new[] { root, other, self }.ShouldAllBe(p => Runs(p));
        _store.LoadAcpProcesses().ShouldBeEmpty();
        _log.Snapshot().ShouldHaveSingleItem().Message.ShouldEndWith("this client was started from it");
    }

    [Fact]
    public async Task Another_client_that_still_runs_is_not_ended_with_the_agent_that_started_it()
    {
        if (!SeesGroups) return;
        var (agent, root, other, second) = await AgentWithAClientAsync();
        using var ends = agent;
        var its = Endless();
        _store.SaveAcpProcess(RowOf(its) with { Client = ProcessIdentity.Of(second)!.Key });
        await EndAloneAsync(root);
        try
        {
            await NewClient().ReapAsync();

            Runs(second).ShouldBeTrue();
            Runs(its.Id).ShouldBeTrue();
            Runs(other).ShouldBeFalse();
            _store.LoadAcpProcesses().ShouldHaveSingleItem().Pid.ShouldBe(its.Id);
        }
        finally
        {
            await EndAloneAsync(second);
        }
    }

    [Fact]
    public async Task An_agent_whose_program_file_was_replaced_is_ended()
    {
        if (!Directory.Exists("/proc") || !File.Exists("/bin/sleep")) return;
        // It keeps its name: where sleep is one of many in a single program (Ubuntu 26.04), a copy with another name ends at once.
        var app = Path.Combine(_dir, "sleep");
        File.Copy("/bin/sleep", app);
        var agent = Process.Start(new ProcessStartInfo(app, ["600"]) { UseShellExecute = false })!;
        _started.Add(agent);
        await HostHarness.Eventually(() => ProcessIdentity.Of(agent.Id)?.Program == app);
        _store.SaveAcpProcess(RowOf(agent));
        File.Delete(app);
        File.Copy("/bin/sleep", app);
        ProcessIdentity.Of(agent.Id)!.Program.ShouldBe($"{app} (deleted)");

        await NewClient().ReapAsync();

        Runs(agent.Id).ShouldBeFalse();
        _store.LoadAcpProcesses().ShouldBeEmpty();
    }

    [Fact]
    public async Task An_agent_of_a_client_that_still_runs_is_not_touched()
    {
        var client = Endless();
        var agent = Endless();
        _store.SaveAcpProcess(RowOf(agent) with { Client = ProcessIdentity.Of(client.Id)!.Key });

        await NewClient().ReapAsync();

        Runs(agent.Id).ShouldBeTrue();
        _store.LoadAcpProcesses().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task An_agent_is_on_the_list_from_its_start_until_its_end()
    {
        using var agent = Agent(ThisClient(), "", "kilo-dev");
        var row = _store.LoadAcpProcesses().ShouldHaveSingleItem();
        (row.Project, row.Handle, row.RunId is null).ShouldBe(("CB", "kilo-dev", false));
        row.Client.ShouldBe(ProcessIdentity.Of(Environment.ProcessId)!.Key);

        (await agent.EndAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();

        _store.LoadAcpProcesses().ShouldBeEmpty();
    }

    [Fact]
    public async Task An_agent_that_is_only_disposed_goes_off_the_list_too()
    {
        var agent = Agent(ThisClient(), "child", "kilo-dev");
        await StartedAsync(2);

        agent.Dispose();

        await HostHarness.Eventually(() => !Pids().Any(Runs));
        // Its processes may have needed a moment longer than the dispose looks: then the next client takes the row off.
        await NewClient().ReapAsync();
        _store.LoadAcpProcesses().Where(r => Runs(r.Pid)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_list_that_can_not_be_read_stops_neither_the_client_nor_an_agent_and_is_said_once()
    {
        var folder = Path.Combine(_dir, "a-folder"); // no database can be opened where a folder is
        Directory.CreateDirectory(folder);
        using var broken = new AgentStateStore(folder);
        var ledger = new AcpProcessLedger(broken, _log);

        await ledger.ReapAsync();
        using var agent = Agent(ledger, "", "kilo-dev");
        agent.IsConnected.ShouldBeTrue();
        (await agent.EndAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();

        _log.Snapshot().ShouldHaveSingleItem().Message.ShouldStartWith("the list of agent processes can't be used");
    }

    /// <summary>CB-3303: an agent of an ordinary run, started as the client starts it.</summary>
    private IAgentProcess Run(AcpProcessLedger ledger, string what, AcpProcessOwner? owner) =>
        new SystemProcessRunner(ledger).Start(new ProcessSpec("dotnet", [FakeAgent, "acp"], _dir,
            new Dictionary<string, string> { ["FAKE_ACP"] = what, ["FAKE_PIDS"] = PidFile }, null, TakesMessages: true, Owner: owner));

    private static AcpProcessOwner Owner => new("CB", "kilo-dev", Guid.NewGuid());

    [Fact]
    public async Task A_run_that_a_killed_client_left_hanging_is_ended_with_its_children_and_a_stranger_is_not()
    {
        var stranger = Endless(); // the same program, started by nobody of ours
        // It has said nothing yet, so on Linux the list still has the program it was started with (setsid).
        using var run = Run(new AcpProcessLedger(_store, _log, GoneClient), "deaf,child", Owner);
        await StartedAsync(2);
        var all = Pids();
        _store.LoadAcpProcesses().ShouldHaveSingleItem().Handle.ShouldBe("kilo-dev");
        await HostHarness.Eventually(() => _store.LoadAcpProcesses().Single().Program.Length > 0, 30_000); // Windows may name it a moment later

        await NewClient().ReapAsync();

        all.Where(Runs).ShouldBeEmpty();
        Runs(stranger.Id).ShouldBeTrue();
        _store.LoadAcpProcesses().ShouldBeEmpty();
        var line = _log.Snapshot().ShouldHaveSingleItem();
        line.Agent.ShouldBe("kilo-dev");
        line.Message.ShouldStartWith("ended dotnet");
        line.Message.ShouldEndWith("which an earlier client had left running");
    }

    [Fact]
    public async Task A_run_is_on_the_list_until_its_agent_ends()
    {
        var owner = Owner;
        using var run = Run(ThisClient(), "", owner);
        var row = _store.LoadAcpProcesses().ShouldHaveSingleItem();
        (row.Project, row.Handle, row.RunId).ShouldBe(("CB", "kilo-dev", owner.RunId));

        run.CloseInput(); // the end of its input ends it

        await run.Exit.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => _store.LoadAcpProcesses().Count == 0);
    }

    [Fact]
    public async Task What_a_run_left_in_the_background_stays_on_the_list_and_ends_with_the_next_client()
    {
        if (!SeesGroups) return;
        using var run = Run(new AcpProcessLedger(_store, _log, GoneClient), "child", Owner);
        await StartedAsync(2);
        var root = _store.LoadAcpProcesses().ShouldHaveSingleItem().Pid;
        var child = Pids().Single(p => p != root);
        run.CloseInput();
        await HostHarness.Eventually(() => !Runs(root));
        AcpProcessLedger.LeftSomething(_store.LoadAcpProcesses().ShouldHaveSingleItem()).ShouldBeTrue();

        await NewClient().ReapAsync();

        Runs(child).ShouldBeFalse();
        _store.LoadAcpProcesses().ShouldBeEmpty();
    }

    /// <summary>
    /// CB-3303: an agent that starts its commands as Claude Code does, each in a session and process group of its own. It then ends
    /// (or, with <paramref name="staysOn"/>, does not). Gives the number of each command.
    /// </summary>
    private async Task<int[]> CommandsOfTheirOwnGroupAsync(string client, string commands, int count, bool staysOn = false)
    {
        var script = $"cd '{_dir}'; {commands} {(staysOn ? "wait" : "sleep 0.2")}";
        var run = new SystemProcessRunner(new AcpProcessLedger(_store, _log, client)).Start(new ProcessSpec("sh", ["-c", script], _dir,
            new Dictionary<string, string>(), null, Owner: Owner));
        _runs.Add(run);
        if (!staysOn) await run.Exit.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => Directory.GetFiles(_dir, "*.pid").Count(f => File.ReadAllText(f).Trim().Length > 0) == count);
        int[] pids = [.. Directory.GetFiles(_dir, "*.pid").Order(StringComparer.Ordinal).Select(f => int.Parse(File.ReadAllText(f), CultureInfo.InvariantCulture))];
        pids.ShouldAllBe(p => Runs(p));
        return pids;
    }

    private static string Command(string name) => $"setsid sh -c 'echo $$ > {name}.pid; exec sleep 600' </dev/null >/dev/null 2>&1 &";

    private readonly List<IAgentProcess> _runs = [];

    [Fact]
    public async Task What_an_ended_agent_left_in_process_groups_of_their_own_is_ended_though_its_row_is_gone()
    {
        if (!SeesGroups) return;
        var left = await CommandsOfTheirOwnGroupAsync(GoneClient, Command("a") + Command("b"), 2);
        await HostHarness.Eventually(() => _store.LoadAcpProcesses().Count == 0);
        var stranger = Endless();

        await NewClient().ReapAsync();

        left.Where(Runs).ShouldBeEmpty();
        Runs(stranger.Id).ShouldBeTrue();
        var line = _log.Snapshot().ShouldHaveSingleItem();
        line.Message.ShouldStartWith("ended what agents of an earlier client had left running: ");
        left.ShouldAllBe(p => line.Message.Contains($"sleep (process {p})", StringComparison.Ordinal));
        _store.LoadAcpClients().ShouldBeEmpty("nothing is left to look for");
    }

    [Fact]
    public async Task What_carries_the_mark_of_a_client_that_runs_or_of_one_this_list_does_not_know_is_not_touched()
    {
        if (!SeesGroups) return;
        var client = Endless();
        var running = await CommandsOfTheirOwnGroupAsync(ProcessIdentity.Of(client.Id)!.Key, Command("a"), 1);
        // A client with a data folder of its own, for instance in a container: its number says nothing here.
        var start = new ProcessStartInfo("sleep", ["600"]) { UseShellExecute = false };
        start.Environment[AcpProcessLedger.StartedBy] = "2147483645@1";
        var foreign = Process.Start(start)!;
        _started.Add(foreign);
        try
        {
            await NewClient().ReapAsync();

            Runs(running[0]).ShouldBeTrue();
            Runs(foreign.Id).ShouldBeTrue();
            _log.Snapshot().ShouldBeEmpty();
            _store.LoadAcpClients().ShouldHaveSingleItem("it still runs");
        }
        finally
        {
            await EndAloneAsync(running[0]);
        }
    }

    [Fact]
    public async Task A_client_that_a_command_of_an_ended_agent_started_spares_itself_and_its_own_command_line()
    {
        if (!SeesGroups) return;
        // As in "coordboard-client | tee log": the second program shares the process group with the client.
        var pids = await CommandsOfTheirOwnGroupAsync(GoneClient,
            "setsid sh -c 'sleep 600 & echo $! > a.pid; sleep 600 & echo $! > b.pid; wait' </dev/null >/dev/null 2>&1 &" + Command("c"), 3);
        var (self, beside, other) = (pids[0], pids[1], pids[2]);
        try
        {
            await new AcpProcessLedger(_store, _log, ProcessIdentity.Of(self)!.Key, self).ReapAsync();

            Runs(self).ShouldBeTrue();
            Runs(beside).ShouldBeTrue();
            Runs(other).ShouldBeFalse();
            _log.Snapshot().ShouldContain(e => e.Message.StartsWith("left running: processes ", StringComparison.Ordinal)
                && e.Message.EndsWith("that an agent of an earlier client started, because a client was started from there", StringComparison.Ordinal));
        }
        finally
        {
            await EndAloneAsync(self);
            await EndAloneAsync(beside);
        }
    }

    [Fact]
    public async Task An_agent_that_is_left_running_keeps_its_commands()
    {
        if (!SeesGroups) return;
        var pids = await CommandsOfTheirOwnGroupAsync(GoneClient, Command("a") + "sleep 600 & echo $! > b.pid;", 2, staysOn: true);
        var self = pids[1];

        await new AcpProcessLedger(_store, _log, ProcessIdentity.Of(self)!.Key, self).ReapAsync();

        pids.ShouldAllBe(p => Runs(p));
        await EndAloneAsync(pids[0]);
    }

    [Fact]
    public async Task A_program_that_is_no_agent_is_not_on_the_list()
    {
        using var run = Run(ThisClient(), "", owner: null);
        await StartedAsync(1);
        _store.LoadAcpProcesses().ShouldBeEmpty();
        run.CloseInput();
        await run.Exit.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_agent_belongs_to_the_client()
    {
        using var agent = Agent(ThisClient(), "", "kilo-dev");
        await StartedAsync(1);
        var pid = Pids()[0];

        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetProcessById(pid);
            ChildProcessJob.Holds(process).ShouldBeTrue("Windows ends it when the client ends in any way");
        }
        else if (Directory.Exists("/proc") && GracefulStop.SetSid() is not null)
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[2].ShouldBe(pid.ToString(CultureInfo.InvariantCulture), "it leads its own process group");
        }
    }
}
