using System.Net;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

public sealed class McpProxyTests
{
    private sealed class RecordingHandler(Func<HttpRequestMessage, byte[], HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, byte[] Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Calls.Add((request, body));
            return respond(request, body);
        }
    }

    private sealed class Rig
    {
        public Rig(Func<HttpRequestMessage, byte[], HttpResponseMessage>? respond = null, TimeSpan? clientTimeout = null)
        {
            Handler = new RecordingHandler(respond ?? ((_, _) => Json200("""{"jsonrpc":"2.0","id":1,"result":{}}""")));
            var config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM" });
            // Like ClientApp's board HttpClient (CB-1101): no overall timeout unless a test sets one.
            var http = new HttpClient(Handler) { Timeout = clientTimeout ?? Timeout.InfiniteTimeSpan };
            Proxy = new McpProxy(http, config, Tokens, AgentTokens, Loops, new ActivityLog(new FakeTimeProvider()));
            Binding = new AgentBinding("BIM", "claude-web-1", Guid.NewGuid(), Guid.NewGuid());
            Token = Tokens.Issue(Binding);
        }

        public RecordingHandler Handler { get; }

        public LocalTokenRegistry Tokens { get; } = new();

        public FakeAgentTokens AgentTokens { get; } = new();

        public LoopDetector Loops { get; } = new();

        public McpProxy Proxy { get; }

        public AgentBinding Binding { get; }

        public string Token { get; }

        public async Task<DefaultHttpContext> SendAsync(byte[] body, string? bearer = null, string? agentHeader = null, string query = "?project=BIM", string? idempotencyKey = null)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/mcp";
            ctx.Request.QueryString = new QueryString(query);
            ctx.Request.ContentType = "application/json";
            ctx.Request.Headers.Accept = "application/json, text/event-stream";
            ctx.Request.Headers["Mcp-Protocol-Version"] = "2025-06-18";
            if (idempotencyKey is not null)
            {
                ctx.Request.Headers[McpProxy.IdempotencyHeader] = idempotencyKey;
            }
            if (bearer is not null)
            {
                ctx.Request.Headers.Authorization = $"Bearer {bearer}";
            }

            if (agentHeader is not null)
            {
                ctx.Request.Headers[McpProxy.AgentHeader] = agentHeader;
            }

            ctx.Request.Body = new MemoryStream(body);
            ctx.Response.Body = new MemoryStream();
            await Proxy.HandleAsync(ctx);
            return ctx;
        }
    }

    private static HttpResponseMessage Json200(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string ResponseText(DefaultHttpContext ctx) => Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());

    private static byte[] Call(string tool, string args, int id = 1) =>
        Encoding.UTF8.GetBytes($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{args}}}}}""");

    [Fact]
    public async Task Forwards_the_body_byte_for_byte_with_the_agent_jwt_to_the_project_endpoint()
    {
        var rig = new Rig();
        // Odd whitespace, key order and unicode escapes must survive untouched.
        var body = Encoding.UTF8.GetBytes("{ \"method\" :\"tools/list\",\n\t\"jsonrpc\":\"2.0\" , \"id\":7, \"x\":\"\\u00e9\" }  ");

        var ctx = await rig.SendAsync(body, bearer: rig.Token);

        ctx.Response.StatusCode.ShouldBe(200);
        var (req, sent) = rig.Handler.Calls.Single();
        sent.ShouldBe(body);
        req.RequestUri!.ToString().ShouldBe("https://board.test/mcp?project=BIM");
        req.Method.ShouldBe(HttpMethod.Post);
        req.Headers.Authorization!.Scheme.ShouldBe("Bearer");
        req.Headers.Authorization.Parameter.ShouldBe("agent-jwt-claude-web-1-0");
        req.Headers.Authorization.Parameter.ShouldNotBe(rig.Token); // the local token never leaves the machine
        req.Content!.Headers.ContentType!.ToString().ShouldBe("application/json");
        req.Headers.GetValues("Mcp-Protocol-Version").ShouldBe(["2025-06-18"]);
    }

    [Fact]
    public async Task Streams_the_server_response_back_unchanged()
    {
        const string sse = "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[]}}\n\n";
        var rig = new Rig((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            r.Headers.Add("Mcp-Session-Id", "abc");
            return r;
        });

        var ctx = await rig.SendAsync(Call("task_get", """{"key":"BIM-1"}"""), bearer: rig.Token);

        ctx.Response.StatusCode.ShouldBe(202);
        ctx.Response.ContentType.ShouldBe("text/event-stream; charset=utf-8");
        ctx.Response.Headers["Mcp-Session-Id"].ToString().ShouldBe("abc");
        ResponseText(ctx).ShouldBe(sse);
    }

    [Fact]
    public async Task Server_errors_are_passed_through_unchanged()
    {
        var rig = new Rig((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"detail":"paused: end your turn"}""", Encoding.UTF8, "application/problem+json") });
        var ctx = await rig.SendAsync(Call("board_done", "{}"), bearer: rig.Token);
        ctx.Response.StatusCode.ShouldBe(403);
        ResponseText(ctx).ShouldBe("""{"detail":"paused: end your turn"}""");
    }

    [Fact]
    public async Task Accepts_the_local_token_in_the_agent_header()
    {
        var rig = new Rig();
        var ctx = await rig.SendAsync(Call("ping", "{}"), agentHeader: rig.Token, query: "");
        ctx.Response.StatusCode.ShouldBe(200);
        rig.Handler.Calls.Single().Request.RequestUri!.Query.ShouldBe("?project=BIM");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cbl_not-a-real-token")]
    [InlineData("some-server-jwt")]
    public async Task Refuses_missing_or_unknown_local_tokens_without_calling_the_server(string? token)
    {
        var rig = new Rig();
        var ctx = await rig.SendAsync(Call("ping", "{}"), bearer: token);
        ctx.Response.StatusCode.ShouldBe(401);
        rig.Handler.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Refuses_a_revoked_local_token()
    {
        var rig = new Rig();
        rig.Tokens.RevokeAgent("claude-web-1");
        (await rig.SendAsync(Call("ping", "{}"), bearer: rig.Token)).Response.StatusCode.ShouldBe(401);
    }

    [Fact]
    public async Task Refuses_a_different_project_than_the_token_is_for()
    {
        var rig = new Rig();
        var ctx = await rig.SendAsync(Call("ping", "{}"), bearer: rig.Token, query: "?project=OTHER");
        ctx.Response.StatusCode.ShouldBe(403);
        rig.Handler.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Fifth_identical_tool_call_is_a_loop_stops_the_run_and_is_not_forwarded()
    {
        var rig = new Rig();
        var loops = new List<string>();
        using var reg = rig.Loops.Register(rig.Binding.RunId, loops.Add);

        for (var i = 1; i <= 4; i++)
        {
            // Same arguments in a different key order still count as the same call.
            var args = i % 2 == 0 ? """{"key":"BIM-1","note":"x"}""" : """{"note":"x","key":"BIM-1"}""";
            (await rig.SendAsync(Call("task_update", args, i), bearer: rig.Token)).Response.StatusCode.ShouldBe(200);
        }

        loops.ShouldBeEmpty();
        var fifth = await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}""", 5), bearer: rig.Token);

        loops.ShouldBe(["task_update"]);
        rig.Handler.Calls.Count.ShouldBe(4);
        var text = ResponseText(fifth);
        text.ShouldContain("\"id\":5");
        text.ShouldContain("Loop detected");
    }

    [Theory]
    [InlineData("task_get", 12)]
    [InlineData("task_update", 5)]
    public async Task CB4207_a_loop_is_named_with_the_number_of_calls_for_its_tool(string tool, int calls)
    {
        var rig = new Rig();
        for (var i = 1; i < calls; i++) ResponseText(await rig.SendAsync(Call(tool, "{}", i), bearer: rig.Token)).ShouldNotContain("Loop detected");

        using var answer = JsonDocument.Parse(ResponseText(await rig.SendAsync(Call(tool, "{}", calls), bearer: rig.Token)));
        answer.RootElement.GetProperty("error").GetProperty("message").GetString().ShouldBe(
            $"Loop detected: {tool} was called {calls} times with the same arguments within 2 minutes. " +
            "Stop repeating it: change what you do, or end your turn (the board wakes you when something new arrives).");
        LoopDetector.Reason(tool).ShouldBe($"loop: {tool} called {calls}× with the same arguments within 2 min");
    }

    [Fact]
    public async Task Repeated_board_wait_is_the_long_poll_not_a_loop()
    {
        // CB-403: an app the board can't wake calls board_wait again and again; each call sleeps on the board.
        var rig = new Rig();
        var loops = new List<string>();
        using var reg = rig.Loops.Register(rig.Binding.RunId, loops.Add);
        for (var i = 1; i <= 12; i++)
        {
            (await rig.SendAsync(Call("board_wait", "{}", i), bearer: rig.Token)).Response.StatusCode.ShouldBe(200);
        }

        loops.ShouldBeEmpty();
        rig.Handler.Calls.Count.ShouldBe(12);
    }

    [Fact]
    public async Task Different_arguments_or_tools_are_not_a_loop()
    {
        var rig = new Rig();
        var loops = new List<string>();
        using var reg = rig.Loops.Register(rig.Binding.RunId, loops.Add);
        for (var i = 0; i < 10; i++)
        {
            await rig.SendAsync(Call("task_get", $$"""{"key":"BIM-{{i}}"}"""), bearer: rig.Token);
            await rig.SendAsync(Call(i % 2 == 0 ? "board_inbox" : "board_status", $$"""{"page":{{i / 2}}}"""), bearer: rig.Token);
        }

        loops.ShouldBeEmpty();
        rig.Handler.Calls.Count.ShouldBe(20);
    }

    [Fact]
    public async Task Batched_requests_are_observed_too()
    {
        var rig = new Rig();
        var loops = new List<string>();
        using var reg = rig.Loops.Register(rig.Binding.RunId, loops.Add);
        var one = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"board_done","arguments":{"n":1}}}""";
        var batch = Encoding.UTF8.GetBytes($"[{one},{one},{one},{one},{one}]");
        await rig.SendAsync(batch, bearer: rig.Token);
        loops.ShouldBe(["board_done"]);
    }

    [Fact]
    public async Task Non_json_bodies_are_forwarded_as_is()
    {
        var rig = new Rig();
        var body = Encoding.UTF8.GetBytes("not json at all");
        await rig.SendAsync(body, bearer: rig.Token);
        rig.Handler.Calls.Single().Body.ShouldBe(body);
    }

    [Fact]
    public async Task A_401_from_the_server_refreshes_the_agent_jwt_once_and_retries()
    {
        var n = 0;
        var rig = new Rig((_, _) => ++n == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Json200("{}"));
        var body = Call("ping", "{}");
        var ctx = await rig.SendAsync(body, bearer: rig.Token);

        ctx.Response.StatusCode.ShouldBe(200);
        rig.Handler.Calls.Count.ShouldBe(2);
        rig.Handler.Calls[1].Body.ShouldBe(rig.Handler.Calls[0].Body);
        rig.AgentTokens.Invalidations.ShouldBe(1);
        rig.Handler.Calls[1].Request.Headers.Authorization!.Parameter.ShouldBe("agent-jwt-claude-web-1-1");
    }

    [Fact]
    public async Task A_502_is_retried_with_back_off_then_succeeds_for_a_non_tool_call()
    {
        // CB-85: an API restart (502/503/504) must not break a read-only call.
        var n = 0;
        var rig = new Rig((_, _) => Interlocked.Increment(ref n) == 1
            ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : Json200("""{"jsonrpc":"2.0","id":1,"result":{}}"""));
        rig.Proxy.RetryDelays = [TimeSpan.Zero];

        var ctx = await rig.SendAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""), bearer: rig.Token);

        ctx.Response.StatusCode.ShouldBe(200);
        rig.Handler.Calls.Count.ShouldBe(2);
        ResponseText(ctx).ShouldContain("\"id\":1");
    }

    [Fact]
    public async Task A_refused_connection_is_retried_for_a_tools_call_because_it_never_reached_the_board()
    {
        var n = 0;
        var rig = new Rig((_, _) => Interlocked.Increment(ref n) == 1
            ? throw Refused()
            : Json200("""{"jsonrpc":"2.0","id":1,"result":{}}"""));
        rig.Proxy.RetryDelays = [TimeSpan.Zero];

        var ctx = await rig.SendAsync(Call("task_get", """{"key":"BIM-1"}"""), bearer: rig.Token);

        ctx.Response.StatusCode.ShouldBe(200);
        rig.Handler.Calls.Count.ShouldBe(2);
    }

    // What SocketsHttpHandler throws when no connection could be made.
    private static HttpRequestException Refused() => new(HttpRequestError.ConnectionError, "connection refused");

    [Theory]
    [InlineData(HttpRequestError.ResponseEnded)]
    [InlineData(HttpRequestError.Unknown)] // a reset while sending or waiting
    public async Task CB3995_a_tools_call_whose_connection_was_lost_is_sent_once_because_the_board_may_have_done_it(HttpRequestError lost)
    {
        var rig = new Rig((_, _) => throw new HttpRequestException(lost, "An error occurred while sending the request."));
        rig.Proxy.RetryDelays = [TimeSpan.Zero, TimeSpan.Zero];

        ShouldSayTheBoardIsAway(await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}"""), bearer: rig.Token));
        rig.Handler.Calls.Count.ShouldBe(1);

        // With a key the board does the write once, however often it arrives; and a request that writes nothing may be repeated.
        await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"y"}"""), bearer: rig.Token, idempotencyKey: "call-1");
        rig.Handler.Calls.Count.ShouldBe(4);
        await rig.SendAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""), bearer: rig.Token);
        rig.Handler.Calls.Count.ShouldBe(7);
    }

    // CB-2196: what SocketsHttpHandler throws when a connect runs past BoardHttp.ConnectTimeout.
    private static TaskCanceledException ConnectTimedOut() =>
        new("A connection could not be established within the configured ConnectTimeout.", new TimeoutException());

    [Fact]
    public async Task A_connect_timeout_is_retried_for_a_tools_call_because_it_never_reached_the_board()
    {
        var n = 0;
        var rig = new Rig((_, _) => Interlocked.Increment(ref n) == 1
            ? throw ConnectTimedOut()
            : Json200("""{"jsonrpc":"2.0","id":1,"result":{}}"""));
        rig.Proxy.RetryDelays = [TimeSpan.Zero];

        var ctx = await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}"""), bearer: rig.Token);

        ctx.Response.StatusCode.ShouldBe(200);
        rig.Handler.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_connect_timeout_is_retried_for_a_non_tool_call()
    {
        var n = 0;
        var rig = new Rig((_, _) => Interlocked.Increment(ref n) == 1
            ? throw ConnectTimedOut()
            : Json200("""{"jsonrpc":"2.0","id":1,"result":{}}"""));
        rig.Proxy.RetryDelays = [TimeSpan.Zero];

        var ctx = await rig.SendAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""), bearer: rig.Token);

        ctx.Response.StatusCode.ShouldBe(200);
        rig.Handler.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Connect_timeouts_past_the_retries_are_answered_instead_of_escaping()
    {
        var rig = new Rig((_, _) => throw ConnectTimedOut());
        rig.Proxy.RetryDelays = [TimeSpan.Zero, TimeSpan.Zero];

        var ctx = await rig.SendAsync(Call("task_get", """{"key":"BIM-1"}"""), bearer: rig.Token);

        ShouldSayTheBoardIsAway(ctx);
        rig.Handler.Calls.Count.ShouldBe(3);
    }

    [Fact]
    public async Task A_tools_call_timeout_is_not_retried_when_the_client_has_an_overall_timeout()
    {
        // An overall timeout can fire after the board ran the call: never replay a write then (CB-514).
        var rig = new Rig((_, _) => throw ConnectTimedOut(), clientTimeout: TimeSpan.FromSeconds(100));
        rig.Proxy.RetryDelays = [TimeSpan.Zero];

        var ctx = await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}"""), bearer: rig.Token);

        ShouldSayTheBoardIsAway(ctx);
        rig.Handler.Calls.Count.ShouldBe(1);
    }

    // CB-3995: a JSON-RPC error the agent can act on, not a web server's error page.
    private static void ShouldSayTheBoardIsAway(DefaultHttpContext ctx, int id = 1)
    {
        ctx.Response.StatusCode.ShouldBe(200);
        using var doc = System.Text.Json.JsonDocument.Parse(ResponseText(ctx));
        doc.RootElement.GetProperty("id").GetInt32().ShouldBe(id);
        var text = doc.RootElement.GetProperty("error").GetProperty("message").GetString()!;
        text.ShouldContain("Wait about 30 seconds");
        text.ShouldContain("task_get, board_inbox");
        text.ShouldNotContain("<html>");
    }

    private static HttpResponseMessage GatewayPage(HttpStatusCode status = HttpStatusCode.BadGateway) =>
        new(status) { Content = new StringContent("<html>Bad Gateway</html>", Encoding.UTF8, "text/html") };

    [Theory]
    [InlineData("502")]
    [InlineData("503")]
    [InlineData("504")]
    [InlineData("no connection")]
    [InlineData("time limit")]
    [InlineData("broken off")]
    [InlineData("broken off after its first bytes")]
    [InlineData("no token")]
    public async Task CB3995_calls_without_an_answer_from_the_board_are_not_a_loop(string outage)
    {
        var away = true;
        var rig = new Rig((_, _) => !away ? Json200("""{"jsonrpc":"2.0","id":1,"result":{}}""") : outage switch
        {
            "no connection" => throw Refused(),
            "time limit" => throw ConnectTimedOut(),
            "broken off" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) { Headers = { ContentLength = 7 } } },
            "broken off after its first bytes" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BrokenStream("{\"jsonrpc\":")) { Headers = { ContentLength = 70, ContentType = new("application/json") } },
            },
            "no token" => throw new Coordboard.Client.Server.ServerApiException(502, "POST /token → 502: <html>Bad Gateway</html>"),
            _ => GatewayPage((HttpStatusCode)int.Parse(outage, System.Globalization.CultureInfo.InvariantCulture)),
        });
        rig.Proxy.RetryDelays = [];
        var loops = new List<string>();
        using var reg = rig.Loops.Register(rig.Binding.RunId, loops.Add);

        for (var i = 1; i <= 7; i++)
        {
            var answer = await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}""", i), bearer: rig.Token);
            ShouldSayTheBoardIsAway(answer, i);
            answer.Response.ContentLength.ShouldBeNull();
        }

        away = false;
        var back = await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}"""), bearer: rig.Token);

        ResponseText(back).ShouldContain("result");
        rig.Handler.Calls.Count.ShouldBe(8, "each call was sent once");
        loops.ShouldBeEmpty();
        rig.Loops.IsLooping(rig.Binding.RunId).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a run started by hand has no loop handler
    public async Task CB3995_an_outage_between_answered_calls_keeps_their_count(bool registered)
    {
        var away = false;
        var rig = new Rig((_, _) => away ? GatewayPage() : Json200("""{"jsonrpc":"2.0","id":1,"result":{}}"""));
        var loops = new List<string>();
        using var reg = registered ? rig.Loops.Register(rig.Binding.RunId, loops.Add) : null;
        Task<DefaultHttpContext> Send() => rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}"""), bearer: rig.Token);

        ResponseText(await Send()).ShouldContain("result");
        ResponseText(await Send()).ShouldContain("result");
        away = true;
        ShouldSayTheBoardIsAway(await Send());
        ShouldSayTheBoardIsAway(await Send());
        away = false;
        ResponseText(await Send()).ShouldContain("result");
        ResponseText(await Send()).ShouldContain("result");
        ResponseText(await Send()).ShouldContain("Loop detected", Case.Sensitive, "the fifth call after four answered ones");

        rig.Handler.Calls.Count.ShouldBe(6);
        loops.ShouldBe(registered ? ["task_update"] : []);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task CB3995_calls_the_board_refuses_still_count(HttpStatusCode status)
    {
        var rig = new Rig((_, _) => new HttpResponseMessage(status) { Content = new StringContent("no") });
        for (var i = 1; i <= 4; i++)
        {
            (await rig.SendAsync(Call("task_update", "{}", i), bearer: rig.Token)).Response.StatusCode.ShouldBe((int)status);
        }

        ResponseText(await rig.SendAsync(Call("task_update", "{}", 5), bearer: rig.Token)).ShouldContain("Loop detected");
    }

    [Fact]
    public async Task CB3995_over_stdio_a_call_in_an_outage_is_sent_once_and_never_a_loop()
    {
        // The bridge sends a 502 again up to three times: two calls of the agent were eight here, and the fifth ended the run.
        var away = true;
        var rig = new Rig((_, _) => away ? GatewayPage() : Json200("""{"jsonrpc":"2.0","id":9,"result":{"done":true}}"""));
        var loops = new List<string>();
        using var reg = rig.Loops.Register(rig.Binding.RunId, loops.Add);
        using var http = new HttpClient(new ProxyHandler(rig));
        async Task<string[]> Pump(int from, int count)
        {
            var output = new StringWriter();
            var input = string.Join('\n', Enumerable.Range(from, count).Select(i => Encoding.UTF8.GetString(Call("task_update", """{"key":"BIM-1","note":"x"}""", i))));
            await McpStdioCommand.PumpAsync(http, "http://127.0.0.1:7788/mcp?project=BIM", rig.Token, new StringReader(input), output, TextWriter.Null);
            return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        var lines = await Pump(1, 5);
        rig.Handler.Calls.Count.ShouldBe(5, "a write the board may have done is not sent again by itself");
        away = false;
        var back = await Pump(6, 1);

        lines.Length.ShouldBe(5);
        lines.ShouldAllBe(l => l.Contains("Wait about 30 seconds") && !l.Contains("html"));
        back.ShouldHaveSingleItem().ShouldContain("\"done\":true");
        loops.ShouldBeEmpty();
    }

    private sealed class AnswerHandler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer());
    }

    /// <summary>The bridge's HTTP client, straight into the proxy.</summary>
    private sealed class ProxyHandler(Rig rig) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var ctx = await rig.SendAsync(await request.Content!.ReadAsByteArrayAsync(cancellationToken), request.Headers.Authorization!.Parameter);
            return new HttpResponseMessage((HttpStatusCode)ctx.Response.StatusCode)
            {
                Content = new StringContent(ResponseText(ctx), Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>An answer whose connection breaks after <paramref name="first"/>.</summary>
    private sealed class BrokenStream(string first = "") : MemoryStream
    {
        private byte[]? _first = first.Length == 0 ? null : Encoding.UTF8.GetBytes(first);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var bytes = Interlocked.Exchange(ref _first, null) ?? throw new IOException("The response ended prematurely.");
            bytes.CopyTo(buffer);
            return ValueTask.FromResult(bytes.Length);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            throw new IOException("The response ended prematurely.");
    }

    /// <summary>A real connection: the server reads the whole call, answers with <paramref name="answer"/> and hangs up.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 70\r\n\r\n{\"jsonrpc\":")]
    [InlineData("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")]
    public async Task CB3995_the_bridge_sends_a_tools_call_once_when_its_answer_is_lost(string answer)
    {
        var call = Encoding.UTF8.GetString(Call("task_update", """{"key":"BIM-1","note":"x"}""", 4));
        using var server = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var arrived = 0;
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await server.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var got = new StringBuilder();
                var buffer = new byte[4096];
                while (!got.ToString().Contains(call, StringComparison.Ordinal) && await stream.ReadAsync(buffer) is > 0 and var n)
                {
                    got.Append(Encoding.UTF8.GetString(buffer, 0, n));
                }

                Interlocked.Increment(ref arrived);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(answer));
            }
        });
        using var http = new HttpClient();
        var output = new StringWriter();

        await McpStdioCommand.PumpAsync(http, $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/mcp", "t", new StringReader(call), output, TextWriter.Null);
        server.Stop();
        await Should.ThrowAsync<Exception>(() => serving); // the accept ended with the server

        arrived.ShouldBe(1);
        using var doc = System.Text.Json.JsonDocument.Parse(output.ToString());
        doc.RootElement.GetProperty("id").GetInt32().ShouldBe(4);
        output.ToString().ShouldContain("Wait about 30 seconds");
    }

    [Fact]
    public async Task CB3995_the_bridge_sends_a_tools_call_again_when_no_connection_was_made()
    {
        var n = 0;
        using var http = new HttpClient(new AnswerHandler(() => ++n < 3 ? throw Refused() : Json200("""{"jsonrpc":"2.0","id":1,"result":{"done":true}}""")));
        var output = new StringWriter();

        await McpStdioCommand.PumpAsync(http, "http://127.0.0.1:7788/mcp", "t", new StringReader(Encoding.UTF8.GetString(Call("task_update", "{}"))), output, TextWriter.Null);

        n.ShouldBe(3);
        output.ToString().ShouldContain("\"done\":true");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task A_tools_call_answered_502_or_504_is_not_retried_because_the_board_may_have_run_it(HttpStatusCode status)
    {
        // CB-85 review: board tools are not replay-safe; the board has no idempotency dedupe.
        var rig = new Rig((_, _) => new HttpResponseMessage(status));
        rig.Proxy.RetryDelays = [TimeSpan.Zero];

        var ctx = await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}"""), bearer: rig.Token, idempotencyKey: "call-1");

        ShouldSayTheBoardIsAway(ctx);
        rig.Handler.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_tools_call_answered_503_with_Retry_After_is_retried()
    {
        // The API says it has not started yet: no work was done.
        var n = 0;
        var rig = new Rig((_, _) =>
        {
            if (Interlocked.Increment(ref n) == 1)
            {
                var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                busy.Headers.TryAddWithoutValidation("Retry-After", "0");
                return busy;
            }

            return Json200("""{"jsonrpc":"2.0","id":1,"result":{}}""");
        });
        rig.Proxy.RetryDelays = [TimeSpan.Zero];

        var ctx = await rig.SendAsync(Call("task_update", """{"key":"BIM-1","note":"x"}"""), bearer: rig.Token);

        ctx.Response.StatusCode.ShouldBe(200);
        rig.Handler.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Tools_call_adds_W3C_traceparent_to_meta_and_header_and_reuses_host_traceparent()
    {
        var rig = new Rig();
        var ctx1 = await rig.SendAsync(Call("task_get", """{"key":"BIM-1"}""", 1), bearer: rig.Token);
        ctx1.Response.StatusCode.ShouldBe(200);
        var (req1, sent1) = rig.Handler.Calls[0];
        var tp1 = req1.Headers.GetValues("traceparent").Single();
        System.Diagnostics.ActivityContext.TryParse(tp1, null, out _).ShouldBeTrue();
        Encoding.UTF8.GetString(sent1).ShouldContain($"\"traceparent\":\"{tp1}\"");

        const string hostTp = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        var withMeta = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{{\"name\":\"task_get\",\"arguments\":{{\"key\":\"BIM-2\"}},\"_meta\":{{\"traceparent\":\"{hostTp}\"}}}}}}");
        var ctx2 = await rig.SendAsync(withMeta, bearer: rig.Token);
        ctx2.Response.StatusCode.ShouldBe(200);
        var (req2, sent2) = rig.Handler.Calls[1];
        req2.Headers.GetValues("traceparent").Single().ShouldBe(hostTp);
        Encoding.UTF8.GetString(sent2).ShouldContain(hostTp);
    }
}
