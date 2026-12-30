using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>
/// CB-4177: one setting under <c>adapters.&lt;app&gt;</c> in client.json, as the guide says, changes that setting only: what
/// the entry leaves out comes from the app's built-in settings.
/// </summary>
public sealed class AppSettingsJoinTests
{
    private const string Agent = "claude-web-1";
    private const string OnlyEnv = """{ "env": { "BASH_MAX_TIMEOUT_MS": "20000000" } }""";

    private static readonly AdapterConfig Claude = DefaultAdapters.All["claude-code"];

    private static ClientConfig Read(string app, string entry) =>
        JsonSerializer.Deserialize<ClientConfig>($$"""{ "adapters": { "{{app}}": {{entry}} } }""", ConfigStore.Json)!;

    private static HostHarness Harness(string entry, string app = "claude-code")
    {
        var h = new HostHarness(c => c.Adapters[app] = Read(app, entry).Adapters[app]);
        h.AddAgent(Agent, app: app);
        return h;
    }

    /// <summary>Everything an app is started with, except <paramref name="but"/>.</summary>
    private static void ShouldStartAs(AdapterConfig joined, AdapterConfig builtIn, string but)
    {
        joined.Command.ShouldBe(builtIn.Command);
        joined.FreshArgs.ShouldBe(builtIn.FreshArgs);
        joined.ResumeArgs.ShouldBe(builtIn.ResumeArgs);
        joined.ModelArgs.ShouldBe(builtIn.ModelArgs);
        joined.ReadOnlyArgs.ShouldBe(builtIn.ReadOnlyArgs);
        joined.PromptVia.ShouldBe(builtIn.PromptVia);
        joined.Parser.ShouldBe(builtIn.Parser);
        if (but != "limitPatterns") joined.LimitPatterns.ShouldBe(builtIn.LimitPatterns);
        if (but != "canCompact") joined.CanCompact.ShouldBe(builtIn.CanCompact);
        if (but != "env") joined.Env.ShouldBe(builtIn.Env);
    }

    [Theory]
    [InlineData("claude-code", "Claude Code")]
    [InlineData("claude-code", "claude")]
    [InlineData("kilo-code", "kilo")]
    [InlineData("goose", "Goose")]
    public void Only_env_changes_only_the_environment(string key, string app)
    {
        var joined = DefaultAdapters.Resolve(Read(key, OnlyEnv), app);

        ShouldStartAs(joined, DefaultAdapters.All[key], but: "env");
        joined.Env.ShouldBe(new Dictionary<string, string> { ["BASH_MAX_TIMEOUT_MS"] = "20000000" });
    }

    [Fact]
    public void Only_canCompact_or_limitPatterns_changes_only_that()
    {
        var compact = DefaultAdapters.Resolve(Read("kilo-code", """{ "canCompact": true }"""), "kilo-code");
        ShouldStartAs(compact, DefaultAdapters.All["kilo-code"], but: "canCompact");
        compact.CanCompact.ShouldBe(true);

        var limits = DefaultAdapters.Resolve(Read("claude-code", """{ "limitPatterns": ["^error:.*quota"], "contextLimitTokens": 0, "limitDetection": "off" }"""), "claude-code");
        ShouldStartAs(limits, Claude, but: "limitPatterns");
        limits.LimitPatterns.ShouldBe(["^error:.*quota"]);
        limits.ContextLimitTokens.ShouldBe(0);
        limits.LimitDetection.ShouldBe("off");
    }

    [Fact]
    public void A_full_entry_is_used_as_it_is_and_an_empty_list_given_on_purpose_wins()
    {
        var joined = DefaultAdapters.Resolve(Read("kilo-code", """
            {
              "command": "my-kilo", "freshArgs": ["go"], "resumeArgs": [], "modelArgs": [], "readOnlyArgs": ["--read"],
              "promptVia": "stdin", "parser": "text", "limitDetection": "auto", "limitPatterns": [], "sessionLogs": ["x"], "env": {}
            }
            """), "kilo-code");

        joined.Command.ShouldBe("my-kilo");
        joined.FreshArgs.ShouldBe(["go"]);
        joined.ResumeArgs.ShouldBeEmpty();
        joined.ModelArgs.ShouldBeEmpty();
        joined.ReadOnlyArgs.ShouldBe(["--read"]);
        joined.PromptVia.ShouldBe("stdin");
        joined.Parser.ShouldBe("text");
        joined.LimitPatterns.ShouldBeEmpty();
        joined.SessionLogs.ShouldBe(["x"]);
    }

