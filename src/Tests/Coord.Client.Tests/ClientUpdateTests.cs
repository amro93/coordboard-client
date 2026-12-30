using System.IO.Compression;
using System.Security.Cryptography;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Coordboard.Client.Update;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>CB-728: the client updater: trampoline, build pointer, download checks, unpack, apply and rollback, report once.</summary>
public sealed class ClientUpdateTests : IDisposable
{
    private const string Current = "10.0.0+aaaaaaa";
    private const string Next = "10.0.0+bbbbbbbcafe";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb728-" + Guid.NewGuid().ToString("N"));
    private readonly string _running;
    private readonly string _pointer;
    private readonly string _temp;

    public ClientUpdateTests()
    {
        _running = Path.Combine(_root, "builds", "coordboard-cb-client-aaaaaaa");
        Directory.CreateDirectory(_running);
        File.WriteAllText(ClientBuilds.ExeIn(_running), "old build");
        _pointer = Path.Combine(_root, "config", ClientBuilds.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(_pointer)!);
        _temp = Path.Combine(_root, "tmp");
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    // ---- trampoline ----

    [Fact]
    public void CB4201_the_notes_and_the_warning_of_an_offer_reach_the_page()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        const string offer = """{"version":"1.5.0+76c8190","os":"win-x64","file":"c.zip","size":1,"sha256":"aa","notes":"https://x.invalid/v1.5.0","warning":"Please read first: x."}""";

        var read = System.Text.Json.JsonSerializer.Deserialize<ClientBuildManifest>(offer, web)!;
        (read.Notes, read.Warning).ShouldBe(("https://x.invalid/v1.5.0", "Please read first: x."));
        var shown = System.Text.Json.JsonSerializer.Serialize(new ClientUpdateAvailability("1.4.2", read, true, false, null, null), web);
        shown.ShouldContain("\"notes\":\"https://x.invalid/v1.5.0\"");
        shown.ShouldContain("\"warning\":\"Please read first: x.\"");

        // An older board says nothing about them.
        var old = System.Text.Json.JsonSerializer.Deserialize<ClientBuildManifest>("""{"version":"1.5.0","file":"c.zip","size":1,"sha256":"aa"}""", web)!;
        (old.Notes, old.Warning).ShouldBe((null, null));
    }

    [Fact]
    public void ClientUpdate_trampoline_runs_the_active_build_only_when_it_is_another_folder_with_an_exe()
    {
        var other = Path.Combine(_root, "builds", "coordboard-cb-client-bbbbbbb");
        var exe = ClientBuilds.ExeIn(other);
        var pointer = new ClientBuildPointer(other, _running, null);
        bool Exists(string p) => string.Equals(p, exe, StringComparison.OrdinalIgnoreCase);

        ClientBuilds.TrampolineTarget(pointer, _running, disabled: false, Exists).ShouldBe(exe);
        ClientBuilds.TrampolineTarget(pointer, _running + Path.DirectorySeparatorChar, disabled: false, Exists).ShouldBe(exe);
        ClientBuilds.TrampolineTarget(null, _running, disabled: false, Exists).ShouldBeNull();
        ClientBuilds.TrampolineTarget(pointer, other, disabled: false, Exists).ShouldBeNull("already the active build");
        ClientBuilds.TrampolineTarget(pointer with { Active = other + Path.DirectorySeparatorChar }, other, disabled: false, Exists).ShouldBeNull();
        ClientBuilds.TrampolineTarget(pointer, _running, disabled: true, Exists).ShouldBeNull("COORDBOARD_NO_TRAMPOLINE");
        ClientBuilds.TrampolineTarget(pointer, _running, disabled: false, _ => false).ShouldBeNull("the active build's exe is missing");
    }

    // ---- pointer ----

    [Fact]
    public void ClientUpdate_pointer_round_trips_atomically_and_a_broken_one_reads_as_none()
    {
        ClientBuilds.Read(_pointer).ShouldBeNull();
        var at = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var p = new ClientBuildPointer("C:/b/new", "C:/b/old", new ClientUpdateOutcome(Current, Next, ClientUpdateOutcomes.RolledBack, "did not start", at));
        ClientBuilds.Write(_pointer, p);

        var read = ClientBuilds.Read(_pointer).ShouldNotBeNull();
        read.Active.ShouldBe("C:/b/new");
        read.Previous.ShouldBe("C:/b/old");
        read.LastUpdate.ShouldBe(p.LastUpdate);
        Directory.GetFiles(Path.GetDirectoryName(_pointer)!).ShouldBe([_pointer], "no temp file is left");
        ClientBuilds.PathFor(Path.Combine(Path.GetDirectoryName(_pointer)!, "client.json")).ShouldBe(_pointer);

        ClientBuilds.MarkReported(_pointer);
        ClientBuilds.Read(_pointer)!.LastUpdate!.Reported.ShouldBeTrue();

        File.WriteAllText(_pointer, "{ not json");
        ClientBuilds.Read(_pointer).ShouldBeNull();
    }

    // ---- update: download, verify, unpack ----

    [Fact]
    public async Task ClientUpdate_already_up_to_date_downloads_nothing()
    {
        var feed = new FakeFeed(Zip(("coordboard-client.exe", "x")), version: "10.0.0+aaaaaaa1234567");
        var launcher = new FakeLauncher();
        var r = await Updater(feed, launcher).UpdateAsync();

        r.Outcome.ShouldBe(ClientUpdateResults.UpToDate);
        feed.Downloads.ShouldBe(0);
        launcher.Helpers.ShouldBeEmpty();
        launcher.Stops.ShouldBe(0);
    }

