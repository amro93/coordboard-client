using System.Diagnostics;
using Coordboard.Client.Agents;

namespace Coord.Client.Tests;

/// <summary>
/// CB-500 (sop-v2/13 §3): fake-agent runs as a real process in a git folder, once per mode, and its stream is read through
/// the FakeAgentCli adapter, as the supervisor's chaos tests will.
/// </summary>
public sealed class FakeAgentTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "fake-agent-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeAgentCli _cli = new();

    public FakeAgentTests()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "-q");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "fake\n");
        Git("add", "-A");
        Git("-c", "user.name=t", "-c", "user.email=t@localhost", "commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal); // git objects are read-only on Windows
            }

            Directory.Delete(_repo, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private sealed record Outcome(int? Exit, List<CliEvent> Events, string Stderr, TimeSpan Took);

    private async Task<Outcome> RunAsync(string mode, TimeSpan? killAfter = null, Dictionary<string, string>? env = null, string? sessionId = null)
    {
        var spec = _cli.Build(_repo, "work on the card", sessionId, env: FakeAgentCli.Env(mode, env));
        var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = spec.WorkDir!, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "fake-agent.dll"));
        foreach (var a in spec.ArgumentList)
        {
            psi.ArgumentList.Add(a);
        }

        foreach (var (k, v) in spec.Env)
        {
            psi.Environment[k] = v;
        }

        var watch = Stopwatch.StartNew();
        using var p = Process.Start(psi)!;
        var events = new List<CliEvent>();
        var stdout = Task.Run(async () =>
        {
            while (await p.StandardOutput.ReadLineAsync() is { } line)
            {
                if (_cli.Parse(line) is { } e)
                {
                    lock (events)
                    {
                        events.Add(e);
                    }
                }
            }
        });
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(killAfter ?? TimeSpan.FromSeconds(60));
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            await p.WaitForExitAsync();
            await stdout;
            return new Outcome(null, events, await stderr, watch.Elapsed);
        }

        await stdout;
        return new Outcome(p.ExitCode, events, await stderr, watch.Elapsed);
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repo, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private int Commits => Git("rev-list", "--count", "HEAD").Trim() is var n && int.TryParse(n, out var c) ? c : 0;

    private static int Tools(Outcome o) => o.Events.Count(e => e.ToolName is not null);

    [Fact]
    public void The_adapter_knows_every_mode_fake_agent_has_and_a_card_label_picks_one()
    {
        FakeAgentCli.Modes.ShouldBe(Coordboard.FakeAgent.Program.Modes);
        FakeAgentCli.ModeFor(["sprint:4", "fake-mode:hang"]).ShouldBe("hang");
        FakeAgentCli.ModeFor(["Fake-Mode: Rate_Limit"]).ShouldBe("rate_limit");
        FakeAgentCli.ModeFor(["fake-mode:nope"]).ShouldBeNull();
        FakeAgentCli.ModeFor(["client"]).ShouldBeNull();
        _cli.Build("w", "p", "fake-1").ArgumentList.ShouldContain("--resume");
    }

    [Fact]
    public async Task Stderr_flood_is_drained_without_deadlock_and_acks_done()
    {
        var o = await RunAsync("stderr_flood");

        o.Exit.ShouldBe(0, o.Stderr);
        o.Events.Single(e => e.AckStatus is not null).AckStatus.ShouldBe("done");
        o.Stderr.ShouldContain("flood 2999");
        Tools(o).ShouldBe(1);
    }

    [Fact]
    public async Task Happy_emits_three_tool_events_commits_acks_done_and_exits_0()
    {
        var o = await RunAsync("happy");

        o.Exit.ShouldBe(0, o.Stderr);
        Tools(o).ShouldBe(3);
        o.Events.Single(e => e.AckStatus is not null).AckStatus.ShouldBe("done");
        o.Events.ShouldContain(e => e.TurnCompleted && !e.IsError);
        o.Events.ShouldAllBe(e => e.SessionId == null || e.SessionId == "fake-local");
        Commits.ShouldBe(2);
        File.Exists(Path.Combine(_repo, "src", "ok.txt")).ShouldBeTrue();
    }

    [Fact]
    public async Task No_ack_commits_and_exits_0_without_an_ack()
    {
        var o = await RunAsync("no_ack");

        o.Exit.ShouldBe(0, o.Stderr);
        o.Events.ShouldNotContain(e => e.AckStatus != null);
        Commits.ShouldBe(2);
    }

    [Fact]
    public async Task Hang_emits_one_event_and_never_ends()
    {
        var o = await RunAsync("hang", killAfter: TimeSpan.FromSeconds(3));

        o.Exit.ShouldBeNull(); // killed by the test, as the supervisor's idle timeout would
        Tools(o).ShouldBe(1);
    }

    [Fact]
    public async Task Crash_emits_one_event_and_exits_1_with_a_stderr_line()
    {
        var o = await RunAsync("crash");

        o.Exit.ShouldBe(1);
        Tools(o).ShouldBe(1);
        o.Stderr.ShouldContain("crashed");
        _cli.ClassifyStderr(o.Stderr.Trim()).ShouldBe(CliFailureKind.None); // not a limit: an agent failure by its exit code
    }

    [Fact]
    public async Task Loop_exits_0_with_no_events_no_commit_and_no_ack()
    {
        var o = await RunAsync("loop");

        o.Exit.ShouldBe(0);
        o.Events.ShouldBeEmpty();
        Commits.ShouldBe(1);
    }

    [Fact]
    public async Task Ack_blocked_acks_blocked_with_its_reason()
    {
        var o = await RunAsync("ack_blocked");

        o.Exit.ShouldBe(0);
        var ack = o.Events.Single(e => e.AckStatus is not null);
        ack.AckStatus.ShouldBe("blocked");
        ack.Text.ShouldBe("need approval");
        Commits.ShouldBe(1);
    }

    [Theory]
    [InlineData("rate_limit", CliFailureKind.RateLimited)]
    [InlineData("usage_limit", CliFailureKind.UsageLimit)]
    public async Task Limits_print_the_cli_text_on_stderr_and_exit_1(string mode, CliFailureKind kind)
    {
        var o = await RunAsync(mode);

        o.Exit.ShouldBe(1);
        _cli.ClassifyStderr(o.Stderr.Trim()).ShouldBe(kind);
        o.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task Bad_scope_commits_outside_the_allowed_paths_and_acks_done()
    {
        var o = await RunAsync("bad_scope", env: new() { ["FAKE_BAD_PATH"] = "deploy/secret.txt" });

        o.Exit.ShouldBe(0, o.Stderr);
        Git("show", "--name-only", "--format=", "HEAD").Trim().ShouldBe("deploy/secret.txt");
        o.Events.Single(e => e.AckStatus is not null).AckStatus.ShouldBe("done");
    }

    [Fact]
    public async Task Failing_tests_commits_work_that_fake_agent_verify_fails()
    {
        (await Verify()).ShouldBe(0);

        var o = await RunAsync("failing_tests");

        o.Exit.ShouldBe(0, o.Stderr);
        o.Events.Single(e => e.AckStatus is not null).AckStatus.ShouldBe("done");
        (await Verify()).ShouldBe(1);
    }

    [Fact]
    public async Task Slow_ack_sleeps_then_acks_done()
    {
        var o = await RunAsync("slow_ack", env: new() { ["FAKE_SLEEP"] = "2" });

        o.Exit.ShouldBe(0, o.Stderr);
        o.Took.ShouldBeGreaterThan(TimeSpan.FromSeconds(2));
        o.Events.Single(e => e.AckStatus is not null).AckStatus.ShouldBe("done");
    }

    [Fact]
    public async Task A_resumed_run_keeps_its_session_id_and_an_unknown_mode_exits_2()
    {
        var resumed = await RunAsync("ack_blocked", sessionId: "fake-CB-500");
        resumed.Events.Where(e => e.SessionId is not null).ShouldAllBe(e => e.SessionId == "fake-CB-500");

        var unknown = await RunAsync("nope");
        unknown.Exit.ShouldBe(2);
        unknown.Stderr.ShouldContain("unknown mode");
    }

    private async Task<int> Verify()
    {
        var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = _repo, UseShellExecute = false, RedirectStandardOutput = true };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "fake-agent.dll"));
        psi.ArgumentList.Add("verify");
        using var p = Process.Start(psi)!;
        await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return p.ExitCode;
    }
}
