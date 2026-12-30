using System.Collections.Concurrent;
using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1970: an agent has at most one process tree for its console. These tests start fake-agent as a real ACP agent; it writes
/// the id of every process it is into a file, so a process that stays behind is found.
/// </summary>
public sealed class AcpSessionSupervisorTests : IDisposable
{
    private const string Handle = "claude-web-1";

    private readonly string _dir = Directory.CreateTempSubdirectory("cb1970-").FullName;

    private AgentStateStore? _store;

    private string PidFile => Path.Combine(_dir, "pids.txt");

    public void Dispose()
    {
        foreach (var pid in Alive()) Kill(pid); // only what a failed test left
        _store?.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private int[] Pids() => FakeAgentPids.Read(PidFile);

    private int[] Alive() => [.. Pids().Where(IsFakeAgent)];

    /// <summary>
    /// An id may belong to another program by now: only a process of the runtime that runs fake-agent counts. CB-4271: on Linux
    /// .NET calls a child that has ended alive until it has collected it, up to some 40 ms later, so the system has the last word.
    /// </summary>
    private static bool IsFakeAgent(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName is "dotnet" or "fake-agent" && !HasEnded(pid);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Linux: whether the process is gone or only waits to be collected (a zombie). Elsewhere <see cref="Process.HasExited"/> is enough.</summary>
    private static bool HasEnded(int pid)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[stat.LastIndexOf(')') + 2] is 'Z' or 'X';
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static void Kill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // it has just ended
        }
    }

