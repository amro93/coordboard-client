using System.Diagnostics;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3129: after an agent said done, the client runs the card's build, test and acceptance commands. The card's lease is
/// renewed all that time, so the board does not take a finished card back; it is not renewed after the check, nor once the
/// card is lost.
/// </summary>
public sealed class LeaseDuringCheckTests : IDisposable
{
    private const string Handle = "claude-web-1";
    private const string Card = "BIM-1";
    private const long Fence = 4;

    private static readonly TurnFacts Facts = new(false, null, null, null, null, false, null);

    /// <summary>A command that leaves the file "started" and ends once the test has written the file "go".</summary>
    private static readonly string Waits = OperatingSystem.IsWindows()
        ? "echo ran>started& for /l %i in (1,1,120) do @(if exist go exit 0) & ping -n 2 127.0.0.1 >nul"
        : "echo ran>started; until [ -f go ]; do sleep 0.1; done";

    private readonly string _dir = Directory.CreateTempSubdirectory("lease-check-").FullName;

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a temp folder that stays is no reason to fail
        }
    }

    [Fact]
    public async Task Commands_that_take_16_minutes_keep_the_lease_and_the_card_reaches_verifying()
    {
        using var h = AtChecking(Waits);
        var check = CheckAsync(h);
        await StartedAsync();
        Renewals(h).ShouldBe(1, "the first renewal is made at once");

        for (var beat = 1; beat <= 4; beat++) await BeatAsync(h, beat); // 4 x 4 minutes, past the 15-minute lease
        Renewals(h).ShouldBe(5);
        check.IsCompleted.ShouldBeFalse();
        Go();

        (await check).Outcome.ShouldBe(CheckOutcome.Verifying);
        h.Api.RunStepCalls.ShouldBe([(Handle, Card, Fence, "checking", "verifying")]);

        h.Clock.Advance(TimeSpan.FromMinutes(30));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Renewals(h).ShouldBe(5, "nothing renews after the check");
    }

    [Fact]
    public async Task A_card_lost_during_its_commands_stops_them_and_is_dropped_without_a_write()
    {
        using var h = AtChecking(Waits);
        var check = CheckAsync(h);
        await StartedAsync();
        h.Api.LeaseFailure = () => new ServerApiException(409, "fenced: stale fence");

        await BeatAsync(h, 1, next: false);

        (await check).Outcome.ShouldBe(CheckOutcome.Fenced); // the command never got its "go"
        h.Api.RunStepCalls.ShouldBeEmpty();
        h.Api.LeaseFailure = null;
        h.Clock.Advance(TimeSpan.FromMinutes(30));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Renewals(h).ShouldBe(1, "a lost card is not renewed again");
    }

    [Fact]
    public async Task When_the_board_can_not_be_reached_the_commands_stop_and_the_card_waits_for_its_next_check()
    {
        using var h = AtChecking(Waits);
        var check = CheckAsync(h);
        await StartedAsync();
        h.Api.LeaseFailure = () => new HttpRequestException("board unreachable");

        await BeatAsync(h, 1);
        check.IsCompleted.ShouldBeFalse("one failed renewal stops nothing");
        await BeatAsync(h, 2, next: false);

        (await check).Outcome.ShouldBe(CheckOutcome.Unchecked);
        h.Api.RunStepCalls.ShouldBeEmpty("not a nudge: the agent did nothing wrong");
    }

    [Fact]
    public async Task The_commands_together_have_a_limit_of_their_own()
    {
        using var h = AtChecking(Waits, c => c.VerifyMaxMinutes = 3);
        var check = CheckAsync(h);
        await StartedAsync();

        h.Clock.Advance(TimeSpan.FromMinutes(3));

        var result = await check;
        result.Outcome.ShouldBe(CheckOutcome.Nudged);
        result.NudgePrompt.ShouldNotBeNull().ShouldContain("took longer than 3 minutes together (verifyMaxMinutes");
    }

    [Fact]
    public async Task A_card_left_at_checking_is_checked_with_its_commands_at_the_next_wake()
    {
        // Before, the second check had no work folder: no command ran and the card passed.
        using var h = AtChecking("echo ran>>b.txt");

        (await h.Host.WakeAsync(Handle, "test")).Outcome.ShouldBe(WakeOutcome.NothingNew);

        File.ReadAllLines(Path.Combine(_dir, "b.txt")).Length.ShouldBe(1);
        h.Runner.Started.ShouldBeEmpty();
        Renewals(h).ShouldBe(1);
        h.Api.RunStepCalls.ShouldBe([(Handle, Card, Fence, "checking", "verifying")]);
    }

    [Fact]
    public async Task A_second_check_that_takes_long_does_not_hold_up_the_other_agents()
    {
        const string Other = "claude-web-2";
        using var h = AtChecking(Waits, c => c.Agents[Other] = new AgentLocalConfig { Supervised = true });
        h.AddAgent(Other);
        await using var none = new ServiceCollection().BuildServiceProvider();
        using var loop = new SupervisorLoop(h.Host, new Enrolments(none, h.Config, new ClientOverrides { RunWorker = false }), h.Slots,
            new SupervisorState(), h.Config, h.Clock, h.Log);

        var pass = loop.PassAsync(TestContext.Current.CancellationToken);
        await StartedAsync();
        h.Api.ClaimCalls.Select(c => c.Handle).ShouldBe([Handle]);
        for (var i = 0; i < 200 && !pass.IsCompleted; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        (await pass).ShouldBe(2);
        h.Api.ClaimCalls.Select(c => c.Handle).ShouldBe([Handle, Other]);
        h.Host.IdleSupervised().ShouldNotContain(Handle, "its check still goes on");
        Go();
        await HostHarness.Eventually(() => h.Api.RunStepCalls.Count == 1, timeoutMs: 60_000);
    }

    /// <summary>A card at checking whose agent said done, with one commit in its folder and one command the owner allowed.</summary>
    private HostHarness AtChecking(string command, Action<ClientConfig>? more = null)
    {
        NewRepository();
        var h = new HostHarness(c =>
        {
            c.Agents[Handle] = new AgentLocalConfig { Supervised = true, WorkDir = _dir };
            c.CardCommandsAllowed = [command];
            more?.Invoke(c);
        });
        h.AddAgent();
        var device = h.Config.Current.DeviceId!.Value.ToString();
        var spec = JsonSerializer.Serialize(new { allowedPaths = new[] { "src/" }, verify = new { build = command } });
        h.Api.AsyncClaimFactory = _ =>
        {
            var batch = FakeServerApi.Batch("fp-" + Guid.NewGuid().ToString("N"), Card);
            // Only the first agent has the card.
            return Task.FromResult(h.Api.ClaimCalls[^1].Handle == Handle
                ? batch with { CurrentCard = new CurrentCard(Card, "Card", "In progress", null, Fence, "checking", true, device) }
                : batch with { CurrentCard = null });
        };
        h.Api.CardRuns = _ => new CardRunDto(Card, "doing", "active", Fence, "checking", device, 0, 3,
            new AgentReportDto("done", "built and tested", Fence, DateTimeOffset.UtcNow), spec);
        return h;
    }

    private Task<CheckResult> CheckAsync(HostHarness h) =>
        h.Host.Driver.CheckAsync("BIM", Handle, new DrivenCard(Card, Fence), Facts, TestContext.Current.CancellationToken, _dir);

    private Task StartedAsync() => HostHarness.Eventually(() => File.Exists(Path.Combine(_dir, "started")), timeoutMs: 60_000);

    private void Go() => File.WriteAllText(Path.Combine(_dir, "go"), "");

    private static int Renewals(HostHarness h)
    {
        lock (h.Api.LeaseRenewals) return h.Api.LeaseRenewals.Count;
    }

    /// <summary>One interval passes; <paramref name="next"/>: the beat is over once the one after it waits.</summary>
    private static async Task BeatAsync(HostHarness h, int nth, bool next = true)
    {
        await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted >= nth); // CB-594: the timer is registered first
        h.Clock.Advance(SupervisedDriver.DefaultHeartbeatEvery);
        if (next) await HostHarness.Eventually(() => h.Host.Driver.LeaseLoopsStarted > nth);
    }

    private void NewRepository()
    {
        Git("init", "-q", "-b", "main");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Test");
        Commit("base");
        Git("checkout", "-q", "-b", "agent/card");
        Commit("change");
    }

    private void Commit(string text)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "src", "a.txt"), text + "\n");
        Git("add", ".");
        Git("commit", "-qm", text);
    }

    private void Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _dir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!;
        var error = git.StandardError.ReadToEnd();
        git.WaitForExit();
        git.ExitCode.ShouldBe(0, error);
    }
}
