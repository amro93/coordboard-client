using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2286 live checks, opt in with <c>COORDBOARD_LIVE=1</c>: the real nodejs.org archive, npm and adapter in a temp folder,
/// then an ACP handshake (no prompt, so no model tokens). Nothing outside that folder changes but npm's download cache.
/// </summary>
public sealed class ClaudeAcpInstallLiveTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_real_adapter_installs_and_opens_an_acp_session(bool withoutNode)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORDBOARD_LIVE") == "1", "set COORDBOARD_LIVE=1 to run the live adapter install");
        using var scope = CommandResolver.Isolate();
        var folder = Directory.CreateTempSubdirectory("cb 2286 live's ").FullName; // a space and a quote, as a user name can have
        try
        {
            using var config = new ConfigStore(Path.Combine(folder, "client.json"));
            var runner = new Machine(withoutNode);
            var clis = new AgentCliRegistry([new ClaudeCodeCli()], runner, find: _ => null);
            var service = new CliInstallService(clis, new CliPathService(config, clis, runner), runner, new NoApproval(), AgentStateStore.InMemory(), config, TimeProvider.System);
            using var http = new HttpClient();

            var result = await service.InstallAdapterCopyAsync(folder, new PrivateNodeRuntime(http, runner), CancellationToken.None);

            result.Ok.ShouldBeTrue(result.Detail);
            result.Version.ShouldBe("0.118.1");
            Directory.Exists(Path.Combine(folder, "runtime")).ShouldBe(withoutNode);
            var options = new AcpOptions { HandshakeTimeout = TimeSpan.FromSeconds(60), SessionTimeout = TimeSpan.FromSeconds(60) };
            var acp = new AcpSessionClient(new StdioAcpTransportFactory(options, NullLogger<StdioAcpTransport>.Instance), options, NullLogger<AcpSessionClient>.Instance);
            var opened = await acp.OpenAsync(AcpRegistry.For("claude-code", null).Command!, folder);
            opened.Ok.ShouldBeTrue(opened.Failure?.Detail);
            await using var session = opened.Session!;
            session.Agent.ShouldNotBeNull().ShouldContain("claude-agent-acp");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>The real processes; <paramref name="withoutNode"/> hides the computer's own npm and Node.js.</summary>
    private sealed class Machine(bool withoutNode) : IProcessRunner
    {
        private readonly SystemProcessRunner _real = new();

        public IAgentProcess Start(ProcessSpec spec) => withoutNode && spec.FileName is ("npm" or "node")
            ? throw new System.ComponentModel.Win32Exception(2, "not found")
            : _real.Start(spec);
    }

    private sealed class NoApproval : IInstallApproval
    {
        public Task<InstallApproval> RequestAsync(CliInstallRecipe recipe, CancellationToken ct = default) => throw new InvalidOperationException("never asked");
    }
}
