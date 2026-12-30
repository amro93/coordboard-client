using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-1202: which agents speak ACP v1, found with a live handshake and told to the board.</summary>
public sealed class AcpDiscoveryTests
{
    /// <summary>An ACP session client that answers from a script, per executable.</summary>
    private sealed class ScriptedAcp : IAcpSessionClient
    {
        public Dictionary<string, Func<AcpOpenResult>> Answers { get; } = new(StringComparer.Ordinal);

        public List<(AcpAgentCommand Command, string Folder)> Opened { get; } = [];

        public Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default, IReadOnlyList<AcpMcpServer>? mcpServers = null,
            Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null, string? resumeSessionId = null)
        {
            Opened.Add((agent, folder));
            return Task.FromResult(Answers.TryGetValue(agent.Executable, out var answer)
                ? answer()
                : new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.NotInstalled, $"{agent.Executable} not found")));
        }

        public Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default) =>
            throw new InvalidOperationException("discovery never prompts");
    }

    private sealed class OpenSession(string agent, IReadOnlyList<string> auth) : IAcpSession
    {
        public bool Disposed { get; private set; }

        public string SessionId => "s-1";

        public string? Agent => agent;

        public IReadOnlyList<string> AuthMethods => auth;

        public Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null) => throw new InvalidOperationException("discovery never prompts");

        public Task CancelAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static (HostHarness H, ScriptedAcp Acp, AcpDiscovery D) Setup(Action<ClientConfig>? configure = null)
    {
        var h = new HostHarness(configure);
        var acp = new ScriptedAcp();
        return (h, acp, new AcpDiscovery(acp, h.Api, h.DeviceTokens, h.Config, h.Clock, h.Log));
    }

    [Theory]
    [InlineData("kilo", "kilo acp")]
    [InlineData("Kilo Code", "kilo acp")]
    [InlineData("antigravity", "agy acp")]
    [InlineData("claude", "claude-agent-acp")]
    [InlineData("Goose", "goose acp")] // CB-4193
    public void The_registry_names_each_ACP_app_s_command(string app, string command) =>
        AcpRegistry.For(app, null).Command!.ToString().ShouldBe(command);

    [Fact]
    public void Other_apps_are_MCP_only_and_an_override_replaces_or_turns_off_the_command()
    {
        AcpRegistry.For("muse", null).ShouldBe((null, "no ACP command known for muse"));
        AcpRegistry.For("gemini", null).Reason.ShouldBe("no ACP command known for gemini-cli");
        AcpRegistry.For("opencode", null).Reason.ShouldBe("no ACP command known for opencode", "only when the agent says so");
        AcpRegistry.For("goose", "none").ShouldBe((null, "ACP turned off for this agent (acp none)"));
        AcpRegistry.For("muse", "D:/tools/muse-acp --stdio").Command!.ToString().ShouldBe("D:/tools/muse-acp --stdio");
        AcpRegistry.For("kilo", "none").ShouldBe((null, "ACP turned off for this agent (acp none)"));
    }

    [Fact]
    public async Task A_handshake_that_opens_records_ACP_v1_with_the_agent_and_its_auth_methods_and_closes_the_session()
    {
        var (h, acp, d) = Setup(c => c.Agents["kilo-dev"] = new AgentLocalConfig { App = "kilo" });
        using var _ = h;
        var session = new OpenSession("kilo/7.8.40", ["api-key"]);
        acp.Answers["kilo"] = () => new AcpOpenResult(session, null);

        var done = await d.ReportAsync([("kilo-dev", "kilo")], force: false);

        done.ShouldHaveSingleItem().Result.ToString().ShouldBe("ACP v1 (kilo/7.8.40)");
        session.Disposed.ShouldBeTrue();
        var (handle, report) = h.Api.Acps.ShouldHaveSingleItem();
        handle.ShouldBe("kilo-dev");
        report.ShouldBe(report with { Supported = true, Protocol = 1, Agent = "kilo/7.8.40", Reason = null });
        report.AuthMethods.ShouldBe(["api-key"]);
    }

    [Fact]
    public async Task CB4193_a_goose_agent_without_an_acp_setting_is_checked_and_reported_as_ACP_v1()
    {
        var (h, acp, d) = Setup(c => c.Agents["goose-off"] = new AgentLocalConfig { Acp = "none" });
        using var _ = h;
        acp.Answers["goose"] = () => new AcpOpenResult(new OpenSession("goose/1.64.0", []), null);

        var done = await d.ReportAsync([("goose-dev", "goose"), ("goose-off", "goose")], force: false);

        done.Select(x => $"{x.Handle}: {x.Result}").ShouldBe(["goose-dev: ACP v1 (goose/1.64.0)", "goose-off: MCP-only (ACP turned off for this agent (acp none))"]);
        acp.Opened.ShouldHaveSingleItem().Command.ToString().ShouldBe("goose acp");
    }

    [Fact]
    public async Task No_command_not_installed_a_timeout_or_another_protocol_record_MCP_only_with_the_reason()
    {
        var (h, acp, d) = Setup();
        using var _ = h;
        acp.Answers["agy"] = () => new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.Timeout, "initialize: no answer in 00:00:15"));
        acp.Answers["claude-agent-acp"] = () => new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.ProtocolVersion, "the agent speaks ACP protocol 2, not 1"));

        var done = await d.ReportAsync([("muse-1", "muse"), ("kilo-1", "kilo"), ("agy-1", "antigravity"), ("claude-1", "claude-code")], force: false);

        done.Select(x => $"{x.Handle}: {x.Result}").ShouldBe([
            "muse-1: MCP-only (no ACP command known for muse)",
            "kilo-1: MCP-only (kilo is not installed)",
            "agy-1: MCP-only (agy acp: no answer in time (initialize: no answer in 00:00:15))",
            "claude-1: MCP-only (the agent speaks ACP protocol 2, not 1)",
        ]);
        h.Api.Acps.Count.ShouldBe(4);
        h.Api.Acps.ShouldAllBe(x => !x.Report.Supported && x.Report.Protocol == null && x.Report.Reason != null);
        acp.Opened.Select(o => o.Command.Executable).ShouldBe(["kilo", "agy", "claude-agent-acp"]); // muse: no handshake at all
    }

    [Fact]
    public async Task A_missing_claude_adapter_is_reported_as_Claude_ACP_adapter_not_installed()
    {
        using var scope = CommandResolver.Isolate();
        var (h, acp, d) = Setup();
        using var _ = h;
        acp.Answers["claude-agent-acp"] = () => new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.NotInstalled, "'claude-agent-acp' is not installed on this computer"));

        var result = await d.CheckAsync("claude-1", "claude-code");

        result.Supported.ShouldBeFalse();
        result.ToString().ShouldBe("MCP-only (Claude ACP adapter not installed)");
    }

    [Fact]
    public async Task Installing_the_claude_adapter_changes_the_key_and_rechecks_without_a_restart()
    {
        using var scope = CommandResolver.Isolate();
        var installed = Path.Combine(Path.GetTempPath(), $"claude-agent-acp-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(installed, "");
        try
        {
            var (h, acp, d) = Setup(c => c.Agents["claude-main"] = new AgentLocalConfig { App = "claude-code" });
            using var _ = h;
            acp.Answers["claude-agent-acp"] = () => new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.NotInstalled, "not installed"));
            await d.ReportAsync([("claude-main", "claude-code")], force: false);
            h.Api.Acps.ShouldHaveSingleItem().Report.Supported.ShouldBeFalse();
            h.Api.Acps[0].Report.Reason.ShouldBe("Claude ACP adapter not installed");
            acp.Opened.Count.ShouldBe(1);

            CommandResolver.SetConfigured(AcpRegistry.ClaudeAdapter, installed);
            acp.Answers["claude-agent-acp"] = () => new AcpOpenResult(new OpenSession("claude-agent-acp/0.118.1", []), null);
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await d.ReportAsync([("claude-main", "claude-code")], force: false);

            acp.Opened.Count.ShouldBe(2);
            h.Api.Acps.Count.ShouldBe(2);
            h.Api.Acps[^1].Report.Supported.ShouldBeTrue();
            h.Api.Acps[^1].Report.Protocol.ShouldBe(1);
        }
        finally
        {
            File.Delete(installed);
        }
    }

    [Fact]
    public async Task A_session_client_that_throws_still_only_means_MCP_only()
    {
        var (h, acp, d) = Setup();
        using var _ = h;
        acp.Answers["kilo"] = () => throw new IOException("pipe broken");

        var result = await d.CheckAsync("kilo-1", "kilo");

        result.ToString().ShouldBe("MCP-only (kilo acp: pipe broken)");
    }

    [Fact]
    public async Task It_checks_again_daily_at_once_after_a_change_and_always_when_forced()
    {
        var (h, acp, d) = Setup(c => c.Agents["kilo-dev"] = new AgentLocalConfig { App = "kilo" });
        using var _ = h;
        acp.Answers["kilo"] = () => new AcpOpenResult(new OpenSession("kilo/7.8.40", []), null);

        await d.ReportAsync([("kilo-dev", "kilo")], force: false);
        await d.ReportAsync([("kilo-dev", "kilo")], force: false);
        acp.Opened.Count.ShouldBe(1);

        h.Clock.Advance(AcpDiscovery.Refresh);
        await d.ReportAsync([("kilo-dev", "kilo")], force: false);
        acp.Opened.Count.ShouldBe(2);

        h.Config.Current.Agents["kilo-dev"].Acp = "kilo-nightly acp";
        acp.Answers["kilo-nightly"] = () => new AcpOpenResult(new OpenSession("kilo/7.9.0", []), null);
        await d.ReportAsync([("kilo-dev", "kilo")], force: false);
        acp.Opened.Count.ShouldBe(3);
        acp.Opened[^1].Command.ToString().ShouldBe("kilo-nightly acp");

        await d.ReportAsync([("kilo-dev", "kilo")], force: true);
        acp.Opened.Count.ShouldBe(4);
        h.Api.Acps.Count.ShouldBe(4);
    }

    [Fact]
    public async Task A_failed_report_backs_off_the_check_and_reports_the_cached_result_on_the_next_success()
    {
        var (h, acp, d) = Setup(c => c.Agents["kilo-dev"] = new AgentLocalConfig { App = "kilo" });
        using var _ = h;
        acp.Answers["kilo"] = () => new AcpOpenResult(new OpenSession("kilo/7.8.40", ["api-key"]), null);
        var attempts = 0;
        h.Api.AcpReportFailure = (_, _) => ++attempts <= 3 ? new HttpRequestException("board down") : null;
        var agents = new[] { ("kilo-dev", (string?)"kilo") };

        await d.ReportAsync(agents, force: false);
        attempts.ShouldBe(1);
        acp.Opened.Count.ShouldBe(1);
        h.Api.Acps.ShouldBeEmpty();

        // 5 minutes after the first failure: not yet due.
        h.Clock.Advance(TimeSpan.FromMinutes(4));
        await d.ReportAsync(agents, force: false);
        attempts.ShouldBe(1);
        acp.Opened.Count.ShouldBe(1);

        // At 5 minutes the cached result is reported again without starting another ACP process; it fails again.
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await d.ReportAsync(agents, force: false);
        attempts.ShouldBe(2);
        acp.Opened.Count.ShouldBe(1);

        // Next backoff is 15 minutes.
        h.Clock.Advance(TimeSpan.FromMinutes(14));
        await d.ReportAsync(agents, force: false);
        attempts.ShouldBe(2);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await d.ReportAsync(agents, force: false);
        attempts.ShouldBe(3);
        acp.Opened.Count.ShouldBe(1);

        // Next backoff is 60 minutes.
        h.Clock.Advance(TimeSpan.FromMinutes(59));
        await d.ReportAsync(agents, force: false);
        attempts.ShouldBe(3);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await d.ReportAsync(agents, force: false);
        attempts.ShouldBe(4);
        acp.Opened.Count.ShouldBe(1);
        var report = h.Api.Acps.ShouldHaveSingleItem().Report;
        report.Supported.ShouldBeTrue();
        report.Protocol.ShouldBe(1);
        report.Agent.ShouldBe("kilo/7.8.40");
        report.AuthMethods.ShouldBe(["api-key"]);
        report.Reason.ShouldBeNull();
    }

    [Fact]
    public async Task A_changed_agent_is_checked_at_once_even_while_its_old_report_backs_off()
    {
        var (h, acp, d) = Setup(c => c.Agents["kilo-dev"] = new AgentLocalConfig { App = "kilo" });
        using var _ = h;
        acp.Answers["kilo"] = () => new AcpOpenResult(new OpenSession("kilo/7.8.40", []), null);
        acp.Answers["kilo-nightly"] = () => new AcpOpenResult(new OpenSession("kilo/7.9.0", []), null);
        var attempts = 0;
        h.Api.AcpReportFailure = (_, _) => ++attempts <= 1 ? new HttpRequestException("board down") : null;
        var agents = new[] { ("kilo-dev", (string?)"kilo") };

        await d.ReportAsync(agents, force: false);
        attempts.ShouldBe(1);
        acp.Opened.Count.ShouldBe(1);

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        h.Config.Current.Agents["kilo-dev"].Acp = "kilo-nightly acp";
        await d.ReportAsync(agents, force: false);

        attempts.ShouldBe(2);
        acp.Opened.Count.ShouldBe(2);
        h.Api.Acps.ShouldHaveSingleItem().Report.Agent.ShouldBe("kilo/7.9.0");
    }

    [Fact]
    public async Task Claude_executable_in_the_environment_is_passed_to_the_claude_agent_acp_probe_when_it_exists()
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"claude-{Guid.NewGuid():N}.exe");
        File.WriteAllText(fixture, "fixture claude cli");
        var previous = Environment.GetEnvironmentVariable(AcpRegistry.ClaudeExecutableVariable);
        try
        {
            Environment.SetEnvironmentVariable(AcpRegistry.ClaudeExecutableVariable, fixture);
            var (h, acp, d) = Setup();
            using var _ = h;
            acp.Answers["claude-agent-acp"] = () => new AcpOpenResult(new OpenSession("claude-agent-acp/0.118.0", []), null);

            var result = await d.CheckAsync("claude-1", "claude-code");

            result.Supported.ShouldBeTrue();
            result.Agent.ShouldBe("claude-agent-acp/0.118.0");
            var opened = acp.Opened.ShouldHaveSingleItem();
            opened.Command.Executable.ShouldBe("claude-agent-acp");
            opened.Command.Environment.ShouldNotBeNull();
            opened.Command.Environment![AcpRegistry.ClaudeExecutableVariable].ShouldBe(fixture);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AcpRegistry.ClaudeExecutableVariable, previous);
            File.Delete(fixture);
        }
    }

    [Fact]
    public async Task A_missing_claude_executable_is_not_passed_and_an_explicit_acp_env_value_wins()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"claude-missing-{Guid.NewGuid():N}.exe");
        var previous = Environment.GetEnvironmentVariable(AcpRegistry.ClaudeExecutableVariable);
        try
        {
            Environment.SetEnvironmentVariable(AcpRegistry.ClaudeExecutableVariable, missing);
            var (h, acp, d) = Setup();
            using var _ = h;
            acp.Answers["claude-agent-acp"] = () => new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.NotInstalled, "claude not found"));
            var result = await d.CheckAsync("claude-1", "claude-code");
            result.Supported.ShouldBeFalse();
            acp.Opened.ShouldHaveSingleItem().Command.Environment.ShouldBeNull();

            var fixture = Path.Combine(Path.GetTempPath(), $"claude-{Guid.NewGuid():N}.exe");
            File.WriteAllText(fixture, "fixture claude cli");
            try
            {
                Environment.SetEnvironmentVariable(AcpRegistry.ClaudeExecutableVariable, fixture);
                var explicitEnv = new Dictionary<string, string> { [AcpRegistry.ClaudeExecutableVariable] = "C:/configured/claude.exe" };
                var explicitCommand = AcpRegistry.For("claude-code", null, explicitEnv).Command!;
                explicitCommand.Environment![AcpRegistry.ClaudeExecutableVariable].ShouldBe("C:/configured/claude.exe");
            }
            finally
            {
                File.Delete(fixture);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(AcpRegistry.ClaudeExecutableVariable, previous);
        }
    }

    [Fact]
    public async Task The_handshake_runs_in_the_agent_s_folder_when_it_has_one()
    {
        var dir = Directory.CreateTempSubdirectory("acp-").FullName;
        try
        {
            var (h, acp, d) = Setup(c => c.Agents["kilo-dev"] = new AgentLocalConfig { App = "kilo", WorkDir = dir });
            using var _ = h;
            await d.CheckAsync("kilo-dev", null);
            acp.Opened.ShouldHaveSingleItem().Folder.ShouldBe(dir);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
