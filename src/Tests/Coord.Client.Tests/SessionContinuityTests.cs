using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>CB-32 (SOP 12): a wake continues the agent's session by default; fresh only when continuing is impossible.</summary>
public sealed class SessionContinuityTests
{
    private const string Agent = "claude-web-1";

    private const string BigContext =
        """{"type":"assistant","message":{"usage":{"input_tokens":2000,"cache_read_input_tokens":150000,"cache_creation_input_tokens":3000,"output_tokens":800}}}""";

    [Fact]
    public async Task An_app_that_compacts_itself_continues_past_the_context_limit()
    {
        using var h = new HostHarness(c =>
        {
            c.ContextLimitTokens = 150_000;
            c.Adapters["fake"].CanCompact = true;
        });
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), Agent, BigContext);
        first.ContextTokens.ShouldBe(155_800);

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        second.FreshSession.ShouldBeFalse();
        second.SessionId.ShouldBe(first.SessionId);
    }

    [Fact]
    public async Task An_adapter_limit_of_zero_never_starts_fresh_because_of_size()
    {
        using var h = new HostHarness(c =>
        {
            c.ContextLimitTokens = 150_000;
            c.Adapters["fake"].ContextLimitTokens = 0;
        });
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), Agent, BigContext);

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        second.FreshSession.ShouldBeFalse();
        second.SessionId.ShouldBe(first.SessionId);
    }

    [Fact]
    public async Task An_app_that_compacts_itself_starts_fresh_once_it_is_past_twice_the_limit()
    {
        // CB-2293: a compacting app whose context runs far past the limit (about 305K per call, the limit 150K) starts fresh.
        const string HugeContext =
            """{"type":"assistant","message":{"usage":{"input_tokens":2000,"cache_read_input_tokens":300000,"cache_creation_input_tokens":3000,"output_tokens":800}}}""";
        using var h = new HostHarness(c =>
        {
            c.ContextLimitTokens = 150_000;
            c.Adapters["fake"].CanCompact = true;
        });
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), Agent, HugeContext);
        first.ContextTokens.ShouldBe(305_800);

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        second.FreshSession.ShouldBeTrue();
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain("fresh instead of waiting for the app to compact");
    }

    [Fact]
    public async Task An_adapter_limit_applies_to_an_app_that_compacts()
    {
        using var h = new HostHarness(c =>
        {
            c.Adapters["fake"].CanCompact = true;
            c.Adapters["fake"].ContextLimitTokens = 100_000;
        });
        h.AddAgent();
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), Agent, BigContext);

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        second.FreshSession.ShouldBeTrue();
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain("context 155800 > 100000 tokens");
    }

    [Fact]
    public async Task The_boards_auto_compact_setting_decides_whether_a_long_context_starts_fresh()
    {
        // CB-2018: the agents list names it; a board that does not (an older one) keeps today's behaviour.
        using var h = new HostHarness(c => c.ContextLimitTokens = 150_000);
        var id = h.AddAgent();
        void Board(bool? autoCompact) => h.Host.SyncAgents([new AgentInfo(id, Agent, Agent, "fake", "opus", ["web"], false, false, null, AutoCompact: autoCompact)]);
        Board(false);
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), Agent, BigContext);

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), Agent, BigContext);
        second.FreshSession.ShouldBeFalse();
        second.SessionId.ShouldBe(first.SessionId);

        Board(null);
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1))).FreshSession.ShouldBeTrue();
    }

    [Fact]
    public async Task A_fresh_session_drops_the_board_tokens_of_the_one_before_so_100_runs_keep_as_many_as_one()
    {
        // CB-1965: before, every session's token was kept until the agent was revoked.
        using var h = new HostHarness();
        h.AddAgent();
        var sessions = new List<Guid>();
        for (var i = 0; i < 100; i++)
        {
            if (h.Host.Find(Agent) is { } a) a.ForceFresh = true;
            sessions.Add((await h.RunOnceAsync(0, TimeSpan.FromMinutes(20))).SessionId);
        }

        sessions.Distinct().Count().ShouldBe(100);
        h.AgentTokens.Ended.ShouldBe(sessions.Take(99).Select(s => (Agent, s)), "all but the last one, each once");
    }

    [Fact]
    public async Task A_continued_session_keeps_its_board_tokens()
    {
        using var h = new HostHarness(c => c.Adapters["fake"].CanCompact = true);
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(20));
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(20))).SessionId.ShouldBe(first.SessionId);

        h.AgentTokens.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void Auto_compact_off_never_starts_fresh_because_of_size_but_still_when_asked()
    {
        // CB-2018: also over an adapter's own limit.
        var cfg = new ClientConfig { ContextLimitTokens = 150_000 };
        var a = new AgentState("kilo-dev") { SessionId = Guid.NewGuid(), CliSessionId = "ses_1", LastContextTokens = 900_000 };
        SessionContinuity.Decide(cfg, "kilo", a).Fresh.ShouldBeTrue();
        a.AutoCompact = false;
        SessionContinuity.Decide(cfg, "kilo", a).ShouldBe((false, null));
        a.ForceFresh = true;
        SessionContinuity.Decide(cfg, "kilo", a).Fresh.ShouldBeTrue();
    }

    [Fact]
    public void Claude_Code_compacts_by_default_and_the_other_apps_use_the_client_limit()
    {
        var cfg = new ClientConfig { ContextLimitTokens = 150_000 };
        SessionContinuity.CanCompact(cfg, "claude").ShouldBeTrue();
        SessionContinuity.ContextLimit(cfg, "claude-code").ShouldBe(0);
        foreach (var app in new[] { "kilo", "antigravity", "codex", "gemini" })
        {
            SessionContinuity.CanCompact(cfg, app).ShouldBeFalse(app);
            SessionContinuity.ContextLimit(cfg, app).ShouldBe(150_000, app);
        }
    }

    [Fact]
    public void An_app_without_resume_arguments_or_without_a_recorded_conversation_cannot_resume()
    {
        var cfg = new ClientConfig();
        SessionContinuity.CannotResume(cfg, "codex", null).ShouldBe("no resumable conversation was recorded");
        SessionContinuity.CannotResume(cfg, "codex", "019a1b2c-3d4e-7f00-8a9b-0c1d2e3f4a5b").ShouldBeNull();
        SessionContinuity.CannotResume(cfg, "gemini", null).ShouldBe("the agent app cannot resume a session");
        SessionContinuity.CannotResume(cfg, "kilo", null).ShouldBe("no resumable conversation was recorded");
        SessionContinuity.CannotResume(cfg, "kilo", "ses_1").ShouldBeNull();
        SessionContinuity.CannotResume(cfg, "claude-code", null).ShouldBeNull();
    }

    [Fact]
    public async Task An_app_without_resume_arguments_starts_fresh_every_wake_and_says_why()
    {
        using var h = new HostHarness(c => c.Adapters["fake"].ResumeArgs = []);
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        second.FreshSession.ShouldBeTrue();
        second.SessionId.ShouldNotBe(first.SessionId);
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain("the agent app cannot resume a session");
        h.Log.Snapshot(e => e.Message.Contains("(the agent app cannot resume a session)", StringComparison.Ordinal)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_missing_conversation_id_starts_fresh_with_a_handover_note()
    {
        using var h = new HostHarness(c => c.Adapters["fake"].ResumeArgs = ["--session", "{cliSessionId}"]);
        h.AddAgent();
        await h.RunOnceAsync(0, TimeSpan.FromMinutes(1)); // the run reports no conversation id

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        second.FreshSession.ShouldBeTrue();
        h.Api.Sessions[^1].Session.HandoverNote!.ShouldContain("no resumable conversation was recorded");
    }

    [Fact]
    public async Task A_resume_that_fails_is_retried_once_in_the_same_session_then_starts_fresh()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        // A continued run that exits at once with no session output did not resume.
        var failed = await h.RunOnceAsync(1, TimeSpan.FromSeconds(3));
        failed.FreshSession.ShouldBeFalse();
        h.Host.Find(Agent)!.StartFailures.ShouldBe(1);
        h.Host.Find(Agent)!.BackoffUntil = null;

        var retry = await h.RunOnceAsync(1, TimeSpan.FromSeconds(3));
        retry.FreshSession.ShouldBeFalse();
        retry.SessionId.ShouldBe(first.SessionId);
        h.Runner.Last.Spec.Args.ShouldBe(["--resume", first.SessionId.ToString()]);
        h.Host.Find(Agent)!.StartFailures.ShouldBe(2);
        h.Host.Find(Agent)!.BackoffUntil = null;

        var fresh = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        fresh.FreshSession.ShouldBeTrue();
        fresh.SessionId.ShouldNotBe(first.SessionId);
        var note = h.Api.Sessions[^1].Session.HandoverNote!;
        note.ShouldContain("the session failed to start 2 times in a row");
        note.ShouldContain(first.SessionId.ToString());
        h.Log.Snapshot(e => e.Message.Contains("the session did not start (1 in a row)", StringComparison.Ordinal)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_run_that_did_some_work_before_failing_keeps_the_session()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        await h.RunOnceAsync(1, TimeSpan.FromSeconds(3), Agent,
            """{"type":"assistant","message":{"usage":{"input_tokens":10,"output_tokens":5},"content":[{"type":"text","text":"working"}]}}""");
        h.Host.Find(Agent)!.StartFailures.ShouldBe(0);
    }

    [Fact]
    public async Task A_moved_agent_starts_fresh_on_this_device_with_a_handover_note_from_its_card()
    {
        using var h = new HostHarness();
        h.AddAgent();
        h.Api.Claims.Enqueue(FakeServerApi.Batch("a", "BIM-7", 1));

        var run = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        run.FreshSession.ShouldBeTrue();
        var note = h.Api.Sessions[^1].Session.HandoverNote!;
        note.ShouldContain("Fresh session (first session)");
        note.ShouldContain("Current card: BIM-7");
        h.Runner.Last.Spec.StdIn!.ShouldContain("Hand-over from your previous session");
    }

    [Fact]
    public void The_card_change_is_the_line_after_the_greeting()
    {
        var claim = FakeServerApi.Batch("a", "BIM-8", 1);
        var prompt = PromptBuilder.Build("dev", "BIM", null, null, claim, null, new CardChange("BIM-7", "BIM-8"));
        var lines = prompt.Split('\n');
        lines[0].ShouldStartWith("You are dev on the coordboard project BIM.");
        lines[1].ShouldStartWith("You finished or left BIM-7; you are now on BIM-8");
    }
}
