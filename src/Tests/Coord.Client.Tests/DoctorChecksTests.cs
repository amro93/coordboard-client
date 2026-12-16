using Coordboard.Client.Agents;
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
    public void SharedKiloSessionPort_names_the_agents_on_one_port_and_the_one_to_restart()
    {
        var config = new ClientConfig();
        config.Agents["kilo-1"] = new AgentLocalConfig { KiloSessionPort = 47801 };
        config.Agents["kilo-2"] = new AgentLocalConfig { KiloSessionPort = 47801 };
        config.Agents["kilo-3"] = new AgentLocalConfig { KiloSessionPort = 47803 };
        var processes = new SystemSnapshot(
        [
            new ProcessInfo(10, 0, "coordboard-client", "coordboard-client kilo-session kilo-2 --attach 47801 --session ses_2", null),
        ], new Dictionary<int, IReadOnlyList<int>>());
        var context = new DoctorContext(Now, config, null, [], [], [], "ok", "ok", processes, _ => null, _ => null);

        var findings = DoctorChecks.SharedKiloSessionPort(context).ToList();

        var finding = findings.ShouldHaveSingleItem();
        finding.Id.ShouldBe("shared-kilo-session-port:47801");
        finding.Agent.ShouldBe("kilo-1");
        finding.Title.ShouldBe("kilo-1 and kilo-2 are registered on one Kilo session port (47801)");
        finding.Evidence.ShouldContain("kiloSessionPort = 47801 for kilo-1, kilo-2");
        finding.Fix.ShouldContain("coordboard-client kilo-session kilo-1 --restart");
        finding.Fix.ShouldNotContain("kilo-session kilo-2");
    }

    [Fact]
    public void SharedKiloSessionPort_is_empty_while_every_agent_has_its_own_port()
    {
        var config = new ClientConfig();
        config.Agents["kilo-1"] = new AgentLocalConfig { KiloSessionPort = 47800 };
        config.Agents["kilo-2"] = new AgentLocalConfig { KiloSessionPort = 47801 };

        DoctorChecks.SharedKiloSessionPort(new DoctorContext(Now, config, null, [], [], [], "ok", "ok", SystemSnapshot.Empty, _ => null, _ => null))
            .ShouldBeEmpty();
    }
}
