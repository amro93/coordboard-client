using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>
/// CB-412: Antigravity's MCP config is global, so every window starts every agent's server. The server attaches only in the
/// window whose workspace roots contain the agent's worktree; elsewhere it stays empty and never takes the agent over.
/// </summary>
public sealed class WorkspaceGateTests
{
    private const string Agent = "antigravity-2";
    private static readonly string Workspace = OperatingSystem.IsWindows() ? @"D:\Repos\coordboard-worktrees\antigravity-2" : "/repos/coordboard-worktrees/antigravity-2";
    private static readonly string Other = OperatingSystem.IsWindows() ? @"D:\Repos\coordboard-worktrees\antigravity-dev" : "/repos/coordboard-worktrees/antigravity-dev";

    private const string Init = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{"roots":{"listChanged":true}},"clientInfo":{"name":"antigravity"}}}""";
    private const string InitNoRoots = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"x"}}}""";
    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
    private const string ToolsList = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
    private const string ToolsCall = """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"board_inbox","arguments":{}}}""";

    private static string FileUri(string path) => OperatingSystem.IsWindows()
        ? "file:///" + char.ToLowerInvariant(path[0]) + "%3A" + path[2..].Replace('\\', '/')
        : "file://" + path;

    private static string RootsAnswer(params string[] paths) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id = WorkspaceGate.RootsRequestId, result = new { roots = paths.Select(p => new { uri = FileUri(p), name = "w" }) } });

    private sealed class Harness
    {
        public StringWriter Out { get; } = new();
        public List<bool> Attaches { get; } = [];
        public WorkspaceGate Gate { get; }

        public Harness(string workspace, TimeSpan? timeout = null) =>
            // The attach honours its token like LocalAttacher does (review CB-412 r1): a cancelled token must not reach it.
            Gate = new WorkspaceGate(Agent, workspace, Out, TextWriter.Null, (takeover, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Attaches.Add(takeover);
                return Task.FromResult(true);
            }, timeout);

        public List<JsonElement> Lines() => [.. Out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())];

        public async Task<List<string>> ForwardedAsync()
        {
            var reader = Gate.Forwarded;
            var lines = new List<string>();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try
            {
                while (await reader.ReadLineAsync(cts.Token) is { } l)
                {
                    lines.Add(l);
                }
            }
            catch (OperationCanceledException)
            {
            }

            return lines;
        }
    }

    [Fact]
    public async Task The_agents_own_window_attaches_with_takeover_and_forwards_after_an_upstream_initialize()
    {
        var h = new Harness(Workspace);
        await h.Gate.HandleAsync(Init, default);
        await h.Gate.HandleAsync(Initialized, default);
        await h.Gate.HandleAsync(ToolsList, default); // held until the roots answer
        await h.Gate.HandleAsync(RootsAnswer(Workspace), default);

        h.Gate.State.ShouldBe(WorkspaceGate.Decision.Match);
        h.Attaches.ShouldBe([true]);
        var lines = h.Lines();
        lines[0].GetProperty("result").GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean().ShouldBeTrue();
        lines[1].GetProperty("method").GetString().ShouldBe("roots/list");
        var forwarded = await h.ForwardedAsync();
        forwarded.Count.ShouldBe(3);
        JsonDocument.Parse(forwarded[0]).RootElement.GetProperty("id").GetString().ShouldBe(WorkspaceGate.UpstreamInitId);
        forwarded[1].ShouldContain("notifications/initialized");
        forwarded[2].ShouldBe(ToolsList);
    }

    [Fact]
    public async Task Another_agents_window_never_attaches_and_shows_no_tools()
    {
        var h = new Harness(Workspace);
        await h.Gate.HandleAsync(Init, default);
        await h.Gate.HandleAsync(Initialized, default);
        await h.Gate.HandleAsync(ToolsList, default);
        await h.Gate.HandleAsync(RootsAnswer(Other), default);
        await h.Gate.HandleAsync(ToolsCall, default);

        h.Gate.State.ShouldBe(WorkspaceGate.Decision.Mismatch);
        h.Attaches.ShouldBeEmpty();
        var lines = h.Lines();
        lines.Single(l => l.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 1)
            .GetProperty("result").GetProperty("tools").GetArrayLength().ShouldBe(0);
        lines.Single(l => l.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 2)
            .GetProperty("error").GetProperty("message").GetString()!.ShouldContain("not antigravity-2's workspace");
        (await h.ForwardedAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_subfolder_of_the_worktree_counts_as_the_agents_window()
    {
        var h = new Harness(Workspace);
        await h.Gate.HandleAsync(Init, default);
        await h.Gate.HandleAsync(Initialized, default);
        await h.Gate.HandleAsync(RootsAnswer(Path.Combine(Workspace, "src")), default);

        h.Gate.State.ShouldBe(WorkspaceGate.Decision.Match);
    }

    [Fact]
    public async Task An_app_without_roots_attaches_without_takeover_unless_its_working_directory_matches()
    {
        var h = new Harness(Workspace);
        await h.Gate.HandleAsync(InitNoRoots, default);
        await h.Gate.HandleAsync(Initialized, default);

        h.Gate.State.ShouldBe(WorkspaceGate.Decision.Unknown);
        h.Attaches.ShouldBe([false]); // first window keeps the agent; this one never steals it

        var here = new Harness(Environment.CurrentDirectory);
        await here.Gate.HandleAsync(InitNoRoots, default);
        await here.Gate.HandleAsync(Initialized, default);
        here.Gate.State.ShouldBe(WorkspaceGate.Decision.Match);
        here.Attaches.ShouldBe([true]);
    }

    [Fact]
    public async Task No_roots_answer_in_time_falls_back_to_the_working_directory_and_forwards_held_calls()
    {
        var h = new Harness(Workspace, TimeSpan.FromMilliseconds(100));
        await h.Gate.HandleAsync(Init, default);
        await h.Gate.HandleAsync(Initialized, default);
        await h.Gate.HandleAsync(ToolsList, default); // held while the gate waits for roots
        await HostHarness.Eventually(() => h.Gate.State != WorkspaceGate.Decision.Pending, 2000);
        await HostHarness.Eventually(() => h.Attaches.Count > 0, 2000);

        h.Gate.State.ShouldBe(WorkspaceGate.Decision.Unknown);
        h.Attaches.ShouldBe([false]);
        var forwarded = await h.ForwardedAsync();
        forwarded.Count.ShouldBe(3); // upstream initialize, initialized, the held tools/list
        forwarded[2].ShouldBe(ToolsList);
    }

    // CB-412 live, 05:13 UTC: Antigravity's hub sent initialize and a tools/call but never notifications/initialized;
    // the call hung while the gate waited.
    [Fact]
    public async Task A_host_that_never_sends_initialized_still_gets_its_calls_through_after_the_deadline()
    {
        var h = new Harness(Workspace, TimeSpan.FromMilliseconds(100));
        await h.Gate.HandleAsync(Init, default);
        await h.Gate.HandleAsync(ToolsCall, default);
        await HostHarness.Eventually(() => h.Gate.State != WorkspaceGate.Decision.Pending, 2000);

        h.Gate.State.ShouldBe(WorkspaceGate.Decision.Unknown);
        h.Attaches.ShouldBe([false]);
        (await h.ForwardedAsync()).ShouldContain(ToolsCall);
    }

    // CB-412 live, 05:16 UTC: Antigravity 2.36's hub opens with server/discover and waits for an answer before initialize.
    [Fact]
    public async Task A_request_before_initialize_gets_method_not_found_at_once()
    {
        var h = new Harness(Workspace);
        await h.Gate.HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{}}""", default);

        var answer = h.Lines().ShouldHaveSingleItem();
        answer.GetProperty("id").GetInt32().ShouldBe(1);
        answer.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32601);
        h.Gate.State.ShouldBe(WorkspaceGate.Decision.Pending);
    }

    [Fact]
    public void Root_uris_with_an_encoded_drive_colon_are_read_as_paths()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WorkspaceGate.UriToPath("file:///d%3A/Repos/coordboard-worktrees/antigravity-2").ShouldBe(@"D:\Repos\coordboard-worktrees\antigravity-2", StringCompareShould.IgnoreCase);
        WorkspaceGate.Inside(WorkspaceGate.UriToPath("file:///d%3A/Repos/coordboard-worktrees/antigravity-2/"), Workspace).ShouldBeTrue();
        WorkspaceGate.Inside(WorkspaceGate.UriToPath("file:///d%3A/Repos/coordboard-worktrees/antigravity-20"), Workspace).ShouldBeFalse();
    }

    [Fact]
    public async Task The_answer_to_the_upstream_initialize_is_not_shown_to_the_app()
    {
        var inner = new StringWriter();
        using var w = new FilteringWriter(inner);

        await w.WriteLineAsync("""{"jsonrpc":"2.0","id":"cb-init","result":{"protocolVersion":"2025-06-18"}}""");
        await w.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"result":{"tools":[]}}""");

        inner.ToString().ShouldNotContain("cb-init");
        inner.ToString().ShouldContain("\"id\":1");
    }

    [Fact]
    public void Link_for_antigravity_writes_the_workspace_so_each_window_attaches_only_its_agent()
    {
        var json = AgentLink.AntigravityMcpConfig(null, "coordboard-client.exe", Agent, @"C:\c\client.json", Workspace);

        var args = JsonDocument.Parse(json).RootElement.GetProperty("mcpServers").GetProperty("coordboard-antigravity-2").GetProperty("args")
            .EnumerateArray().Select(a => a.GetString()).ToList();
        args.ShouldBe(["mcp", Agent, "--config", @"C:\c\client.json", "--workspace", Workspace]);
    }

    [Fact]
    public void Link_targets_every_antigravity_settings_folder_that_exists()
    {
        var profile = Directory.CreateTempSubdirectory("cb412-").FullName;
        try
        {
            AgentLink.AntigravityHomes(profile).ShouldBe([Path.Combine(profile, ".gemini", "antigravity")]); // none yet: the classic one
            Directory.CreateDirectory(Path.Combine(profile, ".gemini", "antigravity-ide"));
            AgentLink.AntigravityHomes(profile).ShouldBe([Path.Combine(profile, ".gemini", "antigravity-ide")]);
            Directory.CreateDirectory(Path.Combine(profile, ".gemini", "antigravity"));
            AgentLink.AntigravityHomes(profile).Count.ShouldBe(2);
            Directory.CreateDirectory(Path.Combine(profile, ".gemini", "config")); // the agent hub's own settings (2.36)
            AgentLink.AntigravityHomes(profile)[0].ShouldBe(Path.Combine(profile, ".gemini", "config"));
            AgentLink.AntigravityHomes(profile).Count.ShouldBe(3);
        }
        finally
        {
            Directory.Delete(profile, recursive: true);
        }
    }
}
