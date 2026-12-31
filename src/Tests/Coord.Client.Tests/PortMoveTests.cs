using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Setup;
using Coordboard.Client.Update;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3462: the port in client.json changed while the client ran (amro-G3, 26 Dec: 7788 to 7784). Every command then looked
/// for the client on the new number, where nothing listened, and a Claude Code window opened from the board showed only
/// "connection timed out after 30000ms".
/// </summary>
public sealed class PortMoveTests : IDisposable
{
    private const string Agent = "kilo-dev";
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{}}}""";

    private readonly string _dir = Directory.CreateTempSubdirectory("cb3462-").FullName;

    private string ConfigPath => Path.Combine(_dir, "client.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // temp is cleaned by the system
        }
    }

    private ConfigStore ConfigWithPort(int port)
    {
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new { port }));
        return new ConfigStore(ConfigPath);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // ───────────── where the commands look ─────────────

    [Fact]
    public void A_command_finds_the_running_client_on_the_port_it_listens_on_not_the_one_in_client_json()
    {
        var config = ConfigWithPort(7784); // changed while the client ran
        using var running = ClientInstanceLock.TryAcquire(ConfigPath, TimeSpan.Zero)!;
        ListeningPort.Write(ConfigPath, 7788, Environment.ProcessId, DateTimeOffset.UtcNow).ShouldBeNull();

        config.LocalPort.ShouldBe(7788);
        config.Current.Port.ShouldBe(7784, "the saved number is the one the next start takes");
    }

    [Fact]
    public void An_entry_of_a_client_that_has_ended_does_no_harm()
    {
        var config = ConfigWithPort(7784);
        ListeningPort.Write(ConfigPath, 7788, 999_999, DateTimeOffset.UtcNow).ShouldBeNull(); // crashed: never cleared, lock free

        ClientInstanceLock.IsHeld(ConfigPath).ShouldBeFalse();
        config.LocalPort.ShouldBe(7784);
        ListeningPort.ReadFile(ConfigPath)!.Port.ShouldBe(7788, "still readable, for the reason that names the other port");
    }

    [Fact]
    public void Without_a_running_client_the_port_of_client_json_counts()
    {
        ConfigWithPort(7790).LocalPort.ShouldBe(7790);
        new ConfigStore(null, new ClientConfig { Port = 7791 }).LocalPort.ShouldBe(7791);
    }

    [Fact]
    public void A_broken_entry_is_ignored()
    {
        var config = ConfigWithPort(7784);
        using var running = ClientInstanceLock.TryAcquire(ConfigPath, TimeSpan.Zero)!;
        File.WriteAllText(ListeningPort.PathFor(ConfigPath), "{ not json");
        config.LocalPort.ShouldBe(7784);

        File.WriteAllText(ListeningPort.PathFor(ConfigPath), """{"port":0,"pid":1,"since":"2026-12-26T20:00:00Z"}""");
        config.LocalPort.ShouldBe(7784);
    }

    [Fact]
    public void The_lock_is_seen_as_held_only_while_a_client_holds_it_and_looking_does_not_take_it()
    {
        ClientInstanceLock.IsHeld(ConfigPath).ShouldBeFalse("no lock file yet");
        var running = ClientInstanceLock.TryAcquire(ConfigPath, TimeSpan.Zero)!;
        ClientInstanceLock.IsHeld(ConfigPath).ShouldBeTrue();
        ClientInstanceLock.IsHeld(ConfigPath).ShouldBeTrue("asking twice changes nothing");
        running.Dispose();
        ClientInstanceLock.IsHeld(ConfigPath).ShouldBeFalse();
        using var next = ClientInstanceLock.TryAcquire(ConfigPath, TimeSpan.Zero);
        next.ShouldNotBeNull("a look never keeps the next start out");
    }

    [Fact]
    public void A_client_clears_only_its_own_entry_and_a_start_discards_what_a_crash_left()
    {
        ListeningPort.Write(ConfigPath, 7788, 4711, DateTimeOffset.UtcNow);
        ListeningPort.Clear(ConfigPath, 4712);
        File.Exists(ListeningPort.PathFor(ConfigPath)).ShouldBeTrue("another client's entry stays");
        ListeningPort.Clear(ConfigPath, 4711);
        File.Exists(ListeningPort.PathFor(ConfigPath)).ShouldBeFalse();

        ListeningPort.Write(ConfigPath, 7788, 4711, DateTimeOffset.UtcNow);
        ListeningPort.Discard(ConfigPath);
        File.Exists(ListeningPort.PathFor(ConfigPath)).ShouldBeFalse();
        ListeningPort.Discard(ConfigPath); // nothing there: no error
    }

    [Fact]
    public void Inside_the_running_client_the_port_it_bound_counts_whatever_the_file_says_later()
    {
        var config = ConfigWithPort(7788);
        config.ListeningOn = 7788;
        config.Update(c =>
        {
            c.Port = 7784;
            c.Projects.Add(new EnrolmentConfig { Server = "https://board2.test", Project = "CB2" });
        });

        config.LocalPort.ShouldBe(7788);
        config.ForEnrolment(config.Current.Projects[0].Key).LocalPort.ShouldBe(7788, "a second project of the same client is reached on the same port");
    }

    // ───────────── coordboard-client mcp ─────────────

    [Fact]
    public async Task A_session_started_after_the_port_in_client_json_changed_reaches_the_running_client()
    {
        await using var client = await StubClient.StartAsync();
        var config = ConfigWithPort(FreePort()); // the number somebody saved; nothing listens there
        using var running = ClientInstanceLock.TryAcquire(ConfigPath, TimeSpan.Zero)!;
        ListeningPort.Write(ConfigPath, client.Port, Environment.ProcessId, DateTimeOffset.UtcNow);
        await using var wire = new Wire();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var server = McpStdioCommand.ExecuteAsync([Agent], config, wire.Input, wire.Output, TextWriter.Null, cts.Token,
            cliSecret: (port, _) => Task.FromResult(port == client.Port ? "s" : null), probe: new EmptyProbe());
        wire.Send(Initialize);
        var first = await wire.AnswerAsync(1, cts.Token);
        wire.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"board_status"}}""");
        var call = await wire.AnswerAsync(2, cts.Token);
        wire.Close();
        (await server).ShouldBe(0);

        first.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString().ShouldBe("stub board", "the board's own answer, not this server's");
        call.GetProperty("result").GetProperty("echo").GetString().ShouldBe("tools/call");
        client.Attaches.ShouldBe(1);
    }

    [Fact]
    public async Task CB3632_an_attached_session_finds_the_client_that_restarted_on_another_port()
    {
        var old = await StubClient.StartAsync();
        var config = ConfigWithPort(old.Port);
        using var running = ClientInstanceLock.TryAcquire(ConfigPath, TimeSpan.Zero)!;
        ListeningPort.Write(ConfigPath, old.Port, Environment.ProcessId, DateTimeOffset.UtcNow);
        await using var wire = new Wire();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var server = McpStdioCommand.ExecuteAsync([Agent], config, wire.Input, wire.Output, TextWriter.Null, cts.Token,
            cliSecret: (_, _) => Task.FromResult<string?>("s"), probe: new EmptyProbe());
        wire.Send(Initialize);
        await wire.AnswerAsync(1, cts.Token);
        old.Attaches.ShouldBe(1);

        await old.DisposeAsync();
        await using var moved = await StubClient.StartElsewhereAsync(old.Port);
        ListeningPort.Write(ConfigPath, moved.Port, Environment.ProcessId, DateTimeOffset.UtcNow);
        wire.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"board_status"}}""");
        var call = await wire.AnswerAsync(2, cts.Token);
        wire.Close();
        (await server).ShouldBe(0);

        call.GetProperty("result").GetProperty("echo").GetString().ShouldBe("tools/call", "one call, the same session");
        moved.Attaches.ShouldBe(1);
        moved.LastAttach.GetProperty("handle").GetString().ShouldBe(Agent);
        moved.LastAttach.GetProperty("takeover").GetBoolean().ShouldBeFalse("it comes back, it takes nobody's place");
        moved.LastAttach.GetProperty("workDir").GetString().ShouldBe(Environment.CurrentDirectory);
        moved.LastSession.ShouldBe("stub-1", "the board's session goes on");
    }

    [Fact]
    public async Task CB3632_while_no_client_runs_each_call_names_the_port_tried_and_the_first_one_after_it_is_answered()
    {
        var old = await StubClient.StartAsync();
        var config = ConfigWithPort(old.Port);
        await using var wire = new Wire();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var server = McpStdioCommand.ExecuteAsync([Agent], config, wire.Input, wire.Output, TextWriter.Null, cts.Token,
            cliSecret: (_, _) => Task.FromResult<string?>("s"), probe: new EmptyProbe());
        wire.Send(Initialize);
        await wire.AnswerAsync(1, cts.Token);

        // The client has stopped and left its entry behind, as after a crash; no client holds the lock.
        await old.DisposeAsync();
        ListeningPort.Write(ConfigPath, FreePort(), 999_999, DateTimeOffset.UtcNow);
        wire.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"board_status"}}""");
        var away = await wire.AnswerAsync(2, cts.Token);
        // It starts on another port: the next call finds it at once.
        await using var moved = await StubClient.StartElsewhereAsync(old.Port);
        using var running = ClientInstanceLock.TryAcquire(ConfigPath, TimeSpan.Zero)!;
        ListeningPort.Write(ConfigPath, moved.Port, Environment.ProcessId, DateTimeOffset.UtcNow);
        wire.Send("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"board_status"}}""");
        var back = await wire.AnswerAsync(3, cts.Token);
        wire.Close();
        (await server).ShouldBe(0);

        away.GetProperty("error").GetProperty("message").GetString()!.ShouldContain($"port {old.Port}: nothing answers");
        back.GetProperty("result").GetProperty("echo").GetString().ShouldBe("tools/call");
        moved.Attaches.ShouldBe(1);
    }

    [Fact]
    public async Task With_no_client_at_all_the_first_call_is_answered_within_two_seconds_and_each_call_says_why()
    {
        var dead = FreePort();
        var config = ConfigWithPort(dead);
        await using var wire = new Wire();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var watch = Stopwatch.StartNew();
        var server = McpStdioCommand.ExecuteAsync([Agent], config, wire.Input, wire.Output, TextWriter.Null, cts.Token,
            cliSecret: (_, _) => Task.FromResult<string?>(null), probe: new EmptyProbe());
        wire.Send(Initialize);
        var first = await wire.AnswerAsync(1, cts.Token);
        var took = watch.Elapsed;
        wire.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var tools = await wire.AnswerAsync(2, cts.Token);
        wire.Send("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"board_inbox"}}""");
        var call = await wire.AnswerAsync(3, cts.Token);
        wire.Close();
        await server;

        took.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        first.GetProperty("result").GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean().ShouldBeTrue();
        first.GetProperty("result").GetProperty("instructions").GetString()!.ShouldContain($"port {dead}");
        tools.GetProperty("result").GetProperty("tools").GetArrayLength().ShouldBe(0);
        var why = call.GetProperty("error").GetProperty("message").GetString()!;
        why.ShouldContain($"port {dead}");
        why.ShouldContain("the coordboard client is not running on this device");
    }

    [Fact]
    public async Task CB4427_without_a_handle_the_app_is_answered_before_the_sign_in_and_gets_the_tools_after_it()
    {
        await using var client = await StubClient.StartAsync();
        var config = new ConfigStore(ConfigPath); // no client.json yet
        await using var wire = new Wire();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var watch = Stopwatch.StartNew();
        var server = McpStdioCommand.ExecuteAsync(["--config", ConfigPath], config, wire.Input, wire.Output, TextWriter.Null, cts.Token,
            cliSecret: (_, _) => Task.FromResult<string?>("s"), probe: new EmptyProbe());
        wire.Send(Initialize);
        var first = await wire.AnswerAsync(1, cts.Token);
        var took = watch.Elapsed;
        wire.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var tools = await wire.AnswerAsync(2, cts.Token);
        wire.Send("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"board_inbox"}}""");
        var early = await wire.AnswerAsync(3, cts.Token);
        client.Attaches.ShouldBe(0);

        File.WriteAllText(ConfigPath, $$$"""{"server":"https://board.test","project":"CB","port":{{{client.Port}}},"agents":{"{{{Agent}}}":{} } }""");
        await wire.LineAsync("notifications/tools/list_changed", cts.Token);
        wire.Send("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"board_inbox"}}""");
        var late = await wire.AnswerAsync(4, cts.Token);
        wire.Close();
        (await server).ShouldBe(0);

        took.ShouldBeLessThan(TimeSpan.FromSeconds(3));
        first.GetProperty("result").GetProperty("instructions").GetString()!.ShouldContain("not connected to the board yet");
        tools.GetProperty("result").GetProperty("tools").GetArrayLength().ShouldBe(0);
        early.GetProperty("error").GetProperty("message").GetString()!.ShouldContain("after the sign-in");
        late.GetProperty("result").GetProperty("echo").GetString().ShouldBe("tools/call");
        client.LastAttach.GetProperty("handle").GetString().ShouldBe(Agent);
    }

    // Review round 2: every attach waits for the look at the process table (powershell and Win32_Process on Windows). When
    // that took longer than the first call's 1.5 s, this server answered initialize itself, and the session never saw the
    // board's instructions, though the client ran and answered.
    [Fact]
    public async Task R3462_with_a_running_client_and_a_slow_process_table_the_app_still_gets_the_boards_own_initialize_answer()
    {
        await using var client = await StubClient.StartAsync();
        var config = ConfigWithPort(client.Port);
        await using var wire = new Wire();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var server = McpStdioCommand.ExecuteAsync([Agent], config, wire.Input, wire.Output, TextWriter.Null, cts.Token,
            cliSecret: (_, _) => Task.FromResult<string?>("s"), probe: new SlowProbe(TimeSpan.FromSeconds(2)));
        wire.Send(Initialize);
        var first = await wire.AnswerAsync(1, cts.Token);
        wire.Close();
        await server;

        first.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString().ShouldBe("stub board");
        client.Attaches.ShouldBe(1);
    }

    [Fact]
    public async Task With_no_client_and_a_slow_process_table_the_first_call_is_still_answered_within_two_seconds()
    {
        var dead = FreePort();
        var config = ConfigWithPort(dead);
        await using var wire = new Wire();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var watch = Stopwatch.StartNew();
        var server = McpStdioCommand.ExecuteAsync([Agent], config, wire.Input, wire.Output, TextWriter.Null, cts.Token,
            cliSecret: (_, _) => Task.FromResult<string?>(null), probe: new SlowProbe(TimeSpan.FromSeconds(4)));
        wire.Send(Initialize);
        var first = await wire.AnswerAsync(1, cts.Token);
        var took = watch.Elapsed;
        wire.Close();
        await server;

        took.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        first.GetProperty("result").GetProperty("instructions").GetString()!.ShouldContain($"port {dead}");
    }

    [Theory]
    [InlineData(false)] // the first try ends and has failed
    [InlineData(true)] // the try goes on (a refused secret is read again), and its reason is there
    public async Task A_client_that_answers_but_does_not_attach_the_agent_gets_no_longer_wait_than_its_reason_takes(bool tryGoesOn)
    {
        var reason = false;
        var output = new LineSink();
        using var writer = new FilteringWriter(output);
        var early = new McpEarlyAnswer(Agent, writer, TextWriter.Null, async (_, token) =>
            {
                await Task.Delay(300, token);
                reason = true;
                if (tryGoesOn)
                {
                    await Task.Delay(Timeout.Infinite, token);
                }

                return false;
            },
            () => "This agent is not attached to the coordboard client yet (port 7784: attach refused (403)). Try again shortly.", () => false,
            TimeSpan.FromMilliseconds(50), clientAnswers: _ => Task.FromResult(true), patientWait: TimeSpan.FromSeconds(40),
            reasonKnown: () => reason);
        var input = new LineFeed();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = early.RunAsync(input, cts.Token);

        input.Send(Initialize);
        var first = await output.AnswerAsync(1, cts.Token);
        input.Close();
        await run;

        first.GetProperty("result").GetProperty("instructions").GetString()!.ShouldContain("attach refused (403)");
    }

    [Fact]
    public async Task A_client_that_answers_is_waited_for_and_the_first_call_is_forwarded()
    {
        var output = new LineSink();
        using var writer = new FilteringWriter(output);
        var early = new McpEarlyAnswer(Agent, writer, TextWriter.Null, async (_, token) =>
            {
                await Task.Delay(600, token);
                return true;
            },
            () => "not attached", () => false, TimeSpan.FromMilliseconds(50), clientAnswers: _ => Task.FromResult(true));
        var input = new LineFeed();
        var forwarded = early.Forwarded;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = early.RunAsync(input, cts.Token);

        input.Send(Initialize);
        var line = await forwarded.ReadLineAsync(cts.Token);
        input.Close();
        await run;

        line.ShouldBe(Initialize, "forwarded as it came: the board answers it");
        early.State.ShouldBe(McpEarlyAnswer.Mode.Forwarding);
        output.Lines.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_look_at_the_process_table_of_this_machine_ends_within_its_limit_and_its_time_is_printed()
    {
        // Review round 2 asked for the number on Windows: the Windows job prints it (tests.yml).
        var times = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            var watch = Stopwatch.StartNew();
            await McpStdioCommand.LauncherAsync(new SystemProbe(listeners: false), Environment.ProcessId);
            times.Add(watch.ElapsedMilliseconds);
        }

        TestContext.Current.TestOutputHelper!.WriteLine($"CB-3462 process table lookup on {System.Runtime.InteropServices.RuntimeInformation.OSDescription}: {string.Join(", ", times)} ms");
        times.Max().ShouldBeLessThan(16_000);
    }

    [Fact]
    public async Task The_reason_names_the_port_that_was_tried_and_the_other_one_a_client_answers_on()
    {
        await using var client = await StubClient.StartAsync();
        var dead = FreePort();
        var config = ConfigWithPort(dead);
        // An older client (or one that could not write its entry) left nothing the session may trust: the entry is stale.
        ListeningPort.Write(ConfigPath, client.Port, 999_999, DateTimeOffset.UtcNow);
        await using var wire = new Wire();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var server = McpStdioCommand.ExecuteAsync([Agent], config, wire.Input, wire.Output, TextWriter.Null, cts.Token,
            cliSecret: (_, _) => Task.FromResult<string?>("s"), probe: new EmptyProbe(), firstWait: TimeSpan.FromMilliseconds(200));
        wire.Send(Initialize);
        await wire.AnswerAsync(1, cts.Token);
        string why;
        var id = 10;
        do
        {
            // The first attempt may still be on its way, and its reason comes in two steps: the plain one at once, the
            // other port when the look for it has answered (seconds on Windows). Ask until the whole reason is there.
            wire.Send("{\"jsonrpc\":\"2.0\",\"id\":" + ++id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"board_inbox\"}}");
            why = (await wire.AnswerAsync(id, cts.Token)).GetProperty("error").GetProperty("message").GetString()!;
            await Task.Delay(100, cts.Token);
        }
        while (!why.Contains("a coordboard client answers on port", StringComparison.Ordinal) && !cts.IsCancellationRequested);
        wire.Close();
        await server;

        why.ShouldContain($"port {dead}: the coordboard client is not reachable");
        why.ShouldContain($"a coordboard client answers on port {client.Port}, not on {dead}");
    }

    [Fact]
    public async Task Another_client_is_looked_for_on_the_saved_the_last_left_and_the_default_port_only()
    {
        var config = ConfigWithPort(7784);
        ListeningPort.Write(ConfigPath, 7790, 999_999, DateTimeOffset.UtcNow);
        var asked = new List<int>();

        (await McpStdioCommand.OtherClientAsync(config, 7784, (p, _) =>
        {
            asked.Add(p);
            return Task.FromResult(p == 7788);
        })).ShouldBe(7788);
        asked.ShouldBe([7790, 7788]);
        (await McpStdioCommand.OtherClientAsync(config, 7784, (_, _) => Task.FromResult(false))).ShouldBeNull();
    }

    [Fact]
    public async Task A_client_that_comes_up_later_is_initialized_upstream_and_the_app_is_told_that_the_tools_changed()
    {
        var up = false;
        var output = new LineSink();
        using var writer = new FilteringWriter(output);
        var early = new McpEarlyAnswer(Agent, writer, TextWriter.Null, (_, _) => Task.FromResult(up),
            () => "This agent is not attached to the coordboard client yet (port 7784: nothing there). Try again shortly.", () => false,
            TimeSpan.FromMilliseconds(50));
        var input = new LineFeed();
        var forwarded = early.Forwarded;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = early.RunAsync(input, cts.Token);

        input.Send(Initialize);
        var first = await output.AnswerAsync(1, cts.Token);
        input.Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        input.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        (await output.AnswerAsync(2, cts.Token)).GetProperty("result").GetProperty("tools").GetArrayLength().ShouldBe(0);
        early.State.ShouldBe(McpEarlyAnswer.Mode.Local);
        first.GetProperty("result").GetProperty("instructions").GetString()!.ShouldContain("port 7784: nothing there");

        up = true; // the next background try (after 5 s) attaches
        var upstreamInit = await forwarded.ReadLineAsync(cts.Token);
        var initialized = await forwarded.ReadLineAsync(cts.Token);
        await output.LineAsync(l => l.Contains("notifications/tools/list_changed", StringComparison.Ordinal), cts.Token);
        input.Send("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""");
        var next = await forwarded.ReadLineAsync(cts.Token);
        input.Close();
        await run;

        JsonDocument.Parse(upstreamInit!).RootElement.GetProperty("id").GetString().ShouldBe(WorkspaceGate.UpstreamInitId);
        JsonDocument.Parse(upstreamInit!).RootElement.GetProperty("method").GetString().ShouldBe("initialize");
        initialized!.ShouldContain("notifications/initialized");
        next!.ShouldContain("\"id\":3");
        early.State.ShouldBe(McpEarlyAnswer.Mode.Forwarding);
        // The upstream answer to this server's own initialize never reaches the app.
        await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"" + WorkspaceGate.UpstreamInitId + "\",\"result\":{}}");
        output.Lines.ShouldNotContain(l => l.Contains(WorkspaceGate.UpstreamInitId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_plain_reason_is_there_while_the_look_for_another_client_still_runs()
    {
        // Review r1: on Windows the look at the other ports takes seconds, and the reason was stored only after it.
        var looked = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var attacher = new LocalAttacher(() => 7784, Agent, TextWriter.Null, (_, _) => looked.Task,
            (_, _) => Task.FromResult<string?>(null));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var attach = attacher.TryAttachAsync(takeover: false, TimeSpan.Zero, cts.Token);
        while (attacher.LastReason is null && !attach.IsCompleted)
        {
            await Task.Delay(20, cts.Token);
        }

        attach.IsCompleted.ShouldBeFalse("the look for another client has not answered yet");
        attacher.LastReason.ShouldBe("the coordboard client is not running on this device");
        McpStdioCommand.NotAttached(attacher.LastReason, attacher.LastPort).ShouldContain("port 7784: the coordboard client is not running on this device");

        looked.SetResult(7788);
        (await attach).ShouldBeFalse();
        attacher.LastReason!.ShouldContain("a coordboard client answers on port 7788, not on 7784");
    }

    [Fact]
    public async Task The_other_ports_are_asked_at_the_same_moment_and_one_that_fails_counts_as_no_answer()
    {
        var config = ConfigWithPort(7784);
        ListeningPort.Write(ConfigPath, 7790, 999_999, DateTimeOffset.UtcNow);
        var slow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new List<int>();

        var found = McpStdioCommand.OtherClientAsync(config, 7784, (p, _) =>
        {
            asked.Add(p);
            return p == 7790 ? slow.Task : Task.FromResult(true);
        });
        asked.ShouldBe([7790, 7788], "the second port is asked before the first has answered");
        slow.SetException(new HttpRequestException("refused"));

        (await found).ShouldBe(7788);
    }

    [Fact]
    public async Task An_attach_that_throws_is_a_failed_try_and_a_later_one_still_connects()
    {
        // Review r1: a client that accepts the connection and never answers ends the try with TaskCanceledException.
        var tries = 0;
        var output = new LineSink();
        var log = new StringWriter();
        using var writer = new FilteringWriter(output);
        var early = new McpEarlyAnswer(Agent, writer, log, (_, _) =>
            ++tries == 1 ? Task.FromException<bool>(new TaskCanceledException("the request timed out")) : Task.FromResult(true),
            () => "This agent is not attached to the coordboard client yet (port 7784: still connecting). Try again shortly.", () => false,
            TimeSpan.FromMilliseconds(50));
        var input = new LineFeed();
        var forwarded = early.Forwarded;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = early.RunAsync(input, cts.Token);

        input.Send(Initialize);
        await output.AnswerAsync(1, cts.Token);
        input.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"board_inbox"}}""");
        var why = (await output.AnswerAsync(2, cts.Token)).GetProperty("error").GetProperty("message").GetString()!;

        var upstreamInit = await forwarded.ReadLineAsync(cts.Token); // the second try (after 5 s) attached
        input.Close();
        await run;

        why.ShouldContain("the coordboard client did not answer in time");
        upstreamInit!.ShouldContain(WorkspaceGate.UpstreamInitId);
        early.State.ShouldBe(McpEarlyAnswer.Mode.Forwarding);
        tries.ShouldBe(2);
        log.ToString().ShouldContain("the attach failed (the coordboard client did not answer in time); trying again");
    }

    [Fact]
    public async Task The_log_takes_lines_from_several_tasks_one_at_a_time()
    {
        // Review r1: the launcher lookup, the background connect and the read loop write to the same log.
        var file = new OneAtATimeWriter();
        using var log = new TeeWriter(TextWriter.Null, file);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                await log.WriteLineAsync($"task {t} line {i}");
            }
        })));

        file.Overlaps.ShouldBe(0);
        file.Lines.ShouldBe(400);
    }

    /// <summary>Counts writes that began while another one was still running (a StreamWriter throws on those).</summary>
    private sealed class OneAtATimeWriter : TextWriter
    {
        private int _busy;
        private int _overlaps;
        private int _lines;

        public int Overlaps => _overlaps;

        public int Lines => _lines;

        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override async Task WriteLineAsync(string? value)
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1)
            {
                Interlocked.Increment(ref _overlaps);
            }

            await Task.Yield();
            Interlocked.Increment(ref _lines);
            Volatile.Write(ref _busy, 0);
        }
    }

    [Fact]
    public async Task A_refusal_for_good_is_the_whole_answer_and_is_not_tried_again()
    {
        var tries = 0;
        var output = new LineSink();
        using var writer = new FilteringWriter(output);
        var early = new McpEarlyAnswer(Agent, writer, TextWriter.Null, (_, _) =>
        {
            tries++;
            return Task.FromResult(false);
        }, () => "Antigravity started this server, but kilo-dev is a Kilo agent.", () => true, TimeSpan.FromMilliseconds(50));
        var input = new LineFeed();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = early.RunAsync(input, cts.Token);

        input.Send(Initialize);
        await output.AnswerAsync(1, cts.Token);
        input.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"board_inbox"}}""");
        var call = await output.AnswerAsync(2, cts.Token);
        input.Close();
        await run;

        call.GetProperty("error").GetProperty("message").GetString().ShouldBe("Antigravity started this server, but kilo-dev is a Kilo agent.");
        tries.ShouldBe(1);
    }

    [Fact]
    public void The_reason_keeps_its_wording_and_says_still_connecting_before_the_first_attempt_ended()
    {
        McpStdioCommand.NotAttached("the coordboard client is not reachable (connection refused)", 7789)
            .ShouldBe("This agent is not attached to the coordboard client yet (port 7789: the coordboard client is not reachable (connection refused)). Try again shortly.");
        McpStdioCommand.NotAttached(null, 7784).ShouldContain("port 7784: still connecting");
        McpStdioCommand.NotAttached("wrong app", 7784, final: true).ShouldBe("wrong app");
        McpStdioCommand.NotAttached("client.json not found at /x", null).ShouldBe("client.json not found at /x");
    }

    // ───────────── the log and the restart ─────────────

    [Fact]
    public void Every_change_of_the_port_is_logged_with_what_changed_it()
    {
        var config = ConfigWithPort(7788);
        config.ListeningOn = 7788;
        var log = new ActivityLog(TimeProvider.System);
        using var ports = new PortChangeLog(config, log);

        ports.By(PortChangeLog.SettingsPage);
        config.Update(c => c.Port = 7784);
        ports.By(PortChangeLog.Setup);
        config.Update(c => c.Port = 7790);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new { port = 7791 }));
        config.Reload().ShouldBeTrue();
        config.Update(c => c.DeviceName = "another setting"); // no port change: no line

        log.Snapshot().Select(e => e.Message).ShouldBe(
        [
            "local port in client.json: 7788 -> 7784, changed by the settings page; this client goes on listening on 7788 until it is restarted",
            "local port in client.json: 7784 -> 7790, changed by the setup in the terminal; this client goes on listening on 7788 until it is restarted",
            "local port in client.json: 7790 -> 7791, changed by an edit of client.json; this client goes on listening on 7788 until it is restarted",
        ]);
    }

    [Fact]
    public void A_port_option_at_the_start_is_logged_once_the_client_runs()
    {
        var config = ConfigWithPort(7784); // --port 7784 was saved just before this client began
        config.ListeningOn = 7784;
        var log = new ActivityLog(TimeProvider.System);
        using var ports = new PortChangeLog(config, log);

        ports.StartedWith(7788);
        ports.StartedWith(7784); // the same number: nothing to say

        log.Snapshot().Single().Message.ShouldBe("local port in client.json: 7788 -> 7784, changed by the start option --port; this client listens on 7784");
    }

    [Fact]
    public void A_restart_after_a_port_change_leaves_the_port_option_of_the_first_start_out()
    {
        ClientRestarter.WithoutPortOption(["serve", "--port", "7788", "--config", "c.json"]).ShouldBe(["serve", "--config", "c.json"]);
        ClientRestarter.WithoutPortOption(["serve"]).ShouldBe(["serve"]);
        ClientRestarter.WithoutPortOption(["serve", "--port"]).ShouldBe(["serve"]);
    }

    [Fact]
    public void The_boards_restart_keeps_a_port_option_that_still_is_the_saved_port_and_drops_one_that_was_overruled()
    {
        var config = ConfigWithPort(7788);
        var launcher = new Launcher();
        var context = new ClientUpdateContext(_dir, "1.0.0", 4711, ["serve", "--port", "7788"], _dir, 7788, Path.Combine(_dir, "client-build.json"), _dir);
        var restarter = new ClientRestarter(launcher, context, config);

        restarter.Restart("client");
        config.Update(c => c.Port = 7784); // the settings page, after the start
        restarter.Restart("client");

        launcher.Helpers[0].ShouldContain("--port");
        launcher.Helpers[1].ShouldNotContain("--port");
        launcher.Helpers[1].ShouldNotContain("7788");
    }

    private sealed class Launcher : IUpdateLauncher
    {
        public List<IReadOnlyList<string>> Helpers { get; } = [];

        public Task<string?> TryBuildAsync(string exe, string version, CancellationToken ct) => Task.FromResult<string?>(null);

        public void StartHelper(string exe, IReadOnlyList<string> args, string workDir) => Helpers.Add(args);

        public void StopClient()
        {
        }
    }

    // ───────────── helpers ─────────────

    private sealed class EmptyProbe : ISystemProbe
    {
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => throw new OperationCanceledException("no process table in this test");
    }

    private sealed class SlowProbe(TimeSpan takes) : ISystemProbe
    {
        public async Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default)
        {
            await Task.Delay(takes, ct);
            throw new OperationCanceledException("no process table in this test");
        }
    }

    /// <summary>The app's side of the stdio transport: lines in, lines out.</summary>
    private sealed class Wire : IAsyncDisposable
    {
        private readonly LineFeed _in = new();
        private readonly LineSink _out = new();

        public TextReader Input => _in;

        public TextWriter Output => _out;

        public void Send(string line) => _in.Send(line);

        public void Close() => _in.Close();

        public Task<JsonElement> AnswerAsync(int id, CancellationToken ct) => _out.AnswerAsync(id, ct);

        public Task<string> LineAsync(string part, CancellationToken ct) => _out.LineAsync(l => l.Contains(part, StringComparison.Ordinal), ct);

        public ValueTask DisposeAsync()
        {
            _in.Close();
            _out.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class LineFeed : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public void Send(string line) => _lines.Writer.TryWrite(line);

        public override void Close() => _lines.Writer.TryComplete();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken ct) =>
            await _lines.Reader.WaitToReadAsync(ct) && _lines.Reader.TryRead(out var line) ? line : null;

        public override Task<string?> ReadLineAsync() => ReadLineAsync(CancellationToken.None).AsTask();
    }

    private sealed class LineSink : TextWriter
    {
        private readonly ConcurrentQueue<string> _lines = new();
        private readonly SemaphoreSlim _news = new(0);

        public override Encoding Encoding => Encoding.UTF8;

        public IReadOnlyCollection<string> Lines => _lines;

        public override void WriteLine(string? value)
        {
            if (value is not null)
            {
                _lines.Enqueue(value);
                _news.Release();
            }
        }

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }

        public async Task<string> LineAsync(Func<string, bool> wanted, CancellationToken ct)
        {
            while (true)
            {
                if (_lines.FirstOrDefault(wanted) is { } line)
                {
                    return line;
                }

                await _news.WaitAsync(TimeSpan.FromMilliseconds(100), ct);
            }
        }

        public async Task<JsonElement> AnswerAsync(int id, CancellationToken ct)
        {
            var line = await LineAsync(l =>
            {
                using var doc = JsonDocument.Parse(l);
                return doc.RootElement.TryGetProperty("id", out var found) && found.ValueKind == JsonValueKind.Number && found.GetInt32() == id;
            }, ct);
            using var answer = JsonDocument.Parse(line);
            return answer.RootElement.Clone();
        }
    }

    /// <summary>What a running client answers on its port: the sign-in refusal a probe knows it by, the attach and the board proxy.</summary>
    private sealed class StubClient : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _attaches;

        private StubClient(WebApplication app, int port)
        {
            _app = app;
            Port = port;
        }

        public int Port { get; }

        public int Attaches => _attaches;

        public JsonElement LastAttach { get; private set; }

        public string? LastSession { get; private set; }

        public static async Task<StubClient> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            StubClient? stub = null;
            app.MapGet("/api/local/state", () => Results.Text("Open the sign-in link the client printed.", statusCode: 401));
            app.MapPost("/api/local/attach", async (HttpContext ctx) =>
            {
                if (ctx.Request.Headers[LocalAdmin.CliHeader] != "s")
                {
                    return Results.Unauthorized();
                }

                stub!.LastAttach = await ctx.Request.ReadFromJsonAsync<JsonElement>();
                Interlocked.Increment(ref stub._attaches);
                return Results.Json(new { runId = Guid.NewGuid(), mcpUrl = $"http://127.0.0.1:{stub.Port}/mcp", token = "cbl_stub" });
            });
            app.MapPost("/api/local/attach/{id:guid}/end", () => Results.NoContent());
            app.MapPost("/mcp", async (HttpContext ctx) =>
            {
                var message = await ctx.Request.ReadFromJsonAsync<JsonElement>();
                if (!message.TryGetProperty("id", out var id))
                {
                    return Results.Accepted();
                }

                stub!.LastSession = ctx.Request.Headers["Mcp-Session-Id"];
                var method = message.GetProperty("method").GetString();
                ctx.Response.Headers["Mcp-Session-Id"] = "stub-1";
                return method == "initialize"
                    ? Results.Json(new { jsonrpc = "2.0", id, result = new { protocolVersion = "2025-06-18", capabilities = new { tools = new { } }, serverInfo = new { name = "stub board", version = "1" } } })
                    : Results.Json(new { jsonrpc = "2.0", id, result = new { echo = method } });
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            stub = new StubClient(app, new Uri(address).Port);
            return stub;
        }

        /// <summary>
        /// CB-4271: a client on another port than <paramref name="taken"/>. The system may give out a port again as soon as it is
        /// free; a call then reaches the new client at the old address, without a new attach.
        /// </summary>
        public static async Task<StubClient> StartElsewhereAsync(int taken)
        {
            var client = await StartAsync();
            if (client.Port != taken) return client;
            await using var holds = client; // keeps the port until the second one has its own
            return await StartAsync();
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}

/// <summary>
/// CB-3462 (and CB-3302 item 1): the running client after its port in client.json was changed on the settings page. It goes
/// on listening where it started, so its own page, its sessions and its reports must go on naming that port.
/// </summary>
public sealed class PortMoveApiTests : IAsyncLifetime
{
    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api = new();
    private readonly RecordingLauncher _launcher = new();
    private readonly string _root = Directory.CreateTempSubdirectory("cb3462-api-").FullName;
    private readonly ConfigStore _config = new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _api.AgentList.Add(new Coordboard.Client.Server.AgentInfo(Guid.NewGuid(), "claude-web-1", "Claude web", "fake", null, ["web"], false, false, null));
        var store = CredentialVault.InMemory();
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = _config,
            CredentialStore = store,
            ServerApi = _api,
            Git = new FakeGit(),
            StateStore = new AgentStateStore(Path.Combine(_root, AgentStateStore.FileName)),
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            CliFind = _ => null,
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            Admin = _admin,
            UpdateLauncher = _launcher,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("http://127.0.0.1:7788");
        _app.Services.GetRequiredService<AgentHost>().SyncAgents(_api.AgentList);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private HttpRequestMessage Req(HttpMethod method, string path)
    {
        var r = new HttpRequestMessage(method, path);
        r.Headers.Add("Cookie", $"{LocalAdmin.CookieName}=admin-secret");
        return r;
    }

    private async Task SavePortAsync(int port)
    {
        var req = Req(HttpMethod.Put, "/api/local/settings");
        req.Content = JsonContent.Create(new { server = _config.Current.Server, tenant = _config.Current.Tenant, project = _config.Current.Project, port });
        (await _client.SendAsync(req)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task After_a_port_change_the_page_shows_the_saved_port_as_from_the_next_start()
    {
        await SavePortAsync(7784);

        var settings = await (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/settings"))).Content.ReadFromJsonAsync<JsonElement>();
        settings.GetProperty("port").GetInt32().ShouldBe(7784);
        settings.GetProperty("listeningPort").GetInt32().ShouldBe(7788);
        var state = await (await _client.SendAsync(Req(HttpMethod.Get, "/api/local/state"))).Content.ReadFromJsonAsync<JsonElement>();
        state.GetProperty("port").GetInt32().ShouldBe(7788);
        state.GetProperty("savedPort").GetInt32().ShouldBe(7784);
    }

    [Fact]
    public async Task After_a_port_change_the_pages_own_buttons_are_still_accepted()
    {
        await SavePortAsync(7784);

        var same = Req(HttpMethod.Post, "/api/local/agents/claude-web-1/pause");
        same.Headers.Add("Origin", "http://127.0.0.1:7788"); // the page is still open where the client listens
        (await _client.SendAsync(same)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var other = Req(HttpMethod.Post, "/api/local/agents/claude-web-1/pause");
        other.Headers.Add("Origin", "http://127.0.0.1:7784"); // nothing of this client is served there yet
        (await _client.SendAsync(other)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task After_a_port_change_a_new_session_is_sent_to_the_port_the_client_listens_on()
    {
        await SavePortAsync(7784);

        var attach = new HttpRequestMessage(HttpMethod.Post, "/api/local/attach") { Content = JsonContent.Create(new { handle = "claude-web-1", pid = Environment.ProcessId, takeover = true }) };
        attach.Headers.Add(LocalAdmin.CliHeader, "cli-secret");
        var answer = await _client.SendAsync(attach);

        answer.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mcpUrl").GetString()!.ShouldStartWith("http://127.0.0.1:7788/");
        _app.Services.GetRequiredService<AgentReportBuilder>().BuildClient().Port.ShouldBe(7788, "the board is told where the client is reached");
    }

    [Fact]
    public async Task The_port_change_on_the_settings_page_is_in_the_clients_log()
    {
        await SavePortAsync(7784);
        await SavePortAsync(7784); // saved again unchanged: no second line

        _app.Services.GetRequiredService<ActivityLog>().Snapshot(e => e.Message.StartsWith("local port", StringComparison.Ordinal)).Select(e => e.Message)
            .ShouldBe(["local port in client.json: 7788 -> 7784, changed by the settings page; this client goes on listening on 7788 until it is restarted"]);
    }

    [Fact]
    public async Task The_restart_button_restarts_the_client_without_the_port_option_of_its_first_start()
    {
        var answer = await _client.SendAsync(Req(HttpMethod.Post, "/api/local/restart"));

        answer.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("restarting").GetBoolean().ShouldBeTrue();
        _launcher.Stops.ShouldBe(1);
        var helper = _launcher.Helpers.Single();
        helper.Args[0].ShouldBe(ClientRestarter.HelperCommand);
        helper.Args.ShouldNotContain("--port");
    }

    [Fact]
    public async Task The_restart_needs_the_pages_sign_in()
    {
        var answer = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/local/restart"));

        answer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _launcher.Stops.ShouldBe(0);
    }

    private sealed class RecordingLauncher : IUpdateLauncher
    {
        public List<(string Exe, IReadOnlyList<string> Args, string WorkDir)> Helpers { get; } = [];

        public int Stops { get; private set; }

        public Task<string?> TryBuildAsync(string exe, string version, CancellationToken ct) => Task.FromResult<string?>(null);

        public void StartHelper(string exe, IReadOnlyList<string> args, string workDir) => Helpers.Add((exe, args, workDir));

        public void StopClient() => Stops++;
    }
}
