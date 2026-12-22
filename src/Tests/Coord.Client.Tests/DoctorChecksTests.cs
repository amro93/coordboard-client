using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Coordboard.Client.Hosting;

namespace Coord.Client.Tests;

/// <summary>CB-721 slice 3: when the client gives up starting an agent, the doctor raises one incident naming
/// what was tried, instead of the repeated waiting-for-session one.</summary>
public sealed class DoctorChecksTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 13, 0, 0, TimeSpan.Zero);

    private static DoctorContext Context(params AgentState[] agents) =>
        new(Now, new ClientConfig(), null, agents.Select(a => a.Handle).ToList(), agents, [],
            "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null);

    private static AgentState Agent(string handle = "kilo-1") => new(handle);

    [Fact]
    public void FallbackFailed_raises_one_incident_naming_what_was_tried()
    {
        var agent = Agent();
        agent.FallbackFailedAt = Now;
        agent.FallbackFailureDetail = "asked #12345 at 12:00 UTC and got no usable answer within an hour; " +
            "the configured Kilo command 'kilo' is not on PATH and the board has no usable run recipe for it " +
            "(no run recipe on the board for kilo-1)";

        var findings = DoctorChecks.FallbackFailed(Context(agent)).ToList();

        findings.ShouldHaveSingleItem();
        findings[0].Id.ShouldBe("fallback-failed:kilo-1");
        findings[0].Check.ShouldBe("fallback-failed");
        findings[0].Agent.ShouldBe("kilo-1");
        findings[0].Title.ShouldContain("cannot start");
        findings[0].Evidence.ShouldContain("#12345");
        findings[0].Evidence.ShouldContain("no usable answer");
        findings[0].Evidence.ShouldContain("not on PATH");
    }

    [Fact]
    public void FallbackFailed_is_empty_when_the_client_never_gave_up()
    {
        DoctorChecks.FallbackFailed(Context(Agent())).ShouldBeEmpty();
    }

    [Fact]
    public void WaitingForSession_skips_an_agent_with_a_fallback_failure()
    {
        var agent = Agent();
        agent.WaitingForSessionSince = Now.AddMinutes(-11);
        agent.FallbackFailedAt = Now;
        agent.FallbackFailureDetail = "asked #12345, no usable answer";

        DoctorChecks.WaitingForSession(Context(agent)).ShouldBeEmpty();
        DoctorChecks.FallbackFailed(Context(agent)).Count().ShouldBe(1);
    }

    [Fact]
    public void WaitingForSession_still_fires_without_a_fallback_failure()
    {
        var agent = Agent();
        agent.WaitingForSessionSince = Now.AddMinutes(-11);

        var findings = DoctorChecks.WaitingForSession(Context(agent)).ToList();

        findings.ShouldHaveSingleItem();
        findings[0].Id.ShouldBe("waiting-for-session:kilo-1");
    }

    [Fact]
    public void AcpAdapterMissing_flags_a_claude_code_agent_without_the_adapter_and_offers_its_install()
    {
        var cfg = new ClientConfig();
        cfg.Agents["claude-main"] = new AgentLocalConfig { App = "claude-code" };
        var agent = new AgentState("claude-main");
        var context = new DoctorContext(Now, cfg, null, ["claude-main"], [agent], [], "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null);

        var finding = DoctorChecks.AcpAdapterMissing(context).ShouldHaveSingleItem();

        finding.Id.ShouldBe("acp-adapter-missing:claude-main");
        finding.Check.ShouldBe("acp-adapter");
        finding.Title.ShouldBe("Claude ACP adapter not installed");
        finding.InstallCli.ShouldBe(AcpRegistry.ClaudeAdapter);
        finding.FixKind.ShouldBe(FixKinds.Manual);
        finding.Evidence.ShouldContain("claude-agent-acp");
    }

    [Fact]
    public void AcpAdapterMissing_is_empty_when_the_adapter_resolves_or_acp_is_off_or_the_app_is_not_claude_code()
    {
        var cfg = new ClientConfig();
        cfg.Agents["claude-main"] = new AgentLocalConfig { App = "claude-code" };
        cfg.Agents["claude-off"] = new AgentLocalConfig { App = "claude-code", Acp = "none" };
        cfg.Agents["kilo-main"] = new AgentLocalConfig { App = "kilo" };
        var agents = new[] { new AgentState("claude-main"), new AgentState("claude-off"), new AgentState("kilo-main") };
        var present = new DoctorContext(Now, cfg, null, ["claude-main"], agents, [], "ok", "ok", SystemSnapshot.Empty,
            c => c == AcpRegistry.ClaudeAdapter ? "/usr/bin/claude-agent-acp" : null, _ => null);
        DoctorChecks.AcpAdapterMissing(present).ShouldBeEmpty();

        var missing = new DoctorContext(Now, cfg, null, ["claude-main"], agents, [], "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null);

        DoctorChecks.AcpAdapterMissing(missing).Select(f => f.Agent).ShouldBe(["claude-main"]);
    }

    [Fact]
    public void AcpAdapterMissing_names_why_the_automatic_install_failed_or_that_it_is_off()
    {
        var cfg = new ClientConfig();
        cfg.Agents["claude-main"] = new AgentLocalConfig { App = "claude-code" };
        var context = new DoctorContext(Now, cfg, null, ["claude-main"], [new AgentState("claude-main")], [], "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null,
            AcpInstallFailure: new ClaudeAcpInstallState.Failure("pin", 1, "the archive has the wrong SHA-256.", Now.AddMinutes(15)));

        DoctorChecks.AcpAdapterMissing(context).ShouldHaveSingleItem().Evidence.ShouldContain("the automatic install failed: the archive has the wrong SHA-256.");

        cfg.AutoInstallClaudeAcp = false;
        DoctorChecks.AcpAdapterMissing(context).ShouldHaveSingleItem().Evidence.ShouldContain("automatic install is off on this device");
    }

    [Fact]
    public void WorkFolders_flags_plain_and_missing_folders_but_accepts_git_repositories_and_worktrees()
    {
        var root = Directory.CreateTempSubdirectory("cb-work-folders-");
        try
        {
            var plain = Directory.CreateDirectory(Path.Combine(root.FullName, "plain")).FullName;
            var repo = Directory.CreateDirectory(Path.Combine(root.FullName, "repo")).FullName;
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            var worktree = Directory.CreateDirectory(Path.Combine(root.FullName, "worktree")).FullName;
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: ../repo/.git/worktrees/worktree");
            var missing = Path.Combine(root.FullName, "missing");
            var cfg = new ClientConfig();
            cfg.Agents["plain"] = new AgentLocalConfig { WorkDir = plain };
            cfg.Agents["repo"] = new AgentLocalConfig { WorkDir = repo };
            cfg.Agents["worktree"] = new AgentLocalConfig { WorkDir = worktree };
            cfg.Agents["missing"] = new AgentLocalConfig { WorkDir = missing };
            var context = new DoctorContext(Now, cfg, null, [], [], [], "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null);

            var findings = DoctorChecks.WorkFolders(context).ToList();

            findings.Select(f => f.Agent).ShouldBe(["missing", "plain"]);
            findings.Single(f => f.Agent == "plain").Evidence.ShouldContain(plain);
            findings.Single(f => f.Agent == "plain").Title.ShouldContain("not a git worktree");
            findings.Single(f => f.Agent == "missing").Evidence.ShouldContain("does not exist");
            findings.ShouldAllBe(f => f.Check == "work-folder" && f.FixKind == FixKinds.Manual);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
