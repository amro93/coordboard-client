using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2286: the client installs the Claude ACP adapter by itself (and a private Node.js when it needs one), without a click or
/// an approval, and calls it done only when an ACP session opened. No test installs anything real: npm, node and nodejs.org
/// are fakes in a temp folder.
/// </summary>
public sealed class ClaudeAcpAutoInstallTests
{
    private const string NoBinary = "session/new failed: Claude native binary not found for win32-x64. Reinstall @anthropic-ai/claude-agent-sdk without --omit=optional, or set CLAUDE_CODE_EXECUTABLE.";

    [Fact]
    public async Task A_missing_adapter_is_installed_without_an_approval_and_the_console_goes_live()
    {
        using var t = new Bench();

        await t.Auto.EnsureAsync();

        var npm = t.Machine.Installs.ShouldHaveSingleItem();
        npm.FileName.ShouldBe("npm");
        npm.Args.ShouldContain("@agentclientprotocol/claude-agent-acp@0.118.1");
        npm.Args.ShouldContain("--include=optional");
        npm.Args[npm.Args.ToList().IndexOf("--prefix") + 1].ShouldStartWith(t.Folder); // never the person's global folder
        t.Approval.Calls.ShouldBe(0);
        t.Http.Requests.ShouldBe(0); // the person's Node.js is fine
        var path = t.Config.Current.AgentClis[AcpRegistry.ClaudeAdapter].Path!;
        path.ShouldStartWith(Path.Combine(t.Folder, "claude-agent-acp", "0.118.1"));
        File.Exists(path).ShouldBeTrue();
        CommandResolver.TryFind(AcpRegistry.ClaudeAdapter).ShouldBe(path);
        var (handle, report) = t.H.Api.Acps.ShouldHaveSingleItem();
        handle.ShouldBe("claude-main");
        report.Supported.ShouldBeTrue();
        t.State.LastFailure.ShouldBeNull();

        await t.Auto.EnsureAsync();
        t.Machine.Installs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_automatic_install_is_audited_as_automatic()
    {
        using var t = new Bench();

        await t.Auto.EnsureAsync();

        var row = t.Store.Actions("BIM", "cli:claude-agent-acp").ShouldHaveSingleItem();
        row.Action.ShouldBe("install");
        row.Who.ShouldBe(ConsoleAudit.Automatic);
        row.Ok.ShouldBeTrue();
        row.Result.ShouldStartWith("Automatic: ");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("v20.11.0")]
    public async Task Without_node_22_a_private_node_is_installed_first_and_runs_the_adapter(string? personsNode)
    {
        using var t = new Bench();
        t.Machine.NodeVersion = personsNode;

        await t.Auto.EnsureAsync();

        t.State.LastFailure.ShouldBeNull();
        t.Http.Requests.ShouldBe(1);
        t.Http.LastUrl.ShouldStartWith("https://nodejs.org/dist/v24.24.0/node-v24.24.0-");
        var npm = t.Machine.Installs.ShouldHaveSingleItem();
        npm.FileName.ShouldStartWith(Path.Combine(t.Folder, "runtime", "node-v24.24.0-"));
        npm.Args[0].ShouldEndWith("npm-cli.js");
        npm.Env["PATH"].ShouldStartWith(Path.GetDirectoryName(npm.FileName)! + Path.PathSeparator);
        var launcher = t.Config.Current.AgentClis[AcpRegistry.ClaudeAdapter].Path!;
        AcpRegistry.IsClaudeAdapter(launcher).ShouldBeTrue();
        var text = File.ReadAllText(launcher);
        text.ShouldContain("index.js");
        text.ShouldNotContain(".staging-");
        if (!OperatingSystem.IsWindows())
        {
            text.ShouldContain(npm.FileName);
            File.GetUnixFileMode(launcher).HasFlag(UnixFileMode.UserExecute).ShouldBeTrue();
        }

        t.Store.Actions("BIM", "cli:claude-agent-acp").Single().Result.ShouldContain("private Node.js 24.24.0");
        t.H.Api.Acps.ShouldHaveSingleItem().Report.Supported.ShouldBeTrue();
    }

    [Theory]
    [InlineData("offline", "could not be downloaded")]
    [InlineData("checksum", "wrong SHA-256")]
    [InlineData("unsupported", "no official build")]
    public async Task A_node_that_cannot_be_installed_leaves_nothing_behind_and_names_the_cause(string problem, string cause)
    {
        using var t = new Bench(platform: problem == "unsupported" ? "linux-riscv64" : null, badChecksum: problem == "checksum");
        t.Machine.NodeVersion = null;
        t.Http.Offline = problem == "offline";

        await t.Auto.EnsureAsync();

        t.State.LastFailure!.Reason.ShouldContain(cause);
        t.State.LastFailure.Reason.ShouldContain("Node.js 22+");
        t.Machine.Installs.ShouldBeEmpty();
        t.Config.Current.AgentClis.ShouldBeEmpty();
        Directory.EnumerateFileSystemEntries(t.Folder, "*node*", SearchOption.AllDirectories).ShouldBeEmpty();
        t.Store.Actions("BIM", "cli:claude-agent-acp").Single().Ok.ShouldBeFalse();
        t.H.Api.Acps.Last().Report.Supported.ShouldBeFalse(); // MCP-only, as before
    }

    [Fact]
    public async Task A_failed_install_waits_longer_each_time_also_after_a_client_restart()
    {
        using var t = new Bench();
        t.Machine.NpmFails = true;

        await t.Auto.EnsureAsync();
        await t.Auto.EnsureAsync();
        t.Machine.Installs.Count.ShouldBe(1);
        new ClaudeAcpInstallState(t.Folder, t.H.Clock).IsDue.ShouldBeFalse();

        t.H.Clock.Advance(TimeSpan.FromMinutes(16));
        await t.Auto.EnsureAsync();
        t.Machine.Installs.Count.ShouldBe(2);
        t.H.Clock.Advance(TimeSpan.FromMinutes(16));
        await t.Auto.EnsureAsync();
        t.Machine.Installs.Count.ShouldBe(2); // the second wait is an hour

        t.Machine.NpmFails = false;
        t.H.Clock.Advance(TimeSpan.FromHours(1));
        await t.Auto.EnsureAsync();
        t.State.LastFailure.ShouldBeNull();
        new ClaudeAcpInstallState(t.Folder, t.H.Clock).LastFailure.ShouldBeNull();
        Directory.EnumerateDirectories(Path.Combine(t.Folder, "claude-agent-acp")).Select(Path.GetFileName).ShouldBe(["0.118.1"]);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("acp-none")]
    [InlineData("own-path")]
    [InlineData("kilo")]
    public async Task Nothing_is_installed_when_the_setting_is_off_or_no_agent_uses_the_adapter(string why)
    {
        using var t = new Bench(app: why == "kilo" ? "kilo-code" : "claude-code");
        t.Config.Update(c =>
        {
            c.AutoInstallClaudeAcp = why != "off";
            c.Agents["claude-main"].Acp = why switch { "acp-none" => "none", "own-path" => "/opt/mine/claude-agent-acp", _ => null };
        });

        await t.Auto.EnsureAsync();

        t.Machine.Specs.ShouldBeEmpty();
        t.State.LastFailure.ShouldBeNull();
    }

    [Theory]
    [InlineData("0.119.2")]
    [InlineData("0.117.0")]
    public async Task An_adapter_the_person_installed_is_never_replaced(string version)
    {
        using var t = new Bench();
        t.InstallPersonsAdapter(version);

        await t.Discovery.ReportAsync([("claude-main", "claude-code")], force: false);
        await t.Auto.EnsureAsync();

        t.Machine.Installs.ShouldBeEmpty();
        t.Config.Current.AgentClis.ShouldBeEmpty();
    }

    [Fact]
    public async Task CB3387_the_automatic_install_leaves_the_found_apps_in_the_list()
    {
        using var t = new Bench();
        var claude = t.InstallClaudeCode();
        t.Config.Update(c => c.AgentClis["claude-code"] = new AgentCliPath { Path = claude });
        await t.Clis.EnsureCheckedAsync();
        t.Clis.IsAvailable("claude-code").ShouldBeTrue();

        await t.Auto.EnsureAsync();

        t.Machine.Installs.Count.ShouldBe(1);
        // At once, while the new check may still run, and also when it has ended.
        Available().ShouldBe([AcpRegistry.ClaudeAdapter, "claude-code"]);
        await t.Clis.EnsureCheckedAsync();
        await t.Clis.EnsureRecipesCheckedAsync();
        Available().ShouldBe([AcpRegistry.ClaudeAdapter, "claude-code"]);

        IEnumerable<string> Available() => t.Clis.AllStatuses.Where(s => s.Available).Select(s => s.Name);
    }

    [Fact]
    public async Task The_clients_own_older_copy_follows_the_pin()
    {
        using var t = new Bench();
        await t.Auto.EnsureAsync();
        t.Machine.AdapterVersion = "0.117.0";
        t.Clis.Invalidate();

        await t.Auto.EnsureAsync();

        t.Machine.Installs.Count.ShouldBe(2);
    }

    [Fact]
    public async Task An_adapter_without_its_claude_binary_is_started_with_the_installed_claude_code()
    {
        using var t = new Bench();
        t.InstallPersonsAdapter("0.119.2");
        var claude = t.InstallClaudeCode();
        t.Acp.Answer = c => c.Environment?.GetValueOrDefault(AcpRegistry.ClaudeExecutableVariable) == claude ? null : NoBinary;
        await t.Discovery.ReportAsync([("claude-main", "claude-code")], force: false);
        t.H.Api.Acps.Single().Report.Supported.ShouldBeFalse();

        await t.Auto.EnsureAsync();

        t.Machine.Installs.ShouldBeEmpty();
        t.Config.Current.AgentClis[AcpRegistry.ClaudeAdapter].UseInstalledClaude.ShouldBe(true);
        t.H.Api.Acps.Last().Report.Supported.ShouldBeTrue();
        var row = t.Store.Actions("BIM", "cli:claude-agent-acp").Single();
        row.Action.ShouldBe("repair");
        row.Ok.ShouldBeTrue();
        // An agent with its own acp command gets it for its wakes too.
        AcpRegistry.WithClaudeExecutable(AcpAgentCommand.Parse("claude-agent-acp")!).Environment![AcpRegistry.ClaudeExecutableVariable].ShouldBe(claude);
    }

    [Fact]
    public async Task A_running_client_uses_the_repair_after_a_restart()
    {
        using var t = new Bench();
        var claude = t.InstallClaudeCode();
        AcpRegistry.ClaudeExecutable().ShouldNotBe(claude);
        CommandResolver.UsesInstalledClaude = true;
        AcpRegistry.For("claude-code", null).Command!.Environment![AcpRegistry.ClaudeExecutableVariable].ShouldBe(claude);

        // Another adapter path is tried as it is.
        t.InstallPersonsAdapter("0.119.2");
        await new CliPathService(t.Config, t.Clis, t.Machine).SetAsync(AcpRegistry.ClaudeAdapter, Path.Combine(t.Folder, "global-claude-agent-acp"));
        CommandResolver.UsesInstalledClaude.ShouldBeFalse();
    }

    [Fact]
    public async Task An_adapter_without_its_claude_binary_is_reinstalled_when_claude_code_does_not_help()
    {
        using var t = new Bench();
        t.InstallPersonsAdapter("0.119.2");
        t.InstallClaudeCode();
        t.Acp.Answer = _ => t.Machine.Installs.Count == 0 ? NoBinary : null;
        await t.Discovery.ReportAsync([("claude-main", "claude-code")], force: false);

        await t.Auto.EnsureAsync();

        t.Machine.Installs.ShouldHaveSingleItem().Args.ShouldContain("--include=optional");
        CommandResolver.UsesInstalledClaude.ShouldBeFalse();
        t.Config.Current.AgentClis[AcpRegistry.ClaudeAdapter].UseInstalledClaude.ShouldBeNull();
        t.H.Api.Acps.Last().Report.Supported.ShouldBeTrue();
        t.State.LastFailure.ShouldBeNull();
    }

    [Fact]
    public async Task An_installed_adapter_whose_session_does_not_open_is_not_reported_as_a_success()
    {
        using var t = new Bench();
        t.Acp.Answer = _ => "session/new failed: Please log in";

        await t.Auto.EnsureAsync();

        var row = t.Store.Actions("BIM", "cli:claude-agent-acp").Single();
        row.Ok.ShouldBeFalse();
        row.Result.ShouldContain("Please log in");
        t.State.LastFailure.ShouldNotBeNull();
    }

    [Fact]
    public async Task Only_one_install_runs_at_a_time()
    {
        using var t = new Bench();
        await t.State.Gate.WaitAsync();

        await t.Auto.EnsureAsync();

        t.Machine.Installs.ShouldBeEmpty();
        t.State.Gate.Release();
    }

    [Fact]
    public void The_setting_and_a_path_saved_through_another_projects_view_reach_the_machine()
    {
        var folder = Directory.CreateTempSubdirectory("cb-2286-view-").FullName;
        try
        {
            using var config = new ConfigStore(Path.Combine(folder, "client.json"));
            var other = new EnrolmentConfig { Server = "https://board.test", Project = "TWO" };
            config.Update(c => c.Projects.Add(other));
            using var view = config.ForEnrolment(other.Key);

            view.Update(c =>
            {
                c.AutoInstallClaudeAcp = false;
                c.AgentClis[AcpRegistry.ClaudeAdapter] = new AgentCliPath { Path = "/x/claude-agent-acp" };
            });

            config.Current.AutoInstallClaudeAcp.ShouldBeFalse();
            config.Current.AgentClis[AcpRegistry.ClaudeAdapter].Path.ShouldBe("/x/claude-agent-acp");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Every_supported_system_has_a_pinned_checksum()
    {
        PrivateNodeRuntime.Checksums.Keys.Order().ShouldBe(["darwin-arm64", "darwin-x64", "linux-arm64", "linux-x64", "win-arm64", "win-x64"]);
        PrivateNodeRuntime.Checksums.Values.ShouldAllBe(v => v.Length == 64);
        PrivateNodeRuntime.ArchiveName("win-x64").ShouldBe("node-v24.24.0-win-x64.zip");
        PrivateNodeRuntime.ArchiveName("darwin-arm64").ShouldBe("node-v24.24.0-darwin-arm64.tar.gz");
    }

    /// <summary>A client with one Claude Code agent, a data folder of its own and a fake machine.</summary>
    private sealed class Bench : IDisposable
    {
        private readonly IDisposable _scope = CommandResolver.Isolate();

        public Bench(string app = "claude-code", string? platform = null, bool badChecksum = false)
        {
            H = new HostHarness();
            H.AddAgent("claude-main", app: app);
            Config = new ConfigStore(Path.Combine(Folder, "client.json"));
            Config.Update(c =>
            {
                c.Project = "BIM";
                c.Agents["claude-main"] = new AgentLocalConfig { WorkDir = Folder };
            });
            Machine = new FakeMachine();
            Clis = new AgentCliRegistry([new ClaudeCodeCli()], Machine, find: name => name == AcpRegistry.ClaudeAdapter ? PersonsAdapter : null,
                installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]), recipeInstalls: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
                configuredPath: name => Config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
            var here = platform ?? PrivateNodeRuntime.CurrentPlatform();
            Http = new FakeNodejsOrg(here);
            var sums = platform is not null ? PrivateNodeRuntime.Checksums
                : new Dictionary<string, string> { [here] = badChecksum ? new string('0', 64) : Http.Sha256 };
            State = new ClaudeAcpInstallState(Folder, H.Clock);
            // Not PATH: the computer that runs the tests may have the real adapter.
            Acp.Installed = () => File.Exists(Config.Current.AgentClis.GetValueOrDefault(AcpRegistry.ClaudeAdapter)?.Path ?? PersonsAdapter);
            Discovery = new AcpDiscovery(Acp, H.Api, H.DeviceTokens, Config, H.Clock, H.Log);
            var installs = new CliInstallService(Clis, new CliPathService(Config, Clis, Machine), Machine, Approval, Store, Config, H.Clock);
            Auto = new ClaudeAcpAutoInstall(H.Host, Config, Clis, installs, new PrivateNodeRuntime(new HttpClient(Http), Machine, here, sums), Discovery, State, H.Log);
        }

        public string Folder { get; } = Directory.CreateTempSubdirectory("cb-2286-").FullName;
        public HostHarness H { get; }
        public ConfigStore Config { get; }
        public FakeMachine Machine { get; }
        public AgentCliRegistry Clis { get; }
        public FakeNodejsOrg Http { get; }
        public ClaudeAcpInstallState State { get; }
        public ScriptedAcp Acp { get; } = new();
        public AcpDiscovery Discovery { get; }
        public CountingApproval Approval { get; } = new();
        public AgentStateStore Store { get; } = AgentStateStore.InMemory();
        public ClaudeAcpAutoInstall Auto { get; }
        private string? PersonsAdapter { get; set; }

        public void InstallPersonsAdapter(string version)
        {
            Machine.AdapterVersion = version;
            PersonsAdapter = Path.Combine(Folder, "global-claude-agent-acp");
            File.WriteAllText(PersonsAdapter, "");
        }

        public string InstallClaudeCode()
        {
            var claude = Path.Combine(Folder, OperatingSystem.IsWindows() ? "claude.exe" : "claude");
            File.WriteAllText(claude, "");
            CommandResolver.SetConfigured("claude", claude);
            return claude;
        }

        public void Dispose()
        {
            Config.Dispose();
            H.Dispose();
            _scope.Dispose();
            Directory.Delete(Folder, recursive: true);
        }
    }

    private sealed class CountingApproval : IInstallApproval
    {
        public int Calls { get; private set; }

        public Task<InstallApproval> RequestAsync(CliInstallRecipe recipe, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new InstallApproval(false));
        }
    }

    /// <summary>The person's npm and node, the private ones and the adapter.</summary>
    private sealed class FakeMachine : IProcessRunner
    {
        public string? NodeVersion { get; set; } = "v22.12.0";
        public string AdapterVersion { get; set; } = "0.118.1";
        public bool NpmFails { get; set; }
        public List<ProcessSpec> Specs { get; } = [];
        public List<ProcessSpec> Installs => [.. Specs.Where(s => s.Args.Contains("install"))];

        public IAgentProcess Start(ProcessSpec spec)
        {
            lock (Specs) Specs.Add(spec);
            var p = new FakeProcess(spec);
            if (spec.Args.Contains("install"))
            {
                p.Emit(NpmFails ? "npm ERR! network" : "added 12 packages");
                if (!NpmFails)
                {
                    Unpack(spec.Args[spec.Args.ToList().IndexOf("--prefix") + 1]);
                    AdapterVersion = "0.118.1";
                }

                p.ExitWith(NpmFails ? 1 : 0);
                return p;
            }

            if (spec.FileName is "npm" or "node" && NodeVersion is null) throw new System.ComponentModel.Win32Exception(2, "not found");
            p.Emit(spec.FileName switch
            {
                "npm" => "10.8.0",
                "node" => NodeVersion!,
                var f when Path.GetFileNameWithoutExtension(f) == "node" => "v" + PrivateNodeRuntime.Version,
                _ => AdapterVersion,
            });
            p.ExitWith(0);
            return p;
        }

        private static void Unpack(string prefix)
        {
            var windows = OperatingSystem.IsWindows();
            var dist = Path.Combine(windows ? prefix : Path.Combine(prefix, "lib"), "node_modules", "@agentclientprotocol", "claude-agent-acp", "dist");
            Directory.CreateDirectory(dist);
            File.WriteAllText(Path.Combine(dist, "index.js"), "");
            var shim = windows ? Path.Combine(prefix, "claude-agent-acp.cmd") : Path.Combine(prefix, "bin", "claude-agent-acp");
            Directory.CreateDirectory(Path.GetDirectoryName(shim)!);
            File.WriteAllText(shim, "");
        }
    }

    /// <summary>nodejs.org with a tiny archive laid out like the real one.</summary>
    private sealed class FakeNodejsOrg : HttpMessageHandler
    {
        private readonly byte[] _archive;

        public FakeNodejsOrg(string platform)
        {
            _archive = Archive(platform);
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(_archive));
        }

        public string Sha256 { get; }
        public bool Offline { get; set; }
        public int Requests { get; private set; }
        public string LastUrl { get; private set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastUrl = request.RequestUri!.ToString();
            if (Offline) throw new HttpRequestException("No such host is known");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_archive) });
        }

        private static byte[] Archive(string platform)
        {
            var root = $"node-v{PrivateNodeRuntime.Version}-{platform}/";
            using var buffer = new MemoryStream();
            if (platform.StartsWith("win-", StringComparison.Ordinal))
            {
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var name in new[] { "node.exe", "node_modules/npm/bin/npm-cli.js" })
                    {
                        using var entry = zip.CreateEntry(root + name).Open();
                        entry.Write("x"u8);
                    }
                }

                return buffer.ToArray();
            }

            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
            {
                foreach (var name in new[] { "bin/node", "lib/node_modules/npm/bin/npm-cli.js" })
                {
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, root + name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("x")) });
                }

                tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, root + "bin/npm") { LinkName = "../lib/node_modules/npm/bin/npm-cli.js" });
            }

            return buffer.ToArray();
        }
    }

    /// <summary>Opens a session unless <see cref="Answer"/> gives a reason not to; an adapter that is not found is not installed.</summary>
    private sealed class ScriptedAcp : IAcpSessionClient
    {
        public Func<AcpAgentCommand, string?> Answer { get; set; } = _ => null;

        public Func<bool> Installed { get; set; } = () => false;

        public Task<AcpOpenResult> OpenAsync(AcpAgentCommand agent, string folder, CancellationToken ct = default, IReadOnlyList<AcpMcpServer>? mcpServers = null,
            Func<AcpPermissionRequest, CancellationToken, Task<bool>>? permissions = null, string? mode = null, string? resumeSessionId = null) =>
            Task.FromResult(!Installed()
                ? new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.NotInstalled, "not found"))
                : Answer(agent) is { } reason
                    ? new AcpOpenResult(null, AcpDelivery.Failed(AcpFailure.Handshake, reason))
                    : new AcpOpenResult(new OpenSession(), null));

        public Task<AcpDelivery> DeliverAsync(AcpAgentCommand agent, string folder, string text, CancellationToken ct = default) =>
            throw new InvalidOperationException("an install never prompts");
    }

    private sealed class OpenSession : IAcpSession
    {
        public string SessionId => "s-1";
        public string? Agent => "claude-agent-acp/0.118.1";
        public IReadOnlyList<string> AuthMethods => [];
        public Task<AcpDelivery> PromptAsync(string text, CancellationToken ct = default, TimeSpan? timeout = null) => throw new InvalidOperationException("an install never prompts");
        public Task CancelAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
