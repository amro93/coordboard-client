using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Coordboard.Client;

namespace Coord.Client.Tests;

/// <summary>
/// CB-4082: while a <c>board_wait</c> is open, the agent's other calls are sent and answered at once; all other calls keep
/// their order. No test measures time: the wait ends only when the test lets it, so an answer before that did not wait for it.
/// </summary>
public sealed class StdioCallsBesideWaitTests
{
    private static readonly TimeSpan Stuck = TimeSpan.FromMinutes(1);

    private static string Call(int id, string tool) => $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}"} }""";

    [Fact]
    public async Task A_call_sent_during_a_wait_is_answered_before_the_wait_ends()
    {
        await using var rig = new Rig();

        rig.Send(Call(1, "board_wait"));
        await rig.Board.ArrivedAsync(1);
        rig.Send(Call(2, "board_inbox"));
        (await rig.AnswerAsync()).ShouldBe(2);
        rig.Send(Call(3, "task_get"));
        (await rig.AnswerAsync()).ShouldBe(3);

        rig.Board.Answer(1);
        (await rig.AnswerAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Two_ordinary_calls_go_one_after_the_other()
    {
        await using var rig = new Rig();
        rig.Board.Hold(1);

        rig.Send(Call(1, "task_update"));
        rig.Send(Call(2, "task_get"));
        await rig.Board.ArrivedAsync(1);
        rig.Board.Answer(1);

        (await rig.AnswerAsync()).ShouldBe(1);
        (await rig.AnswerAsync()).ShouldBe(2);
        rig.Board.Order.ShouldBe([1, 2]);
        rig.Board.MostAtOnce.ShouldBe(1);
    }

    [Fact]
    public async Task A_wait_the_app_cancels_ends_without_an_answer_and_the_board_is_told()
    {
        await using var rig = new Rig();

        rig.Send(Call(1, "board_wait"));
        await rig.Board.ArrivedAsync(1);
        rig.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}""");
        rig.Send(Call(2, "board_inbox"));

        (await rig.AnswerAsync()).ShouldBe(2);
        await rig.Board.GivenUpAsync(1);
        rig.Board.Cancelled.ShouldBe(1);
        await rig.EndAsync();
        rig.Left().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_wait_and_a_call_refused_with_the_same_token_attach_again_once()
    {
        var token = 1;
        var renewals = 0;
        await using var rig = new Rig((renew, _) =>
        {
            if (renew)
            {
                renewals++;
                token++;
            }

            return Task.FromResult<(string, string)?>(("http://127.0.0.1:7788/mcp", $"t{token}"));
        });

        rig.Send(Call(1, "board_wait"));
        await rig.Board.ArrivedAsync(1);
        rig.Board.Refuse("t1");
        rig.Send(Call(2, "board_inbox"));
        (await rig.AnswerAsync()).ShouldBe(2); // refused, attached again, sent again

        rig.Board.Answer(1); // the wait is refused now too, with the token of before
        await rig.Board.ArrivedAsync(1);
        rig.Board.Answer(1);

        (await rig.AnswerAsync()).ShouldBe(1);
        renewals.ShouldBe(1);
    }

    [Fact]
    public async Task A_wait_that_ends_late_does_not_bring_an_older_session_back()
    {
        await using var rig = new Rig();
        rig.Board.Session = "old";
        rig.Send(Call(1, "task_get"));
        (await rig.AnswerAsync()).ShouldBe(1);

        rig.Send(Call(2, "board_wait"));
        await rig.Board.ArrivedAsync(2);
        rig.Board.Session = "new";
        rig.Send(Call(3, "task_get"));
        (await rig.AnswerAsync()).ShouldBe(3);
        rig.Board.Session = "old";
        rig.Board.Answer(2);
        (await rig.AnswerAsync()).ShouldBe(2);

        rig.Send(Call(4, "task_get"));
        (await rig.AnswerAsync()).ShouldBe(4);
        rig.Board.SessionOf(4).ShouldBe("new");
    }

    [Fact]
    public async Task Answers_that_come_together_are_written_one_line_at_a_time()
    {
        await using var rig = new Rig();
        var waits = Enumerable.Range(1, 20).ToList();
        foreach (var id in waits)
        {
            rig.Send(Call(id, "board_wait"));
        }

        foreach (var id in waits)
        {
            await rig.Board.ArrivedAsync(id);
        }

        Parallel.ForEach(waits, rig.Board.Answer);

        var got = new List<int>();
        foreach (var _ in waits)
        {
            got.Add(await rig.AnswerAsync());
        }

        got.Order().ShouldBe(waits);
        rig.WritesMet.ShouldBeFalse();
    }

    /// <summary>The stdio server between a made-up app and a made-up board.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly Channel<string> _in = Channel.CreateUnbounded<string>();
        private readonly OneAtATime _out = new();
        private readonly HttpClient _http;
        private readonly Task _pump;

        public Rig(McpStdioCommand.Connection? connection = null)
        {
            _http = new HttpClient(Board) { Timeout = Timeout.InfiniteTimeSpan };
            connection ??= (_, _) => Task.FromResult<(string, string)?>(("http://127.0.0.1:7788/mcp", "t"));
            _pump = Task.Run(() => McpStdioCommand.PumpAsync(_http, connection, new Lines(_in.Reader), _out, TextWriter.Null));
        }

        public HeldBoard Board { get; } = new();

        public bool WritesMet => _out.Met;

        public void Send(string line) => _in.Writer.TryWrite(line).ShouldBeTrue();

        /// <summary>The id of the next answer the app reads.</summary>
        public async Task<int> AnswerAsync()
        {
            using var doc = JsonDocument.Parse(await _out.Written.Reader.ReadAsync().AsTask().WaitAsync(Stuck));
            doc.RootElement.TryGetProperty("result", out _).ShouldBeTrue(doc.RootElement.GetRawText());
            return doc.RootElement.GetProperty("id").GetInt32();
        }

        public async Task EndAsync()
        {
            _in.Writer.TryComplete();
            await _pump.WaitAsync(Stuck);
        }

        public List<string> Left()
        {
            var left = new List<string>();
            while (_out.Written.Reader.TryRead(out var line))
            {
                left.Add(line);
            }

            return left;
        }

        public async ValueTask DisposeAsync()
        {
            Board.AnswerAll();
            await EndAsync();
            _http.Dispose();
        }
    }

    /// <summary>A board that holds every wait (and what <see cref="Hold"/> names) until the test answers it.</summary>
    private sealed class HeldBoard : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<int, Channel<bool>> _arrived = new();
        private readonly ConcurrentDictionary<int, SemaphoreSlim> _held = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _givenUp = new();
        private readonly ConcurrentDictionary<int, string?> _sessions = new();
        private readonly ConcurrentQueue<int> _order = new();
        private volatile string? _refused;
        private volatile bool _all;
        private int _now;
        private int _most;

        public string? Session { get; set; }

        public int? Cancelled { get; private set; }

        public int MostAtOnce => _most;

        public IReadOnlyList<int> Order => [.. _order];

        public void Hold(int id) => _held.TryAdd(id, new SemaphoreSlim(0));

        public void Refuse(string token) => _refused = token;

        public void Answer(int id) => _held[id].Release();

        public void AnswerAll()
        {
            _all = true;
            foreach (var held in _held.Values)
            {
                held.Release(10);
            }
        }

        public string? SessionOf(int id) => _sessions[id];

        public async Task ArrivedAsync(int id) => await Arrivals(id).Reader.ReadAsync().AsTask().WaitAsync(Stuck);

        public Task GivenUpAsync(int id) => _givenUp.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(Stuck);

        private Channel<bool> Arrivals(int id) => _arrived.GetOrAdd(id, _ => Channel.CreateUnbounded<bool>());

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(CancellationToken.None));
            if (!doc.RootElement.TryGetProperty("id", out var number))
            {
                Cancelled = doc.RootElement.GetProperty("params").GetProperty("requestId").GetInt32();
                return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("") };
            }

            var id = number.GetInt32();
            var now = Interlocked.Increment(ref _now);
            InterlockedMax(ref _most, now);
            try
            {
                _order.Enqueue(id);
                _sessions[id] = request.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.First() : null;
                if (doc.RootElement.GetProperty("params").GetProperty("name").GetString() == "board_wait")
                {
                    Hold(id);
                }

                Arrivals(id).Writer.TryWrite(true);
                if (!_all && _held.TryGetValue(id, out var held))
                {
                    try
                    {
                        await held.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        _givenUp.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                        throw;
                    }
                }

                if (request.Headers.Authorization!.Parameter == _refused)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("unknown token") };
                }

                var answer = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"ok":true}}""", Encoding.UTF8, "application/json"),
                };
                if (Session is { } session)
                {
                    answer.Headers.Add("Mcp-Session-Id", session);
                }

                return answer;
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }

        private static void InterlockedMax(ref int most, int value)
        {
            int seen;
            while (value > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, value, seen) != seen)
            {
            }
        }
    }

    /// <summary>The app's messages.</summary>
    private sealed class Lines(ChannelReader<string> reader) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await reader.WaitToReadAsync(cancellationToken) && reader.TryRead(out var line) ? line : null;
    }

    /// <summary>What the app reads. It notices two writes that meet, which would mix two answers on stdout.</summary>
    private sealed class OneAtATime : TextWriter
    {
        private int _writing;

        public Channel<string> Written { get; } = Channel.CreateUnbounded<string>();

        public bool Met { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override async Task WriteLineAsync(string? value)
        {
            if (Interlocked.Increment(ref _writing) != 1)
            {
                Met = true;
            }

            await Task.Yield();
            Interlocked.Decrement(ref _writing);
            Written.Writer.TryWrite(value!);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