    [Fact]
    public async Task ClientUpdate_no_build_offered()
    {
        var r = await Updater(new FakeFeed(null), new FakeLauncher()).UpdateAsync();
        r.Outcome.ShouldBe(ClientUpdateResults.NoBuild);
    }

    [Fact]
    public async Task ClientUpdate_is_refused_before_the_download_when_the_keyring_ends_with_the_client()
    {
        var feed = new FakeFeed(Zip((ClientBuilds.ExeName, "new build")));
        var launcher = new FakeLauncher();
        var r = await Updater(feed, launcher, KeyringSession.EndsWithClient).UpdateAsync();

        r.Outcome.ShouldBe(ClientUpdateResults.Failed);
        r.Detail.ShouldContain("coordboard-cloud.sh update");
        r.Detail.ShouldContain("keeps running");
        feed.Downloads.ShouldBe(0);
        launcher.Helpers.ShouldBeEmpty();
        launcher.Stops.ShouldBe(0);
        ClientBuilds.Read(_pointer)!.LastUpdate!.Reason.ShouldBe(KeyringSession.EndsWithClient, "the board hears why");
    }

    [Fact]
    public void Client_restart_is_refused_when_the_keyring_ends_with_the_client()
    {
        var launcher = new FakeLauncher();
        var restarter = new ClientRestarter(launcher, new ClientUpdateContext(_running, Current, 4242, ["serve"], _root, 7788, _pointer, _temp)
        {
            CannotBeFollowed = KeyringSession.EndsWithClient,
        });

        Should.Throw<InvalidOperationException>(() => restarter.Restart("client")).Message.ShouldBe(KeyringSession.EndsWithClient);
        launcher.Helpers.ShouldBeEmpty();
        launcher.Stops.ShouldBe(0);
    }

    [Theory]
    [InlineData(true, "dbus-run-sessio")]
    [InlineData(true, "coordboard-clie", "dbus-run-sessio")] // the installed build waits for the active one
    [InlineData(false, "bash", "dbus-run-sessio")] // the loop in the session outlives the client
    [InlineData(false, "systemd")]
    [InlineData(false)]
    public void Keyring_session_ends_with_the_client_only_when_the_client_is_its_program(bool ends, params string[] above)
    {
        (string, int)? Read(int pid) => pid switch
        {
            1 => ("coordboard-clie", above.Length > 0 ? 2 : 0),
            _ when pid - 2 < above.Length => (above[pid - 2], pid - 1 < above.Length ? pid + 1 : 0),
            _ => null,
        };

        KeyringSession.EndsWith(1, Read).ShouldBe(ends);
    }

    [Fact]
    public void Keyring_session_reads_the_name_and_the_parent_of_a_process()
    {
        KeyringSession.Parse(["Name:\tdbus-run-sessio", "Umask:\t0022", "Pid:\t12", "PPid:\t7"]).ShouldBe(("dbus-run-sessio", 7));
        KeyringSession.Parse(["Name:\tx"]).ShouldBeNull();
    }

    [Fact]
    public async Task ClientUpdate_refuses_a_sha_mismatch_and_removes_the_download()
    {
        var feed = new FakeFeed(Zip((ClientBuilds.ExeName, "new build")), sha: new string('0', 64));
        var launcher = new FakeLauncher();
        var r = await Updater(feed, launcher).UpdateAsync();

        r.Outcome.ShouldBe(ClientUpdateResults.Failed);
        r.Detail.ShouldContain("SHA-256");
        feed.Downloads.ShouldBe(1);
        Directory.GetFiles(_temp).ShouldBeEmpty("the refused download is deleted");
        Directory.GetDirectories(Path.GetDirectoryName(_running)!).ShouldBe([_running], "nothing is unpacked");
        launcher.Helpers.ShouldBeEmpty();
        launcher.Stops.ShouldBe(0);
    }

    [Fact]
    public async Task ClientUpdate_refuses_a_size_mismatch()
    {
        var zip = Zip((ClientBuilds.ExeName, "new build"));
        var feed = new FakeFeed(zip, size: zip.Length + 1);
        var r = await Updater(feed, new FakeLauncher()).UpdateAsync();

        r.Outcome.ShouldBe(ClientUpdateResults.Failed);
        r.Detail.ShouldContain("size");
        Directory.GetFiles(_temp).ShouldBeEmpty();
    }

    [Fact]
    public async Task ClientUpdate_unpacks_into_a_new_sibling_folder_starts_the_helper_and_stops_the_client()
    {
        var feed = new FakeFeed(Zip((ClientBuilds.ExeName, "new build"), ("wwwroot/index.html", "<html>")));
        var launcher = new FakeLauncher();
        var updater = Updater(feed, launcher);
        var r = await updater.UpdateAsync();

        r.Outcome.ShouldBe(ClientUpdateResults.Updating, r.Detail);
        var newDir = Path.Combine(Path.GetDirectoryName(_running)!, "coordboard-cb-client-bbbbbbb");
        r.NewDir.ShouldBe(newDir);
        File.ReadAllText(ClientBuilds.ExeIn(newDir)).ShouldBe("new build");
        File.Exists(Path.Combine(newDir, "wwwroot", "index.html")).ShouldBeTrue();
        File.ReadAllText(ClientBuilds.ExeIn(_running)).ShouldBe("old build", "the running folder is never written");
        Directory.GetFiles(_temp).ShouldBeEmpty();

        var (exe, args, _) = launcher.Helpers.ShouldHaveSingleItem();
        exe.ShouldBe(ClientBuilds.ExeIn(newDir));
        var parsed = UpdateApplyArgs.Parse(args.Skip(1).ToList()).ShouldNotBeNull();
        args[0].ShouldBe(UpdateApplier.HelperCommand);
        parsed.OldDir.ShouldBe(_running);
        parsed.NewDir.ShouldBe(newDir);
        parsed.OldPid.ShouldBe(4242);
        parsed.Port.ShouldBe(7788);
        parsed.PointerPath.ShouldBe(_pointer);
        parsed.ClientArgs.ShouldBe(["--config", "C:/cfg/client.json"]);
        parsed.To.ShouldBe(Next);
        launcher.Stops.ShouldBe(1);
        updater.IsUpdating.ShouldBeTrue("stays busy while the client stops");
        (await updater.UpdateAsync()).Outcome.ShouldBe(ClientUpdateResults.Busy);
    }

