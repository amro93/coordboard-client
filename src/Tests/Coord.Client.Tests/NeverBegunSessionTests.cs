using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3424: a new session whose program never started has no conversation to resume, so the next run starts a new one. A
/// session that began is resumed as before (SOP 12, CB-32).
/// </summary>
public sealed class NeverBegunSessionTests : IDisposable
{
    private const string Agent = "claude-web-1";

    /// <summary>Shorter than the wait after a failed run, whose end wakes the agent once more.</summary>
    private static readonly TimeSpan ShortRun = TimeSpan.FromSeconds(10);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "coord-neverbegun-" + Guid.NewGuid().ToString("N"));

    private AgentStateStore NewStore() => new(Path.Combine(_dir, AgentStateStore.FileName));

    /// <summary>The board names the agent's app, as after the client has found one on the computer.</summary>
    private static void SetApp(HostHarness h, string app) =>
        h.Host.SyncAgents([.. h.Host.Agents.Select(a => new AgentInfo(a.ParticipantId, a.Handle, a.Name, app, null, a.Roles, a.ServerPaused, a.Retired, a.LimitUntil))]);

    /// <summary>A run that ends before any program starts: the agent has no app yet, or its program can't be started.</summary>
    private static async Task<RunRecord> RunWithoutProgramAsync(HostHarness h)
    {
        var started = h.Runner.Started.Count;
        var wake = await h.Host.WakeAsync(Agent, "test");
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        var run = await wake.Run!;
        run.Result.ShouldBe(RunResults.Error);
        h.Runner.Started.Count.ShouldBe(started);
        h.Host.Find(Agent)!.BackoffUntil = null; // the wait is not what these tests are about
        return run;
    }

    [Fact]
    public async Task An_app_installed_after_connecting_begins_its_first_run_with_a_new_conversation()
    {
        using var h = new HostHarness();
        h.AddAgent(app: "other");
        var without = await RunWithoutProgramAsync(h);
        without.Error!.ShouldContain("No command is configured for agent app 'other'");

        SetApp(h, "claude-code");
        var first = await h.RunOnceAsync(0, ShortRun);

        h.Runner.Last.Spec.Args.ShouldNotContain("--resume");
        first.FreshSession.ShouldBeTrue();
        first.SessionId.ShouldNotBe(without.SessionId);
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain("the last session never began");

        // The real session goes on from here.
        var second = await h.RunOnceAsync(0, ShortRun);
        second.FreshSession.ShouldBeFalse();
        second.SessionId.ShouldBe(first.SessionId);
        h.Runner.Last.Spec.Args.ShouldContain("--resume");
    }

    [Fact]
    public async Task A_new_session_whose_program_cannot_be_started_is_not_resumed()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Runner.FailStart = true;
        var failed = await RunWithoutProgramAsync(h);
        failed.FreshSession.ShouldBeTrue();
        var again = await RunWithoutProgramAsync(h);
        again.FreshSession.ShouldBeTrue();

        h.Runner.FailStart = false;
        var run = await h.RunOnceAsync(0, ShortRun);

        run.FreshSession.ShouldBeTrue();
        h.Runner.Last.Spec.Args.ShouldBe(["--session-id", run.SessionId.ToString()]);
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("kilo-code")]
    [InlineData("opencode")]
    [InlineData("codex")]
    [InlineData("gemini-cli")]
    [InlineData("antigravity")]
    [InlineData("goose")]
    public async Task No_app_resumes_a_session_that_never_began(string app)
    {
        using var h = new HostHarness();
        h.AddAgent(app: "other");
        await RunWithoutProgramAsync(h);
        SetApp(h, app);

        SessionContinuity.Decide(h.Config.Current, app, h.Host.Find(Agent)!).Fresh.ShouldBeTrue();
    }

    [Fact]
    public async Task A_first_run_that_started_and_then_failed_is_resumed_as_before()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var first = await h.RunOnceAsync(1, TimeSpan.FromSeconds(3));
        h.Host.Find(Agent)!.BackoffUntil = null;

        var second = await h.RunOnceAsync(0, ShortRun);

        second.FreshSession.ShouldBeFalse();
        h.Runner.Last.Spec.Args.ShouldBe(["--resume", first.SessionId.ToString()]);
    }

    [Fact]
    public async Task A_session_that_began_goes_on_after_a_run_that_found_no_command()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var real = await h.RunOnceAsync(0, ShortRun);

        h.Config.Update(c => c.Adapters["fake"].Command = "");
        (await RunWithoutProgramAsync(h)).SessionId.ShouldBe(real.SessionId);
        h.Config.Update(c => c.Adapters["fake"].Command = "fake-agent");

        var next = await h.RunOnceAsync(0, ShortRun);
        next.FreshSession.ShouldBeFalse();
        h.Runner.Last.Spec.Args.ShouldBe(["--resume", real.SessionId.ToString()]);
    }

    [Fact]
    public async Task A_client_restart_does_not_forget_that_the_session_never_began()
    {
        Guid without;
        using (var store = NewStore())
        using (var before = new HostHarness(store: store))
        {
            before.AddAgent(app: "other");
            without = (await RunWithoutProgramAsync(before)).SessionId;
        }

        using var store2 = NewStore();
        using var after = new HostHarness(store: store2);
        after.AddAgent(app: "claude-code");
        after.Host.Find(Agent)!.SessionId.ShouldBe(without);
        after.Host.Find(Agent)!.BackoffUntil = null;

        var first = await after.RunOnceAsync(0, ShortRun);

        first.FreshSession.ShouldBeTrue();
        after.Runner.Last.Spec.Args.ShouldNotContain("--resume");
    }

    [Fact]
    public async Task It_alone_starts_no_run_when_nothing_is_new()
    {
        using var h = new HostHarness();
        h.AddAgent(app: "other");
        h.Api.ClaimFactory = _ => FakeServerApi.Batch("nothing", null);
        (await (await h.Host.WakeByHandAsync(Agent)).Run!).Result.ShouldBe(RunResults.Error); // no message: nothing has to come again (CB-3497)
        h.Host.Find(Agent)!.BackoffUntil = null;
        SetApp(h, "claude-code");

        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.NothingNew);

        h.Runner.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_window_attached_afterwards_gets_a_session_of_its_own()
    {
        using var h = new HostHarness();
        h.AddAgent(app: "other");
        var without = await RunWithoutProgramAsync(h);
        SetApp(h, "claude-code");

        var (_, session, _) = await h.Host.AttachAsync(Agent, ownerPid: Environment.ProcessId);

        session.ShouldNotBe(without.SessionId);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // a leftover in the temp folder does no harm
        }
    }
}
