using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>Follow-ups from the review of PR #4 (app parity): setup refusals and ACP line parsing.</summary>
public sealed class PrFourFollowupTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("claude-code", false)]
    [InlineData("gemini-cli", false)]
    [InlineData("codex", false)]
    [InlineData("kilo-code", false)]
    [InlineData("goose", true)]
    [InlineData("opencode", false)]
    [InlineData("antigravity", true)]
    public void Setup_refuses_apps_it_cannot_wire_before_anything_is_registered(string app, bool refused)
    {
        var refusal = McpConfigWriter.SetupRefusal(AgentApps.Find(app)!);
        (refusal is not null).ShouldBe(refused);
        if (refused) refusal!.ShouldContain($"--app {app}");
    }

    [Fact]
    public void Writing_settings_for_an_app_setup_cannot_wire_throws_the_same_refusal_and_writes_nothing()
    {
        var dir = Directory.CreateTempSubdirectory("cb-setup-refusal-").FullName;
        try
        {
            Should.Throw<InvalidOperationException>(() => McpConfigWriter.Write(AgentApps.Find("antigravity")!, dir, "http://127.0.0.1:7788/mcp"));
            Directory.EnumerateFileSystemEntries(dir).ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenCode_has_no_default_ACP_command_only_Goose_does()
    {
        DefaultAdapters.DefaultAcp("opencode").ShouldBeNull();
        DefaultAdapters.DefaultAcp("goose").ShouldBe("goose acp");
    }

    [Fact]
    public void A_failed_tool_whose_output_mentions_a_usage_limit_does_not_mark_the_agent_limited()
    {
        var adapter = new TemplateAdapter("goose", DefaultAdapters.All["goose"]);
        var usage = new RunUsage();
        adapter.ParseLine("""{"acp":{"tool":{"id":"t1","name":"shell","kind":"execute","status":"failed","isError":true,"output":"src/a.cs: usage limit reached, resets 3pm"}}}""", usage, Now);

        usage.LimitHit.ShouldBeFalse("a grep hit in a tool's output is the tool's text, not the provider's limit");
        usage.LastErrorMessage.ShouldNotBeNull("the tool failure is still recorded");
    }

    [Fact]
    public void A_non_numeric_cost_does_not_crash_the_CLI_parsers()
    {
        Should.NotThrow(() => new OpenCodeCli().Parse("""{"type":"step_finish","sessionID":"s","part":{"reason":"stop","cost":null,"tokens":{"input":1,"output":2}}}"""));
        Should.NotThrow(() => new KiloCli().Parse("""{"type":"step_finish","sessionID":"s","part":{"reason":"stop","cost":"free","tokens":{"input":1,"output":2}}}"""));
        Should.NotThrow(() => new ClaudeCodeCli().Parse("""{"type":"result","subtype":"success","session_id":"s","total_cost_usd":null,"result":"ok"}"""));
    }

    [Fact]
    public void Launchers_for_a_macOS_app_bundle_go_next_to_the_app_not_inside_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "cb-mac");
        var exe = Path.Combine(root, "coordboard-client.app", "Contents", "MacOS", "coordboard-client");
        CommandAliases.DefaultDirectory(exe).ShouldBe(root);

        var plain = Path.Combine(root, "bin", "coordboard-client");
        CommandAliases.DefaultDirectory(plain).ShouldBe(Path.Combine(root, "bin"));
    }

    [Fact]
    public void An_ACP_session_line_records_the_session_for_the_next_wake()
    {
        var usage = new RunUsage();
        OutputParsers.TryParseAcpLine("""{"acp":{"session":"sess-42"}}""", usage).ShouldBeTrue();
        usage.ExternalSessionId.ShouldBe("sess-42");
    }
}
