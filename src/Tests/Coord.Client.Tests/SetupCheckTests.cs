using Coordboard.Client.Doctor;
using Coordboard.Client.Setup;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2703: the check at the end of setup doesn't report what is only a matter of the start.</summary>
public sealed class SetupCheckTests
{
    private const string Agent = "claude-builder-1";

    private readonly FakeTimeProvider _clock = new();
    private int _runs;

    private static DoctorFinding NoPush => new(DoctorChecks.PushFinding, "connection", null, Severities.High, "Board events are not arriving (push is off)", "", "", FixKinds.Auto);

    private static DoctorFinding NotHomed(string handle) =>
        new($"not-homed-config:{handle}", "not-homed", handle, Severities.Low, $"{handle} is configured here but not homed on this device", "", "", FixKinds.Manual);

    /// <summary>Runs the check with what the doctor finds at each second since the setup, and moves the clock on while it waits.</summary>
    private async Task<IReadOnlyList<DoctorFinding>> CheckAsync(Func<double, DoctorFinding[]> at, string? agent = Agent)
    {
        var start = _clock.GetUtcNow();
        var check = SetupCheck.RunAsync(_ =>
        {
            _runs++;
            return Task.FromResult(new DoctorReport(_clock.GetUtcNow(), 0, at((_clock.GetUtcNow() - start).TotalSeconds)));
        }, agent, _clock);
        for (var i = 0; i < 1000 && !check.IsCompleted; i++)
        {
            _clock.Advance(SetupCheck.Every);
            await Task.Delay(1);
        }

        return (await check.WaitAsync(TimeSpan.FromSeconds(10))).Findings;
    }

    [Fact]
    public async Task What_is_gone_a_few_seconds_after_the_start_is_not_reported()
    {
        (await CheckAsync(s => s < 2 ? [NoPush, NotHomed(Agent)] : s < 5 ? [NotHomed(Agent)] : [])).ShouldBeEmpty();
    }

    [Fact]
    public async Task Events_that_never_arrive_are_still_reported()
    {
        (await CheckAsync(_ => [NoPush])).ShouldHaveSingleItem().Title.ShouldStartWith("Board events are not arriving");
        _runs.ShouldBeGreaterThan(1);
    }

    [Fact]
    public async Task An_agent_that_never_gets_its_home_here_is_still_reported()
    {
        (await CheckAsync(_ => [NotHomed(Agent)])).ShouldHaveSingleItem().Agent.ShouldBe(Agent);
    }

    [Fact]
    public async Task Other_findings_are_reported_at_once()
    {
        var other = NotHomed("kilo-old");

        (await CheckAsync(_ => [other])).ShouldBe([other]);
        _runs.ShouldBe(1);

        (await CheckAsync(_ => [NotHomed(Agent)], agent: null)).ShouldHaveSingleItem();
        _runs.ShouldBe(2);
    }
}
