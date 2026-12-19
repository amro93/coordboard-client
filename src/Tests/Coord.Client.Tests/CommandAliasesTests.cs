using System.Diagnostics;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// <c>coordboard-client aliases [--dir DIR] [--force]</c>: writes the <c>coordboard</c> and <c>cb</c> launchers
/// (shell scripts on Unix, <c>.cmd</c> on Windows) that run the real client exe with their arguments.
/// </summary>
public sealed class CommandAliasesTests
{
    private static string Ext(bool windows = false) => windows ? ".cmd" : "";

    private static (string Dir, string Exe) MakeClient()
    {
        var dir = Directory.CreateTempSubdirectory("cb-aliases-").FullName;
        var exeName = OperatingSystem.IsWindows() ? "coordboard-client.exe" : "coordboard-client";
        var exe = Path.Combine(dir, exeName);
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(exe, "#!/bin/sh\necho \"client:$@\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            File.WriteAllText(exe, "");
        }

        return (dir, exe);
    }

    [Fact]
    public void Both_launchers_are_written_beside_the_exe_and_the_folder_path_is_reported()
    {
        var (dir, exe) = MakeClient();
        try
        {
            var output = new StringWriter();
            var error = new StringWriter();

            var code = CommandAliases.Install(dir, exe, force: false, output, error, pathEnv: dir);

            code.ShouldBe(0, error.ToString());
            error.ToString().ShouldBeEmpty();
            foreach (var alias in new[] { "coordboard", "cb" })
            {
                var path = Path.Combine(dir, alias + Ext(OperatingSystem.IsWindows()));
                File.Exists(path).ShouldBeTrue(path);
                var text = File.ReadAllText(path);
                if (OperatingSystem.IsWindows())
                {
                    text.ShouldContain("@echo off");
                    text.ShouldContain("%~dp0coordboard-client.exe");
                    text.ShouldContain("%*");
                }
                else
                {
                    text.ShouldStartWith("#!/bin/sh");
                    text.ShouldContain("DIR=$(CDPATH= cd -- \"$(dirname -- \"$0\")\" && pwd)");
                    text.ShouldContain("exec \"$DIR/coordboard-client\" \"$@\"");
                    File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute).ShouldBeTrue();
                }
            }

            output.ToString().ShouldContain($"{dir} is on PATH");

            // Idempotent: writing again without --force is not a conflict.
            var again = new StringWriter();
            var againError = new StringWriter();
            CommandAliases.Install(dir, exe, force: false, again, againError, pathEnv: null).ShouldBe(0, againError.ToString());
            again.ToString().ShouldContain("is not on PATH");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_different_existing_file_is_refused_without_force_and_replaced_with_it()
    {
        var (dir, exe) = MakeClient();
        try
        {
            var cb = Path.Combine(dir, "cb" + Ext(OperatingSystem.IsWindows()));
            File.WriteAllText(cb, "not ours\n");

            var output = new StringWriter();
            var error = new StringWriter();
            var code = CommandAliases.Install(dir, exe, force: false, output, error, pathEnv: dir);

            code.ShouldBe(2);
            error.ToString().ShouldContain(cb);
            error.ToString().ShouldContain("--force");
            File.ReadAllText(cb).ShouldBe("not ours\n");
            File.Exists(Path.Combine(dir, "coordboard" + Ext(OperatingSystem.IsWindows()))).ShouldBeFalse("nothing is written on a conflict");

            var forced = new StringWriter();
            CommandAliases.Install(dir, exe, force: true, forced, error, pathEnv: dir).ShouldBe(0);
            File.ReadAllText(cb).ShouldNotBe("not ours\n");
            File.Exists(Path.Combine(dir, "coordboard" + Ext(OperatingSystem.IsWindows()))).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Scripts_in_another_folder_point_at_the_absolute_exe_path()
    {
        var (exeDir, exe) = MakeClient();
        var other = Directory.CreateTempSubdirectory("cb-aliases-other-").FullName;
        try
        {
            var output = new StringWriter();
            CommandAliases.Install(other, exe, force: false, output, new StringWriter(), pathEnv: exeDir).ShouldBe(0);

            var script = File.ReadAllText(Path.Combine(other, "cb" + Ext(OperatingSystem.IsWindows())));
            script.ShouldContain(OperatingSystem.IsWindows() ? exe : $"'{exe}'");
            script.ShouldContain(OperatingSystem.IsWindows() ? "%*" : "\"$@\"");
        }
        finally
        {
            Directory.Delete(exeDir, recursive: true);
            Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public void A_Unix_launcher_runs_the_exe_with_the_arguments_it_was_given()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "POSIX shell launchers only");
        var (dir, exe) = MakeClient();
        try
        {
            CommandAliases.Install(dir, exe, force: false, new StringWriter(), new StringWriter(), pathEnv: dir).ShouldBe(0);
            foreach (var alias in new[] { "coordboard", "cb" })
            {
                var psi = new ProcessStartInfo(Path.Combine(dir, alias))
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("status");
                psi.ArgumentList.Add("my agent");
                using var p = Process.Start(psi)!;
                var stdout = p.StandardOutput.ReadToEnd();
                var stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(10_000).ShouldBeTrue();
                p.ExitCode.ShouldBe(0, stderr);
                stdout.Trim().ShouldBe("client:status my agent");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Path_matching_handles_quotes_trailing_separators_and_empty_entries()
    {
        var sep = Path.PathSeparator;
        var dir = Path.Combine(Path.GetTempPath(), "cb path test");
        CommandAliases.IsOnPath(dir, $"/usr/bin{sep}\"{dir}{sep}\"{sep}{sep}").ShouldBeTrue();
        CommandAliases.IsOnPath(dir, $"/usr/bin{sep}/other").ShouldBeFalse();
        CommandAliases.IsOnPath(dir, null).ShouldBeFalse();
        CommandAliases.IsOnPath(dir, "").ShouldBeFalse();
    }

    [Fact]
    public void The_aliases_command_parses_its_flags()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        CommandAliases.ExecuteAsync(["--bogus"], output, error).ShouldBe(2);
        error.ToString().ShouldContain("usage");

        var error2 = new StringWriter();
        CommandAliases.ExecuteAsync(["--dir"], new StringWriter(), error2).ShouldBe(2);
        error2.ToString().ShouldContain("--dir needs a folder");
    }
}
