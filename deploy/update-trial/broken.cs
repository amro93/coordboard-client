using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

/// Trial only: stands in front of the real client. "--version" and the update helper work, starting as a client does not:
/// it ends at once, or, with a file "hang" beside it, it stays and never answers.
static class Broken
{
    static int Main(string[] args)
    {
        string here = AppDomain.CurrentDomain.BaseDirectory;
        if (args.Length == 0 || (args[0] != "--version" && args[0] != "update-apply"))
        {
            if (File.Exists(Path.Combine(here, "hang"))) Thread.Sleep(Timeout.Infinite);
            Console.Error.WriteLine("this build is broken on purpose");
            return 1;
        }

        string line = Environment.CommandLine;
        int end = line[0] == '"' ? line.IndexOf('"', 1) + 1 : line.IndexOf(' ');
        using (Process p = Process.Start(new ProcessStartInfo(Path.Combine(here, "client-real.exe"), line.Substring(end).Trim()) { UseShellExecute = false }))
        {
            p.WaitForExit();
            return p.ExitCode;
        }
    }
}
