using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-670: a real run reads the work folder's kilo.json and ends a 7.8.40 no-tool answer as a denial.</summary>
public sealed class KiloDenialTests
{
    private const string Agent = "claude-kilo-1";

    private static ClaimResponse Claimed(string card) =>
        new([], null, "fp-claimed", new CurrentCard(card, $"Card {card}", "doing", $"Status prompt for {card}"), false, CardClaimed: true);

    private static string Fixture(string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "Fixtures", "kilo", file);
            if (File.Exists(candidate)) return candidate;
            var repoCandidate = Path.Combine(dir, "src", "Tests", "Coord.Client.Tests", "Fixtures", "kilo", file);
            if (File.Exists(repoCandidate)) return repoCandidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Fixture kilo/{file} not found");
    }

    [Fact]
    public async Task A_kilo_run_whose_work_folder_denies_bash_ends_as_a_permission_denial()
    {
        var work = Path.Combine(Path.GetTempPath(), "kilo-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "kilo.json"),
                """{"permission":{"bash":"deny","edit":"deny","webfetch":"deny"}}""");
            using var h = new HostHarness(cfg =>
            {
                cfg.Adapters["kilo"] = new AdapterConfig
                {
                    Command = "fake-agent",
                    FreshArgs = ["--session-id", "{sessionId}"],
                    ResumeArgs = ["--resume", "{sessionId}"],
                    PromptVia = "stdin",
                    Parser = "kilo-json",
                };
                cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = work, AutoClaim = true };
            });
            h.AddAgent(Agent, app: "kilo");
            h.Api.ClaimFactory = _ => Claimed("BIM-35");

            (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Started);
            await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
            var process = h.Runner.Last;
            foreach (var line in File.ReadAllLines(Fixture("permission-denied-unavailable.ndjson"))) process.Emit(line);
            process.ExitWith(0);

            await HostHarness.Eventually(() => h.Host.Runs(Agent).Any(r => r.EndedAt is not null));
            var run = h.Host.Runs(Agent).Last(r => r.EndedAt is not null);
            run.Result.ShouldBe(RunResults.Error);
            run.Error.ShouldNotBeNull();
            run.Error.ShouldContain("permission denied");
            run.Error.ShouldContain("bash");
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public async Task A_successful_run_that_mentions_a_denied_rule_stays_ok()
    {
        // CB-670 review: the same work folder, but the model talks about the rule instead of saying it has no tool.
        var work = Path.Combine(Path.GetTempPath(), "kilo-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "kilo.json"), """{"permission":{"bash":"deny"}}""");
            using var h = new HostHarness(cfg =>
            {
                cfg.Adapters["kilo"] = new AdapterConfig
                {
                    Command = "fake-agent",
                    FreshArgs = ["--session-id", "{sessionId}"],
                    ResumeArgs = ["--resume", "{sessionId}"],
                    PromptVia = "stdin",
                    Parser = "kilo-json",
                };
                cfg.Agents[Agent] = new AgentLocalConfig { WorkDir = work, AutoClaim = true };
            });
            h.AddAgent(Agent, app: "kilo");
            h.Api.ClaimFactory = _ => Claimed("BIM-36");

            (await h.Host.WakeAsync(Agent, "push")).Outcome.ShouldBe(WakeOutcome.Started);
            await HostHarness.Eventually(() => h.Runner.Started.Count == 1);
            var process = h.Runner.Last;
            process.Emit("""{"type":"step_start","sessionID":"s","part":{"type":"step-start"}}""");
            process.Emit("""{"type":"text","sessionID":"s","part":{"type":"text","text":"git push is denied here, so I stopped at the commit."}}""");
            process.Emit("""{"type":"step_finish","sessionID":"s","part":{"type":"step-finish","reason":"stop"}}""");
            process.ExitWith(0);

            await HostHarness.Eventually(() => h.Host.Runs(Agent).Any(r => r.EndedAt is not null));
            var run = h.Host.Runs(Agent).Last(r => r.EndedAt is not null);
            run.Result.ShouldBe(RunResults.Ok);
            run.Error.ShouldBeNull();
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }
}