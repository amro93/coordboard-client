using System;
using System.Diagnostics;
using System.IO;

/// Test only: a new build that passes the version check and runs the update helper, but does not start as a client.
static class Broken
{
    static int Main(string[] args)
    {
        if (args.Length == 0 || (args[0] != "--version" && args[0] != "update-apply")) { Console.Error.WriteLine("this build is broken on purpose"); return 1; }
        string line = Environment.CommandLine;
        int end = line[0] == '"' ? line.IndexOf('"', 1) + 1 : line.IndexOf(' ');
        string real = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "client-real.exe");
        using (Process p = Process.Start(new ProcessStartInfo(real, line.Substring(end).Trim()) { UseShellExecute = false })) { p.WaitForExit(); return p.ExitCode; }
    }
}
