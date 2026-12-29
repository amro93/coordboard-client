using System.Diagnostics;
using System.Text;
using Coordboard.Client.Agents.Claude;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-3879: the finished command is pasted into a real shell, and the program gets the arguments it shows.</summary>
public sealed class PastedCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cb3879").FullName;

    /// <summary>What the values would make in the work folder if a shell ran them.</summary>
    private static readonly string[] Values =
    [
        "Say \"yes\", it's $HOME & `touch OWNED` $(touch OWNED2); end",
        "", " ", "two  words ", "'", "''", "\"", "a\"b c", "it's", "\u2018curly\u2019 \u201Cquotes\u201D",
        "$env:USERNAME ${HOME} $$ $(1+1)", "`n `t `", "!! wow!", "C:\\my folder\\", "C:\\plain\\", "a\\\"b", "\\\\", "one\ntwo", "ends with a break\n",
        "*", "?", "[a-z]", "~", "~/x", "#no comment", "%PATH%", "^ | < > & ;", "{a,b}", "@list", "a,b", "(x)",
        "--name.with=dots.and:colons", "-x:1.5", "--budget=1.50", "=ls", "--%", "--",
    ];

    [Fact]
    public async Task A_real_sh_hands_on_every_argument_as_it_is_and_runs_none_of_them()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the line for sh is shown on Linux and macOS");

        // printf writes each argument with a zero byte behind it.
        var line = PastedCommand.Line("printf", ["%s\\0", .. Values], PastedCommand.Sh);

        foreach (var shell in new[] { "/bin/sh", "/bin/bash", "/bin/zsh" }.Where(File.Exists))
        {
            var got = await RunAsync(shell, ["-c", line]);
            got.ShouldEndWith("\0");
            got[..^1].Split('\0').ShouldBe(Values, shell);
        }

        Directory.EnumerateFileSystemEntries(_dir).ShouldBeEmpty("nothing of the values ran");
    }

    [Theory]
    [InlineData("powershell.exe")] // ships with Windows
    [InlineData("pwsh.exe")]
    public async Task A_real_powershell_hands_on_every_argument_as_it_is_and_runs_none_of_them(string shell)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the line for PowerShell is shown on Windows");
        Assert.SkipUnless((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Any(d => d.Length > 0 && File.Exists(Path.Combine(d, shell))), $"no {shell} here");

        // A program of its own that writes its arguments, in a folder whose name has to be quoted.
        var tools = Directory.CreateDirectory(Path.Combine(_dir, "it's a tool")).FullName;
        var echo = Path.Combine(tools, "echo args.exe");
        const string source = "public static class P { public static void Main(string[] a) { foreach (var x in a) System.Console.WriteLine(System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(x)) + \";\"); } }";
        await RunAsync("powershell.exe", Script($"Add-Type -TypeDefinition '{source}' -OutputAssembly '{echo.Replace("'", "''", StringComparison.Ordinal)}' -OutputType ConsoleApplication"));

        // The short form of the line, then the one for values the PowerShell of Windows would change.
        var plain = Values.Where(v => v is not ("" or "--%") && !v.EndsWith('\\') && !v.Contains('"', StringComparison.Ordinal)).ToArray();
        foreach (var args in new[] { plain, Values })
        {
            var line = PastedCommand.Line(echo, args, PastedCommand.PowerShell);
            line.StartsWith("& ", StringComparison.Ordinal).ShouldBe(args == plain);
            var got = (await RunAsync(shell, Script(line))).Split(';', StringSplitOptions.TrimEntries)[..^1];
            got.Select(x => Encoding.UTF8.GetString(Convert.FromBase64String(x))).ShouldBe(args);
        }

        Directory.EnumerateFileSystemEntries(_dir).ShouldBe([tools], "nothing of the values ran");
    }

    [Fact]
    public void Plain_words_stay_plain()
    {
        PastedCommand.Line("claude", ["--effort=high", "-p"], PastedCommand.Sh).ShouldBe("claude --effort=high -p");
        PastedCommand.Line("claude", ["--effort=high", "-p"], PastedCommand.PowerShell).ShouldBe("claude --effort=high -p");
        PastedCommand.Line("/opt/a=b/claude", [], PastedCommand.Sh).ShouldBe("'/opt/a=b/claude'", "it would set a variable");
        PastedCommand.Line(@"C:\Program Files\claude.exe", ["-p"], PastedCommand.PowerShell).ShouldBe(@"& 'C:\Program Files\claude.exe' -p");
    }

    private static string[] Script(string text) => ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(text))];

    private async Task<string> RunAsync(string program, string[] args)
    {
        var ct = TestContext.Current.CancellationToken;
        var psi = new ProcessStartInfo(program) { WorkingDirectory = _dir, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi).ShouldNotBeNull();
        var error = p.StandardError.ReadToEndAsync(ct);
        var output = await p.StandardOutput.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        p.ExitCode.ShouldBe(0, await error);
        return output;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
