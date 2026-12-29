using System.Globalization;
using Coordboard.Client.Agents;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-3356: how full the test queue is, read from the files gate-lock.sh writes.</summary>
public sealed class GateLoadTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tmp = Directory.CreateTempSubdirectory("coord-load-").FullName;
    private readonly FakeTimeProvider _clock = new(Now);

    private string LockDir => Path.Combine(_tmp, "gate.lock");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tmp, recursive: true);
        }
        catch (IOException)
        {
            // a scanner may still hold a file
        }
    }

    private TestQueueReport? Load() => new GateProbe(LockDir, _clock).Load();

    private static string At(double? minutesAgo) =>
        minutesAgo is { } m ? Now.AddMinutes(-m).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) : "-";

    private void Ran(double queued, double? taken, double? released, string kind = "card") =>
        File.AppendAllText(LockDir + ".log", string.Join('\t', At(queued), At(taken), At(released), kind, "0", "1", "amro", "D:/x", "tests", "20") + "\n");

    private void Waits(string ticket, double minutes, string kind = "normal")
    {
        var dir = Directory.CreateDirectory(Path.Combine(LockDir + ".q", ticket)).FullName;
        File.WriteAllLines(Path.Combine(dir, "info"),
        [
            $"pid={Environment.ProcessId}", "what=tests", $"kind={kind}", "limit=180", $"started={At(minutes)}",
            $"started_at={Now.AddMinutes(-minutes).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}", "dir=D:/x",
        ]);
    }

    [Fact]
    public void A_machine_without_a_queue_reports_none() => Load().ShouldBeNull();

    [Fact]
    public void The_wait_is_the_middle_one_of_the_last_hour_without_releases()
    {
        Ran(queued: 200, taken: 100, released: 90); // longer ago
        Ran(50, 45, 40);
        Ran(50, 30, 20);
        Ran(50, 10, 5);
        Ran(55, 1, 0, "release");
        Ran(30, null, 2); // gave up: it never had a turn

        Load()!.WaitMinutes.ShouldBe(20);
    }

    [Fact]
    public void Tests_that_still_wait_count_as_soon_as_they_wait_longer()
    {
        Ran(12, 10, 5);
        Waits("000001", 40);
        Waits("000002", 170, "release");

        var load = Load()!;
        load.Waiting.ShouldBe(2);
        load.WaitMinutes.ShouldBe(40);
    }

    [Fact]
    public void The_busy_share_counts_the_last_hour_over_all_places()
    {
        Ran(80, 75, 45); // 15 minutes of it lie in the last hour
        Ran(30, 30, 15);
        Load()!.BusyPercent.ShouldBe(50);

        File.WriteAllText(Path.Combine(_tmp, "lanes.conf"), "# two places\nlanes = 2 # since 28 Dec\nlane1_cores=12\n");
        var two = Load()!;
        two.Places.ShouldBe(2);
        two.BusyPercent.ShouldBe(25);
        two.Running.ShouldBe(0);
    }

    [Fact]
    public void A_quiet_hour_has_no_wait()
    {
        Ran(300, 200, 190);

        Load().ShouldBe(new TestQueueReport(0, 0, 1, null, 0));
    }
}
