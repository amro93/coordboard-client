using System.Collections.Concurrent;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Microsoft.Extensions.Logging.Abstractions;
using SalmonEgg.Acp.Client;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// ACP turns report usage like headless runs: the real Goose 1.64 <c>session/update</c> stream (captured fixture) is
/// translated into normalized events by <see cref="AcpSessionClient"/>, <see cref="AcpTurnProcess"/> writes neutral
/// <c>{"acp":{...}}</c> lines, and the adapter fills <see cref="RunUsage"/> from them (text, context/input/output tokens,
/// cost, tool calls, commands, files, limit detection).
/// </summary>
public sealed class AcpUsageTests
{
    private const string Handle = "goose-acp";
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 1, 0, 0, TimeSpan.Zero);

    private static string FixturePath(string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "Fixtures", "acp", file);
            if (File.Exists(candidate)) return candidate;
            var repoCandidate = Path.Combine(dir, "src", "Tests", "Coord.Client.Tests", "Fixtures", "acp", file);
            if (File.Exists(repoCandidate)) return repoCandidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Fixture acp/{file} not found");
    }

    private static AcpOptions Fast() => new()
    {
        HandshakeTimeout = TimeSpan.FromSeconds(5),
        SessionTimeout = TimeSpan.FromSeconds(5),
        PromptTimeout = TimeSpan.FromSeconds(5),
    };

    [Fact]
    public async Task A_real_goose_ACP_turn_is_translated_into_text_usage_and_tool_events()
    {
        var transport = new ReplayGooseTransport(FixturePath("goose-turn-updates.jsonl"));
        var client = new AcpSessionClient(new FakeFactory(transport), Fast(), NullLogger<AcpSessionClient>.Instance);
        var opened = await client.OpenAsync(new AcpAgentCommand("fake", ["acp"]), "/work");
        opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
        await using var session = opened.Session!;
        var events = new ConcurrentQueue<AcpSessionEvent>();
        session.TurnEvent += events.Enqueue;

        var result = await session.PromptAsync("Reply with one word: pong");

        result.Ok.ShouldBeTrue(result.Detail);
        result.StopReason.ShouldBe("end_turn");
        var list = events.ToArray();
        list.OfType<AcpTextEvent>().Select(e => e.Text).ShouldBe(["pong"]);
        list.OfType<AcpUsageEvent>().ShouldContain(u => u.ContextTokens == 8607 && u.ContextLimit == 1048576);
        list.OfType<AcpUsageEvent>().ShouldContain(u => u.InputTokens == 8603 && u.OutputTokens == 4 && u.ContextTokens == null);
    }

    [Fact]
    public async Task The_prompt_response_total_does_not_replace_the_context_that_usage_update_reported()
    {
        // CB-2293: the response's totalTokens is the turn's sum (900K here); the context is the usage_update's 80K.
        var transport = new ReplayGooseTransport(
        [
            """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"usage_update","used":80000,"size":1048576}}}""",
            """{"jsonrpc":"2.0","id":4,"result":{"stopReason":"end_turn","usage":{"totalTokens":900000,"inputTokens":899000,"outputTokens":1000}}}""",
        ]);
        var client = new AcpSessionClient(new FakeFactory(transport), Fast(), NullLogger<AcpSessionClient>.Instance);
        var opened = await client.OpenAsync(new AcpAgentCommand("fake", ["acp"]), "/work");
        opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
        await using var session = opened.Session!;
        var events = new ConcurrentQueue<AcpSessionEvent>();
        session.TurnEvent += events.Enqueue;

        var result = await session.PromptAsync("count");

        result.Ok.ShouldBeTrue(result.Detail);
        var usage = events.ToArray().OfType<AcpUsageEvent>().ToArray();
        usage.Where(u => u.ContextTokens != null).Select(u => u.ContextTokens!.Value).ShouldBe([80000L]);
        usage.ShouldContain(u => u.InputTokens == 899000 && u.OutputTokens == 1000 && u.ContextTokens == null);
    }

    private const string Context80K =
        """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"usage_update","used":80000,"size":1048576}}}""";

    private const string Compacted =
        """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"usage_update","used":0,"size":1048576}}}""";

    private const string Total900K =
        """{"jsonrpc":"2.0","id":4,"result":{"stopReason":"end_turn","usage":{"totalTokens":900000,"inputTokens":899000,"outputTokens":1000}}}""";

    /// <summary>The contexts that a session reports over one prompt per turn.</summary>
    private static async Task<long[]> ContextsAsync(List<string> first, params List<string>[] more)
    {
        var client = new AcpSessionClient(new FakeFactory(new ReplayGooseTransport(first, more)), Fast(), NullLogger<AcpSessionClient>.Instance);
        var opened = await client.OpenAsync(new AcpAgentCommand("fake", ["acp"]), "/work");
        opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
        await using var session = opened.Session!;
        var events = new ConcurrentQueue<AcpSessionEvent>();
        session.TurnEvent += events.Enqueue;
        for (var turn = 0; turn <= more.Length; turn++) await session.PromptAsync("count");
        return [.. events.OfType<AcpUsageEvent>().Where(u => u.ContextTokens is not null).Select(u => u.ContextTokens!.Value)];
    }

    [Fact]
    public async Task CB2645_the_total_of_a_turn_that_ends_after_a_compaction_is_not_the_context()
    {
        (await ContextsAsync([Context80K, Compacted, Total900K])).ShouldBe([80000L, 0L]);
        (await ContextsAsync([Compacted, Total900K])).ShouldBeEmpty(); // nothing known before it: still not the total
    }

    [Fact]
    public async Task CB2645_an_app_without_usage_update_gets_its_context_from_the_total()
    {
        (await ContextsAsync([Total900K], [Total900K])).ShouldBe([900000L, 900000L]);
    }

    [Fact]
    public async Task CB2645_after_a_cancelled_turn_the_next_total_is_still_not_the_context()
    {
        const string Cancelled = """{"jsonrpc":"2.0","id":4,"result":{"stopReason":"cancelled"}}""";

        (await ContextsAsync([Context80K, Cancelled], [Total900K], [Total900K])).ShouldBe([80000L]);
    }

    [Theory]
    [InlineData(80_000)]
    [InlineData(310_000)] // past twice the limit: without the compaction the next wake starts fresh
    public async Task CB2645_the_wake_after_a_compaction_continues_the_session(long before)
    {
        using var h = new HostHarness(c =>
        {
            c.ContextLimitTokens = 150_000;
            c.Adapters["fake"].CanCompact = true;
        });
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), "claude-web-1",
            "{\"acp\":{\"usage\":{\"contextTokens\":" + before + "}}}",
            """{"acp":{"usage":{"contextTokens":0}}}""",
            """{"acp":{"usage":{"inputTokens":899000,"outputTokens":1000}}}""");
        first.ContextTokens.ShouldBeNull();

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        second.FreshSession.ShouldBeFalse();
        second.SessionId.ShouldBe(first.SessionId);
    }

    [Fact]
    public async Task ACP_turn_lines_fill_RunUsage_like_headless_output()
    {
        var session = new ScriptedSession(async raise =>
        {
            raise(new AcpTextEvent("po"));
            raise(new AcpTextEvent("ng"));
            raise(new AcpUsageEvent(ContextTokens: 8607, ContextLimit: 1048576, CostUsd: 0.05m));
            raise(new AcpUsageEvent(ContextTokens: 8607, InputTokens: 8603, OutputTokens: 4));
            var shell = new AcpToolCallEvent("call_1", "shell", "Run echo", "execute", "completed", "echo hi", [],
                false, null, "Passed!  - Failed: 0, Passed: 12, Skipped: 0\n");
            raise(shell);
            raise(shell with { Status = "completed" }); // an update of the same call counts once
            raise(new AcpToolCallEvent("call_2", "write", "Write hello", "edit", "completed", null, ["/work/hello.txt"], false, null, null));
            await Task.CompletedTask;
            return AcpDelivery.Delivered("end_turn", "goose/1.64.0");
        });
        var process = new AcpTurnProcess(session, "prompt", TimeSpan.FromMinutes(1));
        var lines = new List<string>();
        await foreach (var line in process.Output.ReadAllAsync())
        {
            lines.Add(line);
        }

        (await process.Exit).ShouldBe(0);
        lines.Count(l => l.StartsWith("{\"acp\":", StringComparison.Ordinal)).ShouldBeGreaterThanOrEqualTo(6);

        var usage = new RunUsage();
        var adapter = new TemplateAdapter("goose", DefaultAdapters.All["goose"]);
        foreach (var line in lines)
        {
            adapter.ParseLine(line, usage, Now);
        }

        usage.LastText.ShouldBe("pong");
        usage.ContextTokens.ShouldBe(8607);
        usage.TokensIn.ShouldBe(8603);
        usage.TokensOut.ShouldBe(4);
        usage.CostUsd.ShouldBe(0.05m);
        usage.ToolCalls.ShouldBe(2);
        usage.ToolsUsed.Order(StringComparer.Ordinal).ShouldBe(["shell", "write"]);
        usage.CommandsRun.ShouldContain("echo hi");
        usage.FilesWritten.ShouldBe(["hello.txt"]);
        usage.Tests.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task An_ACP_error_reaches_limit_detection_like_a_headless_error_line()
    {
        var errorSession = new ScriptedSession(raise =>
        {
            raise(new AcpErrorEvent("You have hit your limit · resets 4am (UTC)"));
            return Task.FromResult(AcpDelivery.Delivered("end_turn", "goose/1.64.0"));
        });
        var errorProcess = new AcpTurnProcess(errorSession, "prompt", TimeSpan.FromMinutes(1));
        var errorLines = new List<string>();
        await foreach (var line in errorProcess.Output.ReadAllAsync()) errorLines.Add(line);
        await errorProcess.Exit;

        var errorUsage = new RunUsage();
        var adapter = new TemplateAdapter("goose", DefaultAdapters.All["goose"]);
        foreach (var line in errorLines) adapter.ParseLine(line, errorUsage, Now);
        errorUsage.LimitHit.ShouldBeTrue();
        errorUsage.LimitUntil.ShouldBe(Now.AddHours(3).AddMinutes(-Now.Minute).AddSeconds(-Now.Second)); // CB-3822: 4am is read
        errorUsage.LimitWindow.ShouldBe("5h");

        var failedSession = new ScriptedSession(_ => Task.FromResult(AcpDelivery.Failed(AcpFailure.Refused, "usage limit reached", "goose/1.64.0")));
        var failedProcess = new AcpTurnProcess(failedSession, "prompt", TimeSpan.FromMinutes(1));
        var failedLines = new List<string>();
        await foreach (var line in failedProcess.Output.ReadAllAsync()) failedLines.Add(line);
        (await failedProcess.Exit).ShouldBe(1);
        failedLines.ShouldContain(l => l.Contains("\"acp\":{\"error\":\"Refused: usage limit reached\"}", StringComparison.Ordinal));

        var failedUsage = new RunUsage();
        foreach (var line in failedLines) adapter.ParseLine(line, failedUsage, Now);
        failedUsage.LimitHit.ShouldBeTrue();
    }

    [Fact]
    public async Task An_ACP_wake_stores_usage_on_the_run_record_like_a_headless_wake()
    {
        var dir = Directory.CreateTempSubdirectory("acp-usage-host-").FullName;
        try
        {
            var session = new ScriptedSession(raise =>
            {
                raise(new AcpTextEvent("done"));
                raise(new AcpUsageEvent(ContextTokens: 8607, CostUsd: 0.05m, InputTokens: 8603, OutputTokens: 4));
                return Task.FromResult(AcpDelivery.Delivered("end_turn", "goose/1.64.0"));
            });
            using var h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = dir });
            h.Host.AcpClient = new OneSessionClient(session);
            h.AddAgent(Handle, app: "goose");

            var wake = await h.Host.WakeAsync(Handle, "test");
            wake.Outcome.ShouldBe(WakeOutcome.Started);
            var run = await wake.Run!;

            run.Result.ShouldBe(RunResults.Ok, run.Error);
            run.ContextTokens.ShouldBe(8607);
            run.TokensIn.ShouldBe(8603);
            run.TokensOut.ShouldBe(4);
            run.CostUsd.ShouldBe(0.05m);
            h.Runner.Started.ShouldBeEmpty();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class FakeFactory(IAcpProcessTransport transport) : IAcpTransportFactory
    {
        public IAcpProcessTransport Create(AcpAgentCommand agent, string folder) => transport;
    }

    /// <summary>Replays the captured Goose turn: update notifications then the prompt response result (id 4).</summary>
    private sealed class ReplayGooseTransport : IAcpProcessTransport
    {
        private readonly Queue<(string[] Updates, string Result)> _turns = new();
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ReplayGooseTransport(string fixture)
            : this(File.ReadLines(fixture).Where(l => l.StartsWith('{')).ToList())
        {
        }

        /// <param name="lines">The first prompt's updates and its response.</param>
        /// <param name="more">The same for each further prompt.</param>
        public ReplayGooseTransport(List<string> lines, params List<string>[] more)
        {
            foreach (var turn in more.Prepend(lines))
            {
                var response = turn.Single(l => l.Contains("\"id\":4", StringComparison.Ordinal));
                using var doc = JsonDocument.Parse(response);
                _turns.Enqueue(([.. turn.Where(l => l.Contains("\"session/update\"", StringComparison.Ordinal))],
                    doc.RootElement.GetProperty("result").GetRawText()));
            }
        }

        public event EventHandler<AcpTransportMessageReceivedEventArgs>? MessageReceived;

        public event EventHandler<AcpTransportErrorEventArgs>? ErrorOccurred
        {
            add { }
            remove { }
        }

        public bool IsConnected { get; private set; } = true;

        public Task Exited => _exited.Task;

        public void Start() => IsConnected = true;

        public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<bool> DisconnectAsync()
        {
            IsConnected = false;
            _exited.TrySetResult();
            return Task.FromResult(true);
        }

        public Task<bool> SendMessageAsync(string message, AcpTransportSendOptions options, CancellationToken ct = default) =>
            SendMessageAsync(message, ct);

        public Task<bool> SendMessageAsync(string message, CancellationToken ct = default)
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
            if (method is null) return Task.FromResult(true);
            JsonElement? id = root.TryGetProperty("id", out var i) ? i.Clone() : null;
            switch (method)
            {
                case "initialize":
                    Raw($"{{\"jsonrpc\":\"2.0\",\"id\":{id?.GetRawText()},\"result\":{{\"protocolVersion\":1,\"agentCapabilities\":{{\"mcpCapabilities\":{{\"http\":true}}}},\"authMethods\":[],\"agentInfo\":{{\"name\":\"goose\",\"version\":\"1.64.0\"}}}}}}");
                    break;
                case "session/new":
                    Raw($"{{\"jsonrpc\":\"2.0\",\"id\":{id?.GetRawText()},\"result\":{{\"sessionId\":\"20261219_15\"}}}}");
                    break;
                case "session/prompt":
                    var (updates, result) = _turns.Dequeue();
                    _ = Task.Run(() =>
                    {
                        foreach (var update in updates) Raw(update);
                        Raw($"{{\"jsonrpc\":\"2.0\",\"id\":{id?.GetRawText()},\"result\":{result}}}");
                    }, CancellationToken.None);
                    break;
            }

            return Task.FromResult(true);
        }

        public void Dispose()
        {
            IsConnected = false;
            _exited.TrySetResult();
        }

        private void Raw(string line) => MessageReceived?.Invoke(this, new AcpTransportMessageReceivedEventArgs(line));
    }

    private sealed class OneSessionClient(IAcpSession session) : IAcpSessionClient
    {
        public Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default,
            IReadOnlyList<AcpMcpServer>? mcpServers = null, Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null,
            string? resumeSessionId = null) =>
            Task.FromResult(new AcpOpenResult(session, null));

        public Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class ScriptedSession(Func<Action<AcpSessionEvent>, Task<AcpDelivery>> prompt) : IAcpSession
    {
        public event Action<AcpSessionEvent>? TurnEvent;

        public string SessionId => "s1";

        public string? Agent => "goose/1.64.0";

        public bool McpPassed => true;

        public Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null) =>
            prompt(ev => TurnEvent?.Invoke(ev));

        public Task CancelAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
