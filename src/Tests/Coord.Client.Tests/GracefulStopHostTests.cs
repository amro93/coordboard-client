using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-498: every stop of a run goes through the graceful stop, and the next wake resumes the session only for an app
/// verified to resume after a stop (CB-485: Claude Code); any other starts fresh (the fallback), unless its adapter says
/// <c>resumeAfterStop</c>.
/// </summary>
public sealed class GracefulStopHostTests
{
    private static async Task<(FakeProcess Stopped, FakeProcess Next)> StopThenWakeAsync(HostHarness h)
    {
        h.AddAgent();
        var (wake, process) = await h.StartRunAsync();
        h.Host.StopAll("test stop");
        (await wake.Run!).Result.ShouldBe(RunResults.Killed);
        var (_, next) = await h.StartRunAsync();
        return (process, next);
    }


    [Fact]
    public async Task Console_kill_kills_at_once_while_stop_keeps_the_graceful_path()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var (killWake, killedProcess) = await h.StartRunAsync();
        h.Host.StopAgent("claude-web-1", kill: true);
        killedProcess.Killed.ShouldBeTrue();
        killedProcess.GracefulStops.ShouldBe(0, "Kill must not wait for the polite stop");
        (await killWake.Run!).Result.ShouldBe(RunResults.Killed);

        var (stopWake, stoppedProcess) = await h.StartRunAsync();
        h.Host.StopAgent("claude-web-1", kill: false);
        // CB-1102: the graceful stop runs on the host's own task; a fixed 1 s poll missed it under full-suite load.
        await HostHarness.Eventually(() => stoppedProcess.GracefulStops > 0);
        stoppedProcess.GracefulStops.ShouldBe(1, "Stop keeps CB-498's graceful path");
        (await stopWake.Run!).Result.ShouldBe(RunResults.Killed);
    }
    [Fact]
    public async Task A_stopped_run_of_an_app_verified_to_resume_continues_its_session()
    {
        using var h = new HostHarness(c => c.Adapters["fake"].ResumeAfterStop = true);
        var (stopped, next) = await StopThenWakeAsync(h);

        stopped.GracefulStops.ShouldBe(1, "the stop went through the graceful path");
        next.Spec.Args[0].ShouldBe("--resume", "the same session is resumed by its id");
        next.Spec.Args[1].ShouldBe(stopped.Spec.Args[1]);
    }

    [Fact]
    public async Task A_stopped_run_of_an_app_not_verified_to_resume_starts_fresh()
    {
        using var h = new HostHarness();
        var (stopped, next) = await StopThenWakeAsync(h);

        stopped.GracefulStops.ShouldBe(1);
        next.Spec.Args[0].ShouldBe("--session-id", "the fallback: a fresh session (CB-485)");
        next.Spec.Args[1].ShouldNotBe(stopped.Spec.Args[1]);
    }

    [Fact]
    public async Task A_run_that_ends_by_itself_keeps_its_session_whatever_the_app()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        var (_, next) = await h.StartRunAsync();
        next.Spec.Args[0].ShouldBe("--resume", "only a stop forces a fresh session");
        next.Spec.Args[1].ShouldBe(first.SessionId.ToString());
    }

    [Theory]
    [InlineData("Claude Code", true)]
    [InlineData("claude", true)]
    [InlineData("kilo", false)]
    [InlineData("codex", false)]
    [InlineData("antigravity", false)]
    public void Only_the_apps_the_check_verified_resume_after_a_stop_by_default(string app, bool resumes) =>
        DefaultAdapters.ResumesAfterStop(new ClientConfig(), app).ShouldBe(resumes);

    [Fact]
    public void An_adapter_can_say_its_app_resumes_after_a_stop()
    {
        var cfg = new ClientConfig();
        cfg.Adapters["kilo-code"] = new AdapterConfig { Command = "kilo", ResumeAfterStop = true };
        DefaultAdapters.ResumesAfterStop(cfg, "kilo").ShouldBeTrue();
    }
}
