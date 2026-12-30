using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2080: attaching the console to the agent's live Kilo session over <c>kilo serve</c>. No process starts; the newest
/// top-level conversation in the agent's folder is attached; the server's events stream into console updates; Stop aborts
/// that conversation; detaching leaves the Kilo server and the person's window running.
/// </summary>
public sealed class KiloServeAttachTests
{
    private static readonly CredentialName Key = CredentialKeys.KiloSessionPassword("BIM", "kilo-dev");
    private static readonly KiloSessionTarget Target = new("kilo-dev", 47800, "/work/kilo-dev", Key);

    private sealed class FakeHost : IConsoleHost
    {
        public string McpUrl => "http://127.0.0.1:7788/mcp";

        public KiloSessionTarget? Target { get; set; } = KiloServeAttachTests.Target;

        public bool IsWakeRunning(string handle) => false;

        public bool HasPendingWake(string handle) => false;

        public Task<RunTakeover> TakeOverRunAsync(string handle, string reason, CancellationToken ct = default) => Task.FromResult(RunTakeover.NoRun);

        public void NotifyConsoleTurnEnded(string handle) { }

        public string App { get; set; } = "kilo-code";

        public string? AppOf(string handle) => App;

        public void AttachConsole(ConsoleSessionManager console) { }

        public AttachedRunView? AttachedFor(string handle) => null;

        public bool IsAttachedOnly(string handle) => false;

        public KiloSessionTarget? KiloSession(string handle) => Target;
    }

    private sealed class FakeCredentials : ICredentialStore
    {
        public string Name => "fake";

        public string? Password { get; set; } = "pw-1";

        public Task<byte[]?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Password is null || key != Key.Name ? null : Encoding.UTF8.GetBytes(Password));

