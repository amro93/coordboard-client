using System.Diagnostics;
using Coordboard.Client.Agents;

namespace Coord.Client.Tests;

/// <summary>
/// CB-498: the one stop path for agent runs: a polite stop to the agent's own process group, a wait, then the process
/// tree is killed. Real processes on Windows (the path the Phase 0 check verified for Claude Code, CB-485).
/// </summary>
public sealed class GracefulStopTests
{
    private static readonly StopTimings Short = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));

    private static IAgentProcess Start(string file, params string[] args) =>
        new SystemProcessRunner().Start(new ProcessSpec(file, args, null, new Dictionary<string, string>(), null));

    [Fact]
    public async Task A_process_that_honours_the_polite_stop_ends_with_its_whole_group_without_a_kill()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows: Ctrl-Break to the process group (Linux is not verified, CB-485)");
        // cmd and the waitfor it started share the agent's process group: the one Ctrl-Break ends both.
        // CB-1153: a waitfor signal name is machine-wide and a second waiter on the same name exits at once, so each run
        // waits on its own name (overlapping test runs made this test see AlreadyExited).
        using var p = Start("cmd", "/c", "waitfor /t 60 cb498polite" + Guid.NewGuid().ToString("N")[..12]);
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        (await p.StopAsync(Short)).ShouldBe(StopHow.Polite);
        sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3), "it ended on the signal, not on the kill after the wait");
        (await p.Exit.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ShouldBe(unchecked((int)0xC000013A), "STATUS_CONTROL_C_EXIT");
    }

    [Fact]
    public async Task A_process_that_ignores_the_polite_stop_is_killed_after_the_wait()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows: Ctrl-Break to the process group (Linux is not verified, CB-485)");
        // ping -t prints its statistics on Ctrl-Break and goes on: the stop must not wait for ever.
        using var p = Start("ping", "-t", "127.0.0.1");
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        (await p.StopAsync(Short)).ShouldBe(StopHow.Killed);
        sw.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2.5), "the polite stop got its wait first");
        await p.Exit.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var output = new List<string>();
        while (p.Output.TryRead(out var line)) output.Add(line);
        output.ShouldContain(l => l.Contains("Control-Break", StringComparison.Ordinal), "the Ctrl-Break reached it before the kill");
    }

    [Fact]
    public async Task A_process_that_already_ended_is_not_signalled()
    {
        using var p = Start(OperatingSystem.IsWindows() ? "cmd" : "true", OperatingSystem.IsWindows() ? ["/c", "exit 0"] : []);
        await p.Exit.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        (await p.StopAsync(Short)).ShouldBe(StopHow.AlreadyExited);
    }

    [Fact]
    public async Task A_process_that_cannot_be_signalled_is_killed()
    {
        // A runner without the graceful path (a test fake) still stops: the interface's default kills.
        var fake = new KillOnly();
        (await ((IAgentProcess)fake).StopAsync(Short)).ShouldBe(StopHow.Killed);
        fake.Killed.ShouldBeTrue();
    }

    [Fact]
    public void The_helper_is_the_client_itself_and_refuses_a_bad_pid()
    {
        var (file, args) = GracefulStop.Helper(1234);
        args[^2..].ShouldBe([GracefulStop.HelperCommand, "1234"]);
        (file == "dotnet" || Path.GetFileNameWithoutExtension(file).StartsWith("coordboard-client", StringComparison.OrdinalIgnoreCase)).ShouldBeTrue();
        GracefulStop.RunHelper(["not-a-pid"]).ShouldBe(2);
        GracefulStop.RunHelper([]).ShouldBe(2);
    }

    private sealed class KillOnly : IAgentProcess
    {
        public bool Killed { get; private set; }

        public System.Threading.Channels.ChannelReader<string> Output => System.Threading.Channels.Channel.CreateUnbounded<string>().Reader;

        public Task<int> Exit => Task.FromResult(0);

        public void Kill() => Killed = true;

        public void Dispose()
        {
        }
    }
}
