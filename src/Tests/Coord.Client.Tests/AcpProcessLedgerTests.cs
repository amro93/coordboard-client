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

    private readonly string _dir = Directory.CreateTempSubdirectory("cb1971-").FullName;
    private readonly ActivityLog _log = new(TimeProvider.System);
    private readonly AgentStateStore _store;
    private readonly List<Process> _started = [];

    public AcpProcessLedgerTests() => _store = new AgentStateStore(Path.Combine(_dir, AgentStateStore.FileName));

    public void Dispose()
    {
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

    private int[] Pids()
    {
        try
        {
            return File.Exists(PidFile) ? [.. File.ReadAllLines(PidFile).Where(l => l.Length > 0).Select(l => int.Parse(l, CultureInfo.InvariantCulture))] : [];
        }
        catch (IOException)
        {
            return []; // one of them is writing
        }
    }

    private static bool Runs(int pid) => ProcessIdentity.Of(pid) is not null;

    private AcpProcessRow RowOf(Process process)
    {
        var id = ProcessIdentity.Of(process.Id)!;
        return new AcpProcessRow(process.Id, id.Started, id.Program, "CB", "kilo-dev", null, GoneClient);
    }

    private AcpProcessLedger NewClient() => new(_store, _log);

    [Fact]
    public async Task What_a_client_that_is_gone_left_with_two_sessions_running_is_ended_with_its_children()
    {
        var crashed = new AcpProcessLedger(_store, _log, GoneClient);
        using var first = Agent(crashed, "deaf,child", "kilo-dev");
        using var second = Agent(crashed, "deaf,child", "claude-dev");
        await HostHarness.Eventually(() => Pids().Length == 4);
        _store.LoadAcpProcesses().Select(r => r.Handle).ShouldBe(["kilo-dev", "claude-dev"], ignoreOrder: true);
        var all = Pids();
        // Not Windows: the first answer writes the program again, for the process became another one after its start.
        await first.SendMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
        await second.SendMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""");
        await HostHarness.Eventually(() => _store.LoadAcpProcesses().All(r => ProcessIdentity.Of(r.Pid)?.Program == r.Program));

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
        using var agent = Agent(NewClient(), "", "kilo-dev");
        var row = _store.LoadAcpProcesses().ShouldHaveSingleItem();
        (row.Project, row.Handle, row.RunId is null).ShouldBe(("CB", "kilo-dev", false));
        row.Client.ShouldBe(ProcessIdentity.Of(Environment.ProcessId)!.Key);

        (await agent.EndAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();

        _store.LoadAcpProcesses().ShouldBeEmpty();
    }

    [Fact]
    public async Task An_agent_that_is_only_disposed_goes_off_the_list_too()
    {
        var agent = Agent(NewClient(), "child", "kilo-dev");
        await HostHarness.Eventually(() => Pids().Length == 2);

        agent.Dispose();

        await HostHarness.Eventually(() => !Pids().Any(Runs));
        // Its processes may have needed a moment longer than the dispose looks: then the next client takes the row off.
        await new AcpProcessLedger(_store, _log, "2147483645@1").ReapAsync();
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

    [Fact]
    public async Task An_agent_belongs_to_the_client()
    {
        using var agent = Agent(NewClient(), "", "kilo-dev");
        await HostHarness.Eventually(() => Pids().Length == 1);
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