        public Task SetAsync(string key, byte[] secret, CancellationToken ct = default) => Task.CompletedTask;

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(false);
    }

    /// <summary>A fake <c>kilo serve</c>: session list, status, prompt_async, abort and a pushable event stream.</summary>
    private sealed class FakeKiloServe : HttpMessageHandler
    {
        private readonly object _gate = new();
        public string Password { get; set; } = "pw-1";
        public bool Down;
        public string SessionsJson { get; set; } = "[]";
        public volatile bool Busy;
        public HttpStatusCode PromptStatus = HttpStatusCode.NoContent;
        public List<string> Prompts { get; } = [];
        public List<string> PromptSessions { get; } = [];
        public List<string> Aborts { get; } = [];
        public List<string> Paths { get; } = [];
        public TaskCompletionSource EventConnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Prompted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private PushStream? _eventStream;

        public void Push(string type, object properties)
        {
            var line = "data: " + JsonSerializer.Serialize(new { type, properties }) + "\n\n";
            lock (_gate) _eventStream?.Push(Encoding.UTF8.GetBytes(line));
        }

        public void PushRaw(string text)
        {
            lock (_gate) _eventStream?.Push(Encoding.UTF8.GetBytes(text));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) throw new HttpRequestException("connection refused");
            var auth = request.Headers.Authorization?.Parameter;
            if (auth != Convert.ToBase64String(Encoding.UTF8.GetBytes($"kilo:{Password}")))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            var path = request.RequestUri!.AbsolutePath;
            lock (_gate) Paths.Add(request.RequestUri.PathAndQuery);
            if (path == "/session" && request.Method == HttpMethod.Get)
            {
                return Json(SessionsJson);
            }

            if (path == "/session/status")
            {
                return Json(Busy ? "{\"ses_new\":{\"type\":\"busy\"}}" : "{}");
            }

            if (path.EndsWith("/prompt_async", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                if (PromptStatus != HttpStatusCode.NoContent) return new HttpResponseMessage(PromptStatus);
                var body = await request.Content!.ReadAsStringAsync(ct);
                var session = path.Split('/')[2];
                lock (_gate)
                {
                    PromptSessions.Add(session);
                    Prompts.Add(body);
                }

                Prompted.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (path.EndsWith("/abort", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                lock (_gate) Aborts.Add(path.Split('/')[2]);
                return Json("true");
            }

            if (path == "/event" && request.Method == HttpMethod.Get)
            {
                var stream = new PushStream();
                lock (_gate) _eventStream = stream;
                EventConnected.TrySetResult();
                var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
                res.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return res;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    /// <summary>A stream the fake server pushes event text into and that blocks a reader until text arrives or it is cancelled.</summary>
    private sealed class PushStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = [];
        private int _offset;

        public void Push(byte[] bytes) => _chunks.Writer.TryWrite(bytes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
                if (!_chunks.Reader.TryRead(out var next)) continue;
                _current = next;
                _offset = 0;
            }

            var n = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsSpan(_offset, n).CopyTo(buffer.Span);
            _offset += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static (KiloServeAttach Attach, FakeKiloServe Serve, FakeHost Host, FakeCredentials Credentials, ActivityLog Log) Make()
    {
        var serve = new FakeKiloServe();
        var host = new FakeHost();
        var credentials = new FakeCredentials();
        var log = new ActivityLog(new FakeTimeProvider(HostHarness.Start));
        return (new KiloServeAttach(host, new CredentialVault(credentials), log, serve), serve, host, credentials, log);
    }

    private static string Sessions(params (string Id, long Updated, string Title, string? Parent)[] sessions) =>
        JsonSerializer.Serialize(sessions.Select(s => new
        {
            id = s.Id,
            title = s.Title,
            parentID = s.Parent,
            time = new { created = 100L, updated = s.Updated },
        }));

    [Fact]
    public async Task CB2080_attach_picks_the_newest_top_level_kilo_conversation_in_the_folder()
    {
        var (attach, serve, _, _, _) = Make();
        serve.SessionsJson = Sessions(("ses_old", 1000, "Older work", null), ("ses_new", 5000, "Current work", null), ("ses_child", 9999, "Subagent", "ses_new"));

        var result = await attach.AttachAsync("kilo-dev");

        result.Refused.ShouldBeNull();
        result.Session.ShouldNotBeNull();
        result.Conversation.ShouldBe("ses_new");
        result.Title.ShouldBe("Current work");
        result.UpdatedAt.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(5000));
        serve.Paths.ShouldContain(p => p.StartsWith("/session?roots=true", StringComparison.Ordinal) && p.Contains("directory=%2Fwork%2Fkilo-dev", StringComparison.Ordinal));
        serve.Paths.ShouldNotContain(p => p == "/session", "attach creates no conversation");
        serve.Prompts.ShouldBeEmpty();
        await result.Session!.DisposeAsync();
    }

    [Fact]
    public async Task CB2080_attach_refuses_plainly_without_a_registered_live_kilo_session()
    {
        var (attach, serve, host, _, _) = Make();
        host.Target = null;

        var result = await attach.AttachAsync("kilo-dev");

        result.Session.ShouldBeNull();
        var refused = result.Refused ?? "";
        refused.ShouldContain("no live Kilo session is registered for @kilo-dev");
        refused.ShouldContain("coordboard-client kilo-session kilo-dev --start");
        serve.Paths.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3469_an_agent_of_another_app_gets_no_kilo_advice()
    {
        var (attach, serve, host, _, _) = Make();
        host.Target = null;
        host.App = "claude-code";

        var refused = (await attach.AttachAsync("kilo-dev")).Refused ?? "";

        refused.ShouldContain("in use in a claude-code session");
        refused.ShouldNotContain("kilo-session");
        refused.ShouldNotContain("kilo serve");
        serve.Paths.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB2080_attach_refuses_plainly_when_the_kilo_server_refuses_the_password_or_is_not_reachable()
    {
        var (attach, serve, _, credentials, _) = Make();
        credentials.Password = "wrong";
        ((await attach.AttachAsync("kilo-dev")).Refused ?? "").ShouldContain("refused the password");
        credentials.Password = "pw-1";
        serve.Down = true;
        ((await attach.AttachAsync("kilo-dev")).Refused ?? "").ShouldContain("can't be reached");
        serve.Down = false;
        serve.SessionsJson = "[]";
        ((await attach.AttachAsync("kilo-dev")).Refused ?? "").ShouldContain("no Kilo conversation was found for @kilo-dev in /work/kilo-dev");
        credentials.Password = null;
        ((await attach.AttachAsync("kilo-dev")).Refused ?? "").ShouldContain("is not running");
    }

    [Fact]
    public async Task CB2080_a_prompt_streams_kilo_events_and_ends_with_the_turn_close()
    {
        var (_, serve, _, _, log) = Make();
        var session = new KiloServeSession(Target, "pw-1", "ses_new", "Current work", DateTimeOffset.FromUnixTimeMilliseconds(5000), log, serve);
        var updates = new ConcurrentQueue<AcpSessionUpdateEvent>();
        session.UpdateReceived += updates.Enqueue;
        session.Start();
        await serve.EventConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var prompt = session.PromptAsync("fix the test");
        await serve.Prompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        serve.PromptSessions.ShouldBe(["ses_new"]);
        serve.Prompts.Single().ShouldContain("\"text\":\"fix the test\"");
        serve.Paths.ShouldContain(p => p == "/event?directory=%2Fwork%2Fkilo-dev");
        serve.Paths.ShouldContain(p => p.StartsWith("/session/status?", StringComparison.Ordinal) && p.Contains("directory=%2Fwork%2Fkilo-dev", StringComparison.Ordinal));

        serve.Push("session.next.text.delta", new { timestamp = 1, sessionID = "ses_new", assistantMessageID = "msg_1", textID = "t1", delta = "Hello " });
        serve.Push("session.next.text.delta", new { timestamp = 2, sessionID = "ses_new", assistantMessageID = "msg_1", textID = "t1", delta = "world" });
        serve.Push("session.next.reasoning.delta", new { timestamp = 3, sessionID = "ses_new", assistantMessageID = "msg_1", reasoningID = "r1", delta = "thinking" });
        serve.Push("session.next.tool.called", new { timestamp = 4, sessionID = "ses_new", assistantMessageID = "msg_1", callID = "call_1", tool = "bash", input = new { command = "ls" }, provider = new { executed = true } });
        serve.Push("session.next.tool.success", new { timestamp = 5, sessionID = "ses_new", assistantMessageID = "msg_1", callID = "call_1", content = new[] { new { type = "text", text = "a.txt" } }, result = "a.txt", structured = new { }, provider = new { executed = true } });
        serve.Push("session.next.tool.called", new { timestamp = 6, sessionID = "ses_new", assistantMessageID = "msg_1", callID = "call_2", tool = "read", input = new { path = "x" }, provider = new { executed = true } });
        serve.Push("session.next.tool.failed", new { timestamp = 7, sessionID = "ses_new", assistantMessageID = "msg_1", callID = "call_2", error = new { type = "unknown", message = "boom" }, provider = new { executed = true } });
        serve.Push("session.next.text.delta", new { timestamp = 8, sessionID = "ses_other", assistantMessageID = "msg_9", textID = "t9", delta = "not ours" });
        serve.Push("session.turn.close", new { sessionID = "ses_new", reason = "completed" });

        var delivery = await prompt.WaitAsync(TimeSpan.FromSeconds(5));
        delivery.Ok.ShouldBeTrue(delivery.Detail);
        delivery.StopReason.ShouldBe("end_turn");
        await HostHarness.Eventually(() => updates.Count >= 7);
        var list = updates.ToList();
        list.Where(u => u.Kind == "assistant_message_chunk").Select(u => JsonSerializer.Serialize(u.Data))
            .ShouldBe(["""{"messageId":"msg_1","text":"Hello "}""", """{"messageId":"msg_1","text":"world"}"""]);
        JsonSerializer.Serialize(list.Single(u => u.Kind == "thought_chunk").Data).ShouldContain("\"thinking\"");
        list.ShouldNotContain(u => JsonSerializer.Serialize(u.Data).Contains("not ours", StringComparison.Ordinal));

        var calls = list.Where(u => u.Kind == "tool_call").Select(u => JsonSerializer.SerializeToElement(u.Data)).ToList();
        calls.Count.ShouldBe(4);
        calls[0].GetProperty("toolCallId").GetString().ShouldBe("call_1");
        calls[0].GetProperty("name").GetString().ShouldBe("bash");
        calls[0].GetProperty("kind").GetString().ShouldBe("execute");
        calls[0].GetProperty("status").GetString().ShouldBe("in_progress");
        calls[0].GetProperty("rawInput").GetProperty("command").GetString().ShouldBe("ls");
        calls[1].GetProperty("toolCallId").GetString().ShouldBe("call_1");
        calls[1].GetProperty("status").GetString().ShouldBe("completed");
        calls[1].GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("a.txt");
        calls[2].GetProperty("toolCallId").GetString().ShouldBe("call_2");
        calls[2].GetProperty("status").GetString().ShouldBe("in_progress");
        calls[3].GetProperty("toolCallId").GetString().ShouldBe("call_2");
        calls[3].GetProperty("status").GetString().ShouldBe("failed");
        calls[3].GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("boom");

        // Detach: the session ends as closed, and nothing on the Kilo server is aborted or stopped.
        await session.DisposeAsync();
        (await session.Ended.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("the console session was closed");
        serve.Aborts.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB2080_live_kilo_message_part_events_stream_text_reasoning_and_tool_calls()
    {
        var (_, serve, _, _, log) = Make();
        await using var session = new KiloServeSession(Target, "pw-1", "ses_new", null, null, log, serve);
        var updates = new ConcurrentQueue<AcpSessionUpdateEvent>();
        session.UpdateReceived += updates.Enqueue;
        session.Start();
        await serve.EventConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var prompt = session.PromptAsync("say hello");
        await serve.Prompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        serve.Push("message.updated", new { sessionID = "ses_new", info = new { id = "msg_user", role = "user" } });
        serve.Push("message.part.updated", new { sessionID = "ses_new", part = new { id = "prt_user", sessionID = "ses_new", messageID = "msg_user", type = "text", text = "say hello" }, time = 1 });
        serve.Push("message.part.delta", new { sessionID = "ses_new", messageID = "msg_user", partID = "prt_user", field = "text", delta = "not assistant" });
        serve.Push("message.updated", new { sessionID = "ses_new", info = new { id = "msg_a1", role = "assistant" } });
        serve.Push("message.part.updated", new { sessionID = "ses_new", part = new { id = "prt_r1", sessionID = "ses_new", messageID = "msg_a1", type = "reasoning", text = "", time = new { start = 1 } }, time = 1 });
        serve.Push("message.part.delta", new { sessionID = "ses_new", messageID = "msg_a1", partID = "prt_r1", field = "text", delta = "Think" });
        serve.Push("message.part.updated", new { sessionID = "ses_new", part = new { id = "prt_t1", sessionID = "ses_new", messageID = "msg_a1", type = "text", text = "", time = new { start = 2 } }, time = 2 });
        serve.Push("message.part.delta", new { sessionID = "ses_new", messageID = "msg_a1", partID = "prt_t1", field = "text", delta = "Hello " });
        serve.Push("message.part.delta", new { sessionID = "ses_new", messageID = "msg_a1", partID = "prt_t1", field = "text", delta = "world" });
        serve.Push("message.part.updated", new { sessionID = "ses_new", part = new { id = "prt_t1", sessionID = "ses_new", messageID = "msg_a1", type = "text", text = "Hello world", time = new { start = 2, end = 3 } }, time = 3 });
        serve.Push("message.part.updated", new { sessionID = "ses_new", part = new { id = "prt_tool1", sessionID = "ses_new", messageID = "msg_a1", type = "tool", callID = "call_1", tool = "bash", state = new { status = "running", input = new { command = "ls" }, title = "Run ls", metadata = new { }, time = new { start = 4 } } }, time = 4 });
        serve.Push("message.part.updated", new { sessionID = "ses_new", part = new { id = "prt_tool1", sessionID = "ses_new", messageID = "msg_a1", type = "tool", callID = "call_1", tool = "bash", state = new { status = "completed", input = new { command = "ls" }, output = "a.txt", title = "Run ls", metadata = new { }, time = new { start = 4, end = 5 } } }, time = 5 });
        serve.Push("message.part.updated", new { sessionID = "ses_new", part = new { id = "prt_tool2", sessionID = "ses_new", messageID = "msg_a1", type = "tool", callID = "call_2", tool = "read", state = new { status = "error", input = new { path = "x" }, error = "boom", metadata = new { }, time = new { start = 6, end = 7 } } }, time = 7 });
        serve.Push("message.part.delta", new { sessionID = "ses_other", messageID = "msg_other", partID = "prt_other", field = "text", delta = "not ours" });
        serve.Push("session.turn.close", new { sessionID = "ses_new", reason = "completed" });

        var delivery = await prompt.WaitAsync(TimeSpan.FromSeconds(5));
        delivery.Ok.ShouldBeTrue(delivery.Detail);
        await HostHarness.Eventually(() => updates.Count(u => u.Kind == "tool_call") >= 3);
        var list = updates.ToList();
        list.Where(u => u.Kind == "assistant_message_chunk").Select(u => JsonSerializer.Serialize(u.Data))
            .ShouldBe(["""{"messageId":"msg_a1","text":"Hello "}""", """{"messageId":"msg_a1","text":"world"}"""]);
        list.Where(u => u.Kind == "thought_chunk").Select(u => JsonSerializer.Serialize(u.Data))
            .ShouldBe(["""{"messageId":"msg_a1","text":"Think"}"""]);
        list.ShouldNotContain(u => JsonSerializer.Serialize(u.Data).Contains("not assistant", StringComparison.Ordinal));
        list.ShouldNotContain(u => JsonSerializer.Serialize(u.Data).Contains("not ours", StringComparison.Ordinal));

        var calls = list.Where(u => u.Kind == "tool_call").Select(u => JsonSerializer.SerializeToElement(u.Data)).ToList();
        calls.Count.ShouldBe(3);
        calls[0].GetProperty("toolCallId").GetString().ShouldBe("call_1");
        calls[0].GetProperty("name").GetString().ShouldBe("bash");
        calls[0].GetProperty("kind").GetString().ShouldBe("execute");
        calls[0].GetProperty("status").GetString().ShouldBe("in_progress");
        calls[0].GetProperty("title").GetString().ShouldBe("Run ls");
        calls[0].GetProperty("rawInput").GetProperty("command").GetString().ShouldBe("ls");
        calls[1].GetProperty("toolCallId").GetString().ShouldBe("call_1");
        calls[1].GetProperty("status").GetString().ShouldBe("completed");
        calls[1].GetProperty("rawOutput").GetString().ShouldBe("a.txt");
        calls[1].GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("a.txt");
        calls[2].GetProperty("toolCallId").GetString().ShouldBe("call_2");
        calls[2].GetProperty("status").GetString().ShouldBe("failed");
        calls[2].GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("boom");
    }

    [Fact]
    public async Task CB2080_stop_posts_abort_to_the_live_conversation_and_ends_the_turn_as_cancelled()
    {
        var (_, serve, _, _, log) = Make();
        await using var session = new KiloServeSession(Target, "pw-1", "ses_new", null, null, log, serve);
        session.Start();
        await serve.EventConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var prompt = session.PromptAsync("long work");
        await serve.Prompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.CancelAsync();

        serve.Aborts.ShouldBe(["ses_new"]);
        var delivery = await prompt.WaitAsync(TimeSpan.FromSeconds(5));
        delivery.Ok.ShouldBeFalse();
        delivery.Failure.ShouldBe(AcpFailure.Cancelled);
        session.IsAlive.ShouldBeTrue("Stop ends the turn, not the attachment");
    }

    [Fact]
    public async Task CB2080_a_timed_out_prompt_while_the_window_is_busy_does_not_abort_the_windows_turn()
    {
        var (_, serve, _, _, log) = Make();
        serve.Busy = true;
        await using var session = new KiloServeSession(Target, "pw-1", "ses_new", null, null, log, serve);
        session.Start();
        await serve.EventConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var delivery = await session.PromptAsync("not sent", timeout: TimeSpan.FromMilliseconds(400)).WaitAsync(TimeSpan.FromSeconds(5));

        delivery.Ok.ShouldBeFalse();
        delivery.Failure.ShouldBe(AcpFailure.Timeout);
        delivery.Detail.ShouldBe("the Kilo window is still busy; your prompt was not sent");
        serve.Prompts.ShouldBeEmpty("the prompt never reached the conversation");
        serve.Aborts.ShouldBeEmpty("a window turn is never aborted by a console prompt that did not run");
        session.IsAlive.ShouldBeTrue();
    }

    [Fact]
    public async Task CB2080_stop_while_waiting_for_a_busy_window_does_not_abort_the_windows_turn()
    {
        var (_, serve, _, _, log) = Make();
        serve.Busy = true;
        await using var session = new KiloServeSession(Target, "pw-1", "ses_new", null, null, log, serve);
        session.Start();
        await serve.EventConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var stop = new CancellationTokenSource();
        var prompt = session.PromptAsync("after the window's turn", stop.Token, timeout: TimeSpan.FromSeconds(30));
        await Task.Delay(150);
        await stop.CancelAsync();
        await session.CancelAsync(CancellationToken.None);

        var delivery = await prompt.WaitAsync(TimeSpan.FromSeconds(5));
        delivery.Ok.ShouldBeFalse();
        delivery.Failure.ShouldBe(AcpFailure.Cancelled);
        serve.Prompts.ShouldBeEmpty();
        serve.Aborts.ShouldBeEmpty("Stop withdraws the waiting prompt and leaves the window's turn alone");
        session.IsAlive.ShouldBeTrue();
    }

    [Fact]
    public async Task CB2080_a_turn_that_ends_with_an_error_carries_the_kilo_error_message()
    {
        var (_, serve, _, _, log) = Make();
        await using var session = new KiloServeSession(Target, "pw-1", "ses_new", null, null, log, serve);
        session.Start();
        await serve.EventConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var prompt = session.PromptAsync("works");
        await serve.Prompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        serve.Push("session.error", new { sessionID = "ses_new", error = new { type = "unknown", message = "provider broke" } });
        serve.Push("session.turn.close", new { sessionID = "ses_new", reason = "error" });

        var delivery = await prompt.WaitAsync(TimeSpan.FromSeconds(5));
        delivery.Ok.ShouldBeFalse();
        delivery.Failure.ShouldBe(AcpFailure.Refused);
        delivery.Detail.ShouldBe("provider broke");
    }

    [Fact]
    public async Task CB2080_a_busy_conversation_is_waited_for_and_the_deleted_conversation_ends_the_session()
    {
        var (_, serve, _, _, log) = Make();
        serve.Busy = true;
        await using var session = new KiloServeSession(Target, "pw-1", "ses_new", null, null, log, serve);
        session.Start();
        await serve.EventConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var prompt = session.PromptAsync("after the window's turn");
        await Task.Delay(150);
        serve.Prompts.ShouldBeEmpty("a prompt is posted only to an idle live conversation");
        serve.Busy = false;
        await serve.Prompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        serve.Push("session.turn.close", new { sessionID = "ses_new", reason = "completed" });
        (await prompt.WaitAsync(TimeSpan.FromSeconds(5))).Ok.ShouldBeTrue();

        serve.Push("session.deleted", new { sessionID = "ses_new", info = new { id = "ses_new" } });
        (await session.Ended.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("the Kilo conversation was deleted");
        session.IsAlive.ShouldBeFalse();
    }

    [Theory]
    [InlineData("bash", "execute")]
    [InlineData("read", "read")]
    [InlineData("edit", "edit")]
    [InlineData("glob", "search")]
    [InlineData("webfetch", "fetch")]
    [InlineData("board_post", "other")]
    public void CB2080_kilo_tool_names_map_to_the_console_tool_kinds(string tool, string kind) =>
        KiloServeSession.KindOf(tool).ShouldBe(kind);
}
