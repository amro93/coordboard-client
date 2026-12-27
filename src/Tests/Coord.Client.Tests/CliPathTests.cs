using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-655: a per-CLI path setting is tried first, validated by --version, can be cleared, and a bad path is never saved.</summary>
public sealed class CliPathTests
{
    [Fact]
    public void A_run_resolves_the_configured_path_not_the_bare_name_on_PATH()
    {
        // CB-655 MUST: the setting must change the run, not only the status. SystemProcessRunner resolves the command
        // through CommandResolver, where the registry and the set/clear service put the configured path.
        using var scope = CommandResolver.Isolate(); // CB-1318: its own configured paths, cleared with the scope
        using var temp = new TempDir();
        var exe = Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "claude.exe" : "claude");
        File.WriteAllText(exe, "");
        _ = new AgentCliRegistry([new ClaudeCodeCli()], configuredPath: _ => exe);
        CommandResolver.Resolve("claude").ShouldBe(exe);
    }
    [Fact]
    public async Task A_configured_path_is_used_first_and_says_so()
    {
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit("2.1.331 (Claude Code)");
            p.ExitWith(0);
            return p;
        });
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, _ => @"C:\path\claude.exe",
            configuredPath: _ => @"C:\set\claude.exe");

        var status = (await registry.CheckAllAsync()).Single(s => s.Name == "claude-code");

        status.Available.ShouldBeTrue();
        status.Path.ShouldBe(@"C:\set\claude.exe");
        status.Source.ShouldBe("setting");
    }

    [Fact]
    public async Task A_configured_path_that_no_longer_runs_falls_back_to_PATH()
    {
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            if (spec.FileName == @"C:\set\claude.exe")
            {
                p.ExitWith(3);
            }
            else
            {
                p.Emit("2.1.331 (Claude Code)");
                p.ExitWith(0);
            }

            return p;
        });
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, _ => @"C:\path\claude.exe",
            configuredPath: _ => @"C:\set\claude.exe");

        var status = (await registry.CheckAllAsync()).Single(s => s.Name == "claude-code");
        status.Path.ShouldBe(@"C:\path\claude.exe");
        status.Source.ShouldBe("PATH");
    }

    [Fact]
    public async Task CB3387_an_app_installed_after_the_start_is_found_without_a_restart()
    {
        using var scope = CommandResolver.Isolate();
        string? installed = null;
        var starts = 0;
        var runner = new Runner(spec =>
        {
            Interlocked.Increment(ref starts);
            var p = new FakeProcess(spec);
            p.Emit("2.6.7");
            p.ExitWith(0);
            return p;
        });
        var registry = new AgentCliRegistry([new OpenCodeCli()], runner, _ => installed, installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));
        (await registry.EnsureCheckedAsync()).Single().Available.ShouldBeFalse();
        (await registry.EnsureCheckedAsync()).Single().Available.ShouldBeFalse();

        installed = "/usr/local/bin/opencode";

        var status = (await registry.EnsureCheckedAsync()).Single();
        (status.Available, status.Path, status.Version).ShouldBe((true, "/usr/local/bin/opencode", "2.6.7"));
        registry.IsAvailable("opencode").ShouldBeTrue();
        await registry.EnsureCheckedAsync();
        starts.ShouldBe(1, "what was found is not started again at every look");
    }

    [Fact]
    public async Task CB3387_an_app_that_does_not_run_is_not_tried_again_at_every_look()
    {
        using var scope = CommandResolver.Isolate();
        string? installed = null;
        var starts = 0;
        var runner = new Runner(spec =>
        {
            Interlocked.Increment(ref starts);
            var p = new FakeProcess(spec);
            p.ExitWith(3);
            return p;
        });
        var registry = new AgentCliRegistry([new OpenCodeCli()], runner, _ => installed, installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));
        await registry.EnsureCheckedAsync();
        installed = "/usr/local/bin/opencode";

        for (var i = 0; i < 3; i++) await registry.EnsureCheckedAsync();

        registry.Statuses.Single().Reason.ShouldBe("--version exited 3");
        starts.ShouldBe(1);
    }

    [Fact]
    public async Task Setting_a_working_path_is_saved_and_clearing_it_falls_back_to_PATH()
    {
        using var temp = new TempDir();
        var exe = Path.Combine(temp.Path, "claude.exe");
        await File.WriteAllTextAsync(exe, "");
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit("2.1.331 (Claude Code)");
            p.ExitWith(0);
            return p;
        });
        using var config = new ConfigStore(Path.Combine(temp.Path, "client.json"));
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, _ => @"C:\path\claude.exe",
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var service = new CliPathService(config, registry);

        await service.SetAsync("claude-code", exe);

        config.Current.AgentClis["claude-code"].Path.ShouldBe(exe);
        (await registry.CheckAllAsync()).Single(s => s.Name == "claude-code").Source.ShouldBe("setting");

        service.Clear("claude-code");
        config.Current.AgentClis.ContainsKey("claude-code").ShouldBeFalse();
        (await registry.CheckAllAsync()).Single(s => s.Name == "claude-code").Source.ShouldBe("PATH");
    }

    [Fact]
    public async Task A_path_that_does_not_run_is_refused_with_the_version_error_and_not_saved()
    {
        using var temp = new TempDir();
        using var config = new ConfigStore(Path.Combine(temp.Path, "client.json"));
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.ExitWith(7);
            return p;
        });
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, _ => @"C:\path\claude.exe",
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var service = new CliPathService(config, registry);
        var missing = Path.Combine(temp.Path, "missing.exe");
        var bad = Path.Combine(temp.Path, "bad.exe");
        await File.WriteAllTextAsync(bad, "");

        Should.Throw<InvalidOperationException>(() => service.SetAsync("claude-code", missing)).Message.ShouldContain("no file");
        Should.Throw<InvalidOperationException>(() => service.SetAsync("claude-code", bad)).Message.ShouldContain("--version exited 7");
        config.Current.AgentClis.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_path_for_a_cli_without_a_run_adapter_is_validated_and_saved()
    {
        // CB-656: Antigravity is installed before its adapter (CB-504); its path is still validated with --version and saved.
        using var temp = new TempDir();
        var exe = Path.Combine(temp.Path, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
        await File.WriteAllTextAsync(exe, "");
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            if (string.Equals(spec.FileName, exe, StringComparison.OrdinalIgnoreCase))
            {
                p.Emit("agy 7.0.0");
                p.ExitWith(0);
            }
            else
            {
                p.ExitWith(9);
            }

            return p;
        });
        using var config = new ConfigStore(Path.Combine(temp.Path, "client.json"));
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner,
            find: _ => null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]),
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null);
        var service = new CliPathService(config, registry, runner);

        await service.SetAsync("agy", exe);

        config.Current.AgentClis["antigravity"].Path.ShouldBe(exe);
        service.Clear("antigravity");
        config.Current.AgentClis.ContainsKey("antigravity").ShouldBeFalse();
    }

    private sealed class Runner(Func<ProcessSpec, FakeProcess> start) : IProcessRunner
    {
        public IAgentProcess Start(ProcessSpec spec) => start(spec);
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cb-cli-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }
}
