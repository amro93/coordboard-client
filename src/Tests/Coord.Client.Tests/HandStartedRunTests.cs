using Coordboard.Client.Agents;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// <c>coordboard-client run</c>: a hand-started run ends when its wrapper says so; a wrapper that was killed never
/// does, so the host releases the run once the wrapper's process is gone (otherwise the agent stays "running"
/// and every new attach is refused until the client restarts).
/// </summary>
public sealed class HandStartedRunTests
{
    private const string Agent = "claude-bell";
    private const int WrapperPid = 4242;

    [Fact]
    public async Task A_second_attach_is_refused_while_the_wrapper_lives()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;

        await h.Host.AttachAsync(Agent, WrapperPid);

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => h.Host.AttachAsync(Agent, WrapperPid + 1));
        refused.Message.ShouldContain("is attached by another session"); // CB-1304
    }

    [Fact]
    public async Task A_killed_wrapper_does_not_block_the_next_attach()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        var alive = new HashSet<int> { WrapperPid };
        h.Host.IsOwnerAlive = (pid, _) => alive.Contains(pid);

        var (_, _, first) = await h.Host.AttachAsync(Agent, WrapperPid);
        alive.Remove(WrapperPid); // the wrapper was killed: its "end" never came

        var (_, _, second) = await h.Host.AttachAsync(Agent, WrapperPid + 1);

        second.ShouldNotBe(first);
        var lost = h.Host.Runs(Agent).Single(r => r.RunId == first);
        lost.ExitCode.ShouldBe(AgentHost.LostExitCode);
        lost.Result.ShouldBe(RunResults.Error);
        lost.EndedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_periodic_sweep_releases_a_lost_run_so_the_agent_is_idle_again()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        var alive = true;
        h.Host.IsOwnerAlive = (_, _) => alive;

        await h.Host.AttachAsync(Agent, WrapperPid);
        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(0);
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("working");

        alive = false;
        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(1);
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("idle");
        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_run_attached_without_a_pid_is_left_alone()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => false;

        await h.Host.AttachAsync(Agent);

        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(0);
        await Should.ThrowAsync<InvalidOperationException>(() => h.Host.AttachAsync(Agent, WrapperPid));
    }

    [Fact]
    public async Task Revoking_a_token_releases_an_attached_run_so_the_agent_can_attach_again()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;
        var (_, _, first) = await h.Host.AttachAsync(Agent, WrapperPid);

        h.Host.RevokeToken(Agent).ShouldBeTrue();

        h.Host.AttachedRuns().ShouldBeEmpty();
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("idle");
        var ended = h.Host.Runs(Agent).Single(r => r.RunId == first);
        ended.Result.ShouldBe(RunResults.Killed);
        ended.ExitCode.ShouldBe(AgentHost.RevokedExitCode);
        ended.EndedAt.ShouldNotBeNull();
        ended.Error.ShouldBe("agent token revoked");

        // The release is complete: a new session attaches at once instead of "already running".
        var (_, _, second) = await h.Host.AttachAsync(Agent, WrapperPid + 1);
        second.ShouldNotBe(first);
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("working");
    }

    [Fact]
    public async Task Client_stop_does_not_wait_for_or_error_about_an_attached_run()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(Agent, WrapperPid);

        await h.Host.ShutdownAsync(TimeSpan.FromSeconds(5));

        // A hand-started run lives outside the client (SOP 25): it is kept, and the stop neither waits for it nor logs it.
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("working");
        h.Log.Snapshot(e => e.Message.Contains("did not end in time", StringComparison.Ordinal), 10).ShouldBeEmpty();
    }

    [Fact]
    public void The_real_probe_sees_this_process_alive_and_an_unused_pid_gone()
    {
        OwnerProcess.IsAlive(Environment.ProcessId, DateTimeOffset.UtcNow).ShouldBeTrue();
        OwnerProcess.IsAlive(int.MaxValue, DateTimeOffset.UtcNow).ShouldBeFalse();
        // A pid now used by a process that started after the run was attached is not the wrapper.
        OwnerProcess.IsAlive(Environment.ProcessId, DateTimeOffset.UtcNow.AddYears(-1)).ShouldBeFalse();
    }
}