    private (HostHarness H, ConsoleSessionManager Manager) Make(string acp)
    {
        var h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig
        {
            WorkDir = _dir,
            Acp = "dotnet " + Path.Combine(AppContext.BaseDirectory, "fake-agent.dll") + " acp",
            AcpEnv = new() { ["FAKE_ACP"] = acp, ["FAKE_PIDS"] = PidFile },
        });
        h.AddAgent(Handle);
        _store = new AgentStateStore(Path.Combine(_dir, AgentStateStore.FileName));
        var options = new AcpOptions { HandshakeTimeout = TimeSpan.FromSeconds(60), SessionTimeout = TimeSpan.FromSeconds(60) };
        var client = new AcpSessionClient(new StdioAcpTransportFactory(options, NullLogger<StdioAcpTransport>.Instance, new AcpProcessLedger(_store, h.Log)), options, NullLogger<AcpSessionClient>.Instance);
        var manager = new ConsoleSessionManager(client, h.Host, h.Config, h.LocalTokens, h.AgentTokens, h.Api, h.DeviceTokens, h.Log, h.Clock,
            supervisor: new AcpSessionSupervisor(h.Sessions, h.Clock, h.Log));
        h.Host.AttachConsole(manager);
        return (h, manager);
    }

    private static SessionEntry[] Consoles(HostHarness h) => [.. h.Sessions.Active().Where(e => e.Kind == SessionKind.AcpConsole)];

    [Fact]
    public async Task Two_opens_that_come_together_leave_one_process_tree()
    {
        var (h, manager) = Make("child");
        using var host = h;

        var opened = await Task.WhenAll(
            Task.Run(() => manager.OpenAsync(Handle, Guid.NewGuid())),
            Task.Run(() => manager.OpenAsync(Handle, Guid.NewGuid())));

        opened.ShouldContain(o => o.Status == "done");
        await HostHarness.Eventually(() => Alive().Length == 2); // the agent and its child
        Consoles(h).ShouldHaveSingleItem().Handle.ShouldBe(Handle);

        await manager.CloseAsync(Handle, "test");
        Alive().ShouldBeEmpty();
        Consoles(h).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_agent_that_does_not_react_is_ended_with_its_children_within_the_limit()
    {
        var (h, manager) = Make("deaf,child");
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Alive().Length == 2);
        (await manager.PromptAsync(Handle, null, "are you there?", "alice")).Status.ShouldBe("done");

        var watch = Stopwatch.StartNew();
        await manager.CloseAsync(Handle, "test");

        // At most: 2 s for the cancel, 5 s of grace, 5 s to end the tree, 5 s to let go of its pipes, and some room.
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(25));
        Alive().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // another project's manager is only disposed
    public async Task A_stop_right_after_a_restart_leaves_neither_the_old_nor_the_new_agent(bool stopped)
    {
        var (h, manager) = Make("deaf,child");
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Alive().Length == 2);

        var restart = manager.OpenAsync(Handle, Guid.NewGuid());
        var watch = Stopwatch.StartNew();
        await StopAsync(manager, stopped);

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
        Alive().ShouldBeEmpty();
        _store!.LoadAcpProcesses().ShouldBeEmpty();
        await restart.WaitAsync(TimeSpan.FromSeconds(30));
        Alive().ShouldBeEmpty("the restart starts nothing after the stop");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_waits_for_a_close_that_is_on_its_way(bool stopped)
    {
        var (h, manager) = Make("deaf,child");
        using var host = h;
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await HostHarness.Eventually(() => Alive().Length == 2);

        var close = manager.CloseAsync(Handle, "test");
        await StopAsync(manager, stopped);

        Alive().ShouldBeEmpty();
        _store!.LoadAcpProcesses().ShouldBeEmpty();
        await close.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task No_agent_starts_once_the_client_stops()
    {
        var (h, manager) = Make("child");
        using var host = h;
        await manager.StopAsync(CancellationToken.None);

        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldNotBe("done");

        Pids().ShouldBeEmpty();
        Consoles(h).ShouldBeEmpty();
    }

    private static Task StopAsync(ConsoleSessionManager manager, bool stopped) =>
        stopped ? manager.StopAsync(CancellationToken.None) : manager.DisposeAsync().AsTask();

    [Fact]
    public async Task A_session_asked_for_while_the_old_one_ends_is_refused_when_the_client_stops_meanwhile()
    {
        var clock = TimeProvider.System;
        var registry = new SessionRegistry(clock);
        var supervisor = new AcpSessionSupervisor(registry, clock, new ActivityLog(clock));
        var old = new SlowSession();
        var first = (await supervisor.AcquireAsync("CB", Handle))!;
        await first.OpenAsync(_ => Task.FromResult(new AcpOpenResult(old, null)));
        var second = supervisor.AcquireAsync("CB", Handle);
        await old.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var stop = supervisor.StopAsync();
        stop.IsCompleted.ShouldBeFalse("the old process still runs");
        old.Gone.SetResult(true);

        await stop.WaitAsync(TimeSpan.FromSeconds(30));
        (await second.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeNull();
        registry.Active().ShouldBeEmpty();
        old.Graces.ToArray().ShouldBe([AcpSessionSupervisor.Grace], "there is one end, and both wait for it");
    }

    [Fact]
    public async Task Opening_and_closing_twenty_times_leaves_no_process()
    {
        var (h, manager) = Make("");
        using var host = h;

        for (var i = 0; i < 20; i++)
        {
            (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
            await manager.CloseAsync(Handle, "test");
            Alive().ShouldBeEmpty($"after round {i + 1}");
        }

        Pids().Length.ShouldBe(20);
        Consoles(h).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_next_session_starts_only_when_the_old_one_is_gone()
    {
        var clock = TimeProvider.System;
        var supervisor = new AcpSessionSupervisor(new SessionRegistry(clock), clock, new ActivityLog(clock));
        var old = new SlowSession();
        var first = (await supervisor.AcquireAsync("CB", Handle))!;
        (await first.OpenAsync(_ => Task.FromResult(new AcpOpenResult(old, null)))).Ok.ShouldBeTrue();

        var second = supervisor.AcquireAsync("CB", Handle);
        await old.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        second.IsCompleted.ShouldBeFalse("the old process still runs");
        old.Gone.SetResult(true);

        (await second.WaitAsync(TimeSpan.FromSeconds(30))).ShouldNotBeNull();
        old.Graces.ToArray().ShouldBe([AcpSessionSupervisor.Grace]);
    }

    [Fact]
    public async Task No_second_process_starts_beside_one_that_can_not_be_ended()
    {
        var clock = TimeProvider.System;
        var supervisor = new AcpSessionSupervisor(new SessionRegistry(clock), clock, new ActivityLog(clock));
        var old = new SlowSession();
        old.Gone.SetResult(false);
        var first = (await supervisor.AcquireAsync("CB", Handle))!;
        await first.OpenAsync(_ => Task.FromResult(new AcpOpenResult(old, null)));

        (await Should.ThrowAsync<AcpStartException>(() => supervisor.AcquireAsync("CB", Handle))).Failure.ShouldBe(AcpFailure.StartFailed);
        old.Graces.ToArray().ShouldBe([AcpSessionSupervisor.Grace, TimeSpan.Zero], "it was tried once more");
        (await supervisor.AcquireAsync("CB", "another-agent")).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_session_that_is_still_starting_ends_with_its_lease()
    {
        var clock = TimeProvider.System;
        var supervisor = new AcpSessionSupervisor(new SessionRegistry(clock), clock, new ActivityLog(clock));
        var lease = (await supervisor.AcquireAsync("CB", Handle))!;
        var late = new SlowSession();
        late.Gone.SetResult(true);
        var starting = lease.OpenAsync(async stop =>
        {
            var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = stop.Register(() => told.TrySetResult());
            await told.Task;
            return new AcpOpenResult(late, null); // it had started all the same
        });

        (await supervisor.EndAsync(lease, "test")).ShouldBeTrue();

        (await starting).Failure!.Failure.ShouldBe(AcpFailure.Cancelled);
        late.Graces.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_console_that_closed_meanwhile_does_not_end_the_session_that_took_its_place()
    {
        var clock = TimeProvider.System;
        var registry = new SessionRegistry(clock);
        var supervisor = new AcpSessionSupervisor(registry, clock, new ActivityLog(clock));
        var current = (await supervisor.AcquireAsync("CB", Handle))!;

        (await supervisor.AcquireAsync("CB", Handle, () => false)).ShouldBeNull();

        registry.HasEnded(current.Entry.RunId).ShouldBeFalse();
    }

    /// <summary>A session whose end the test decides.</summary>
    private sealed class SlowSession : IAcpSession
    {
        private readonly ConsoleSessionTests.FakeSession _inner = new(waitForCancel: false);

        public ConcurrentQueue<TimeSpan> Graces { get; } = new();

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<AcpSessionUpdateEvent>? UpdateReceived
        {
            add => _inner.UpdateReceived += value;
            remove => _inner.UpdateReceived -= value;
        }

        public string SessionId => _inner.SessionId;

        public string? Agent => _inner.Agent;

        public bool McpPassed => _inner.McpPassed;

        public Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null) => _inner.PromptAsync(text, ct, timeout);

        public Task CancelAsync(CancellationToken ct = default) => _inner.CancelAsync(ct);

        public Task<bool> EndAsync(TimeSpan grace)
        {
            Graces.Enqueue(grace);
            Asked.TrySetResult();
            return Gone.Task;
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
