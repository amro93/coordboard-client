using System.Diagnostics;
using System.Globalization;
using Coordboard.Client.Doctor;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2197: KillTree must not throw for a process this one did not start (a Kilo session outliving a client update).</summary>
public sealed class AppProcessesTests
{
    [Fact]
    public void KillTree_of_a_non_child_process_does_not_throw_on_unix()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "only Unix cannot report the exit status of a non-child process");

        var psi = new ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("sleep 30 >/dev/null 2>&1 & echo $!");
        int pid;
        using (var sh = Process.Start(psi).ShouldNotBeNull())
        {
            pid = int.Parse(sh.StandardOutput.ReadLine()!.Trim(), CultureInfo.InvariantCulture);
            sh.WaitForExit(5000).ShouldBeTrue();
        }

        // sh has exited, so sleep was reparented: a process this test process did not start.
        var apps = new AppProcesses(new SystemProbe(listeners: false));
        try
        {
            Should.NotThrow(() => apps.KillTree(pid));

            var gone = false;
            for (var i = 0; i < 50 && !gone; i++)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    Thread.Sleep(100);
                }
                catch (ArgumentException)
                {
                    gone = true;
                }
            }

            gone.ShouldBeTrue("KillTree should have ended the non-child process");
        }
        finally
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
            }
            catch (ArgumentException)
            {
                // already gone
            }
        }
    }
}