    [Fact]
    public void An_app_that_is_not_built_in_has_only_its_own_entry()
    {
        var own = DefaultAdapters.Resolve(Read("my-app", """{ "command": "my-app" }"""), "my-app");

        own.Command.ShouldBe("my-app");
        own.FreshArgs.ShouldBeEmpty();
        own.PromptVia.ShouldBe("stdin");
        own.Parser.ShouldBe("text");
        DefaultAdapters.Resolve(new ClientConfig(), "another-app").ShouldBeSameAs(DefaultAdapters.All["generic"]);
    }

    [Fact]
    public void Saving_client_json_writes_only_what_was_given()
    {
        var file = Path.Combine(Path.GetTempPath(), "cb-4177-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(file, $$"""{ "adapters": { "claude-code": {{OnlyEnv}} } }""");
            using (var store = new ConfigStore(file))
            {
                store.Update(c => c.Port = 7999);
            }

            using var saved = JsonDocument.Parse(File.ReadAllText(file));
            saved.RootElement.GetProperty("port").GetInt32().ShouldBe(7999);
            saved.RootElement.GetProperty("adapters").GetProperty("claude-code").EnumerateObject().Select(p => p.Name).ShouldBe(["env"]);
            using var again = new ConfigStore(file);
            ShouldStartAs(DefaultAdapters.Resolve(again.Current, "claude-code"), Claude, but: "env");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void An_entry_an_older_client_filled_in_with_empty_values_works_again()
    {
        var joined = DefaultAdapters.Resolve(Read("claude-code", """
            {
              "command": "", "freshArgs": [], "resumeArgs": [], "modelArgs": [], "readOnlyArgs": [], "promptVia": "stdin",
              "parser": "text", "limitDetection": "auto", "limitPatterns": [], "sessionLogs": [],
              "env": { "BASH_MAX_TIMEOUT_MS": "20000000" }
            }
            """), "claude-code");

        ShouldStartAs(joined, Claude, but: "env");
        joined.Env["BASH_MAX_TIMEOUT_MS"].ShouldBe("20000000");
    }

    [Fact]
    public async Task A_run_starts_and_goes_on_with_only_env_set()
    {
        using var h = Harness(OnlyEnv);
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        h.Runner.Last.Spec.Env["BASH_MAX_TIMEOUT_MS"].ShouldBe("20000000");
        h.Runner.Last.Spec.Args.ShouldContain("--permission-prompt-tool");

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        second.FreshSession.ShouldBeFalse();
        second.SessionId.ShouldBe(first.SessionId);
        h.Runner.Last.Spec.Args.ShouldContain("--resume");
    }

    [Theory]
    [InlineData("""{ "canCompact": false }""")]
    [InlineData("""{ "contextLimitTokens": 100000 }""")]
    public async Task A_run_starts_with_only_a_context_setting_and_the_setting_counts(string entry)
    {
        using var h = Harness(entry);
        const string big = """{"type":"assistant","message":{"usage":{"input_tokens":2000,"cache_read_input_tokens":150000,"cache_creation_input_tokens":3000,"output_tokens":800}}}""";
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(20), Agent, big)).ContextTokens.ShouldBe(155_800); // read by the built-in parser

        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1))).FreshSession.ShouldBeTrue();
    }

    [Fact]
    public async Task A_run_starts_with_only_limitPatterns_set()
    {
        using var h = Harness("""{ "limitPatterns": ["^FATAL: credits"] }""");

        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1))).Result.ShouldBe(RunResults.Ok);

        h.Runner.Last.Spec.Args.ShouldContain("stream-json");
    }

    /// <summary>
    /// A wake that was to start fresh claims with a new session id, which ends the old session on the board. Without work no
    /// run begins, and the client went on with the ended session: every later run was refused its board tools.
    /// </summary>
    [Fact]
    public async Task After_a_fresh_wake_without_work_the_next_run_does_not_use_the_ended_session()
    {
        using var h = new HostHarness();
        h.AddAgent();
        var first = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));
        h.Config.Update(c => c.Adapters["fake"].ResumeArgs = []);
        h.Api.Claims.Enqueue(new ClaimResponse([], null, null, null, false));
        (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.NothingNew);
        h.Api.ClaimCalls[^1].Request.SessionId.ShouldNotBe(first.SessionId);
        h.Config.Update(c => c.Adapters["fake"].ResumeArgs = ["--resume", "{sessionId}"]);

        var second = await h.RunOnceAsync(0, TimeSpan.FromMinutes(1));

        second.FreshSession.ShouldBeTrue();
        second.SessionId.ShouldNotBe(first.SessionId);
        (await h.RunOnceAsync(0, TimeSpan.FromMinutes(1))).SessionId.ShouldBe(second.SessionId, "the new session goes on");
    }
}
