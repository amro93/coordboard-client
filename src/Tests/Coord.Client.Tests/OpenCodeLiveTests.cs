using System.Diagnostics;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// Opt-in checks against the installed OpenCode 2.6.4 (npm <c>@opencode/cli</c>): <c>COORDBOARD_LIVE=1</c>. The ACP
/// handshake runs without signing in; the headless turn runs only when OpenCode has a signed-in integration.
/// </summary>
public sealed class OpenCodeLiveTests
{
    private static void RequireLive() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORDBOARD_LIVE") == "1", "set COORDBOARD_LIVE=1 to run live OpenCode tests");

    private static bool SignedIn()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("opencode", ["auth", "list"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null)
            {
                return false;
            }

            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(15_000);
            return !output.Contains("No authenticated integrations", StringComparison.OrdinalIgnoreCase)
                && !output.Contains("0 credentials", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    [Fact]
    public async Task OpenCode_acp_handshakes_with_HTTP_MCP()
    {
        RequireLive();
        var options = new AcpOptions
        {
            HandshakeTimeout = TimeSpan.FromSeconds(60),
            SessionTimeout = TimeSpan.FromSeconds(60),
            PromptTimeout = TimeSpan.FromMinutes(2),
        };
        var client = new AcpSessionClient(new StdioAcpTransportFactory(options, NullLogger<StdioAcpTransport>.Instance), options,
            NullLogger<AcpSessionClient>.Instance);
        var folder = Directory.CreateTempSubdirectory("opencode-acp-live-").FullName;
        var board = new AcpMcpServer("coordboard", "http://127.0.0.1:7788/mcp?project=CB",
            new Dictionary<string, string> { ["Authorization"] = "Bearer live-test-token" });
        try
        {
            var opened = await client.OpenAsync(new AcpAgentCommand("opencode", ["acp"]), folder, default, [board]);

            opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
            await using var session = opened.Session!;
            session.Agent.ShouldNotBeNull().ShouldContain("opencode", Case.Insensitive);
            session.McpPassed.ShouldBeTrue("OpenCode 2 reports HTTP MCP support and takes the board server in session/new");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_headless_turn_answers_and_reports_its_session_and_usage_when_a_model_is_available()
    {
        RequireLive();
        Assert.SkipUnless(SignedIn(), "OpenCode has no signed-in integration (run `opencode auth login`); skipping the model turn");
        var folder = Directory.CreateTempSubdirectory("opencode-live-").FullName;
        try
        {
            var cli = new OpenCodeCli();
            var spec = cli.Build(folder, "Reply with one word: pong");
            var psi = new ProcessStartInfo(spec.FileName)
            {
                WorkingDirectory = folder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in spec.ArgumentList)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await proc.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            var errors = await stderr;

            proc.ExitCode.ShouldBe(0, errors);
            var usage = new RunUsage();
            var adapter = new TemplateAdapter("opencode", DefaultAdapters.All["opencode"]);
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                adapter.ParseLine(line, usage, DateTimeOffset.UtcNow);
            }

            usage.ExternalSessionId.ShouldNotBeNullOrWhiteSpace();
            usage.LastText.ShouldNotBeNullOrWhiteSpace();
            usage.TokensIn.ShouldNotBeNull().ShouldBeGreaterThan(0);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }
}
