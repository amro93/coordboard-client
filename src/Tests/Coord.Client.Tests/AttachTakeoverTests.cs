using System.Net;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-331: a second launcher for the same agent (e.g. <c>run kilo-dev -- kilo.exe</c> plus the <c>mcp kilo-dev</c> server
/// from kilo.json) must not leave the app without board tools. The new session takes the attach over once; the stdio
/// server stays up, waits for a client that isn't running yet, and re-attaches when its token stops working.
/// </summary>
public sealed class AttachTakeoverTests
{
    private const string Agent = "kilo-dev";

    [Fact]
    public async Task Takeover_ends_the_earlier_hand_started_run_and_revokes_its_token()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;

        var (oldToken, _, oldRun) = await h.Host.AttachAsync(Agent, 100);
        var (newToken, _, newRun) = await h.Host.AttachAsync(Agent, 200, takeover: true);

        newRun.ShouldNotBe(oldRun);
        h.LocalTokens.TryResolve(oldToken, out _).ShouldBeFalse();
        h.LocalTokens.TryResolve(newToken, out _).ShouldBeTrue();
        var ended = h.Host.Runs(Agent).Single(r => r.RunId == oldRun);
        ended.ExitCode.ShouldBe(AgentHost.TakenOverExitCode);
        ended.Result.ShouldBe(RunResults.TakenOver); // CB-1100: its own result, not killed
        h.Host.Find(Agent)!.RunId.ShouldBe(newRun);
        // CB-1100: the board is told taken_over; the text stays for people.
        await HostHarness.Eventually(() => h.Api.Runs.Any(r => r.Report.Result == RunResults.TakenOver));
        var report = h.Api.Runs.Single(r => r.Report.Result == RunResults.TakenOver).Report;
        report.ExitCode.ShouldBe(AgentHost.TakenOverExitCode);
        report.Error.ShouldNotBeNull().ShouldStartWith("stopped by takeover");
    }

    [Fact]
    public async Task When_the_newer_session_ends_the_session_it_displaced_gets_the_agent_back()
    {
        // CB-841: an app's long-lived `mcp` session (pid 100) and a short one (pid 200, a one-shot call) for one agent.
        // The short one takes over and ends: the agent must not be left detached while pid 100 is still open, so `wait`
        // keeps working. The restored run belongs to pid 100, whose next call gets its token re-issued (CB-664).
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(Agent, 100, via: AttachVia.Mcp);
        var (_, _, shortRun) = await h.Host.AttachAsync(Agent, 200, takeover: true, via: AttachVia.Mcp);

        (await h.Host.DetachAsync(shortRun, 0)).ShouldBeTrue();

        var a = h.Host.Find(Agent)!;
        a.Running.ShouldBeTrue();
        a.RunId.ShouldNotBeNull();
        a.RunId.ShouldNotBe(shortRun);
        h.Host.AttachedRuns().Single(r => r.RunId == a.RunId).OwnerPid.ShouldBe(100);

        // The displaced process comes back without takeover (its old token was revoked): same run, new token.
        var (token, _, run) = await h.Host.AttachAsync(Agent, 100, via: AttachVia.Mcp);
        run.ShouldBe(a.RunId!.Value);
        h.LocalTokens.TryResolve(token, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task A_displaced_session_whose_process_is_gone_is_not_restored()
    {
        // CB-841: only a still-open session gets the agent back; a dead one is skipped, an older live one is next.
        using var h = new HostHarness();
        h.AddAgent(Agent);
        var alive = new HashSet<int> { 100, 200, 300 };
        h.Host.IsOwnerAlive = (pid, _) => alive.Contains(pid);
        await h.Host.AttachAsync(Agent, 100, via: AttachVia.Mcp);
        await h.Host.AttachAsync(Agent, 200, takeover: true, via: AttachVia.Mcp);
        var (_, _, third) = await h.Host.AttachAsync(Agent, 300, takeover: true, via: AttachVia.Mcp);

        alive.Remove(200);
        (await h.Host.DetachAsync(third, 0)).ShouldBeTrue();
        h.Host.AttachedRuns().Single(r => r.RunId == h.Host.Find(Agent)!.RunId).OwnerPid.ShouldBe(100);

        // Nobody left alive: the agent is simply detached.
        alive.Clear();
        (await h.Host.DetachAsync(h.Host.Find(Agent)!.RunId!.Value, 0)).ShouldBeTrue();
        h.Host.Find(Agent)!.Running.ShouldBeFalse();
    }

    [Fact]
    public async Task Without_takeover_the_refusal_names_the_process_holding_the_agent()
    {
        // CB-1304: the 409 names the session holding the agent (its app and pid, the mcp pid, its folder, since when) and
        // the agent's own worktree, so the person can tell which window to close.
        var worktree = Path.Combine(Path.GetTempPath(), "coordboard-kilo-dev");
        var trunk = Path.Combine(Path.GetTempPath(), "coordboard");
        using var h = new HostHarness(cfg => cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = worktree, App = "kilo-code" });
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(Agent, 100, via: AttachVia.Mcp, origin: new AttachOrigin("claude-code", 4711, trunk));

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => h.Host.AttachAsync(Agent, 200, via: AttachVia.Mcp));

        refused.Message.ShouldBe($"{Agent} is attached by another session (claude-code pid 4711, mcp pid 100, cwd {trunk}, since 08:00): " +
            $"close it, or run from {Agent}'s own worktree {worktree}.");

        // A session that started on an earlier day names the full time.
        h.Clock.Advance(TimeSpan.FromDays(1));
        var later = await Should.ThrowAsync<InvalidOperationException>(() => h.Host.AttachAsync(Agent, 200, via: AttachVia.Mcp));
        later.Message.ShouldContain("since 2026-11-26 08:00:00Z)");
    }

    [Fact]
    public async Task A_holder_restored_after_a_client_restart_is_named_by_its_pid_and_time_only()
    {
        // CB-1304: the app, the folder and the launcher are kept in memory only (the saved run row is unchanged), so a run
        // restored after a client restart names its pid and the time; with no recorded work folder there is no worktree clause.
        var dir = Directory.CreateTempSubdirectory("cb1304-restore-").FullName;
        try
        {
            using (var store = new AgentStateStore(Path.Combine(dir, AgentStateStore.FileName)))
            using (var before = new HostHarness(store: store))
            {
                before.AddAgent(Agent);
                before.Host.IsOwnerAlive = (_, _) => true;
                await before.Host.AttachAsync(Agent, 100, via: AttachVia.Mcp, origin: new AttachOrigin("claude-code", 4711, dir));
                await before.Host.ShutdownAsync(TimeSpan.FromSeconds(1));
            }

            using var again = new AgentStateStore(Path.Combine(dir, AgentStateStore.FileName));
            using var after = new HostHarness(store: again);
            after.Host.IsOwnerAlive = (pid, _) => pid == 100;
            after.AddAgent(Agent);

            var refused = await Should.ThrowAsync<InvalidOperationException>(() => after.Host.AttachAsync(Agent, 200, via: AttachVia.Mcp));

            refused.Message.ShouldBe($"{Agent} is attached by another session (pid 100, since 08:00): close it.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // best effort
            }
        }
    }

    [Fact]
    public async Task A_run_the_client_started_itself_is_never_taken_over()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        await h.StartRunAsync(Agent);

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => h.Host.AttachAsync(Agent, 200, takeover: true));

        // CB-528: the refusal names the headless run going and how to take it over.
        refused.Message.ShouldContain("run headless by this client");
        refused.Message.ShouldContain("--takeover --force");
        refused.Message.ShouldContain($"coordboard-client status {Agent}");
        h.Runner.Last.Killed.ShouldBeFalse();
    }

    [Fact]
    public async Task A_forced_takeover_stops_the_headless_run_records_why_and_attaches()
    {
        // CB-528: run --takeover --force (or a yes at the prompt) stops the client's own run first.
        using var h = new HostHarness();
        h.AddAgent(Agent);
        await h.StartRunAsync(Agent);
        var headless = h.Host.HeadlessRunNow(Agent);
        headless.ShouldNotBeNull();

        var (_, _, newRun) = await h.Host.AttachAsync(Agent, 200, takeover: true, stopHeadless: true);

        h.Runner.Last.Killed.ShouldBeTrue();
        var stopped = h.Host.Runs(Agent).Single(r => r.RunId == headless.RunId);
        stopped.Error.ShouldBe(AgentHost.TakeoverReason);
        stopped.Result.ShouldBe(RunResults.TakenOver);
        h.Host.Find(Agent)!.RunId.ShouldBe(newRun);
        h.Host.HeadlessRunNow(Agent).ShouldBeNull(); // an attached session is not a headless run
    }

    [Fact]
    public async Task An_attached_run_that_ends_badly_says_why()
    {
        // CB-528: a run that ends without a note records the reason (taken over, lost wrapper).
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;
        var (_, _, first) = await h.Host.AttachAsync(Agent, 100);
        await h.Host.AttachAsync(Agent, 200, takeover: true);
        h.Host.Runs(Agent).Single(r => r.RunId == first).Error.ShouldStartWith("stopped by takeover");

        h.Host.IsOwnerAlive = (_, _) => false;
        var second = h.Host.Find(Agent)!.RunId!.Value;
        (await h.Host.ReleaseLostRunsAsync()).ShouldBe(1);
        h.Host.Runs(Agent).Single(r => r.RunId == second).Error.ShouldStartWith("lost:");
    }

    [Fact]
    public async Task Three_lost_runs_in_five_minutes_back_off_attach_and_wake_until_the_window_clears()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => false;
        for (var i = 0; i < 3; i++)
        {
            await h.Host.AttachAsync(Agent, 100 + i, via: AttachVia.Mcp);
        }

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => h.Host.AttachAsync(Agent, 300, via: AttachVia.Mcp));
        refused.Message.ShouldContain("backing off");
        refused.Message.ShouldContain("3 lost/taken-over runs");
        h.Host.Runs(Agent).Count(r => r.ExitCode == AgentHost.LostExitCode).ShouldBe(3);
        h.Log.Snapshot().ShouldContain(l => l.Message.Contains("run storm", StringComparison.Ordinal));

        var wake = await h.Host.WakeAsync(Agent, "push");
        wake.Outcome.ShouldBe(WakeOutcome.BackingOff);
        h.Api.ClaimCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Attach_is_allowed_again_after_the_lost_run_window_passes()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => false;
        for (var i = 0; i < 3; i++)
        {
            await h.Host.AttachAsync(Agent, 100 + i, via: AttachVia.Mcp);
        }

        await Should.ThrowAsync<InvalidOperationException>(() => h.Host.AttachAsync(Agent, 300, via: AttachVia.Mcp));
        h.Clock.Advance(AgentHost.LostRunWindow + TimeSpan.FromSeconds(1));
        h.Host.IsOwnerAlive = (_, _) => true;

        var (_, _, runId) = await h.Host.AttachAsync(Agent, 400, via: AttachVia.Mcp);
        h.Host.Runs(Agent).Single(r => r.RunId == runId).ExitCode.ShouldBeNull();
    }

    [Fact]
    public async Task Attach_is_refused_while_a_headless_run_is_starting()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        var claim = new TaskCompletionSource<ClaimResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.AsyncClaimFactory = _ => claim.Task;
        var waking = h.Host.WakeAsync(Agent, "push");
        await HostHarness.Eventually(() => h.Api.ClaimCalls.Count == 1);

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => h.Host.AttachAsync(Agent, 200, via: AttachVia.Mcp));
        refused.Message.ShouldContain("is starting a run");

        claim.SetResult(FakeServerApi.Batch("fp-1", "BIM-1", 1));
        var wake = await waking;
        wake.Outcome.ShouldBe(WakeOutcome.Started);
        await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
        h.Runner.Last.ExitWith(0);
        await wake.Run!;
    }

    [Fact]
    public async Task Takeover_does_not_fire_a_wake_between_the_two_sessions()
    {
        using var h = new HostHarness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;
        await h.Host.AttachAsync(Agent, 100);
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Queued);

        await h.Host.AttachAsync(Agent, 200, takeover: true);
        await Task.Delay(100);

        h.Api.ClaimCalls.ShouldBeEmpty();
        h.Runner.Started.ShouldBeEmpty();
    }

    // ───────────── coordboard-client mcp: LocalAttacher + PumpAsync ─────────────

    [Fact]
    public async Task The_attacher_waits_for_a_client_that_is_not_running_yet()
    {
        var api = new LocalApiStub();
        string? secret = null;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var attacher = new LocalAttacher(Agent, TextWriter.Null, _ => Task.FromResult(secret), api.Client, clock);

        var attaching = attacher.TryAttachAsync(takeover: true, TimeSpan.FromSeconds(20));
        await HostHarness.Eventually(() => api.Attaches.Count == 0 && !attaching.IsCompleted);
        secret = "s";
        for (var i = 0; i < 20 && !attaching.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        (await attaching).ShouldBeTrue();
        api.Attaches.Single().Takeover.ShouldBeTrue();
    }

    [Fact]
    public async Task A_refusal_retrying_cannot_fix_ends_the_wait_with_its_reason()
    {
        var api = new LocalApiStub { Status = HttpStatusCode.Conflict, Body = "{\"detail\":\"Agent 'kilo-dev' is not homed on this device.\"}" };
        await using var attacher = new LocalAttacher(Agent, TextWriter.Null, _ => Task.FromResult<string?>("s"), api.Client, TimeProvider.System);

        (await attacher.TryAttachAsync(takeover: true, TimeSpan.FromSeconds(20))).ShouldBeFalse();

        api.Attaches.Count.ShouldBe(1);
        attacher.LastReason!.ShouldContain("not homed");
    }

    [Fact]
    public async Task A_refused_token_reattaches_once_without_taking_over_and_the_call_is_retried()
    {
        var api = new LocalApiStub();
        await using var attacher = new LocalAttacher(Agent, TextWriter.Null, _ => Task.FromResult<string?>("s"), api.Client, TimeProvider.System);
        (await attacher.TryAttachAsync(takeover: true, TimeSpan.Zero)).ShouldBeTrue();
        var board = new BoardStub(refuseFirst: true);

        var output = new StringWriter();
        await McpStdioCommand.PumpAsync(board.Client, attacher.ConnectionAsync,
            new StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}\n"), output, TextWriter.Null);

        api.Attaches.Select(a => a.Takeover).ShouldBe([true, false]);
        board.Tokens.ShouldBe(["token-1", "token-2"]);
        output.ToString().ShouldContain("\"result\"");
    }

    [Fact]
    public async Task A_call_made_while_the_client_is_still_restarting_reattaches_within_30_seconds()
    {
        // CB-81: the token died with the old client; the new one is not listening for a moment. The call waits and
        // re-attaches with a new token, and the app is not restarted.
        var api = new LocalApiStub();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var log = new StringWriter();
        await using var attacher = new LocalAttacher(Agent, log, _ => Task.FromResult<string?>("s"), api.Client, clock);
        (await attacher.TryAttachAsync(takeover: true, TimeSpan.Zero)).ShouldBeTrue();

        var board = new BoardStub(refuseFirst: true);
        api.Down = true;
        var output = new StringWriter();
        var pump = McpStdioCommand.PumpAsync(board.Client, attacher.ConnectionAsync,
            new StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}\n"), output, TextWriter.Null);

        await HostHarness.Eventually(() => api.DownAttempts >= 1);
        api.Down = false;
        for (var i = 0; i < 200 && !pump.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        await pump;
        api.Attaches.Select(a => a.Takeover).ShouldBe([true, false]);
        board.Tokens.ShouldBe(["token-1", "token-2"]);
        output.ToString().ShouldContain("\"result\"");
        log.ToString().ShouldContain("restarted; re-attaching");
    }

    [Fact]
    public async Task While_it_cannot_attach_every_call_gets_an_answer_with_the_reason()
    {
        var api = new LocalApiStub { Status = HttpStatusCode.Conflict, Body = "already running" };
        await using var attacher = new LocalAttacher(Agent, TextWriter.Null, _ => Task.FromResult<string?>("s"), api.Client, TimeProvider.System);
        var board = new BoardStub(refuseFirst: false);

        var output = new StringWriter();
        await McpStdioCommand.PumpAsync(board.Client, attacher.ConnectionAsync,
            new StringReader("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/list\"}\n"), output, TextWriter.Null);

        var answer = JsonDocument.Parse(output.ToString().Trim()).RootElement;
        answer.GetProperty("id").GetInt32().ShouldBe(7);
        answer.GetProperty("error").GetProperty("message").GetString()!.ShouldContain("not attached");
        board.Tokens.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_call_with_no_answer_fails_after_its_deadline_and_the_server_keeps_serving()
    {
        // CB-826: a tools/call the board never answers must come back as an error the caller sees (with its id), not end
        // the stdio server (the app would lose its board tools) or hang the caller forever.
        var api = new LocalApiStub();
        await using var attacher = new LocalAttacher(Agent, TextWriter.Null, _ => Task.FromResult<string?>("s"), api.Client, TimeProvider.System);
        (await attacher.TryAttachAsync(takeover: true, TimeSpan.Zero)).ShouldBeTrue();
        var board = new SilentFirstBoard();

        var output = new StringWriter();
        await McpStdioCommand.PumpAsync(new HttpClient(board) { Timeout = TimeSpan.FromMilliseconds(300) }, attacher.ConnectionAsync,
            new StringReader("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"board_wait\"}}\n"
                             + "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/list\"}\n"),
            output, TextWriter.Null);

        var answers = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        answers.Count.ShouldBe(2);
        answers = [.. answers.OrderBy(a => a.GetProperty("id").GetInt32())]; // CB-4082: the second call no longer waits for the first
        answers[0].GetProperty("id").GetInt32().ShouldBe(5);
        answers[0].GetProperty("error").GetProperty("message").GetString()!.ShouldContain("no answer");
        answers[1].GetProperty("id").GetInt32().ShouldBe(6);
        answers[1].TryGetProperty("result", out _).ShouldBeTrue();
    }

    /// <summary>A board that never answers its first call (it waits until the caller gives up), then answers normally.</summary>
    private sealed class SilentFirstBoard : HttpMessageHandler
    {
        private int _calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":6,\"result\":{\"tools\":[]}}", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>The client's local API: /api/local/attach and /end.</summary>
    [Fact]
    public async Task The_attacher_sends_its_folder_and_never_retries_after_a_wrong_folder_refusal()
    {
        // CB-1304: a session in the trunk is refused for good (like CB-697's wrong app): no retry, no takeover later, and
        // every call is answered with the reason.
        var bodies = new List<JsonElement>();
        const string Detail = "kilo-dev works in /w/coordboard-kilo-dev on this device; this session runs in the main checkout /w/coordboard.";
        using var handler = new Answer(async request =>
        {
            bodies.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone());
            var problem = JsonSerializer.Serialize(new { title = AttachRefusals.WrongFolder, detail = Detail });
            return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(problem, Encoding.UTF8, "application/problem+json") };
        });
        var clock = new FakeTimeProvider(HostHarness.Start);
        await using var attacher = new LocalAttacher(Agent, TextWriter.Null, _ => Task.FromResult<string?>("s"),
            new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:7789") }, clock) { WorkDir = "/w/coordboard" };

        (await attacher.TryAttachAsync(takeover: true, TimeSpan.FromSeconds(20))).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMinutes(1));
        (await attacher.ConnectionAsync(renew: false, CancellationToken.None)).ShouldBeNull();
        (await attacher.ConnectionAsync(renew: true, CancellationToken.None)).ShouldBeNull();

        bodies.ShouldHaveSingleItem().GetProperty("workDir").GetString().ShouldBe("/w/coordboard");
        attacher.RefusedForGood.ShouldBeTrue();
        attacher.LastReason.ShouldBe(Detail);
    }

    private sealed class Answer(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request);
    }

    private sealed class LocalApiStub : HttpMessageHandler
    {
        private int _n;

        public LocalApiStub() => Client = new HttpClient(this) { BaseAddress = new Uri("http://127.0.0.1:7789") };

        public HttpClient Client { get; }

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string? Body { get; set; }

        /// <summary>CB-81: the client is not listening (still restarting): every attach throws, as HttpClient does.</summary>
        public bool Down { get; set; }

        public int DownAttempts { get; private set; }

        public List<(bool Takeover, int? Pid)> Attaches { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/end", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (Down)
            {
                DownAttempts++;
                throw new HttpRequestException("connection refused");
            }

            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            lock (Attaches)
            {
                Attaches.Add((body.GetProperty("takeover").GetBoolean(), body.GetProperty("pid").GetInt32()));
            }

            if (Status != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(Status) { Content = new StringContent(Body ?? "") };
            }

            var n = Interlocked.Increment(ref _n);
            var json = JsonSerializer.Serialize(new { token = $"token-{n}", sessionId = Guid.NewGuid(), runId = Guid.NewGuid(), mcpUrl = "http://127.0.0.1:7789/mcp" });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>The client's MCP proxy: refuses the first token once when asked to.</summary>
    private sealed class BoardStub(bool refuseFirst) : HttpMessageHandler
    {
        private bool _refused;

        public HttpClient Client => new(this);

        public List<string> Tokens { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Tokens.Add(request.Headers.Authorization!.Parameter!);
            if (refuseFirst && !_refused)
            {
                _refused = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("unknown token") });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"tools\":[]}}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
