using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Doctor;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2635: on Windows, Open window and Restart start the agent's app through the client's own <c>agent-window</c> command,
/// which names the console after the agent and runs the app in it.
/// </summary>
public sealed class AgentWindowCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb2635-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a scanner still reads the folder: temp is cleaned by the system
        }
    }

    private sealed class NoProbe : ISystemProbe
    {
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private string FileIn(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "");
        return path;
    }

    private static AppProcesses Windows(List<ProcessStartInfo> started, string? clientExe) =>
        new(new NoProbe(), ConsoleHost.Windows, _ => null, _ => null, psi =>
        {
            started.Add(psi);
            return 4242;
        }, clientExe);

    [Theory]
    [InlineData("claude.exe")]
    [InlineData("claude.cmd")]
    public void A_window_on_Windows_runs_the_clients_own_command_with_the_handle_and_the_app(string app)
    {
        var client = FileIn("coordboard-client.exe");
        var exe = FileIn(app);
        var started = new List<ProcessStartInfo>();

        Windows(started, client).StartVisible(exe, ["--resume", "a b"], _root, "claude-1").ShouldBe(4242);

        var psi = started.ShouldHaveSingleItem();
        psi.FileName.ShouldBe(client);
        psi.Arguments.ShouldBe(AppProcesses.JoinArgs(["agent-window", "claude-1", "--", exe, "--resume", "a b"]));
        psi.UseShellExecute.ShouldBeTrue("a console of its own");
        psi.WorkingDirectory.ShouldBe(_root);
    }

    [Fact]
    public void Without_a_title_a_client_exe_or_a_program_it_can_run_the_app_starts_as_before()
    {
        var client = FileIn("coordboard-client.exe");
        var exe = FileIn("claude.exe");
        var script = FileIn("claude.js");
        var missing = Path.Combine(_root, "gone.exe");
        var started = new List<ProcessStartInfo>();

        Windows(started, client).StartVisible(exe, [], _root);
        Windows(started, null).StartVisible(exe, [], _root, "claude-1");
        Windows(started, client).StartVisible(script, [], _root, "claude-1");
        Windows(started, client).StartVisible(missing, [], _root, "claude-1");

        started.Select(p => p.FileName).ShouldBe([exe, exe, script, missing]);
    }

    [Fact]
    public void A_missing_program_is_still_an_error_of_the_start_itself()
    {
        if (!OperatingSystem.IsWindows()) return;
        var apps = new AppProcesses(new NoProbe(), ConsoleHost.Windows, _ => null, _ => null, null, FileIn("coordboard-client.exe"));

        Should.Throw<Win32Exception>(() => apps.StartVisible(Path.Combine(_root, "gone.exe"), [], _root, "claude-1"));
    }

    public static TheoryData<string, bool> Arguments()
    {
        var data = new TheoryData<string, bool>();
        foreach (var argument in new[]
                 {
                     "a&b", "a|b", "a<b", "a>b", "a^b", "a%PATH%b", "100%", "a(b", "a)b", "say \"hi\"", "\"", "a\"&\"b", "a b", "",
                     "C:\\a b\\", "C:\\R&D (x)\\y.json", "!PATH!", "a;b,c=d", "ü ñ",
                 })
        {
            data.Add(argument, false);
            data.Add(argument, true);
        }

        return data;
    }

    /// <summary>The command line as the window gets it, through the real client and a real app (or npm's kind of .cmd).</summary>
    [Theory]
    [MemberData(nameof(Arguments))]
    public async Task An_argument_reaches_the_app_unchanged_and_its_exit_code_comes_back(string argument, bool batch)
    {
        if (!OperatingSystem.IsWindows()) return;
        var app = Path.Combine(AppContext.BaseDirectory, "fake-agent.exe");
        File.Exists(app).ShouldBeTrue(app);
        if (batch)
        {
            var shim = Path.Combine(_root, "R&D (x) 100%", "fake agent.cmd");
            Directory.CreateDirectory(Path.GetDirectoryName(shim)!);
            await File.WriteAllTextAsync(shim, $"@ECHO off\r\ntitle %COMSPEC%\r\n\"{app}\" %*\r\n", TestContext.Current.CancellationToken);
            app = shim;
        }

        var (exit, output, error) = await RunAsync(["claude-1", "--", app, "echo-args", "first", argument, "last"]);

        exit.ShouldBe(7, error);
        JsonSerializer.Deserialize<string[]>(output).ShouldBe(["echo-args", "first", argument, "last"]);
    }

    [Fact]
    public async Task An_app_that_can_not_start_is_named_in_the_window()
    {
        if (!OperatingSystem.IsWindows()) return;

        var (exit, _, error) = await RunAsync(["claude-1", "--", FileIn("broken.exe")]);

        exit.ShouldBe(AgentWindowCommand.CouldNotStart);
        error.ShouldContain("could not start the app");
        error.ShouldContain("broken.exe");
    }

    [Theory]
    [InlineData]
    [InlineData("claude-1")]
    [InlineData("claude-1", "--")]
    [InlineData("claude-1", "claude.exe")]
    [InlineData("--", "claude.exe")]
    public void A_wrong_call_starts_nothing(params string[] args) => AgentWindowCommand.Execute(args).ShouldBe(2);

    [Fact]
    public void Claude_Code_leaves_the_windows_name_alone_unless_the_person_chose_otherwise()
    {
        var exe = FileIn("claude.exe");

        AgentWindowCommand.StartInfo(exe, [], _ => null).Environment[AgentWindowCommand.KeepTitleVariable].ShouldBe("1");
        AgentWindowCommand.StartInfo(exe, [], _ => "0").Environment.TryGetValue(AgentWindowCommand.KeepTitleVariable, out var kept);
        kept.ShouldNotBe("1");
    }

    [Theory]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    public void A_line_break_can_not_go_through_a_batch_file_and_is_refused(string argument) =>
        Should.Throw<StartRefusedException>(() => AgentWindowCommand.StartInfo(FileIn("claude.cmd"), [argument], _ => null));

    private async Task<(int Exit, string Output, string Error)> RunAsync(string[] args)
    {
        // As StartVisible does it: one command line made by JoinArgs; dotnet with the client's assembly stands in for its exe.
        var psi = new ProcessStartInfo("dotnet", AppProcesses.JoinArgs([typeof(AgentWindowCommand).Assembly.Location, AgentWindowCommand.HelperCommand, .. args]))
        {
            UseShellExecute = false, WorkingDirectory = _root, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var output = p.StandardOutput.ReadToEndAsync(cts.Token);
            var error = p.StandardError.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await output, await error);
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
    }
}
