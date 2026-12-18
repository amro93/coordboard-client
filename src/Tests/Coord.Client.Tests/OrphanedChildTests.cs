using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Doctor;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-366: a killed `run` wrapper must not leave its child (a bridge, an app) running with a revoked token. On Windows the
/// child sits in the wrapper's kill-on-close job; the client's lost-run sweep also ends a dead wrapper's children.
/// </summary>
public sealed class OrphanedChildTests
{
    private sealed class FakeProbe(params ProcessInfo[] processes) : ISystemProbe
    {
        public int Calls { get; private set; }

        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new SystemSnapshot(processes, new Dictionary<int, IReadOnlyList<int>>()));
        }
    }

    [Fact]
    public void Closing_the_wrappers_job_ends_the_child_within_two_seconds()
    {
        if (!OperatingSystem.IsWindows()) return; // the job object is Windows; elsewhere the signals and the sweep do it

        var job = ChildProcessJob.CreateKillOnClose();
        job.ShouldNotBe(IntPtr.Zero);
        using var child = Process.Start(new ProcessStartInfo("ping", "-n 60 127.0.0.1") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
        try
        {
            ChildProcessJob.Assign(job, child).ShouldBeTrue();
            child.HasExited.ShouldBeFalse();

            ChildProcessJob.Close(job); // what Windows does when the wrapper holding the job ends, even when it is killed

            child.WaitForExit(2000).ShouldBeTrue("the child outlived its wrapper's job");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task The_lost_run_sweep_ends_the_dead_wrappers_children_only()
    {
        using var h = new HostHarness();
        h.AddAgent("kilo-dev");
        h.Host.IsOwnerAlive = (_, _) => true;
        var (_, _, runId) = await h.Host.AttachAsync("kilo-dev", 4242);
        var attachedAt = h.Host.Runs("kilo-dev").Single(r => r.RunId == runId).StartedAt;

        var probe = new FakeProbe(
            new ProcessInfo(5001, 4242, "python.exe", "python -I bridge.py 7806", attachedAt.AddSeconds(1)),   // the wrapper's bridge
            new ProcessInfo(5002, 4242, "old.exe", "old", attachedAt.AddHours(-3)),                             // pid 4242 reused: not its child
            new ProcessInfo(5003, 1, "explorer.exe", "explorer", attachedAt.AddHours(-5)));                     // unrelated
        var killed = new List<int>();
        h.Host.SystemProbe = probe;
        h.Host.KillTree = killed.Add;

        // The wrapper is alive: nothing is ended and the table is not read.
        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(0);
        probe.Calls.ShouldBe(0);

        h.Host.IsOwnerAlive = (_, _) => false;
        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(1);

        killed.ShouldBe([5001]);
        h.Log.Snapshot().ShouldContain(e => e.Message.Contains("ended python.exe (pid 5001): its run wrapper 4242 is gone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_reused_wrapper_pid_or_an_unknown_start_time_leaves_the_processes_alone()
    {
        // Review r1: the wrapper died and Windows gave pid 4242 to a new process, whose own child started after the attach.
        using var h = new HostHarness();
        h.AddAgent("kilo-dev");
        h.Host.IsOwnerAlive = (_, _) => true;
        var (_, _, runId) = await h.Host.AttachAsync("kilo-dev", 4242);
        var attachedAt = h.Host.Runs("kilo-dev").Single(r => r.RunId == runId).StartedAt;
        var killed = new List<int>();
        h.Host.KillTree = killed.Add;
        h.Host.SystemProbe = new FakeProbe(
            new ProcessInfo(5001, 4242, "python.exe", "python -I bridge.py 7806", attachedAt.AddSeconds(1)),   // the gone wrapper's bridge
            new ProcessInfo(4242, 1, "newapp.exe", "newapp", attachedAt.AddMinutes(10)),                        // the pid, reused later
            new ProcessInfo(5010, 4242, "newchild.exe", "newchild", attachedAt.AddMinutes(11)),                  // the new process's child
            new ProcessInfo(5011, 4242, "unknown.exe", "unknown", null));                                        // start time unknown

        h.Host.IsOwnerAlive = (_, _) => false;
        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(1);

        killed.ShouldBe([5001], "only the child that started before the pid was reused, and with a known start time");
    }

    [Fact]
    public async Task Without_a_process_table_the_run_is_still_released()
    {
        using var h = new HostHarness();
        h.AddAgent("kilo-dev");
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync("kilo-dev", 4242);
        var killed = new List<int>();
        h.Host.KillTree = killed.Add;

        h.Host.IsOwnerAlive = (_, _) => false;
        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(1);
        killed.ShouldBeEmpty();
    }
}
