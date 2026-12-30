using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;
using Coordboard.Client.Proxy;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-404: Streamable HTTP session ids, event ids with Last-Event-ID replay, 15 s heartbeat comments,
/// idempotent tool calls (including mid-call drops and 1000-call chaos), clean takeover, and stdio shim reconnect.
/// </summary>
public sealed class RobustMcpSessionTests : IAsyncLifetime
{
    private sealed class FakeBoardHandler : HttpMessageHandler
    {
        public ConcurrentDictionary<string, int> UpstreamCounts { get; } = new(StringComparer.Ordinal);

        public Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>>? Handler { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.Headers.TryGetValues(McpProxy.IdempotencyHeader, out var keys))
            {
                var key = keys.First();
                UpstreamCounts.AddOrUpdate(key, 1, (_, c) => c + 1);
            }

            if (Handler is not null)
            {
                return await Handler(request, body, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    private const string Handle = "claude-bell";
    private readonly LocalAdmin _admin = new("admin-secret", "cli-secret");
    private readonly FakeServerApi _api = new();
    private readonly FakeBoardHandler _board = new();
    private readonly FakeTimeProvider _clock = new(HostHarness.Start);
    private readonly CredentialVault _store = CredentialVault.InMemory();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private McpProxy _proxy = null!;
    private string _secret = null!;

    public async ValueTask InitializeAsync()
    {
        _api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Handle, "Claude bell", "fake", null, ["builder"], false, false, null));
        using (var key = DeviceKeys.Generate())
        {
            await new DeviceKeys(_store).SaveAsync(CredentialKeys.DeviceKey(new Uri("https://board.test"), "BIM"), key);
        }

        _secret = await LocalAdmin.LoadOrCreateAgentMcpSecretAsync(_store, Handle);
        _app = ClientApp.Build([], new ClientOverrides
        {
            Config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() }),
            CredentialStore = _store,
            ServerApi = _api,
            ServerHandler = _board,
            Clock = _clock,
            ProcessRunner = new FakeProcessRunner(),
            Admin = _admin,
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("http://127.0.0.1:7788");
        _proxy = _app.Services.GetRequiredService<McpProxy>();
        _app.Services.GetRequiredService<AgentHost>().SyncAgents(_api.AgentList);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    /// <summary>Advances the fake clock by <paramref name="step"/> every 20 ms until disposed.</summary>
    private IAsyncDisposable Tick(TimeSpan step)
    {
        var stop = new CancellationTokenSource();
        var loop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                _clock.Advance(step);
                await Task.Delay(20);
            }
        });
        return new Ticker(stop, loop);
    }

    private sealed class Ticker(CancellationTokenSource stop, Task loop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await loop;
            stop.Dispose();
        }
    }

    private HttpRequestMessage PostMcp(string json, string? sessionId = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/agents/{Handle}/mcp")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        if (sessionId is not null)
        {
            req.Headers.Add("Mcp-Session-Id", sessionId);
        }

        return req;
    }

    private async Task<string> InitSessionAsync()
    {
        var r = await _client.SendAsync(PostMcp("""{"jsonrpc":"2.0","id":0,"method":"initialize","params":{}}"""));
        r.StatusCode.ShouldBe(HttpStatusCode.OK);
        var sid = r.Headers.GetValues("Mcp-Session-Id").Single();
        sid.ShouldNotBeNullOrWhiteSpace();
        return sid;
    }

    [Fact]
    public async Task Streamed_events_have_ids_and_Last_Event_ID_replays_missed_events_with_heartbeats()
    {
        _board.Handler = (_, body, _) =>
        {
            if (body.Contains("\"initialize\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"jsonrpc":"2.0","id":0,"result":{}}""", Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"n\":1}}\n\n"
                    + "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"n\":2}}\n\n",
                    Encoding.UTF8,
                    "text/event-stream"),
            });
        };

        var sid = await InitSessionAsync();
        var call = await _client.SendAsync(PostMcp("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"board_inbox"}}""", sid));
        var sseText = await call.Content.ReadAsStringAsync();
        sseText.ShouldContain("id: 1\n");
        sseText.ShouldContain("id: 2\n");

        _proxy.SseHeartbeatInterval = TimeSpan.FromMilliseconds(30);
        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"/agents/{Handle}/mcp");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        getReq.Headers.Add("Mcp-Session-Id", sid);
        getReq.Headers.Add("Last-Event-ID", "1");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var streamResp = await _client.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        streamResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var stream = await streamResp.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var collected = new StringBuilder();
        while (!collected.ToString().Contains("\"n\":2", StringComparison.Ordinal))
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            collected.AppendLine(line);
        }

        // CB-408: keep the fake clock moving until the heartbeat comes: one Advance could run before the stream armed its
        // heartbeat timer, and then no heartbeat ever came (the test waited out its 5 s).
        await using var ticker = Tick(TimeSpan.FromMilliseconds(35));
        while (!collected.ToString().Contains(": heartbeat", StringComparison.Ordinal))
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            collected.AppendLine(line);
        }

        var replayed = collected.ToString();
        replayed.ShouldNotContain("id: 1");
        replayed.ShouldContain("id: 2");
        replayed.ShouldContain("\"n\":2");
        replayed.ShouldContain(": heartbeat");
    }

    [Fact]
    public async Task Resuming_one_stream_never_replays_an_answer_delivered_on_another_stream()
    {
        // Review r1 (claude-bell): POST A's stream breaks after its first event; POST B is answered normally; resuming A with
        // GET + Last-Event-ID must send A's missed event only, never B's answer a second time.
        _board.Handler = (_, body, _) =>
        {
            if (body.Contains("\"initialize\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"jsonrpc":"2.0","id":0,"result":{}}""", Encoding.UTF8, "application/json"),
                });
            }

            var sse = body.Contains("\"id\":10", StringComparison.Ordinal)
                ? "event: message\ndata: {\"a\":1}\n\nevent: message\ndata: {\"a\":2}\n\n"
                : "event: message\ndata: {\"b\":1}\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
        };

        var sid = await InitSessionAsync();
        var a = await (await _client.SendAsync(PostMcp("""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"board_inbox"}}""", sid))).Content.ReadAsStringAsync();
        var b = await (await _client.SendAsync(PostMcp("""{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"task_list"}}""", sid))).Content.ReadAsStringAsync();
        a.ShouldContain("id: 1\n");
        a.ShouldContain("id: 2\n");
        b.ShouldContain("id: 3\n");

        _proxy.SseHeartbeatInterval = TimeSpan.FromMilliseconds(30);
        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"/agents/{Handle}/mcp");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        getReq.Headers.Add("Mcp-Session-Id", sid);
        getReq.Headers.Add("Last-Event-ID", "1"); // A broke after its first event

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var streamResp = await _client.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        streamResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var stream = await streamResp.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var collected = new StringBuilder();
        while (!collected.ToString().Contains("\"a\":2", StringComparison.Ordinal))
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            collected.AppendLine(line);
        }

        // CB-408: keep the fake clock moving until the heartbeat comes: one Advance could run before the stream armed its
        // heartbeat timer, and then no heartbeat ever came (the test waited out its 5 s).
        await using var ticker = Tick(TimeSpan.FromMilliseconds(35));
        while (!collected.ToString().Contains(": heartbeat", StringComparison.Ordinal))
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            collected.AppendLine(line);
        }

        var replayed = collected.ToString();
        replayed.ShouldContain("\"a\":2");
        replayed.ShouldNotContain("\"b\":1");
        replayed.ShouldNotContain("id: 3");
    }

    [Fact]
    public async Task A_new_client_in_the_same_run_starts_a_new_session_and_never_gets_the_old_clients_answers()
    {
        // Review r1 (claude-main): an app reload restarts its request ids; its tools/call id=1 must run, not get the old answer.
        var upstreamCalls = 0;
        _board.Handler = (_, body, _) =>
        {
            if (body.Contains("\"initialize\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"jsonrpc":"2.0","id":0,"result":{}}""", Encoding.UTF8, "application/json"),
                });
            }

            var n = Interlocked.Increment(ref upstreamCalls);
            var answer = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"run\":" + n + "}}", Encoding.UTF8, "application/json"),
            };
            answer.Headers.Add(McpProxy.ReplayableHeader, "1"); // CB-1094: the board marks a write's answer replayable
            return Task.FromResult(answer);
        };
        const string call = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"task_claim"}}""";

        var first = await InitSessionAsync();
        var a = await (await _client.SendAsync(PostMcp(call, first))).Content.ReadAsStringAsync();
        var retry = await (await _client.SendAsync(PostMcp(call, first))).Content.ReadAsStringAsync();
        var second = await InitSessionAsync(); // the app reloaded: initialize with no session header
        var b = await (await _client.SendAsync(PostMcp(call, second))).Content.ReadAsStringAsync();

        a.ShouldContain("\"run\":1");
        retry.ShouldContain("\"run\":1"); // same session, same id: the first answer, not run again
        second.ShouldNotBe(first);
        b.ShouldContain("\"run\":2"); // the new client's call ran
        upstreamCalls.ShouldBe(2);
    }

    [Fact]
    public async Task A_read_with_a_reused_request_id_in_a_long_lived_session_answers_current_data()
    {
        // CB-1094: cbagent-style clients send id 1 on every call. A completed read (no Mcp-Replayable from the board) is
        // never replayed: the second task_get in the same session runs again and shows the card's new status.
        var status = "merging";
        var upstreamCalls = 0;
        _board.Handler = (_, body, _) =>
        {
            if (body.Contains("\"initialize\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"jsonrpc":"2.0","id":0,"result":{}}""", Encoding.UTF8, "application/json"),
                });
            }

            Interlocked.Increment(ref upstreamCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"status\":\"" + status + "\"}}", Encoding.UTF8, "application/json"),
            });
        };
        const string read = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"task_get","arguments":{"key":"CB-987"}}}""";

        var session = await InitSessionAsync();
        var before = await (await _client.SendAsync(PostMcp(read, session))).Content.ReadAsStringAsync();
        status = "merged"; // merge_done ran (in this session or another one)
        var after = await (await _client.SendAsync(PostMcp(read, session))).Content.ReadAsStringAsync();

        before.ShouldContain("\"merging\"");
        after.ShouldContain("\"merged\"");
        upstreamCalls.ShouldBe(2);
    }

    [Fact]
    public void The_retry_key_includes_the_body_so_a_reused_id_never_gets_another_calls_answer()
    {
        var first = McpSession.ExtractToolCallId(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"board_inbox"}}"""));
        var same = McpSession.ExtractToolCallId(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"board_inbox"}}"""));
        var other = McpSession.ExtractToolCallId(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"task_list"}}"""));
        first.ShouldNotBeNull();
        same.ShouldBe(first);
        other.ShouldNotBe(first);
    }

    [Fact]
    public async Task Kill_network_mid_call_then_reconnect_has_no_lost_or_doubled_result()
    {
        var upstreamStarted = new TaskCompletionSource();
        var allowUpstreamFinish = new TaskCompletionSource();
        var upstreamCalls = 0;

        _board.Handler = async (_, body, _) =>
        {
            if (body.Contains("\"initialize\"", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"jsonrpc":"2.0","id":0,"result":{}}""", Encoding.UTF8, "application/json"),
                };
            }

            Interlocked.Increment(ref upstreamCalls);
            upstreamStarted.TrySetResult();
            await allowUpstreamFinish.Task;
            var committed = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":42,"result":{"content":[{"type":"text","text":"committed"}]}}""", Encoding.UTF8, "application/json"),
            };
            committed.Headers.Add(McpProxy.ReplayableHeader, "1"); // CB-1094: board_done is a write the board deduped
            return committed;
        };

        var sid = await InitSessionAsync();
        const string callJson = """{"jsonrpc":"2.0","id":42,"method":"tools/call","params":{"name":"board_done","arguments":{"id":"1"}}}""";

        using var dropCts = new CancellationTokenSource();
        var firstCall = _client.SendAsync(PostMcp(callJson, sid), dropCts.Token);
        await upstreamStarted.Task;
        await dropCts.CancelAsync();
        allowUpstreamFinish.SetResult();
        await Should.ThrowAsync<OperationCanceledException>(async () => await firstCall);

        var retry = await _client.SendAsync(PostMcp(callJson, sid));
        retry.StatusCode.ShouldBe(HttpStatusCode.OK);
        var retryBody = await retry.Content.ReadAsStringAsync();
        retryBody.ShouldContain("committed");
        upstreamCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Thousand_calls_with_random_drops_produce_zero_duplicates()
    {
        _board.Handler = (_, body, _) =>
        {
            using var doc = JsonDocument.Parse(body);
            var id = doc.RootElement.GetProperty("id").GetInt32();
            var answer = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"seq":{{{id}}}}}""", Encoding.UTF8, "application/json"),
            };
            answer.Headers.Add(McpProxy.ReplayableHeader, "1"); // CB-1094: marked replayable so every drop exercises the retry path
            return Task.FromResult(answer);
        };

        var sid = await InitSessionAsync();
        var rng = new Random(404);
        for (var i = 1; i <= 1000; i++)
        {
            var payload = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = i,
                method = "tools/call",
                @params = new { name = "task_get", arguments = new { n = i } },
            });
            if (rng.Next(4) == 0)
            {
                // Simulate a dropped client read after sending, then a retry of the same request id.
                using var first = await _client.SendAsync(PostMcp(payload, sid));
                first.StatusCode.ShouldBe(HttpStatusCode.OK);
            }

            using var resp = await _client.SendAsync(PostMcp(payload, sid));
            resp.StatusCode.ShouldBe(HttpStatusCode.OK);
            var text = await resp.Content.ReadAsStringAsync();
            text.ShouldContain($"\"seq\":{i}");
        }

        _board.UpstreamCounts.Count.ShouldBe(1000);
        _board.UpstreamCounts.Values.ShouldAllBe(count => count == 1);
    }

    [Fact]
    public async Task Takeover_ends_the_old_session_cleanly()
    {
        var oldSid = await InitSessionAsync();
        var newSid = await InitSessionAsync();
        newSid.ShouldNotBe(oldSid);

        var oldCall = await _client.SendAsync(PostMcp("""{"jsonrpc":"2.0","id":9,"method":"tools/list"}""", oldSid));
        oldCall.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var newCall = await _client.SendAsync(PostMcp("""{"jsonrpc":"2.0","id":10,"method":"tools/list"}""", newSid));
        newCall.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CB3995_an_outage_in_an_http_session_is_not_a_loop_and_answered_repeats_still_are()
    {
        var sid = await InitSessionAsync();
        var away = true;
        var sent = 0;
        _board.Handler = (_, _, _) =>
        {
            sent++;
            return Task.FromResult(away
                ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>Bad Gateway</html>", Encoding.UTF8, "text/html") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""", Encoding.UTF8, "application/json") });
        };
        async Task<string> Call(int id)
        {
            var r = await _client.SendAsync(PostMcp($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"board_done","arguments":{"id":7} } }""", sid));
            r.StatusCode.ShouldBe(HttpStatusCode.OK);
            r.Headers.GetValues("Mcp-Session-Id").Single().ShouldBe(sid);
            return await r.Content.ReadAsStringAsync();
        }

        for (var i = 1; i <= 5; i++)
        {
            var text = await Call(i);
            text.ShouldContain("Wait about 30 seconds");
            text.ShouldContain($"\"id\":{i}");
        }

        away = false;
        for (var i = 6; i <= 9; i++)
        {
            (await Call(i)).ShouldContain("\"ok\":true");
        }

        sent.ShouldBe(9);
        (await Call(10)).ShouldContain("Loop detected");
        sent.ShouldBe(9);
    }

    [Theory]
    [InlineData("task_get", 12)]
    [InlineData("board_done", 5)]
    public async Task CB4207_a_loop_in_an_http_session_is_named_with_the_number_of_calls_for_its_tool(string tool, int calls)
    {
        var sid = await InitSessionAsync();
        async Task<string> Call(int id)
        {
            var r = await _client.SendAsync(PostMcp($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{"id":7} } }""", sid));
            return await r.Content.ReadAsStringAsync();
        }

        for (var i = 1; i < calls; i++) (await Call(i)).ShouldNotContain("Loop detected");

        using var answer = JsonDocument.Parse(await Call(calls));
        answer.RootElement.GetProperty("error").GetProperty("message").GetString().ShouldBe(
            $"Loop detected: {tool} was called {calls} times with the same arguments within 2 minutes. " +
            "Stop repeating it: change what you do, or end your turn (the board wakes you when something new arrives).");
    }

    [Fact]
    public async Task Stdio_shim_retries_transient_drops_and_tracks_Last_Event_ID()
    {
        var seenLastEventIds = new List<string?>();
        var callCount = 0;
        var handler = new LambdaHandler(req =>
        {
            callCount++;
            seenLastEventIds.Add(req.Headers.TryGetValues("Last-Event-ID", out var ids) ? ids.FirstOrDefault() : null);
            if (callCount == 1)
            {
                throw new HttpRequestException("connection reset");
            }

            if (callCount == 2)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("id: 77\nevent: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"ok\":true}}\n\n", Encoding.UTF8, "text/event-stream"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":2,"result":{"done":true}}""", Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var input = new StringReader(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}\n"
            + "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\"}\n");
        var output = new StringWriter();

        await McpStdioCommand.PumpAsync(http, "http://127.0.0.1:7789/mcp", "cbl_test", input, output, TextWriter.Null);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Length.ShouldBe(2);
        lines[0].ShouldContain("\"ok\":true");
        lines[1].ShouldContain("\"done\":true");
        seenLastEventIds.ShouldBe([null, null, "77"]);
    }

    private sealed class LambdaHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
