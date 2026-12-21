using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coord.Client.Tests;

/// <summary>CB-1207: the stdio transport's hardening (CB-1528 review), against real child processes of the OS shell.</summary>
public sealed class StdioAcpTransportTests
{
    private static AcpOptions Options() => new() { StderrLinesLogged = 5 };

    private static AcpAgentCommand Shell(string windows, string unix) => OperatingSystem.IsWindows()
        ? new AcpAgentCommand("cmd.exe", ["/d", "/c", windows])
        : new AcpAgentCommand("/bin/sh", ["-c", unix]);

    [Fact]
    public async Task A_flood_on_stderr_never_stalls_the_agent_its_output_still_arrives()
    {
        // 1 000 stderr lines of ~200 bytes (~200 KB) are several times what a pipe buffer holds (4-64 KB): an undrained stderr
        // would block the child before its stdout line, and Exited would never complete. CB-1762 (CB-1749): the same bytes
        // in 10x fewer lines than before, because each cmd.exe echo costs a process step and 10 000 of them took over the
        // old 60 s wait on a loaded machine; the 3 min ceiling is only ever reached by a real stall.
        var pad = new string('x', 190);
        var agent = Shell(
            $"(for /L %i in (1,1,1000) do @echo stderr line %i {pad} 1>&2) & echo {{\"jsonrpc\":\"2.0\"}}",
            $"i=0; while [ $i -lt 1000 ]; do echo \"stderr line $i {pad}\" >&2; i=$((i+1)); done; echo '{{\"jsonrpc\":\"2.0\"}}'");
        using var transport = new StdioAcpTransport(agent, Path.GetTempPath(), Options(), NullLogger.Instance);
        var lines = new List<string>();
        transport.MessageReceived += (_, e) => { lock (lines) lines.Add(e.Message); };

        transport.Start();
        await transport.Exited.WaitAsync(TimeSpan.FromMinutes(3));

        lock (lines) lines.ShouldContain(l => l.Contains("jsonrpc"));
        transport.StderrLines.ShouldBeGreaterThanOrEqualTo(900);
    }

    [Fact]
    public async Task Disposing_twice_is_a_no_op_and_ends_a_running_agent()
    {
        var agent = Shell("ping -n 30 127.0.0.1 >nul", "sleep 30");
        var transport = new StdioAcpTransport(agent, Path.GetTempPath(), Options(), NullLogger.Instance);
        transport.Start();
        transport.IsConnected.ShouldBeTrue();

        transport.Dispose();
        Should.NotThrow(transport.Dispose);

        await transport.Exited.WaitAsync(TimeSpan.FromSeconds(10));
        transport.IsConnected.ShouldBeFalse();
        (await transport.SendMessageAsync("{}")).ShouldBeFalse();
    }

    [Fact]
    public void An_executable_not_on_the_path_is_not_installed()
    {
        var name = "cb1207-missing-" + Guid.NewGuid().ToString("N");
        using var transport = new StdioAcpTransport(new AcpAgentCommand(name, ["acp"]), Path.GetTempPath(), Options(), NullLogger.Instance);

        var ex = Should.Throw<AcpStartException>(transport.Start);

        ex.Failure.ShouldBe(AcpFailure.NotInstalled);
        StdioAcpTransport.ResolveExecutable(name).ShouldBeNull();
    }

    [Fact]
    public void A_configured_cli_path_resolves_the_acp_executable()
    {
        using var scope = CommandResolver.Isolate();
        var file = Path.Combine(Path.GetTempPath(), "claude-agent-acp-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "");
        try
        {
            CommandResolver.SetConfigured("claude-agent-acp", file);
            StdioAcpTransport.ResolveExecutable("claude-agent-acp").ShouldBe(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_rooted_executable_resolves_only_when_the_file_exists()
    {
        var shell = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";

        StdioAcpTransport.ResolveExecutable(shell).ShouldBe(shell);
        StdioAcpTransport.ResolveExecutable(shell + ".missing").ShouldBeNull();
    }
}

/// <summary>
/// CB-1207: a real agent over ACP, only when <c>CB_ACP_AGENT</c> names one (e.g. <c>kilo acp</c> or <c>agy acp</c>): it
/// spends the agent's tokens, so the gate never runs it. Prompts once, then kills the agent mid-prompt.
/// </summary>
public sealed class RealAcpAgentTests
{
    private static AcpAgentCommand? Agent() =>
        Environment.GetEnvironmentVariable("CB_ACP_AGENT") is { Length: > 0 } v && v.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var exe, .. var rest]
            ? new AcpAgentCommand(exe, rest)
            : null;

    private static AcpSessionClient Client() => new(
        new StdioAcpTransportFactory(new AcpOptions(), NullLogger<StdioAcpTransport>.Instance),
        new AcpOptions { PromptTimeout = TimeSpan.FromSeconds(60) },
        NullLogger<AcpSessionClient>.Instance);

    [Fact]
    public async Task A_real_agent_takes_a_prompt_and_a_cancel_then_fails_cleanly_when_killed()
    {
        Assert.SkipWhen(Agent() is null, "set CB_ACP_AGENT (e.g. \"kilo acp\") to run against a real agent");
        var folder = Directory.CreateTempSubdirectory("cb1207-acp-").FullName;
        var client = Client();

        var opened = await client.OpenAsync(Agent()!, folder);
        opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
        await using (var session = opened.Session!)
        {
            var prompt = session.PromptAsync("Reply with the single word: ok");
            await Task.Delay(500);
            await session.CancelAsync();
            var first = await prompt;
            first.Ok.ShouldBeTrue($"{first.Failure}: {first.Detail}");
            first.StopReason.ShouldNotBeNullOrEmpty();
        }

        // Kill mid-session: the next prompt fails as the agent's exit, never hangs or throws.
        var again = await client.OpenAsync(Agent()!, folder);
        again.Ok.ShouldBeTrue(again.Failure?.Detail);
        var second = again.Session!;
        var running = second.PromptAsync("Count from 1 to 200, one number per line.");
        await Task.Delay(500);
        await second.DisposeAsync();
        var killed = await running.WaitAsync(TimeSpan.FromSeconds(30));
        killed.Ok.ShouldBeFalse();
        killed.Failure.ShouldBeOneOf(AcpFailure.Eof, AcpFailure.Cancelled, AcpFailure.Refused);
    }
}