    [Fact]
    public async Task ClientUpdate_never_reuses_an_existing_folder()
    {
        var taken = Path.Combine(Path.GetDirectoryName(_running)!, "coordboard-cb-client-bbbbbbb");
        Directory.CreateDirectory(taken);
        File.WriteAllText(Path.Combine(taken, "keep.txt"), "keep");
        var r = await Updater(new FakeFeed(Zip((ClientBuilds.ExeName, "new build"))), new FakeLauncher()).UpdateAsync();

        r.NewDir.ShouldBe(taken + "-2");
        File.ReadAllText(Path.Combine(taken, "keep.txt")).ShouldBe("keep");
    }

    [Fact]
    public void ClientUpdate_unpack_refuses_path_traversal_and_writes_nothing()
    {
        var zip = Path.Combine(_temp, "evil.zip");
        File.WriteAllBytes(zip, Zip((ClientBuilds.ExeName, "x"), ("../escaped.txt", "evil")));
        var target = Path.Combine(_root, "builds", "coordboard-cb-client-ccccccc");

        Should.Throw<InvalidDataException>(() => ClientUpdater.Unpack(zip, target, _running));
        Directory.Exists(target).ShouldBeFalse();
        File.Exists(Path.Combine(_root, "builds", "escaped.txt")).ShouldBeFalse();
        Directory.GetDirectories(Path.Combine(_root, "builds")).ShouldBe([_running], "no partial folder is left");
    }

    [Fact]
    public void ClientUpdate_unpack_never_writes_into_the_running_folder()
    {
        var zip = Path.Combine(_temp, "ok.zip");
        File.WriteAllBytes(zip, Zip((ClientBuilds.ExeName, "x")));

        Should.Throw<InvalidOperationException>(() => ClientUpdater.Unpack(zip, _running, _running));
        Should.Throw<InvalidOperationException>(() => ClientUpdater.Unpack(zip, Path.Combine(_running, "sub"), _running));
        File.ReadAllText(ClientBuilds.ExeIn(_running)).ShouldBe("old build");
    }

    [Fact]
    public void ClientUpdate_unpack_strips_one_top_folder_and_needs_the_exe()
    {
        var zip = Path.Combine(_temp, "nested.zip");
        File.WriteAllBytes(zip, Zip(($"publish/{ClientBuilds.ExeName}", "x"), ("publish/a.dll", "y")));
        var target = Path.Combine(_root, "builds", "n1");
        ClientUpdater.Unpack(zip, target, _running);
        File.Exists(ClientBuilds.ExeIn(target)).ShouldBeTrue();

        var noExe = Path.Combine(_temp, "noexe.zip");
        File.WriteAllBytes(noExe, Zip(("a.dll", "y")));
        Should.Throw<InvalidDataException>(() => ClientUpdater.Unpack(noExe, Path.Combine(_root, "builds", "n2"), _running));
    }

    // ---- update-apply ----

    [Fact]
    public async Task ClientUpdate_apply_switches_the_pointer_and_starts_the_new_build()
    {
        var a = ApplyArgs();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-08T10:00:00Z"));
        var processes = new FakeUpdateProcesses();
        var probe = new FakeProbe(null, null, "10.0.0+bbbbbbb");
        var applier = new UpdateApplier(processes, probe, clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; });

