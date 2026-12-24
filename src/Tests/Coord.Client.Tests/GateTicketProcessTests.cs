using System.Diagnostics;
using System.Globalization;
using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2823: which process a queue ticket belongs to. In Git Bash the script's <c>pid=</c> is Git Bash's own number, which
/// Windows doesn't know (or knows as another program); the Windows number is <c>winpid=</c>, its program <c>winexe=</c>.
/// </summary>
public sealed class GateTicketProcessTests : IDisposable
{
    /// <summary>No Windows process number (they are multiples of 4) and above the usual Linux limit in the tests.</summary>
    private const int Nobody = 999_999;

    private readonly string _tmp = Directory.CreateTempSubdirectory("coord-ticket-").FullName;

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

    private static string Me => Path.GetFileName(Environment.ProcessPath!);

    private string TicketDir(string name) => Directory.CreateDirectory(Path.Combine(LockDir + ".q", name)).FullName;

    private void Ticket(string name, string what, params string[] process) =>
        File.WriteAllLines(Path.Combine(TicketDir(name), "info"),
        [
            .. process, "who=amro", $"what={what}", "kind=normal", "limit=180",
            $"started={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
            $"started_at={DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}", "dir=D:/Repos/x",
        ]);

    private IEnumerable<string> Waiting() => new GateProbe(LockDir, TimeProvider.System).Queue().Select(t => $"{t.Position} {t.What}");

    [Fact]
    public void On_Windows_a_ticket_is_judged_by_its_Windows_process()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Git Bash has two process numbers");
        // As the script writes it: Windows doesn't know pid=, the waiter lives.
        Ticket("000001", "git bash", $"pid={Nobody}", $"winpid={Environment.ProcessId}", $"winexe={Me}");
        // Its Windows process ended, and pid= happens to be the number of a living one.
        Ticket("000002", "ended", $"pid={Environment.ProcessId}", $"winpid={Nobody}", "winexe=bash.exe");
        // Windows gave the number to another program since.
        Ticket("000003", "number reused", $"pid={Nobody}", $"winpid={Environment.ProcessId}", "winexe=some-other-program.exe");
        // The script could not read the program's name: the number alone decides.
        Ticket("000004", "no program", $"pid={Nobody}", $"winpid={Environment.ProcessId}", "winexe=");
        // No Windows number (an older copy of the script), or an empty one: pid= as before.
        Ticket("000005", "older copy", $"pid={Environment.ProcessId}");
        Ticket("000006", "empty number", $"pid={Environment.ProcessId}", "winpid=", "winexe=");

        Waiting().ShouldBe(["1 git bash", "2 no program", "3 older copy", "4 empty number"]);
    }

    [Fact]
    public void Elsewhere_only_the_pid_counts()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has its own test");
        Ticket("000001", "alive", $"pid={Environment.ProcessId}", $"winpid={Nobody}", "winexe=bash.exe");
        Ticket("000002", "ended", $"pid={Nobody}", $"winpid={Environment.ProcessId}", $"winexe={Me}");

        Waiting().ShouldBe(["1 alive"]);
    }

    [Fact]
    public async Task A_ticket_written_in_Git_Bash_waits_until_its_shell_ends()
    {
        var bash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(bash), "needs Git Bash");
        var ticket = TicketDir("000001");
        // The numbers as gate-lock.sh reads them (its win_pid_of and win_exe_of), in a shell started from a shell.
        File.WriteAllText(Path.Combine(_tmp, "waiter.sh"),
            """
            cd "$(dirname "$0")/gate.lock.q/000001" || exit 1
            read -r w < "/proc/$$/winpid"
            read -r e < "/proc/$$/exename"
            {
              echo "pid=$$"
              echo "winpid=$w"
              echo "winexe=$(basename "$e" .exe).exe"
              echo "what=from git bash"
              echo "started=$(date +%s)"
              echo "started_at=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
              echo "dir=$(pwd -W)"
            } > info.new
            mv info.new info
            read -r _
            """.ReplaceLineEndings("\n"));
        var start = new ProcessStartInfo(bash) { RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _tmp };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("bash ./waiter.sh; exit 0");
        using var shell = Process.Start(start)!;
        try
        {
            await Until(() => File.Exists(Path.Combine(ticket, "info")), "the shell wrote no ticket");
            Waiting().ShouldBe(["1 from git bash"]);
        }
        finally
        {
            shell.StandardInput.Close(); // the shell's read ends, and the shell with it
            await shell.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        await Until(() => !Waiting().Any(), "the ticket of an ended shell still counts");
    }

    private static async Task Until(Func<bool> done, string otherwise)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(100, TestContext.Current.CancellationToken);
        done().ShouldBeTrue(otherwise);
    }
}
