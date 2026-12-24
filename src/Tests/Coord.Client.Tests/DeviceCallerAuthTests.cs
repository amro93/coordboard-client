using System.Net;
using System.Text;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;
using Coordboard.Client.Update;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1964: every caller that sends the computer's board token, run for real (the class itself) over
/// <see cref="HttpServerApi"/> and a scripted board. One 401 is renewed once by <see cref="AuthHandler"/> and the same
/// request goes out again; a second 401 reaches the caller; nothing is sent a third time. The board keeps each body, so
/// the test can check that the retry carries the same bytes.
/// </summary>
public sealed class DeviceCallerAuthTests
{
    private const string Handle = "claude-web-1";
    private const string ProjectName = "BIM";

    private const string Refusal = """{"detail":"the token is not valid"}""";
    private const string Lease = """{"fence":7,"leaseUntil":null,"runStep":null,"urgent":false}""";
    private const string Upload = """{"accepted":1,"duplicates":0,"watchers":0}""";

    private sealed record Sent(string Path, string? Bearer, string Body);

    /// <summary>Answers each request with <paramref name="answer"/>, given the request and how many went to the same path before.</summary>
    private sealed class Board(Func<Sent, int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<Sent> _sent = [];

        public IReadOnlyList<Sent> All
        {
            get
            {
                lock (_gate) return _sent.ToArray();
            }
        }

        public IReadOnlyList<Sent> Ending(string suffix) => All.Where(s => s.Path.EndsWith(suffix, StringComparison.Ordinal)).ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            Sent sent;
            int nth;
            lock (_gate)
            {
                nth = _sent.Count(s => s.Path == path);
                sent = new Sent(path, request.Headers.Authorization?.Parameter, body);
                _sent.Add(sent);
            }

            return answer(sent, nth);
        }
    }

    /// <summary>Issues "device-1", then a new token after each invalidation (what the device token source does on a 401).</summary>
    private sealed class CountingDevice : IDeviceTokenSource
    {
        private int _invalidations;

        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult($"device-{Volatile.Read(ref _invalidations) + 1}");

        public void Invalidate() => Interlocked.Increment(ref _invalidations);
    }

    /// <summary>A workspace probe for a host with no agents: it is never asked.</summary>
    private sealed class NoWorkspace : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => null!;

        public bool HasCommit(string dir, string hash) => false;

        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;
    }

    private sealed class Rig : IDisposable
    {
        public Rig(Func<Sent, int, HttpResponseMessage> answer, Action<ClientConfig>? configure = null)
        {
            H = new HostHarness(configure);
            Board = new Board(answer);
            Device = new CountingDevice();
            Api = ApiWith(Device);
        }

        public HostHarness H { get; }

        public Board Board { get; }

        public CountingDevice Device { get; }

        /// <summary>The board API the callers use: the device token comes from the rig's device source.</summary>
        public HttpServerApi Api { get; }

        public HttpServerApi ApiWith(IDeviceTokenSource device) =>
            new(new HttpClient(Board), H.Config, TimeSpan.FromMilliseconds(1), tokens: new TokenProvider(device, H.AgentTokens));

        public Guid DeviceId => H.Config.Current.DeviceId!.Value;

        public void Dispose() => H.Dispose();
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Refused() => new(HttpStatusCode.Unauthorized) { Content = new StringContent(Refusal, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Stream() => new(HttpStatusCode.OK) { Content = new StringContent("", Encoding.UTF8, "text/event-stream") };

    /// <summary>One refusal, then the answer: the same request is sent again with the renewed token.</summary>
    private static HttpResponseMessage RefusedOnce(int nth, Func<HttpResponseMessage> then) => nth == 0 ? Refused() : then();

    /// <summary>The request went out once with <c>device-1</c>, was refused, and went out again with <c>device-2</c> and the same body.</summary>
    private static void RenewedOnce(IReadOnlyList<Sent> calls)
    {
        calls.Count.ShouldBe(2);
        calls.Select(c => c.Bearer).ToArray().ShouldBe(["device-1", "device-2"]);
        calls[1].Body.ShouldBe(calls[0].Body);
    }

    private static async Task Until(Func<bool> condition) => await HostHarness.Eventually(condition);

    /// <summary>Advances the fake clock one heartbeat at a time until the board has seen <paramref name="beats"/> beats.</summary>
    private static async Task BeatUntil(Rig rig, SupervisedDriver driver, int beats)
    {
        for (var i = 0; i < 500 && rig.Board.Ending("/heartbeat").Count < beats; i++)
        {
            rig.H.Clock.Advance(driver.HeartbeatEvery);
            await Task.Delay(5);
        }

        rig.Board.Ending("/heartbeat").Count.ShouldBeGreaterThanOrEqualTo(beats);
    }

    // ---- one 401, then success: the same request again, one new token ----

    [Fact]
    public async Task The_client_report_is_renewed_once_and_the_same_report_is_sent_again()
    {
        using var rig = new Rig((s, nth) => RefusedOnce(nth, () => Json("null")));
        var reports = new AgentReportBuilder(rig.H.Host, rig.H.Config, new NoWorkspace(), rig.H.Clock, _ => null, Path.GetTempPath());
        var reporter = new ClientReporter(rig.Api, rig.H.Config, reports, rig.H.Clock, rig.H.Log);

        await reporter.ReportAsync(default);

        RenewedOnce(rig.Board.Ending($"/devices/{rig.DeviceId}/report"));
    }

    [Fact]
    public async Task The_merge_queue_read_is_renewed_once_and_read_again()
    {
        var dir = Directory.CreateTempSubdirectory("cb1964-merge-").FullName;
        using var rig = new Rig((s, nth) => RefusedOnce(nth, () => Json("""{"card":null,"title":null,"canClaim":false,"reason":"nothing to merge","repo":null,"targetBranch":null}""")),
            cfg =>
            {
                cfg.MergeWorker.Enabled = true;
                cfg.MergeWorker.CredentialHandle = "merge-1";
                cfg.MergeWorker.WorkDir = dir;
            });
        var store = new InMemoryCredentialStore();
        await store.SetStringAsync(CredentialKeys.MergeCredential(ProjectName, "merge-1"), "secret");
        var merge = new MergeBoardApi(rig.Api, rig.H.Config, store);

        (await merge.ClaimAsync(default)).ShouldBeNull();

        RenewedOnce(rig.Board.Ending("/client/merge/queue"));
    }

    [Fact]
    public async Task The_device_command_receipt_is_renewed_once_and_the_same_receipt_is_sent_again()
    {
        using var rig = new Rig((s, nth) => RefusedOnce(nth, () => Json("""{"run":false,"status":"received","reason":"not for this test"}""")));
        var runner = new BoardCommandRunner(rig.Api, rig.H.Config, new ConsoleSessionTests.NoopBoardActions(), rig.H.Log);
        var command = new BoardCommand(Guid.NewGuid(), rig.DeviceId, "test.unknown", Handle, false);

        (await runner.RunAsync(command, default)).ShouldBeNull();

        RenewedOnce(rig.Board.Ending($"/commands/{command.Id}/progress"));
    }

    [Fact]
    public async Task The_device_status_read_is_renewed_once_and_the_approved_answer_is_read()
    {
        using var rig = new Rig((s, nth) => RefusedOnce(nth, () => Json("""{"status":"approved","name":"PC","fingerprint":"fp","lastSeenAt":null}""")));
        var store = new InMemoryCredentialStore();
        var keys = new DeviceKeys(store);
        using var key = DeviceKeys.Generate();
        await keys.SaveAsync(CredentialKeys.DeviceKey(rig.H.Config.Current.ServerUri!, ProjectName), key); // enrolled: the device has its key
        var device = new DeviceService(rig.Api, rig.H.Config, new SignInService(rig.Api, rig.H.Config, store, rig.H.Clock), keys, rig.Device, rig.H.Clock, rig.H.Log);

        (await device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Approved);

        RenewedOnce(rig.Board.Ending($"/devices/{rig.DeviceId}"));
    }

    [Fact]
    public async Task The_key_rotation_is_renewed_once_and_the_same_proof_is_sent_again()
    {
        using var rig = new Rig((s, nth) => RefusedOnce(nth, () => Json("""{"fingerprint":"fp2"}""")));
        var store = new InMemoryCredentialStore();
        var device = new DeviceService(rig.Api, rig.H.Config, new SignInService(rig.Api, rig.H.Config, store, rig.H.Clock), new DeviceKeys(store), rig.Device, rig.H.Clock, rig.H.Log);

        (await device.RotateAsync(default)).ShouldBe("fp2");

        RenewedOnce(rig.Board.Ending($"/devices/{rig.DeviceId}/rotate"));
    }

    [Fact]
    public async Task The_push_stream_is_renewed_once_and_the_stream_is_opened_again()
    {
        using var rig = new Rig((s, nth) => RefusedOnce(nth, Stream));
        var dropped = new List<string>();
        var listener = new PushListener(rig.Api, rig.Device, rig.H.Host, rig.H.Config, rig.H.Clock, rig.H.Log);
        listener.Dropped += dropped.Add;
        using var cts = new CancellationTokenSource();

        var run = listener.RunAsync(cts.Token);
        await Until(() => rig.Board.Ending("/push").Count >= 2);
        cts.Cancel();
        await run;

        RenewedOnce(rig.Board.Ending("/push"));
        dropped.ShouldNotContain("push refused: 401");
    }

    [Fact]
    public async Task The_console_upload_is_renewed_once_and_the_same_batch_is_sent_again()
    {
        var dir = Directory.CreateTempSubdirectory("cb1964-console-").FullName;
        using var rig = new Rig((s, nth) => s.Path.EndsWith("/events", StringComparison.Ordinal) ? RefusedOnce(nth, () => Json(Upload)) : Json(Upload),
            cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir, Acp = "fake-acp" });
        rig.H.AddAgent(Handle);
        var manager = new ConsoleSessionManager(new ConsoleSessionTests.FakeAcp(), rig.H.Host, rig.H.Config, rig.H.LocalTokens, rig.H.AgentTokens, rig.Api, rig.Device, rig.H.Log, rig.H.Clock);
        rig.H.Host.AttachConsole(manager);

        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await Until(() => rig.Board.Ending("/events").Count >= 2);

        var uploads = rig.Board.Ending("/events");
        RenewedOnce(uploads.Take(2).ToArray());
        await manager.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_console_watchers_read_is_renewed_once_and_the_idle_sweep_reads_the_answer()
    {
        var dir = Directory.CreateTempSubdirectory("cb1964-watch-").FullName;
        using var rig = new Rig((s, nth) => s.Path.EndsWith("/watchers", StringComparison.Ordinal) ? RefusedOnce(nth, () => Json("""{"count":0}""")) : Json(Upload),
            cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir, Acp = "fake-acp" });
        rig.H.AddAgent(Handle);
        var manager = new ConsoleSessionManager(new ConsoleSessionTests.FakeAcp(), rig.H.Host, rig.H.Config, rig.H.LocalTokens, rig.H.AgentTokens, rig.Api, rig.Device, rig.H.Log, rig.H.Clock);
        rig.H.Host.AttachConsole(manager);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await Until(() => rig.Board.Ending("/events").Count >= 1);

        rig.H.Clock.Advance(TimeSpan.FromMinutes(31));
        (await manager.SweepIdleAsync()).ShouldBe(1); // no watcher and idle for 30 minutes: closed

        RenewedOnce(rig.Board.Ending("/console/watchers"));
    }

    // ---- two 401: the caller gets the error, nothing is sent a third time ----

    [Fact]
    public async Task The_client_report_refused_twice_is_logged_and_tried_again_on_the_next_tick()
    {
        using var rig = new Rig((_, _) => Refused());
        var reports = new AgentReportBuilder(rig.H.Host, rig.H.Config, new NoWorkspace(), rig.H.Clock, _ => null, Path.GetTempPath());
        var reporter = new ClientReporter(rig.Api, rig.H.Config, reports, rig.H.Clock, rig.H.Log);

        await reporter.ReportAsync(default);
        rig.Board.Ending($"/devices/{rig.DeviceId}/report").Count.ShouldBe(2);
        rig.H.Log.Snapshot().Select(e => e.Message).ShouldContain(m => m.Contains("client report failed"));

        await reporter.ReportAsync(default); // the next tick sends the report again
        rig.Board.Ending($"/devices/{rig.DeviceId}/report").Count.ShouldBe(4);
    }

    [Fact]
    public async Task The_merge_queue_refused_twice_reaches_the_caller_and_is_not_sent_a_third_time()
    {
        var dir = Directory.CreateTempSubdirectory("cb1964-merge2-").FullName;
        using var rig = new Rig((_, _) => Refused(), cfg =>
        {
            cfg.MergeWorker.Enabled = true;
            cfg.MergeWorker.CredentialHandle = "merge-1";
            cfg.MergeWorker.WorkDir = dir;
        });
        var store = new InMemoryCredentialStore();
        await store.SetStringAsync(CredentialKeys.MergeCredential(ProjectName, "merge-1"), "secret");
        var merge = new MergeBoardApi(rig.Api, rig.H.Config, store);

        var e = await Should.ThrowAsync<ServerApiException>(() => merge.ClaimAsync(default));

        e.IsUnauthorized.ShouldBeTrue();
        rig.Board.Ending("/client/merge/queue").Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_device_command_receipt_refused_twice_is_logged_and_nothing_runs()
    {
        using var rig = new Rig((_, _) => Refused());
        var runner = new BoardCommandRunner(rig.Api, rig.H.Config, new ConsoleSessionTests.NoopBoardActions(), rig.H.Log);
        var command = new BoardCommand(Guid.NewGuid(), rig.DeviceId, "test.unknown", Handle, false);

        var outcome = await runner.RunAsync(command, default);

        rig.Board.Ending($"/commands/{command.Id}/progress").Count.ShouldBe(2); // the receipt was refused twice: no third send
        outcome.ShouldNotBeNull();
        outcome!.Status.ShouldBe("failed"); // the refusal is the command's outcome, reported as failed
        outcome.Detail!.ShouldContain("401");
    }

    [Fact]
    public async Task The_device_status_refused_twice_is_an_error_to_retry_and_the_person_is_asked_only_once()
    {
        using var rig = new Rig((_, _) => Refused());
        var store = new InMemoryCredentialStore();
        var keys = new DeviceKeys(store);
        using var key = DeviceKeys.Generate();
        await keys.SaveAsync(CredentialKeys.DeviceKey(rig.H.Config.Current.ServerUri!, ProjectName), key); // enrolled: the device has its key
        var device = new DeviceService(rig.Api, rig.H.Config, new SignInService(rig.Api, rig.H.Config, store, rig.H.Clock), keys, rig.Device, rig.H.Clock, rig.H.Log);

        (await device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Error);

        device.LastError.ShouldNotBeNull();
        device.LastError!.ToLowerInvariant().ShouldContain("sign in");
        rig.Board.Ending($"/devices/{rig.DeviceId}").Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_push_stream_refused_twice_is_reported_as_refused_and_not_opened_a_third_time()
    {
        using var rig = new Rig((_, _) => Refused());
        var dropped = new List<string>();
        var listener = new PushListener(rig.Api, rig.Device, rig.H.Host, rig.H.Config, rig.H.Clock, rig.H.Log);
        listener.Dropped += dropped.Add;
        using var cts = new CancellationTokenSource();

        var run = listener.RunAsync(cts.Token);
        await Until(() => dropped.Contains("push refused: 401"));
        cts.Cancel();
        await run;

        rig.Board.Ending("/push").Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_console_watchers_refused_twice_are_not_read_and_the_session_stays_open()
    {
        var dir = Directory.CreateTempSubdirectory("cb1964-watch2-").FullName;
        using var rig = new Rig((s, _) => s.Path.EndsWith("/watchers", StringComparison.Ordinal) ? Refused() : Json(Upload),
            cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir, Acp = "fake-acp" });
        rig.H.AddAgent(Handle);
        var manager = new ConsoleSessionManager(new ConsoleSessionTests.FakeAcp(), rig.H.Host, rig.H.Config, rig.H.LocalTokens, rig.H.AgentTokens, rig.Api, rig.Device, rig.H.Log, rig.H.Clock);
        rig.H.Host.AttachConsole(manager);
        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await Until(() => rig.Board.Ending("/events").Count >= 1);

        rig.H.Clock.Advance(TimeSpan.FromMinutes(31));
        (await manager.SweepIdleAsync()).ShouldBe(0); // the watchers could not be read: the session is not closed

        var watchers = rig.Board.Ending("/console/watchers");
        watchers.Count.ShouldBe(2); // the refusal is renewed once; the second refusal is the caller's, not a third send
        watchers.Select(w => w.Bearer).ToArray().ShouldBe(["device-1", "device-2"]);
    }

    [Fact]
    public async Task The_console_upload_refused_twice_is_retried_later_and_the_retry_carries_the_same_batch()
    {
        var dir = Directory.CreateTempSubdirectory("cb1964-upload2-").FullName;
        using var rig = new Rig((s, _) => s.Path.EndsWith("/events", StringComparison.Ordinal) ? Refused() : Json(Upload),
            cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir, Acp = "fake-acp" });
        rig.H.AddAgent(Handle);
        var manager = new ConsoleSessionManager(new ConsoleSessionTests.FakeAcp(), rig.H.Host, rig.H.Config, rig.H.LocalTokens, rig.H.AgentTokens, rig.Api, rig.Device, rig.H.Log, rig.H.Clock);
        rig.H.Host.AttachConsole(manager);

        (await manager.OpenAsync(Handle, Guid.NewGuid())).Status.ShouldBe("done");
        await Until(() => rig.Board.Ending("/events").Count >= 2);
        await manager.StopAsync(CancellationToken.None);

        // The first two sends are one batch: refused with device-1, renewed, refused with device-2. The upload loop then
        // retries on its own schedule (a later send of the batch, not a third send of one call), so only the first two count here.
        var uploads = rig.Board.Ending("/events");
        uploads.Count.ShouldBeGreaterThanOrEqualTo(2);
        uploads.Take(2).Select(u => u.Bearer).ToArray().ShouldBe(["device-1", "device-2"]);
        uploads[1].Body.ShouldBe(uploads[0].Body);
    }

    // ---- a run that survives a token that expires between two beats ----

    [Fact]
    public async Task A_run_survives_a_token_that_expires_between_two_heartbeats_and_no_beat_counts_as_failed()
    {
        // beat 1 is fine, beat 2 is refused with device-1 and renewed to device-2, beat 3 is fine
        using var rig = new Rig((s, nth) => nth == 1 ? Refused() : Json(Lease));
        var driver = new SupervisedDriver(rig.Api, rig.H.Config, rig.H.Log, rig.H.Clock);
        var fenced = new List<string>();
        using var cts = new CancellationTokenSource();

        var run = driver.KeepLeaseAsync(ProjectName, Handle, new DrivenCard("BIM-1", 7), null, fenced.Add, null, cts.Token);
        await BeatUntil(rig, driver, 3);
        cts.Cancel();
        await run;

        rig.Board.Ending("/heartbeat").Select(b => b.Bearer).ToArray().ShouldBe(["device-1", "device-1", "device-2"]);
        fenced.ShouldBeEmpty();
        rig.H.Log.Snapshot().Where(e => e.Message.Contains("lease renewal")).ShouldBeEmpty();
    }

    // ---- no token at all: the refusal comes from fetching the token, inside AuthHandler ----

    [Fact]
    public async Task A_computer_waiting_for_approval_gets_no_board_token_and_no_device_read_is_sent()
    {
        using var rig = new Rig((s, _) => s.Path.EndsWith("/devices/token", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"detail":"device PC is pending approval"}""", Encoding.UTF8, "application/json") }
            : Refused());
        var store = new InMemoryCredentialStore();
        var keys = new DeviceKeys(store);
        using var key = DeviceKeys.Generate();
        await keys.SaveAsync(CredentialKeys.DeviceKey(rig.H.Config.Current.ServerUri!, ProjectName), key);
        using var tokens = new DeviceTokenSource(rig.Api, rig.H.Config, keys, rig.H.Clock);
        var api = rig.ApiWith(tokens);
        var device = new DeviceService(api, rig.H.Config, new SignInService(api, rig.H.Config, store, rig.H.Clock), keys, tokens, rig.H.Clock, rig.H.Log);

        (await device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Error);

        rig.Board.Ending("/devices/token").Count.ShouldBeGreaterThanOrEqualTo(1);
        rig.Board.Ending($"/devices/{rig.DeviceId}").ShouldBeEmpty();
    }
}
