using Coordboard.Client.Agents;
using Coordboard.Client.Config;

namespace Coord.Client.Tests;

/// <summary>
/// CB-330: an agent that only works in hand-attached sessions (<c>run</c> / <c>mcp</c>) is never started by the client.
/// A wake while no session is attached must not claim its messages (they would be marked delivered with nobody to read
/// them) nor start the no-op adapter (which made the agent look active).
/// </summary>
public sealed class AttachedOnlyTests
{
    private const string Agent = "claude-costs";

    private static HostHarness Harness(bool flag = true, string? app = null) => new(cfg =>
        cfg.Agents[Agent] = new AgentLocalConfig { AttachedOnly = flag, App = app });

    [Fact]
    public async Task A_wake_without_a_session_claims_nothing_and_starts_nothing()
    {
        using var h = Harness();
        h.AddAgent(Agent);

        var wake = await h.Host.WakeAsync(Agent, "push message");

        wake.Outcome.ShouldBe(WakeOutcome.WaitingForSession);
        h.Api.ClaimCalls.ShouldBeEmpty();
        h.Runner.Started.ShouldBeEmpty();
        h.Api.Runs.ShouldBeEmpty();
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("no session");
    }

    [Fact]
    public async Task The_attached_session_app_counts_as_attached_only()
    {
        using var h = Harness(flag: false, app: AgentLocalConfig.AttachedSessionApp);
        h.AddAgent(Agent);

        (await h.Host.WakeAsync(Agent, "push message")).Outcome.ShouldBe(WakeOutcome.WaitingForSession);
        h.Api.ClaimCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Repeated_wakes_log_the_wait_once()
    {
        using var h = Harness();
        h.AddAgent(Agent);

        for (var i = 0; i < 5; i++)
        {
            await h.Host.WakeAsync(Agent, "push message");
        }

        h.Log.Snapshot(e => e.Message.Contains("no session attached", StringComparison.Ordinal), 50).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_wake_during_an_attached_session_and_after_it_ends_still_claims_nothing()
    {
        using var h = Harness();
        h.AddAgent(Agent);
        h.Host.IsOwnerAlive = (_, _) => true;

        var (_, _, runId) = await h.Host.AttachAsync(Agent, 4242);
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("working");
        (await h.Host.WakeAsync(Agent, "push message")).Outcome.ShouldBe(WakeOutcome.Queued);

        (await h.Host.DetachAsync(runId, 0)).ShouldBeTrue();
        await Task.Delay(100); // the queued wake runs after the detach

        h.Api.ClaimCalls.ShouldBeEmpty();
        h.Runner.Started.ShouldBeEmpty();
        h.Host.View(h.Host.Find(Agent)!).Status.ShouldBe("no session");
    }

    [Fact]
    public async Task An_agent_the_client_runs_itself_is_still_woken()
    {
        using var h = Harness(flag: false);
        h.AddAgent(Agent);

        var (wake, _) = await h.StartRunAsync(Agent);

        wake.Outcome.ShouldBe(WakeOutcome.Started);
        h.Api.ClaimCalls.Count.ShouldBe(1);
    }
}
