using System.Net;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Proxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace Coord.Client.Tests;

/// <summary>
/// SOP 25 "Hand-started runs" (CB-272): an agent session attached by hand (<c>coordboard-client run</c>) lives
/// outside the client, so a client restart keeps its run and its local token while the wrapper process lives.
/// </summary>
public sealed class HandStartedRestartTests : IDisposable
{
    private const string Agent = "claude-main";
    private const int WrapperPid = 4242;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "coord-attach-" + Guid.NewGuid().ToString("N"));

    private string DbPath => Path.Combine(_dir, AgentStateStore.FileName);

    private AgentStateStore NewStore() => new(DbPath);

    private static bool Resolves(HostHarness h, string token) => h.LocalTokens.TryResolve(token, out _);

    /// <summary>Attaches in one client, stops it, and starts a second client on the same database.</summary>
    private async Task<(string Token, Guid Session, Guid Run)> AttachThenStopAsync()
    {
        using var store = NewStore();
        using var before = new HostHarness(store: store);
        before.AddAgent(Agent);
        before.Host.IsOwnerAlive = (_, _) => true;
        var attached = await before.Host.AttachAsync(Agent, WrapperPid);
        Resolves(before, attached.Token).ShouldBeTrue();
        await before.Host.ShutdownAsync(TimeSpan.FromSeconds(1));
        return attached;
    }

    [Fact]
    public async Task A_live_wrapper_keeps_its_token_session_and_run_after_a_restart()
    {
        var (token, session, runId) = await AttachThenStopAsync();

        using var store = NewStore();
        using var after = new HostHarness(store: store);
        after.Host.IsOwnerAlive = (pid, _) => pid == WrapperPid;
        after.AddAgent(Agent);

        after.LocalTokens.TryResolve(token, out var binding).ShouldBeTrue();
        binding.ShouldBe(new AgentBinding("BIM", Agent, session, runId));
        var a = after.Host.Find(Agent)!;
        a.Running.ShouldBeTrue();
        a.RunId.ShouldBe(runId);
        a.ResumeInterrupted.ShouldBeFalse(); // not cut off: it never stopped
        after.Host.Runs(Agent).Single(r => r.RunId == runId).EndedAt.ShouldBeNull();

        // A second attach is still refused while it runs; its end releases the agent and the token.
        await Should.ThrowAsync<InvalidOperationException>(() => after.Host.AttachAsync(Agent, WrapperPid + 1));
        (await after.Host.DetachAsync(runId, 0)).ShouldBeTrue();
        Resolves(after, token).ShouldBeFalse();
        after.Host.Find(Agent)!.Running.ShouldBeFalse();
    }

    [Fact]
public async Task The_same_wrapper_process_re_attaches_to_its_restored_run_after_a_restart()
{
    // CB-664: an MCP server or a run wrapper whose token the restarted client restored calls attach again with the
    // same process id; it must get a fresh token for the same run instead of "already running" (the 409 that made
    // kilo-dev-3's MCP server unable to re-attach itself).
    var (oldToken, session, runId) = await AttachThenStopAsync();

    using var store = NewStore();
    using var after = new HostHarness(store: store);
    after.Host.IsOwnerAlive = (pid, _) => pid == WrapperPid;
    after.AddAgent(Agent);

    var (token, sessionAgain, runAgain) = await after.Host.AttachAsync(Agent, WrapperPid);

    token.ShouldNotBe(oldToken);
    sessionAgain.ShouldBe(session);
    runAgain.ShouldBe(runId);
    Resolves(after, token).ShouldBeTrue();
    Resolves(after, oldToken).ShouldBeFalse(); // replaced, not a second token for the old hash
    after.Host.Runs(Agent).Count(r => r.EndedAt is null).ShouldBe(1); // still one run, no takeover
    after.Host.Find(Agent)!.RunId.ShouldBe(runId);
}

