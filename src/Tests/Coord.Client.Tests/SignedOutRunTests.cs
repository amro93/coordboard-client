using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2483: a run that fails because its agent app is not signed in here is reported as "signed out", with the command to
/// sign in, until a run gets past it. The lines are made after the apps' documented wording, not captured from a signed-out app.
/// </summary>
public sealed class SignedOutRunTests
{
    private const string Agent = "dev-1";

    private const string Claude = """{"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login","session_id":"s1"}""";
    private const string Codex = """{"type":"turn.failed","error":{"message":"unexpected status 401 Unauthorized: Missing bearer or basic authentication"}}""";
    private const string Kilo = """{"type":"error","sessionID":"ses_1","error":{"name":"ProviderAuthError","data":{"message":"You need to sign in to use this model. Run `kilo auth login`."}}}""";

    private static HostHarness App(string app) => new(cfg => cfg.Adapters[app] = new AdapterConfig
    {
        Command = "fake-agent",
        PromptVia = "stdin",
        Parser = DefaultAdapters.Resolve(new ClientConfig(), app).Parser,
    });

    private static (string Status, string? Reason) Reported(HostHarness h)
    {
        var a = h.Host.Find(Agent)!;
        lock (a.Gate) return AgentReportBuilder.Status(a, h.Clock.GetUtcNow());
    }

    /// <summary>The client tries again by itself when the back-off is over; that run prints <paramref name="line"/> and ends.</summary>
    private static async Task NextTryAsync(HostHarness h, int exitCode, string? line = null)
    {
        var before = h.Runner.Started.Count;
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        await HostHarness.Eventually(() => h.Runner.Started.Count > before);
        var run = h.Host.Find(Agent)!.RunTask!;
        if (line is not null) h.Runner.Last.Emit(line);
        h.Clock.Advance(TimeSpan.FromSeconds(3));
        h.Runner.Last.ExitWith(exitCode);
        await run;
    }

    [Theory]
    [InlineData("claude-code", Claude, "Claude Code", "claude auth login")]
    [InlineData("claude-code", """{"type":"result","is_error":true,"result":"Invalid API key · Please run /login"}""", "Claude Code", "claude auth login")]
    [InlineData("codex", Codex, "Codex CLI", "codex login")]
    [InlineData("codex", "Error: Not logged in. Run `codex login` or set CODEX_API_KEY.", "Codex CLI", "codex login")]
    [InlineData("kilo-code", Kilo, "Kilo Code", "kilo auth login")]
    [InlineData("kilo-code", "\u001b[91m\u001b[1mError: \u001b[0mYou need to sign in. Run `kilo auth login`.", "Kilo Code", "kilo auth login")]
    public async Task A_run_that_fails_for_the_sign_in_is_reported_as_signed_out_until_a_run_works(string app, string line, string name, string command)
    {
        using var h = App(app);
        h.AddAgent(Agent, app: app);

        var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(3), Agent, line);

        var expected = $"signed out: {name} is not signed in on this computer; run `{command}` there and sign in";
        run.Error.ShouldBe(expected);
        Reported(h).ShouldBe(("waiting", expected));
        h.Host.View(h.Host.Find(Agent)!).StatusDetail.ShouldBe(expected);

        // Signed in meanwhile, the client was not restarted: its next try works and clears it.
        await NextTryAsync(h, exitCode: 0);
        Reported(h).ShouldBe(("idle", null));
    }

    [Theory]
    [InlineData("claude-code", """{"type":"result","is_error":true,"result":"API Error: 500 Internal server error"}""")]
    [InlineData("codex", """{"type":"turn.failed","error":{"message":"stream error: exceeded retry limit"}}""")]
    [InlineData("codex", "ERROR mcp server coordboard: 401 Unauthorized")]
    [InlineData("kilo-code", """{"type":"error","error":{"name":"UnknownError","data":{"message":"Model not found: nosuch/model-xyz."}}}""")]
    [InlineData("claude-code", """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"The page says: not logged in, please run /login"}]}}""")]
    public async Task An_ordinary_failed_run_is_not_signed_out(string app, string line)
    {
        using var h = App(app);
        h.AddAgent(Agent, app: app);

        var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(3), Agent, line);

        run.Error!.ShouldNotContain("signed out");
        Reported(h).Reason!.ShouldStartWith("backing off after failed runs");
    }

    [Fact]
    public async Task A_run_that_worked_is_not_signed_out_whatever_it_printed()
    {
        using var h = App("codex");
        h.AddAgent(Agent, app: "codex");

        await h.RunOnceAsync(0, TimeSpan.FromMinutes(3), Agent, "Error: Not logged in. Run `codex login`.");

        Reported(h).ShouldBe(("idle", null));
    }

    [Fact]
    public async Task Another_failure_after_the_sign_in_is_reported_as_itself()
    {
        using var h = App("codex");
        h.AddAgent(Agent, app: "codex");
        await h.RunOnceAsync(1, TimeSpan.FromSeconds(3), Agent, Codex);

        await NextTryAsync(h, 1, """{"type":"turn.failed","error":{"message":"stream error"}}""");

        Reported(h).Reason!.ShouldStartWith("backing off after failed runs");
    }

    [Fact]
    public async Task The_apps_own_words_reach_neither_the_reason_nor_the_log()
    {
        using var h = App("claude-code");
        h.AddAgent(Agent, app: "claude-code");

        var run = await h.RunOnceAsync(1, TimeSpan.FromSeconds(3), Agent,
            """{"type":"result","is_error":true,"result":"Invalid API key sk-test-12345 of jo@example.com · Please run /login"}""");

        var said = run.Error + Reported(h).Reason + JsonSerializer.Serialize(h.Log.Snapshot());
        said.ShouldNotContain("sk-test-12345");
        said.ShouldNotContain("jo@example.com");
    }

    [Fact]
    public async Task The_board_hears_of_it_at_the_next_status_check()
    {
        using var h = App("codex");
        h.AddAgent(Agent, app: "codex");
        var reports = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, "/home/x");
        await h.RunOnceAsync(1, TimeSpan.FromSeconds(3), Agent, """{"type":"turn.failed","error":{"message":"stream error"}}""");
        var ordinary = reports.StatusSignature();

        await NextTryAsync(h, 1, Codex);

        reports.StatusSignature().ShouldNotBe(ordinary);
        reports.Build(h.Host.Find(Agent)!).StatusReason!.ShouldStartWith("signed out: Codex CLI");
    }
}
