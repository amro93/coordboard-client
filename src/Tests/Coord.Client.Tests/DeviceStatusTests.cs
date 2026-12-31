using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-336: a status check that the board refused is not "pending". Only the board's explicit answer says pending
/// (the person's read after the device token was refreshed); 401 means refresh or enrol again, and every other
/// refusal or server error is retried on the next tick with the push stream kept.
/// </summary>
public sealed class DeviceStatusTests
{
    private static readonly Uri Server = new("https://board.test");

    [Fact]
    public async Task Only_the_board_explicit_pending_answer_is_pending_after_the_device_read_is_refused()
    {
        var h = await StatusHarness.CreateAsync(signedIn: true);
        h.Api.DeviceFailure = bearer => bearer != "user-at" ? new ServerApiException(401, "the token is not valid") : null;
        h.Api.DeviceResponder = _ => new DeviceInfo("pending", "PC", "fp", h.Start);

        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Pending);
        h.Device.LastError.ShouldBeNull();
        // CB-1958: the connection renews the device token itself; the refused device read is then asked of the person
        h.Api.DeviceReads.Count.ShouldBe(2);
        h.Api.DeviceReads[1].ShouldBe("user-at"); // only the person's read says pending
    }

    [Fact]
    public async Task A_401_with_nobody_signed_in_is_an_error_to_retry_not_pending()
    {
        var h = await StatusHarness.CreateAsync(signedIn: false);
        h.Api.DeviceFailure = _ => new ServerApiException(401, "the token is not valid");

        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Error);
        h.Device.LastError.ShouldNotBeNull();
        h.Device.LastError!.ShouldContain("sign in", Case.Insensitive);
        h.Api.DeviceReads.Count.ShouldBe(1); // the refused device read only; there is no person to ask
    }

    [Fact]
    public async Task A_403_is_an_error_with_retry_and_is_not_asked_as_the_person()
    {
        var h = await StatusHarness.CreateAsync(signedIn: true);
        h.Api.DeviceFailure = _ => new ServerApiException(403, "a device token reads only its own device");

        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Error);
        h.Device.LastError!.ShouldContain("own device");
        h.Api.DeviceReads.Count.ShouldBe(1); // the refusal is reported, not masked by a person's read
    }

    [Fact]
    public async Task A_server_error_is_an_error_with_retry()
    {
        var h = await StatusHarness.CreateAsync();
        h.Api.DeviceFailure = _ => new ServerApiException(500, "the database is down");

        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Error);
        h.Device.LastError!.ShouldContain("database");
    }

    [Fact]
    public async Task An_unreachable_board_is_unreachable_not_an_error()
    {
        var h = await StatusHarness.CreateAsync();
        h.Api.DeviceFailure = _ => new HttpRequestException("no route to host");

        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Unreachable);
        h.Device.LastError!.ShouldContain("no route");
    }

    [Fact]
    public async Task An_approved_device_reads_its_status_and_last_seen()
    {
        var h = await StatusHarness.CreateAsync();
        h.Api.DeviceResponder = _ => new DeviceInfo("approved", "PC", "fp", h.Start.AddMinutes(5));

        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Approved);
        h.Device.LastError.ShouldBeNull();
        h.Device.LastSeenAt.ShouldBe(h.Start.AddMinutes(5));
    }

    [Fact]
    public async Task An_explicit_revoked_answer_after_the_refresh_is_revoked()
    {
        var h = await StatusHarness.CreateAsync(signedIn: true);
        h.Api.DeviceFailure = bearer => bearer != "user-at" ? new ServerApiException(401, "the token is not valid") : null;
        h.Api.DeviceResponder = _ => new DeviceInfo("revoked", "PC", "fp", null);

        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.Revoked);
        h.Device.LastError.ShouldBeNull();
        h.Api.DeviceReads.Count.ShouldBe(2); // the refused device read, then the person's read
        h.Api.DeviceReads[1].ShouldBe("user-at");
    }

    [Fact]
    public async Task Stale_enrolment_with_missing_device_key_recovers_to_NotEnrolled_clears_DeviceId_and_enrols_without_error()
    {
        var oldDeviceId = Guid.NewGuid();
        var h = await StatusHarness.CreateAsync(signedIn: true, saveDeviceKey: false, deviceId: oldDeviceId, deviceName: "ZEPHYRUS-G16");

        (await h.Device.RefreshStatusAsync(default)).ShouldBe(DeviceStatuses.NotEnrolled);
        h.Device.LastError.ShouldBeNull();
        h.Config.Current.DeviceId.ShouldBeNull();
        h.Config.Current.Fingerprint.ShouldBeNull();
        var entries = h.Log.Snapshot();
        entries.ShouldNotContain(e => e.Kind == LogKinds.Error);
        var info = entries.ShouldHaveSingleItem();
        info.Message.ShouldContain("not enrolled: sign in to enrol this device");
        info.Message.ShouldContain("ZEPHYRUS-G16");
        info.Message.ShouldContain(oldDeviceId.ToString());

        var enrolled = await h.Device.EnrollAsync(default);
        enrolled.DeviceId.ShouldNotBe(Guid.Empty);
        h.Config.Current.DeviceId.ShouldBe(enrolled.DeviceId);
        h.Device.LastError.ShouldBeNull();
        h.Log.Snapshot().ShouldNotContain(e => e.Kind == LogKinds.Error);
    }

    [Fact]
    public async Task Taking_the_computer_off_the_board_is_asked_as_the_person()
    {
        var h = await StatusHarness.CreateAsync(signedIn: true);

        (await h.Device.SignOutOfBoardAsync(default)).ShouldBe(new BoardSignOut("BIM", true, null));
        h.Api.Revoked.ShouldBe([("user-at", "BIM", h.Config.Current.DeviceId!.Value)]);
    }

    [Fact]
    public async Task A_board_that_does_not_take_the_computer_off_is_an_answer_with_the_reason()
    {
        var h = await StatusHarness.CreateAsync(signedIn: true);

        h.Api.RevokeFailure = new HttpRequestException("no route to host");
        (await h.Device.SignOutOfBoardAsync(default)).ShouldBe(new BoardSignOut("BIM", false, "the board can't be reached"));

        h.Api.RevokeFailure = new ServerApiException(403, "permission_denied");
        (await h.Device.SignOutOfBoardAsync(default))!.Why!.ShouldContain("may not remove computers");

        var nobody = await StatusHarness.CreateAsync(signedIn: false);
        (await nobody.Device.SignOutOfBoardAsync(default))!.Why!.ShouldContain("nobody is signed in");
        nobody.Api.Revoked.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_computer_that_is_not_on_the_board_has_nothing_to_take_off()
    {
        var h = await StatusHarness.CreateAsync(signedIn: true);
        h.Config.Update(c => c.DeviceId = null);

        (await h.Device.SignOutOfBoardAsync(default)).ShouldBeNull();
        h.Api.Revoked.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refused_status_check_keeps_the_running_push_and_never_stops_another_enrolments_push()
    {
        using var approved = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        using var refused = WorkerHarness.Create(new ClientConfig { Server = "https://board2.test", Project = "CB2", DeviceId = Guid.NewGuid() });
        refused.Api.DeviceFailure = bearer => bearer != "user-at" ? new ServerApiException(403, "this enrolment is refused") : null;

        await approved.Worker.StartAsync(default);
        await refused.Worker.StartAsync(default);
        try
        {
            await HostHarness.Eventually(() => approved.Api.PushConnects == 1); await HostHarness.Eventually(() => approved.Api.PushConnects == 1);
            await HostHarness.Eventually(() => refused.Device.Status == DeviceStatuses.Error);
            refused.Api.PushConnects.ShouldBe(0); // never approved: no push of its own

            // A later refusal on the approved enrolment is an error: the push keeps running, no reconnect.
            approved.Api.DeviceFailure = _ => new ServerApiException(403, "the board refused this read");
            approved.Worker.Kick();
            await HostHarness.Eventually(() => approved.Api.DeviceReads.Count >= 2 && approved.Device.Status == DeviceStatuses.Error);
            approved.PushChannel.Writer.TryWrite(new PushEvent("hello", Json.Parse("{}")));
            await HostHarness.Eventually(() => approved.Push.State == "live"); // the same stream is still reading
            approved.Api.PushConnects.ShouldBe(1);
        }
        finally
        {
            await approved.Worker.StopAsync(default);
            await refused.Worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task A_clean_stop_deregisters_the_supervisor_with_its_instance()
    {
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        await h.Worker.StartAsync(default);
        try
        {
            await HostHarness.Eventually(() => h.Api.SupervisorRegisters >= 1);
            await h.Worker.StopAsync(default);
            h.Api.SupervisorUnregisters.ShouldContain(h.Supervisor.InstanceId);
        }
        finally
        {
            await h.Worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task A_stop_while_the_first_register_is_in_flight_still_deregisters_and_nothing_follows_the_unregister()
    {
        // CB-1294: the register is counted by the board before the worker knows it succeeded; a stop in that window used to
        // skip the unregister (the device stayed held for the live window).
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.SupervisorRegister = async (_, _, instance, _) =>
        {
            await gate.Task; // answered only after the stop began, whatever the stop does meanwhile
            return new SupervisorStateDto(instance, false, null);
        };
        await h.Worker.StartAsync(default);
        await HostHarness.Eventually(() => h.Api.SupervisorRegisters == 1);

        var stopping = h.Worker.StopAsync(default);
        gate.SetResult();
        await stopping;

        h.Api.SupervisorUnregisters.ShouldBe([h.Supervisor.InstanceId]);
        lock (h.Api.SupervisorCalls) h.Api.SupervisorCalls[^1].ShouldBe("unregister"); // no register or heartbeat after it
    }

    [Fact]
    public async Task A_register_cancelled_by_the_stop_is_deregistered_too()
    {
        // Plan #165 note 1: a register that never answered may still have reached the board; its unregister is idempotent.
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        h.Api.SupervisorRegister = async (_, _, instance, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new SupervisorStateDto(instance, false, null);
        };
        await h.Worker.StartAsync(default);
        await HostHarness.Eventually(() => h.Api.SupervisorRegisters == 1);

        await h.Worker.StopAsync(default);

        h.Api.SupervisorUnregisters.ShouldBe([h.Supervisor.InstanceId]);
        lock (h.Api.SupervisorCalls) h.Api.SupervisorCalls.ShouldBe(["register", "unregister"]);
    }

    [Fact]
    public async Task A_refused_register_is_not_deregistered_at_the_stop()
    {
        // A 409 is the board's clear answer that this instance holds nothing: no unregister for it.
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        h.Api.SupervisorRegister = (_, _, _, _) => throw new ServerApiException(409, "another live supervisor instance already holds device");
        await h.Worker.StartAsync(default);
        await HostHarness.Eventually(() => h.Api.SupervisorRegisters >= 1);

        await h.Worker.StopAsync(default);

        h.Api.SupervisorUnregisters.ShouldBeEmpty();
    }

    [Fact]
    public async Task Losing_the_device_to_another_instance_stops_agents_and_registers_again_later()
    {
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        await h.Worker.StartAsync(default);
        try
        {
            // CB-1341: the agents are read after the registration, so the first loop is through this only now.
            await HostHarness.Eventually(() => h.Api.AgentListCalls >= 1, timeoutMs: 60_000);
            var synced = h.Api.AgentListCalls;

            // A heartbeat from a registered instance answers 409: another instance took the device over, and holds it: a
            // loop too many (the client's own beat wakes it as well) must not register again before the checks below.
            h.Api.SupervisorRegister = (_, _, _, _) =>
                throw new ServerApiException(409, "another live supervisor instance already holds device");
            h.Api.SupervisorHeartbeat = (_, _, _, _) =>
                throw new ServerApiException(409, "supervisor instance is no longer the active owner of device");
            h.Worker.Kick();
            // The line is written once the agents are stopped. The heartbeat is counted before its 409: too early to go on.
            await HostHarness.Eventually(() => h.Host.Log.Snapshot().Any(e => e.Message.Contains("supervisor taken over", StringComparison.Ordinal)), timeoutMs: 60_000);
            h.Api.AgentListCalls.ShouldBe(synced); // the takeover branch does not sync agents
            h.Api.SupervisorUnregisters.ShouldBeEmpty(); // it does not pretend to deregister someone else's takeover

            // It goes back to registering, and does so once the device is free: then it reads its agents again.
            h.Api.SupervisorHeartbeat = null;
            h.Api.SupervisorRegister = null;
            h.Worker.Kick();
            await HostHarness.Eventually(() => h.Api.AgentListCalls > synced, timeoutMs: 60_000);
            h.Api.SupervisorRegisters.ShouldBeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await h.Worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task An_idle_client_keeps_sending_its_own_heartbeat_between_loops_also_after_a_lost_one()
    {
        // CB-2361: the board shows a client offline after 30 s without a word from it; the main loop runs only every 30 s.
        ClientWorker.BeatEvery.ShouldBeLessThan(TimeSpan.FromSeconds(15), "one lost beat must not show the client offline");
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() },
            beat: TimeSpan.FromMilliseconds(30));
        h.Api.SupervisorHeartbeat = (_, _, _, _) => throw new HttpRequestException("no route to host");
        await h.Worker.StartAsync(default);
        try
        {
            await HostHarness.Eventually(() => h.Api.SupervisorHeartbeats >= 2);
            h.Api.SupervisorHeartbeat = null;
            var lost = h.Api.SupervisorHeartbeats;
            await HostHarness.Eventually(() => h.Api.SupervisorHeartbeats >= lost + 3);
            h.Api.SupervisorRegisters.ShouldBe(1);
        }
        finally
        {
            await h.Worker.StopAsync(default);
        }

        h.Api.SupervisorUnregisters.ShouldBe([h.Supervisor.InstanceId]);
        lock (h.Api.SupervisorCalls) h.Api.SupervisorCalls[^1].ShouldBe("unregister"); // CB-1294: no heartbeat after it
    }

    [Fact]
    public async Task A_stop_that_waits_for_a_report_sends_no_heartbeat_meanwhile()
    {
        // CB-3862: with a board that did not answer, the client went on with its signs of life for as long as the stop took.
        const string Agent = "claude-web-1";
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() },
            beat: TimeSpan.FromMilliseconds(20));
        h.Host.Host.ReportWait = TimeSpan.FromSeconds(1);
        h.Api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Agent, Agent, "fake", "opus", ["web"], false, false, null));
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.OnRunReport = _ =>
        {
            sending.TrySetResult();
            return never.Task;
        };
        await h.Worker.StartAsync(default);
        await HostHarness.Eventually(() => h.Host.Runner.Started.Count == 1, timeoutMs: 60_000);
        h.Host.Runner.Last.ExitWith(0);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        await HostHarness.Eventually(() => h.Api.SupervisorHeartbeats >= 2, timeoutMs: 60_000);

        var stopping = h.Worker.StopAsync(default);
        var asked = h.Api.SupervisorHeartbeats;
        await stopping;

        h.Api.SupervisorHeartbeats.ShouldBeLessThanOrEqualTo(asked + 1, "only a beat that was on its way already");
        h.Api.SupervisorUnregisters.ShouldBe([h.Supervisor.InstanceId]);
        never.SetResult();
    }

    [Fact]
    public async Task A_client_that_does_not_hold_the_device_sends_no_heartbeat()
    {
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() },
            beat: TimeSpan.FromMilliseconds(20));
        h.Api.SupervisorRegister = (_, _, _, _) => throw new ServerApiException(409, "another live supervisor instance already holds device");
        await h.Worker.StartAsync(default);
        await HostHarness.Eventually(() => h.Api.SupervisorRegisters >= 1);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await h.Worker.StopAsync(default);

        h.Api.SupervisorHeartbeats.ShouldBe(0);
    }

    [Fact]
    public async Task A_heartbeat_the_board_refuses_as_taken_over_registers_again_without_waiting_for_the_next_loop()
    {
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() },
            beat: TimeSpan.FromMilliseconds(30));
        h.Api.SupervisorHeartbeat = (_, _, _, _) =>
            throw new ServerApiException(409, "supervisor instance is no longer the active owner of device");
        await h.Worker.StartAsync(default);
        try
        {
            // The beat wakes the main loop, whose own heartbeat meets the 409 and stops the agents.
            await HostHarness.Eventually(() => h.Host.Log.Snapshot().Any(e => e.Message.Contains("supervisor taken over", StringComparison.Ordinal)));
        }
        finally
        {
            await h.Worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task A_supervisor_conflict_keeps_the_worker_running_and_retries()
    {
        using var h = WorkerHarness.Create(new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        h.Api.SupervisorRegister = (_, _, _, _) => throw new ServerApiException(409, "another live supervisor instance already holds device");
        await h.Worker.StartAsync(default);
        try
        {
            await HostHarness.Eventually(() => h.Api.SupervisorRegisters == 1);
            h.Api.AgentListCalls.ShouldBe(0); // the conflict returns before the agents are read

            h.Api.SupervisorRegister = null;
            h.Worker.Kick();
            await HostHarness.Eventually(() => h.Api.SupervisorRegisters >= 2 && h.Api.AgentListCalls >= 1);
        }
        finally
        {
            await h.Worker.StopAsync(default);
        }
    }

    /// <summary>A DeviceService (and, for the worker, its push and loop) over fakes, with a device key and sign-in.</summary>
    private sealed class StatusHarness
    {
        private readonly CredentialVault _store = CredentialVault.InMemory();
        private readonly DeviceKeys _keys;
        private readonly SignInService _signIn;
        private readonly DeviceTokenSource _tokens;

        private StatusHarness(ClientConfig config)
        {
            Config = new ConfigStore(null, config);
            Clock = new FakeTimeProvider(HostHarness.Start);
            _keys = new DeviceKeys(_store);
            _tokens = new DeviceTokenSource(Api, Config, _keys, Clock);
            _signIn = new SignInService(Api, Config, _store, Clock);
            Log = new ActivityLog(Clock);
            Device = new DeviceService(Api, Config, _signIn, _keys, _tokens, Clock, Log);
        }

        public FakeServerApi Api { get; } = new();
        public ConfigStore Config { get; }
        public FakeTimeProvider Clock { get; }
        public ActivityLog Log { get; }
        public DeviceService Device { get; }
        public DateTimeOffset Start => HostHarness.Start;

        public static async Task<StatusHarness> CreateAsync(bool signedIn = true, bool saveDeviceKey = true, Guid? deviceId = null, string? deviceName = null)
        {
            var h = new StatusHarness(new ClientConfig
            {
                Server = Server.ToString(),
                Project = "BIM",
                DeviceId = deviceId ?? Guid.NewGuid(),
                DeviceName = deviceName,
                Fingerprint = "old-fp",
            });
            await h.PrepareAsync(signedIn, saveDeviceKey);
            return h;
        }

        private async Task PrepareAsync(bool signedIn, bool saveDeviceKey)
        {
            if (saveDeviceKey)
            {
                using var key = DeviceKeys.Generate();
                await _keys.SaveAsync(CredentialKeys.DeviceKey(Config.Current.ServerUri!, Config.Current.Project!), key);
            }

            if (signedIn)
            {
                await _store.SetStringAsync(CredentialKeys.RefreshToken(Config.Current.ServerUri!), "refresh");
            }
        }
    }

    /// <summary>One enrolment's loop: its own server, device, push and worker (CB-342).</summary>
    private sealed class WorkerHarness : IDisposable
    {
        private readonly CredentialVault _store = CredentialVault.InMemory();
        private readonly DeviceKeys _keys;
        private readonly SignInService _signIn;
        private readonly DeviceTokenSource _tokens;

        private WorkerHarness(ClientConfig config, TimeSpan? beat = null)
        {
            Host = new HostHarness(c =>
            {
                c.Server = config.Server;
                c.Project = config.Project;
                c.DeviceId = config.DeviceId;
            });
            Clock = new FakeTimeProvider(HostHarness.Start);
            _keys = new DeviceKeys(_store);
            _tokens = new DeviceTokenSource(Api, Host.Config, _keys, Clock);
            _signIn = new SignInService(Api, Host.Config, _store, Clock);
            Api.PushFactory = _ => PushChannel = Channel.CreateUnbounded<PushEvent>();
            Device = new DeviceService(Api, Host.Config, _signIn, _keys, _tokens, Clock, Host.Log);
            Push = new PushListener(Api, _tokens, Host.Host, Host.Config, Clock, Host.Log);
            var probe = new NoWorkspace();
            var workspaces = new WorkspaceReporter(Api, _tokens, Host.Config, probe, Clock, Host.Log);
            var trunk = new TrunkVerifier(Api, _tokens, Host.Config, probe, Host.Log);
            var builder = new AgentReportBuilder(Host.Host, Host.Config, probe, Clock);
            var reports = new ClientReporter(Api, Host.Config, builder, Clock, Host.Log);
            Worker = new ClientWorker(Device, Push, Host.Host, Api, _tokens, Host.Config, Host.Log, workspaces, trunk, reports, supervisor: Supervisor)
            {
                BeatInterval = beat ?? ClientWorker.BeatEvery,
            };
        }

        public HostHarness Host { get; }
        public FakeServerApi Api => Host.Api;
        public FakeTimeProvider Clock { get; }
        public DeviceService Device { get; }
        public PushListener Push { get; }
        public ClientWorker Worker { get; }
        public SupervisorState Supervisor { get; } = new();

        /// <summary>The stream of the current push connection (a new one per connect).</summary>
        public Channel<PushEvent> PushChannel { get; private set; } = Channel.CreateUnbounded<PushEvent>();

        public static WorkerHarness Create(ClientConfig config, TimeSpan? beat = null)
        {
            var h = new WorkerHarness(config, beat);
            using var key = DeviceKeys.Generate();
            h._keys.SaveAsync(CredentialKeys.DeviceKey(config.ServerUri!, config.Project!), key).GetAwaiter().GetResult();
            h._store.SetStringAsync(CredentialKeys.RefreshToken(config.ServerUri!), "refresh").GetAwaiter().GetResult();
            return h;
        }

        public void Dispose()
        {
            Worker.Dispose();
            Host.Dispose();
        }
    }

    private sealed class NoWorkspace : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(false, null, null);

        public bool HasCommit(string dir, string hash) => false;

        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;
    }
}