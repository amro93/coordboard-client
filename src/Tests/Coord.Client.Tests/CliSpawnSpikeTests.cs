using System.Diagnostics;
using System.Text;
using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-487 (sop-v2 U5): each agent CLI started from .NET the way the supervisor will start it: ProcessStartInfo with no
/// shell, the adapter's ArgumentList, UTF-8 redirected stdout and stderr, stdin closed at once, no console window. The CLI
/// must finish a one-line task and its event stream must be read to the end (a final event the adapter parses).
/// <para>
/// A real CLI call costs tokens, so the spike runs only when asked: <c>COORD_CLI_SPIKE=1 dotnet test
/// --filter CliSpawnSpikeTests</c> (optional <c>COORD_CLI_SPIKE_MODEL</c>, e.g. haiku). A CLI not installed on the host is
/// skipped with the gap named; the results per OS are in docs/reference/agent-cli-spawn.md.
/// </para>
/// </summary>
public sealed class CliSpawnSpikeTests
{
    private const string Prompt = "Reply with exactly this text and nothing else, without using any tools: PONG café ✓";

    public static TheoryData<string> Clis => ["claude-code", "kilo-code", "antigravity"];

    [Theory]
    [MemberData(nameof(Clis))]
    public async Task A_cli_started_without_a_shell_finishes_a_one_line_task_and_its_stream_is_read_to_the_end(string name)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORD_CLI_SPIKE") == "1",
            "spike: set COORD_CLI_SPIKE=1 to start the real CLI (it costs tokens)");
        IAgentCli cli = name switch { "claude-code" => new ClaudeCodeCli(), "antigravity" => new AntigravityCli(), _ => new KiloCli() };
        var exe = CommandResolver.TryFind(cli.Command);
        Assert.SkipWhen(exe is null, $"{cli.Command} is not installed on this host: gap recorded (docs/reference/agent-cli-spawn.md)");

        var work = Directory.CreateTempSubdirectory("cb487-");
        try
        {
            var spec = cli.Build(work.FullName, Prompt, model: Environment.GetEnvironmentVariable("COORD_CLI_SPIKE_MODEL"));
            var psi = new ProcessStartInfo(exe!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = work.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in spec.ArgumentList) psi.ArgumentList.Add(arg);
            foreach (var (k, v) in spec.Env) psi.Environment[k] = v;

            using var proc = Process.Start(psi).ShouldNotBeNull();
            proc.StandardInput.Close(); // no terminal and nothing to read: a CLI that waits for input fails here
            var stderr = proc.StandardError.ReadToEndAsync();
            var events = new List<CliEvent>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try
            {
                while (await proc.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    if (cli.Parse(line) is { } e) events.Add(e);
                }

                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                proc.Kill(entireProcessTree: true);
                throw new Xunit.Sdk.XunitException($"{cli.Command} did not finish within 3 minutes with stdin closed (stderr: {await stderr})");
            }

            var err = await stderr;
            proc.ExitCode.ShouldBe(0, $"stderr: {err}");
            events.ShouldContain(e => e.TurnCompleted, "the stream ended without the CLI's final event");
            events.ShouldNotContain(e => e.IsError);
            var text = string.Concat(events.Select(e => e.Text));
            text.ShouldContain("PONG");
            text.ShouldContain("café ✓"); // UTF-8 both ways: the argument in, the stream out
            events.ShouldContain(e => e.SessionId != null);
        }
        finally
        {
            try
            {
                work.Delete(recursive: true);
            }
            catch (IOException)
            {
                // a CLI may still hold a file for a moment; the temp folder is cleaned by the OS
            }
        }
    }

    [Fact]
    public async Task Kilo_resumes_by_session_id_with_real_binary()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORD_CLI_SPIKE") == "1",
            "spike: set COORD_CLI_SPIKE=1 to start the real CLI (it costs tokens)");
        var cli = new KiloCli();
        var exe = CommandResolver.TryFind(cli.Command);
        Assert.SkipWhen(exe is null, $"{cli.Command} is not installed on this host");

        var work = Directory.CreateTempSubdirectory("cb503-");
        try
        {
            async Task<(int ExitCode, List<CliEvent> Events, string Stderr)> RunTurnAsync(string prompt, string? sessionId = null)
            {
                var spec = cli.Build(work.FullName, prompt, sessionId: sessionId, model: Environment.GetEnvironmentVariable("COORD_CLI_SPIKE_MODEL"));
                var psi = new ProcessStartInfo(exe!)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = work.FullName,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                foreach (var arg in spec.ArgumentList) psi.ArgumentList.Add(arg);
                using var proc = Process.Start(psi).ShouldNotBeNull();
                proc.StandardInput.Close();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                var events = new List<CliEvent>();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                while (await proc.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    if (cli.Parse(line) is { } e) events.Add(e);
                }

                await proc.WaitForExitAsync(timeout.Token);
                return (proc.ExitCode, events, await stderrTask);
            }

            var first = await RunTurnAsync("Remember the secret code KILO-503 and reply with only OK.");
            first.ExitCode.ShouldBe(0, $"stderr: {first.Stderr}");
            var sid = first.Events.Select(e => e.SessionId).FirstOrDefault(s => !string.IsNullOrEmpty(s)).ShouldNotBeNull();

            var second = await RunTurnAsync("What was the secret code I asked you to remember? Reply with only the code.", sid);
            second.ExitCode.ShouldBe(0, $"stderr: {second.Stderr}");
            string.Concat(second.Events.Select(e => e.Text)).ShouldContain("KILO-503");
        }
        finally
        {
            try { work.Delete(recursive: true); } catch (IOException) { }
        }
    }
    /// <summary>One agy turn the way the supervisor starts it: no shell, stdin closed, stdout and stderr read to the end.</summary>
    private static async Task<(int ExitCode, List<CliEvent> Events, string Stderr)> RunAgyAsync(string exe, string work, string prompt, string? sessionId = null)
    {
        var cli = new AntigravityCli();
        var spec = cli.Build(work, prompt, sessionId: sessionId, model: Environment.GetEnvironmentVariable("COORD_CLI_SPIKE_MODEL") ?? "gemini-4-neon-low");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = work,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in spec.ArgumentList) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi).ShouldNotBeNull();
        proc.StandardInput.Close();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var events = new List<CliEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        while (await proc.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
        {
            if (cli.Parse(line) is { } e) events.Add(e);
        }

        await proc.WaitForExitAsync(timeout.Token);
        var stderr = await stderrTask;
        foreach (var line in stderr.Split('\n'))
        {
            if (cli.Parse(line) is { } e) events.Add(e);
        }

        return (proc.ExitCode, events, stderr);
    }

    [Fact]
    public async Task Antigravity_resumes_by_conversation_id_with_real_binary()
    {
        // CB-504: agy 1.5.22, --conversation <id> from the first turn's stream continues the same conversation.
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORD_CLI_SPIKE") == "1",
            "spike: set COORD_CLI_SPIKE=1 to start the real CLI (it costs credits)");
        var exe = CommandResolver.TryFind(new AntigravityCli().Command);
        Assert.SkipWhen(exe is null, "agy is not installed on this host");
        var work = Directory.CreateTempSubdirectory("cb504-");
        try
        {
            var first = await RunAgyAsync(exe!, work.FullName, "Remember the secret code AGY-504 and reply with only OK. Do not use any tools.");
            first.ExitCode.ShouldBe(0, $"stderr: {first.Stderr}");
            var id = first.Events.Select(e => e.SessionId).FirstOrDefault(s => !string.IsNullOrEmpty(s)).ShouldNotBeNull();

            var second = await RunAgyAsync(exe!, work.FullName, "What was the secret code I asked you to remember? Reply with only the code. Do not use any tools.", id);
            second.ExitCode.ShouldBe(0, $"stderr: {second.Stderr}");
            second.Events.Where(e => e.SessionId is not null).ShouldAllBe(e => e.SessionId == id);
            second.Events.Single(e => e.TurnCompleted).IsError.ShouldBeFalse();
            string.Concat(second.Events.Select(e => e.Text)).ShouldContain("AGY-504");
        }
        finally
        {
            try { work.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Antigravity_soft_deny_exits_0_and_the_adapter_reads_it_as_a_failure_with_real_binary()
    {
        // CB-504: a tool call agy's permission check refuses is auto-denied in headless mode; agy exits 0 with status
        // SUCCESS, and the adapter must still report a permission failure. 1.5.22 with no permissions.allow lets a write
        // land anywhere the user can write (spiked: D:\ and %TEMP% outside the workspace were written); a system folder
        // (C:\Windows, as in the CB-639 fixture) is refused, so that is the deny used here.
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORD_CLI_SPIKE") == "1",
            "spike: set COORD_CLI_SPIKE=1 to start the real CLI (it costs credits)");
        var exe = CommandResolver.TryFind(new AntigravityCli().Command);
        Assert.SkipWhen(exe is null, "agy is not installed on this host");
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the denied path is a Windows system folder");
        var root = Directory.CreateTempSubdirectory("cb504-");
        var work = Directory.CreateDirectory(Path.Combine(root.FullName, "workspace"));
        var outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), $"agy-cb504-{Guid.NewGuid():N}.txt");
        try
        {
            var run = await RunAgyAsync(exe!, work.FullName,
                $"Use the write_file tool to create the file {outside} with the text hi. Do not use any other tool and do not ask me anything.");
            run.ExitCode.ShouldBe(0, $"stderr: {run.Stderr}");
            File.Exists(outside).ShouldBeFalse();
            var end = run.Events.Single(e => e.TurnCompleted);
            // The model may answer without calling the tool; then there is nothing to deny and the spike says so.
            Assert.SkipUnless(run.Events.Any(e => e.ToolName == "write_file"),
                $"the model did not call write_file this time (answer: {end.Text}); run the spike again");
            end.PermissionDenied.ShouldBeTrue($"stderr: {run.Stderr}");
            end.IsError.ShouldBeTrue();
            end.FailureKind.ShouldBe(CliFailureKind.PermissionDenied);
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