/// <summary>
    /// CB-81: the token is put back on its first use, before the agent list reaches the board. The board can be
    /// restarting at the same moment, so waiting for the sync would refuse the still-running wrapper and force a
    /// re-attach (the restart notice the card removes).
    /// </summary>
    [Fact]
    public async Task A_saved_token_works_on_its_first_use_before_the_board_lists_the_agent()
    {
        var (token, session, runId) = await AttachThenStopAsync();

        using var store = NewStore();
        using var after = new HostHarness(store: store);
        after.Host.IsOwnerAlive = (pid, _) => pid == WrapperPid; // no AddAgent: the agent list has not synced yet

        Resolves(after, token).ShouldBeFalse();
        after.Host.TryRestoreSavedToken(token, out var binding).ShouldBeTrue();
        binding.ShouldBe(new AgentBinding("BIM", Agent, session, runId));
        Resolves(after, token).ShouldBeTrue();
    }

    [Fact]
    public async Task The_mcp_proxy_accepts_the_saved_token_on_its_first_use_after_a_restart()
    {
        var (token, session, runId) = await AttachThenStopAsync();

        using var store = NewStore();
        using var after = new HostHarness(store: store);
        after.Host.IsOwnerAlive = (pid, _) => pid == WrapperPid; // no AddAgent: the board has not listed the agent yet

        var board = new BoardHandler();
        var proxy = new McpProxy(new HttpClient(board), after.Config, after.LocalTokens, after.AgentTokens, after.Loops, after.Log, host: after.Host);
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/mcp";
        ctx.Request.QueryString = new QueryString("?project=BIM");
        ctx.Request.ContentType = "application/json";
        ctx.Request.Headers.Authorization = $"Bearer {token}";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}"));
        ctx.Response.Body = new MemoryStream();

        await proxy.HandleAsync(ctx);

        ctx.Response.StatusCode.ShouldBe(200);
        board.Calls.ShouldBe(1);
        after.LocalTokens.TryResolve(token, out var binding).ShouldBeTrue();
        binding.ShouldBe(new AgentBinding("BIM", Agent, session, runId));
    }

    [Fact]
    public async Task A_saved_token_is_refused_and_dropped_when_its_wrapper_is_gone()
    {
        var (token, _, _) = await AttachThenStopAsync();

        using var store = NewStore();
        using var after = new HostHarness(store: store);
        after.Host.IsOwnerAlive = (_, _) => false;

        after.Host.TryRestoreSavedToken(token, out _).ShouldBeFalse();
        Resolves(after, token).ShouldBeFalse();
        store.LoadAttached("BIM").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_wrapper_gone_during_the_restart_gets_its_run_closed_and_its_token_refused()
    {
        var (token, _, runId) = await AttachThenStopAsync();

        using var store = NewStore();
        using var after = new HostHarness(store: store);
        after.Host.IsOwnerAlive = (_, _) => false;
        after.AddAgent(Agent);

        Resolves(after, token).ShouldBeFalse();
        after.Host.Find(Agent)!.Running.ShouldBeFalse();
        after.Host.Runs(Agent).Single(r => r.RunId == runId).EndedAt.ShouldNotBeNull();
        store.LoadAttached("BIM").ShouldBeEmpty();
    }

    [Fact]
    public async Task An_ended_or_revoked_run_does_not_come_back_after_a_restart()
    {
        // Ended before the restart.
        using (var store = NewStore())
        using (var h = new HostHarness(store: store))
        {
            h.AddAgent(Agent);
            h.Host.IsOwnerAlive = (_, _) => true;
            var (token, _, runId) = await h.Host.AttachAsync(Agent, WrapperPid);
            await h.Host.DetachAsync(runId, 0);
            store.LoadAttached("BIM").ShouldBeEmpty();

            // Revoked before the restart.
            var second = await h.Host.AttachAsync(Agent, WrapperPid);
            h.Host.RevokeToken(Agent).ShouldBeTrue();
            Resolves(h, second.Token).ShouldBeFalse();
            store.LoadAttached("BIM").ShouldBeEmpty();
            await h.Host.ShutdownAsync(TimeSpan.FromSeconds(1));
            Resolves(h, token).ShouldBeFalse();
        }

        using var store2 = NewStore();
        using var after = new HostHarness(store: store2);
        after.Host.IsOwnerAlive = (_, _) => true;
        after.AddAgent(Agent);
        after.Host.Find(Agent)!.Running.ShouldBeFalse();
    }

    [Fact]
    public async Task Only_the_hash_of_the_token_is_saved()
    {
        var (token, _, _) = await AttachThenStopAsync();

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT token_hash FROM attached_runs";
        var saved = (string)cmd.ExecuteScalar()!;
        saved.ShouldBe(LocalTokenRegistry.HashOf(token));
        saved.ShouldNotContain(token);

        cmd.CommandText = "SELECT group_concat(state) FROM agents";
        ((cmd.ExecuteScalar() as string) ?? "").ShouldNotContain(token);
    }

    /// <summary>A board that accepts every forward (the restart is what is being tested, not the board).</summary>
    private sealed class BoardHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"tools\":[]}}", Encoding.UTF8, "application/json"),
            });
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