        var outcome = await applier.ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.Updated);
        outcome.Reason.ShouldBeNull();
        processes.Started.ShouldHaveSingleItem().Exe.ShouldBe(ClientBuilds.ExeIn(a.NewDir));
        processes.Started[0].Args.ShouldBe(a.ClientArgs);
        processes.Started[0].WorkDir.ShouldBe(a.WorkDir);
        processes.Killed.ShouldBeEmpty();
        var p = ClientBuilds.Read(_pointer).ShouldNotBeNull();
        p.Active.ShouldBe(a.NewDir);
        p.Previous.ShouldBe(a.OldDir);
        p.LastUpdate.ShouldNotBeNull().Outcome.ShouldBe(ClientUpdateOutcomes.Updated);
        p.LastUpdate.Reported.ShouldBeFalse();
    }

    [Fact]
    public async Task ClientUpdate_apply_rolls_back_when_the_new_build_does_not_answer()
    {
        var a = ApplyArgs();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-08T10:00:00Z"));
        var processes = new FakeUpdateProcesses();
        var applier = new UpdateApplier(processes, new FakeProbe(), clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; });

        var outcome = await applier.ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
        outcome.Reason.ShouldNotBeNull().ShouldContain("did not answer");
        clock.GetUtcNow().ShouldBeGreaterThanOrEqualTo(DateTimeOffset.Parse("2026-12-08T10:01:30Z"));
        processes.Killed.ShouldBe([100]);
        processes.Started.Select(s => s.Exe).ShouldBe([ClientBuilds.ExeIn(a.NewDir), ClientBuilds.ExeIn(a.OldDir)]);
        processes.Started[1].Args.ShouldBe(a.ClientArgs);
        var p = ClientBuilds.Read(_pointer).ShouldNotBeNull();
        p.Active.ShouldBe(a.OldDir);
        p.LastUpdate.ShouldNotBeNull().Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
    }

    [Fact]
    public async Task ClientUpdate_apply_rolls_back_at_once_when_the_new_build_exits()
    {
        var a = ApplyArgs();
        var clock = new FakeTimeProvider();
        var processes = new FakeUpdateProcesses { NewExits = true };
        var outcome = await new UpdateApplier(processes, new FakeProbe(), clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; }).ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
        outcome.Reason.ShouldNotBeNull().ShouldContain("stopped right after it started");
        ClientBuilds.Read(_pointer)!.Active.ShouldBe(a.OldDir);
    }

    [Fact]
    public async Task ClientUpdate_apply_rollback_restores_the_pre_update_client_json()
    {
        // CB-2086: the new build migrated client.json (added an agent, new fields) and then did not answer;
        // the rolled-back old build must get its own config back, byte for byte, or homing breaks.
        var config = Path.Combine(Path.GetDirectoryName(_pointer)!, "client.json");
        File.WriteAllText(config, "{\"agents\":{\"muse-builder\":{}}}");
        var a = ApplyArgs();
        var clock = new FakeTimeProvider();
        var processes = new FakeUpdateProcesses
        {
            OnStart = exe =>
            {
                if (exe == ClientBuilds.ExeIn(a.NewDir)) File.WriteAllText(config, "{\"agents\":{\"muse-builder\":{},\"muse\":{}},\"agentWorkRoots\":[]}");
            },
        };
        var outcome = await new UpdateApplier(processes, new FakeProbe(), clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; }).ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
        File.ReadAllText(config).ShouldBe("{\"agents\":{\"muse-builder\":{}}}", "rollback restores the pre-update config");
        File.Exists(config + ".pre-update").ShouldBeFalse("the snapshot is removed after it was restored");
        processes.WaitedFor.ShouldBe([4242, 100], "the new build is waited for after the kill, before the old build restarts into its port/device");
    }

    [Fact]
    public async Task ClientUpdate_apply_success_keeps_the_new_builds_client_json()
    {
        var config = Path.Combine(Path.GetDirectoryName(_pointer)!, "client.json");
        File.WriteAllText(config, "{\"v\":1}");
        var a = ApplyArgs();
        var clock = new FakeTimeProvider();
        var processes = new FakeUpdateProcesses { OnStart = _ => File.WriteAllText(config, "{\"v\":2}") };
        var outcome = await new UpdateApplier(processes, new FakeProbe("10.0.0+bbbbbbb"), clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; }).ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.Updated);
        File.ReadAllText(config).ShouldBe("{\"v\":2}");
        File.Exists(config + ".pre-update").ShouldBeFalse("a successful update does not leave the snapshot behind");
    }

    [Fact]
    public async Task ClientUpdate_apply_changes_nothing_when_the_old_client_does_not_stop()
    {
        var a = ApplyArgs();
        var processes = new FakeUpdateProcesses { OldStops = false };
        var outcome = await new UpdateApplier(processes, new FakeProbe(), new FakeTimeProvider()).ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
        processes.Started.ShouldBeEmpty();
        ClientBuilds.Read(_pointer)!.Active.ShouldBe(a.OldDir);
    }

    [Fact]
    public async Task ClientUpdate_apply_hands_the_new_build_a_one_time_readiness_token()
    {
        // CB-2086: the probe authenticates to the new build with a one-time nonce (no keyring, no CLI secret).
        var a = ApplyArgs();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-08T10:00:00Z"));
        UpdateReady.Acknowledge(_pointer, "an-older-build", 7).ShouldBeTrue();
        string? seenFile = null;
        var seenAck = true;
        var processes = new FakeUpdateProcesses
        {
            OnStart = _ =>
            {
                seenFile = File.Exists(UpdateReady.PathFor(_pointer)) ? File.ReadAllText(UpdateReady.PathFor(_pointer)) : null;
                seenAck = File.Exists(UpdateReady.AckPathFor(_pointer));
            },
        };
        var probe = new FakeProbe("10.0.0+bbbbbbb");

        var outcome = await new UpdateApplier(processes, probe, clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; }).ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.Updated);
        var token = probe.Tokens.ShouldHaveSingleItem();
        token.ShouldNotBeNullOrWhiteSpace();
        seenFile.ShouldBe(token, "the token file is present while the new build starts");
        seenAck.ShouldBeFalse("a stale acknowledgement from an earlier attempt is removed before the start");
        File.Exists(UpdateReady.PathFor(_pointer)).ShouldBeFalse("the helper removes the token after the wait");
        File.Exists(UpdateReady.AckPathFor(_pointer)).ShouldBeFalse("the helper removes the acknowledgement after the wait");
    }

    [Fact]
    public async Task ClientUpdate_apply_uses_the_file_ack_when_the_http_probe_fails()
    {
        // CB-2086: some sandboxes refuse the helper's direct loopback TCP connection. The new build writes its version
        // and pid in a file beside the token once it is listening, and the helper reads that without opening a socket.
        var port = FreePort();
        var a = ApplyArgs(port);
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-08T10:00:00Z"));
        (await new LocalClientProbe().VersionAsync(port, "the-nonce", _pointer, CancellationToken.None))
            .ShouldBeNull("the HTTP fallback cannot reach the closed loopback port");
        var processes = new FakeUpdateProcesses
        {
            OnStart = exe =>
            {
                if (exe == ClientBuilds.ExeIn(a.NewDir))
                {
                    UpdateReady.Acknowledge(_pointer, Next, 100).ShouldBeTrue();
                }
            },
        };
        var problems = new List<string>();
        var probe = new LocalClientProbe(problems.Add);

        var outcome = await new UpdateApplier(processes, probe, clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; }).ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.Updated);
        problems.ShouldBeEmpty("the file acknowledgement is read first; the HTTP probe is never tried");
        File.Exists(UpdateReady.AckPathFor(_pointer)).ShouldBeFalse("the helper removes the acknowledgement after the wait");
    }

    [Fact]
    public async Task ClientUpdate_apply_rollback_removes_the_readiness_token()
    {
        var a = ApplyArgs();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-08T10:00:00Z"));
        var processes = new FakeUpdateProcesses();
        var probe = new FakeProbe();

        var outcome = await new UpdateApplier(processes, probe, clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; }).ApplyAsync(a);

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
        probe.Tokens.ShouldNotBeEmpty();
        probe.Tokens.ShouldAllBe(t => !string.IsNullOrWhiteSpace(t));
        probe.Tokens.Distinct().Count().ShouldBe(1, "one token for the attempt");
        File.Exists(UpdateReady.PathFor(_pointer)).ShouldBeFalse("no token is left behind after a rollback");
    }

    [Fact]
    public void ClientUpdate_readiness_token_is_taken_once_and_removed()
    {
        var config = Path.Combine(Path.GetDirectoryName(_pointer)!, "client.json");
        var issued = UpdateReady.Issue(_pointer).ShouldNotBeNull();
        UpdateReady.PathFor(_pointer).ShouldBe(UpdateReady.PathFor(config));
        File.Exists(UpdateReady.PathFor(_pointer)).ShouldBeTrue();
        if (!OperatingSystem.IsWindows())
        {
            (File.GetUnixFileMode(UpdateReady.PathFor(_pointer)) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)).ShouldBe(UnixFileMode.None);
        }

        UpdateReady.Take(config).ShouldBe(issued);
        File.Exists(UpdateReady.PathFor(_pointer)).ShouldBeFalse("the new build consumes the token");
        UpdateReady.Take(config).ShouldBeNull("a second start finds no token");
        UpdateReady.Matches(issued, issued).ShouldBeTrue();
        UpdateReady.Matches(issued, issued[..^1]).ShouldBeFalse();
        UpdateReady.Matches(null, issued).ShouldBeFalse();

        UpdateReady.ReadAck(config).ShouldBeNull();
        UpdateReady.Acknowledge(config, Next, 4242).ShouldBeTrue();
        var ack = UpdateReady.ReadAck(config).ShouldNotBeNull();
        ack.Version.ShouldBe(Next);
        ack.Pid.ShouldBe(4242);
        if (!OperatingSystem.IsWindows())
        {
            (File.GetUnixFileMode(UpdateReady.AckPathFor(config)) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)).ShouldBe(UnixFileMode.None);
        }

        File.WriteAllText(UpdateReady.AckPathFor(config), "{ not json");
        UpdateReady.ReadAck(config).ShouldBeNull("a malformed acknowledgement reads as none");
        UpdateReady.Discard(_pointer);
        File.Exists(UpdateReady.AckPathFor(config)).ShouldBeFalse("cleanup removes the acknowledgement");
    }

    [Fact]
    public void ClientUpdate_dotnet_root_is_the_folder_holding_shared()
    {
        var dotnet = Path.GetFullPath(Path.Combine(_root, "dotnet"));
        var runtime = Path.Combine(dotnet, "shared", "Microsoft.NETCore.App", "11.0.1");
        Directory.CreateDirectory(runtime);

        SystemUpdateProcesses.DotnetRootFor(runtime + Path.DirectorySeparatorChar).ShouldBe(dotnet);
        SystemUpdateProcesses.DotnetRootFor(Path.Combine(_root, "self-contained-build")).ShouldBeNull();
    }

    [Fact]
    public void ClientUpdate_local_probe_never_uses_an_inherited_proxy()
    {
        using var handler = LocalClientProbe.LoopbackHandler();
        handler.UseProxy.ShouldBeFalse();
    }

    // ---- CB-3446: the old client comes back from a .NET tool too, or somebody is told what to type ----

    [Fact]
    public void CB3446_a_tools_build_is_started_by_the_command_beside_its_store()
    {
        var (tool, command) = Tool();
        ClientBuilds.StartFileIn(_running, File.Exists).ShouldBe(ClientBuilds.ExeIn(_running));
        ClientBuilds.StartFileIn(tool, File.Exists).ShouldBe(command);
        ClientBuilds.TrampolineTarget(new ClientBuildPointer(tool, null, null), _running, disabled: false, File.Exists).ShouldBe(command);

        ClientBuilds.StartFileIn(tool + "-removed", File.Exists).ShouldBeNull("the command may start another version by now");
        File.Delete(command);
        ClientBuilds.StartFileIn(tool, File.Exists).ShouldBeNull();
    }

    [Fact]
    public async Task CB3446_after_a_failed_update_the_old_client_of_a_tool_installation_runs_again()
    {
        var (tool, command) = Tool();
        var a = ApplyArgs() with { OldDir = tool, ClientArgs = ["serve"] };
        var reports = 0;
        // The old client reads the outcome as it starts, tells the board and marks it: that must stay so.
        var processes = new FakeUpdateProcesses { NewExits = true, OnStart = exe => { if (exe == command) ClientBuilds.MarkReported(_pointer); } };

        var outcome = await Apply(a, processes, TextWriter.Null, () => reports++);

        processes.Started.Select(s => s.Exe).ShouldBe([ClientBuilds.ExeIn(a.NewDir), command]);
        processes.Started[1].Args.ShouldBe(["serve"]);
        outcome.Reason.ShouldBe("the new build stopped right after it started");
        var p = ClientBuilds.Read(_pointer).ShouldNotBeNull();
        p.Active.ShouldBe(tool);
        p.LastUpdate.ShouldNotBeNull().Reported.ShouldBeTrue("the board is told once");
        reports.ShouldBe(0, "the client that runs again reports");
    }

    [Theory]
    [InlineData(true, "its start file is missing")]
    [InlineData(false, "it stopped right after it started")]
    public async Task CB3446_when_the_old_client_does_not_run_again_the_log_the_reason_and_the_board_have_the_command(bool missing, string why)
    {
        var (tool, command) = Tool();
        if (missing) File.Delete(command);
        var a = ApplyArgs() with { OldDir = tool, ClientArgs = ["serve", "--port", "7799"] };
        var log = new StringWriter();
        string? told = null;
        var processes = new FakeUpdateProcesses { NewExits = true, OldExits = true };

        var outcome = await Apply(a, processes, log, () => told = ClientBuilds.Read(_pointer)?.LastUpdate?.Reason);

        processes.Started.Count.ShouldBe(missing ? 1 : 2);
        var typed = (missing ? "coordboard-client" : Coordboard.Client.Doctor.AppProcesses.JoinArgs([command])) + " serve --port 7799";
        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
        outcome.Reason.ShouldNotBeNull().ShouldStartWith($"the new build stopped right after it started; the previous build did not start again either: {why}. Start it by hand: ");
        outcome.Reason.ShouldEndWith(BuildTrial.WithoutHome(typed));
        ClientBuilds.Read(_pointer)!.LastUpdate!.Reason.ShouldBe(outcome.Reason, "the page shows this one");
        told.ShouldBe(outcome.Reason, "no client runs, so the helper tells the board");
        log.ToString().ShouldContain($"no client runs now; start it by hand: {typed}");
    }

    [Fact]
    public async Task CB3446_a_board_that_can_not_be_told_leaves_the_reason_for_the_next_client()
    {
        var log = new StringWriter();
        var outcome = await Apply(ApplyArgs(), new FakeUpdateProcesses { NewExits = true, OldExits = true }, log, () => throw new HttpRequestException("no network"));

        outcome.Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
        ClientBuilds.Read(_pointer)!.LastUpdate!.Reported.ShouldBeFalse();
        log.ToString().ShouldContain("the board was not told (no network)");
    }

    [Fact]
    public void CB3446_the_command_names_no_home_folder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.SkipWhen(home.Length <= 3, "no home folder here");
        BuildTrial.WithoutHome(Path.Combine(home, ".dotnet", "tools", "coordboard-client") + " serve")
            .ShouldBe(Path.Combine("~", ".dotnet", "tools", "coordboard-client") + " serve");
    }

    private static Task<ClientUpdateOutcome> Apply(UpdateApplyArgs a, FakeUpdateProcesses processes, TextWriter log, Action report)
    {
        var clock = new FakeTimeProvider();
        return new UpdateApplier(processes, new FakeProbe(), clock, (d, _) => { clock.Advance(d); return Task.CompletedTask; }, log,
            _ => { report(); return Task.CompletedTask; }).ApplyAsync(a, TestContext.Current.CancellationToken);
    }

    /// <summary>The folders <c>dotnet tool install</c> makes: the build with only its dll, and the command that starts it.</summary>
    private (string Dir, string Command) Tool()
    {
        var tools = Path.Combine(_root, "tools");
        var dir = Path.Combine(tools, ".store", "coordboard-client", "1.2.0", "coordboard-client", "1.2.0", "tools", "net11.0", "any");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "coordboard-client.dll"), "old build");
        File.WriteAllText(ClientBuilds.ExeIn(tools), "command");
        return (dir, ClientBuilds.ExeIn(tools));
    }

    // ---- reported once ----

    [Fact]
    public async Task ClientUpdate_outcome_is_reported_to_the_board_once()
    {
        ClientBuilds.Write(_pointer, new ClientBuildPointer(_running, null,
            new ClientUpdateOutcome(Current, Next, ClientUpdateOutcomes.RolledBack, "the new build did not answer", DateTimeOffset.UtcNow)));
        var api = new FakeServerApi();
        var device = Guid.NewGuid();
        var config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = device });

        (await ClientUpdateReporter.ReportOnceAsync(_pointer, api, new FakeDeviceTokens(), config, null, CancellationToken.None)).ShouldBeTrue();
        (await ClientUpdateReporter.ReportOnceAsync(_pointer, api, new FakeDeviceTokens(), config, null, CancellationToken.None)).ShouldBeTrue();

        var (project, dev, action) = api.ClientActions.ShouldHaveSingleItem();
        project.ShouldBe("BIM");
        dev.ShouldBe(device);
        action.Action.ShouldBe(ClientUpdateReporter.Action);
        action.Ok.ShouldBeFalse();
        action.Reason.ShouldBe("the new build did not answer");
        action.Result.ShouldContain("rolled back");
        ClientBuilds.Read(_pointer)!.LastUpdate!.Reported.ShouldBeTrue();
    }

    [Fact]
    public async Task ClientUpdate_outcome_waits_for_a_connected_project()
    {
        ClientBuilds.Write(_pointer, new ClientBuildPointer(_running, null,
            new ClientUpdateOutcome(Current, Next, ClientUpdateOutcomes.Updated, null, DateTimeOffset.UtcNow)));
        var api = new FakeServerApi();
        (await ClientUpdateReporter.ReportOnceAsync(_pointer, api, new FakeDeviceTokens(), new ConfigStore(null, new ClientConfig()), null, CancellationToken.None))
            .ShouldBeFalse();
        api.ClientActions.ShouldBeEmpty();
        ClientBuilds.Read(_pointer)!.LastUpdate!.Reported.ShouldBeFalse();
    }

    // ---- CB-2684: the new build is tried before the running client stops ----

    [Fact]
    public async Task CB2684_a_build_that_does_not_run_leaves_the_client_running_and_says_why()
    {
        ClientBuilds.Write(_pointer, new ClientBuildPointer(_running, "C:/builds/older", null));
        var stopsAtTrial = -1;
        FakeLauncher launcher = null!;
        launcher = new FakeLauncher
        {
            Trial = (exe, version, _) =>
            {
                stopsAtTrial = launcher.Stops + launcher.Helpers.Count;
                File.Exists(exe).ShouldBeTrue();
                version.ShouldBe(Next);
                return Task.FromResult<string?>("it ended with exit code 131");
            },
        };
        var updater = Updater(new FakeFeed(Zip((ClientBuilds.ExeName, "new build"))), launcher);

        var r = await updater.UpdateAsync();

        stopsAtTrial.ShouldBe(0);
        r.Outcome.ShouldBe(ClientUpdateResults.Failed);
        r.Detail.ShouldContain("exit code 131");
        launcher.Helpers.ShouldBeEmpty();
        launcher.Stops.ShouldBe(0);
        updater.IsUpdating.ShouldBeFalse("the next try is allowed");
        Directory.GetDirectories(Path.GetDirectoryName(_running)!).ShouldBe([_running]);
        var pointer = ClientBuilds.Read(_pointer)!;
        pointer.Active.ShouldBe(_running);
        pointer.Previous.ShouldBe("C:/builds/older");
        pointer.LastUpdate!.Outcome.ShouldBe(ClientUpdateOutcomes.RolledBack);
        pointer.LastUpdate.Reported.ShouldBeFalse();
        pointer.LastUpdate.Reason!.ShouldContain("exit code 131");
    }

    [Fact]
    public async Task CB2684_an_update_cancelled_during_the_trial_leaves_no_folder()
    {
        using var stop = new CancellationTokenSource();
        var launcher = new FakeLauncher
        {
            Trial = async (_, _, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return null;
            },
        };
        await Should.ThrowAsync<OperationCanceledException>(() => Updater(new FakeFeed(Zip((ClientBuilds.ExeName, "new build"))), launcher).UpdateAsync(stop.Token));

        Directory.GetDirectories(Path.GetDirectoryName(_running)!).ShouldBe([_running]);
        launcher.Stops.ShouldBe(0);
    }

    [Fact]
    public async Task CB2684_the_running_client_reports_a_refused_build_without_a_restart()
    {
        var api = new FakeServerApi();
        var file = Path.Combine(Path.GetDirectoryName(_pointer)!, "client.json");
        var config = new ConfigStore(file, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        var clock = new CountingClock();
        using var reporter = new ClientUpdateReporter(api, new FakeDeviceTokens(), config, clock);
        await reporter.StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 500 && clock.Timers == 0; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        clock.Timers.ShouldBeGreaterThan(0, "the first look is over, with nothing to report, and the reporter waits for the next one");

        var launcher = new FakeLauncher { Trial = (_, _, _) => Task.FromResult<string?>("it did not say its version") };
        await Updater(new FakeFeed(Zip((ClientBuilds.ExeName, "new build"))), launcher).UpdateAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 200 && api.ClientActions.Count == 0; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        api.ClientActions.ShouldHaveSingleItem().Item3.Reason!.ShouldContain("did not say its version");
        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        api.ClientActions.Count.ShouldBe(1);
        await reporter.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CB3069_an_outcome_the_board_did_not_answer_for_is_reported_later()
    {
        var api = new FakeServerApi { ClientActionFailure = n => n == 1 ? new TaskCanceledException("no answer") : null };
        var file = Path.Combine(Path.GetDirectoryName(_pointer)!, "client.json");
        var config = new ConfigStore(file, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        var launcher = new FakeLauncher { Trial = (_, _, _) => Task.FromResult<string?>("it did not say its version") };
        await Updater(new FakeFeed(Zip((ClientBuilds.ExeName, "new build"))), launcher).UpdateAsync(TestContext.Current.CancellationToken);
        var clock = new CountingClock();
        using var reporter = new ClientUpdateReporter(api, new FakeDeviceTokens(), config, clock);

        await reporter.StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 200 && api.ClientActions.Count == 0; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        api.ClientActionCalls.Count.ShouldBe(2);
        api.ClientActions.ShouldHaveSingleItem();
        reporter.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await reporter.StopAsync(CancellationToken.None);
    }

    /// <summary>Counts the waits started on it.</summary>
    private sealed class CountingClock : Microsoft.Extensions.Time.Testing.FakeTimeProvider
    {
        private int _timers;
        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    [Theory]
    [InlineData("good", null)]
    [InlineData("crash", "it ended with exit code 131 (no runtime in <new build>)")]
    [InlineData("home", "it ended with exit code 150 (.NET location: ~")]
    [InlineData("other", "it answered with version 10.0.0+ccccccc, not ")]
    [InlineData("silent", "it did not say its version")]
    [InlineData("hang", "it did not answer within 2 seconds")]
    public async Task CB2684_trial_runs_the_new_build_for_real(string build, string? expected)
    {
        var exe = Script(build);
        var limit = build == "hang" ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(60);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var reason = await BuildTrial.RunAsync(exe, Next, limit, TestContext.Current.CancellationToken);

        if (expected is null) reason.ShouldBeNull();
        else reason.ShouldNotBeNull().ShouldStartWith(expected);
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task CB2684_trial_of_a_damaged_file_says_it_could_not_be_started()
    {
        var exe = Path.Combine(_root, "damaged.exe");
        await File.WriteAllBytesAsync(exe, [0x4d, 0x5a, 0, 1, 2, 3], TestContext.Current.CancellationToken);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var reason = (await BuildTrial.RunAsync(exe, Next, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldNotBeNull();
        reason.ShouldStartWith("it could not be started (");
        reason.ShouldNotContain(_root, Case.Insensitive, "the reason goes to the board: no home folder in it");
    }

    /// <summary>A stand-in for a new build: a shell script, or a batch file on Windows. It answers only <c>--version</c>.</summary>
    private string Script(string build)
    {
        var windows = OperatingSystem.IsWindows();
        var body = (build, windows) switch
        {
            ("good", true) => $"if \"%1\"==\"--version\" echo {Next}",
            ("good", false) => $"[ \"$1\" = --version ] && [ \"${ClientBuilds.NoTrampolineVariable}\" = 1 ] && echo '{Next}'",
            ("crash", true) => "echo no runtime in %CD% 1>&2\r\nexit /b 131",
            ("crash", false) => "echo no runtime in $(pwd) >&2; exit 131",
            ("home", true) => "echo .NET location: %USERPROFILE%\\.dotnet 1>&2\r\nexit /b 150",
            ("home", false) => "echo .NET location: $HOME/.dotnet >&2; exit 150",
            ("other", _) => "echo 10.0.0+ccccccc",
            ("hang", true) => "ping -n 60 127.0.0.1 >nul",
            ("hang", false) => "sleep 60",
            _ => windows ? "exit /b 0" : "exit 0",
        };
        var file = Path.Combine(_root, windows ? "build.cmd" : "build.sh");
        File.WriteAllText(file, windows ? $"@echo off\r\n{body}\r\n" : $"#!/bin/sh\n{body}\n");
        if (!windows) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    // ---- helpers ----

    private UpdateApplyArgs ApplyArgs(int port = 7788)
    {
        var newDir = Path.Combine(_root, "builds", "coordboard-cb-client-bbbbbbb");
        ClientBuilds.Write(_pointer, new ClientBuildPointer(_running, null, null));
        return new UpdateApplyArgs(_running, newDir, 4242, _root, port, _pointer, Current, Next, ["--config", "C:/cfg/client.json"]);
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private ClientUpdater Updater(FakeFeed feed, FakeLauncher launcher, string? cannotBeFollowed = null) =>
        new(feed, launcher, new ClientUpdateContext(_running, Current, 4242, ["--config", "C:/cfg/client.json"], _root, 7788, _pointer, _temp)
        {
            CannotBeFollowed = cannotBeFollowed,
        });

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var w = new StreamWriter(archive.CreateEntry(name).Open());
                w.Write(text);
            }
        }

        return ms.ToArray();
    }

    private sealed class FakeFeed(byte[]? zip, string version = Next, string? sha = null, long? size = null) : IClientBuildFeed
    {
        public int Downloads;

        public Task<ClientBuildManifest?> LatestAsync(CancellationToken ct) => Task.FromResult(zip is null
            ? null
            : new ClientBuildManifest(version, "coordboard-client-win-x64.zip", size ?? zip.Length, sha ?? Convert.ToHexStringLower(SHA256.HashData(zip)), "win-x64"));

        public async Task DownloadAsync(ClientBuildManifest build, Stream destination, CancellationToken ct)
        {
            Downloads++;
            await destination.WriteAsync(zip!, ct);
        }
    }

    private sealed class FakeLauncher : IUpdateLauncher
    {
        public List<(string Exe, IReadOnlyList<string> Args, string WorkDir)> Helpers { get; } = [];
        public int Stops;

        /// <summary>What the trial of the new build answers (null: it runs).</summary>
        public Func<string, string, CancellationToken, Task<string?>> Trial { get; init; } = (_, _, _) => Task.FromResult<string?>(null);

        public Task<string?> TryBuildAsync(string exe, string version, CancellationToken ct) => Trial(exe, version, ct);

        public void StartHelper(string exe, IReadOnlyList<string> args, string workDir) => Helpers.Add((exe, args, workDir));

        public void StopClient() => Stops++;
    }

    private sealed class FakeUpdateProcesses : IUpdateProcesses
    {
        private int _next = 100;
        public bool OldStops { get; init; } = true;
        public bool NewExits { get; init; }

        /// <summary>CB-3446: the build started after a rollback ends at once too.</summary>
        public bool OldExits { get; init; }
        public Action<string>? OnStart { get; init; }
        public List<int> WaitedFor { get; } = [];
        public List<(string Exe, IReadOnlyList<string> Args, string WorkDir)> Started { get; } = [];
        public List<int> Killed { get; } = [];

        public Task<bool> WaitForExitAsync(int pid, TimeSpan timeout, CancellationToken ct)
        {
            WaitedFor.Add(pid);
            return Task.FromResult(OldStops);
        }

        public int StartVisible(string exe, IReadOnlyList<string> args, string workDir)
        {
            Started.Add((exe, args, workDir));
            OnStart?.Invoke(exe);
            return _next++;
        }

        public bool IsRunning(int pid) => pid == 100 ? !NewExits : !OldExits;

        public void Kill(int pid) => Killed.Add(pid);
    }

    private sealed class FakeProbe(params string?[] answers) : IClientProbe
    {
        private int _i;
        public List<string?> Tokens { get; } = [];

        public Task<string?> VersionAsync(int port, string? readyToken, string? readyPath, CancellationToken ct)
        {
            Tokens.Add(readyToken);
            return Task.FromResult(answers.Length == 0 ? null : answers[Math.Min(_i++, answers.Length - 1)]);
        }
    }
}
