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

    [Theory]
    [InlineData("2.1.120", "2.1.332")]
    [InlineData("0.179.0", "1.2.0")]
    public async Task CB3279_the_newest_detected_install_is_used(string older, string newer)
    {
        using var scope = CommandResolver.Isolate();
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit(spec.FileName == "/newer/claude" ? newer : older);
            p.ExitWith(0);
            return p;
        });
        var registry = new AgentCliRegistry([new ClaudeCodeCli()], runner, _ => null, installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>(
            [new("/older/claude", "npm global"), new("/newer/claude", "desktop app")]));

        var status = (await registry.CheckAllAsync()).Single(s => s.Name == "claude-code");

        (status.Path, status.Version).ShouldBe(("/newer/claude", newer));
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
    public async Task CB3387_saving_or_clearing_one_path_keeps_the_other_apps_and_checks_all_of_them_again()
    {
        // The test of CB-3387 found it: with two apps here, one saved path made the list say "not found" for the other.
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var exe = Path.Combine(temp.Path, "claude.exe");
        await File.WriteAllTextAsync(exe, "");
        var starts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var runner = new Runner(spec =>
        {
            starts.Enqueue(spec.FileName);
            var p = new FakeProcess(spec);
            p.Emit("2.6.7");
            p.ExitWith(0);
            return p;
        });
        using var config = new ConfigStore(Path.Combine(temp.Path, "client.json"));
        var registry = new AgentCliRegistry([new ClaudeCodeCli(), new OpenCodeCli()], runner, name => "/usr/local/bin/" + name,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));
        var service = new CliPathService(config, registry);
        CliStatus Of(string name) => registry.Statuses.Single(s => s.Name == name);
        int OpenCodeStarts() => starts.Count(f => f == "/usr/local/bin/opencode");
        await registry.EnsureCheckedAsync();
        OpenCodeStarts().ShouldBe(1);

        await service.SetAsync("claude-code", exe);

        registry.Statuses.Select(s => (s.Name, s.Available)).ShouldBe([("claude-code", true), ("opencode", true)], "no app is missing while all are checked again");
        await HostHarness.Eventually(() => OpenCodeStarts() == 2); // nobody asked for it
        await registry.EnsureCheckedAsync();
        (Of("claude-code").Path, Of("claude-code").Source).ShouldBe((exe, "setting"));

        service.Clear("claude-code");

        registry.Statuses.Count.ShouldBe(2);
        await HostHarness.Eventually(() => Of("claude-code").Source == "PATH" && OpenCodeStarts() == 3);
        Of("opencode").Available.ShouldBeTrue();
    }

    [Fact]
    public async Task CB3387_a_check_that_was_running_when_a_path_changed_does_not_have_the_last_word()
    {
        using var scope = CommandResolver.Isolate();
        FakeProcess? old = null;
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            if (spec.FileName == "/old/opencode" && old is null)
            {
                old = p; // answers later
                return p;
            }

            p.Emit("2.6.7");
            p.ExitWith(0);
            return p;
        });
        string? setting = null;
        var registry = new AgentCliRegistry([new OpenCodeCli()], runner, _ => "/old/opencode", configuredPath: _ => setting,
            installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));
        var first = registry.EnsureCheckedAsync();
        await HostHarness.Eventually(() => old is not null);

        setting = "/new/opencode";
        registry.Invalidate();
        var again = registry.EnsureCheckedAsync();
        await Task.Delay(100); // time for a check that would not wait for the old one
        old!.Emit("1.0.0");
        old.ExitWith(0);
        await first;
        await again;

        registry.Statuses.Single().Path.ShouldBe("/new/opencode");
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

    /// <summary>Claude Code in a detected folder (not on PATH) and OpenCode, with a client.json; every file that is there runs.</summary>
    private static (AgentCliRegistry Clis, CliPathService Paths, ConfigStore Config, string Detected) TwoApps(TempDir temp, Func<string, bool>? fails = null)
    {
        var detected = Path.Combine(temp.Path, "detected-claude");
        File.WriteAllText(detected, "");
        var config = new ConfigStore(Path.Combine(temp.Path, "client.json"));
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit("2.6.7");
            p.ExitWith(fails?.Invoke(spec.FileName) == true ? 7 : 0);
            return p;
        });
        var clis = new AgentCliRegistry([new ClaudeCodeCli(), new OpenCodeCli()], runner,
            find: command => command == "opencode" ? "/usr/local/bin/opencode" : null,
            configuredPath: name => config.Current.AgentClis.TryGetValue(name, out var p) ? p.Path : null,
            installs: (cli, _) => Task.FromResult<IReadOnlyList<CliInstall>>(cli.Name == "claude-code" && File.Exists(detected) ? [new(detected, "~/.local/bin")] : []),
            recipeInstalls: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));
        return (clis, new CliPathService(config, clis), config, detected);
    }

    private static CliStatus Of(AgentCliRegistry clis, string name) => clis.Statuses.Single(s => s.Name == name);

    [Fact]
    public async Task CB3177_a_saved_path_keeps_every_app_and_its_installs()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var (clis, paths, config, detected) = TwoApps(temp);
        using var _ = config;
        await clis.RecheckAsync();
        var own = Path.Combine(temp.Path, "own-claude");
        await File.WriteAllTextAsync(own, "");

        await paths.SetAsync("claude-code", own);

        // At once, while the new check may still run, and also when it has ended.
        Check();
        await clis.Settled;
        Check();

        void Check()
        {
            clis.Statuses.ShouldAllBe(s => s.Available);
            Of(clis, "claude-code").Candidates!.Select(c => (c.Path, c.InUse)).ShouldBe([(own, true), (detected, false)]);
            Of(clis, "opencode").Candidates!.Single().Path.ShouldBe("/usr/local/bin/opencode");
        }
    }

    [Fact]
    public async Task CB3177_an_app_only_in_a_detected_folder_is_still_found_after_its_path_is_cleared()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var (clis, paths, config, detected) = TwoApps(temp);
        using var _ = config;
        var own = Path.Combine(temp.Path, "own-claude");
        await File.WriteAllTextAsync(own, "");
        await paths.SetAsync("claude-code", own);
        await clis.RecheckAsync();

        paths.Clear("claude-code");

        CommandResolver.TryFind("claude").ShouldNotBeNull("a run that starts before the check has ended finds it too");
        await clis.Settled;
        (Of(clis, "claude-code").Path, Of(clis, "claude-code").Source).ShouldBe((detected, "detected at ~/.local/bin"));
        CommandResolver.TryFind("claude").ShouldBe(detected);
    }

    [Fact]
    public async Task CB3177_a_second_check_does_not_take_its_own_last_choice_for_PATH()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var older = Path.Combine(temp.Path, "older");
        await File.WriteAllTextAsync(older, "");
        List<CliInstall> installs = [new(older, "npm global")];
        var cli = new FakeAgentCli("cb3177-not-on-path");
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit(spec.FileName == older ? "1.0.0" : "2.0.0");
            p.ExitWith(0);
            return p;
        });
        var clis = new AgentCliRegistry([cli], runner, installs: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([.. installs]),
            recipeInstalls: (_, _) => Task.FromResult<IReadOnlyList<CliInstall>>([]));
        await clis.CheckAllAsync();
        CommandResolver.TryFind(cli.Command).ShouldBe(older);

        await clis.CheckAllAsync();
        clis.Statuses.Single().Source.ShouldBe("detected at npm global");

        installs.Add(new("/newer/tool", "desktop app"));
        await clis.CheckAllAsync();
        clis.Statuses.Single().Path.ShouldBe("/newer/tool", "a newer install is taken");
    }

    [Fact]
    public async Task CB3177_a_path_that_is_refused_leaves_the_list_as_it_was()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var bad = Path.Combine(temp.Path, "bad");
        await File.WriteAllTextAsync(bad, "");
        var (clis, paths, config, detected) = TwoApps(temp, fails: path => path == bad);
        using var _ = config;
        await clis.RecheckAsync();

        await Should.ThrowAsync<InvalidOperationException>(() => paths.SetAsync("claude-code", bad));

        (Of(clis, "claude-code").Available, Of(clis, "claude-code").Path).ShouldBe((true, detected));
    }

    [Fact]
    public async Task CB3177_a_path_changed_in_the_file_is_followed_and_any_other_change_starts_no_check()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var (clis, _, config, _) = TwoApps(temp);
        using var __ = config;
        await clis.RecheckAsync();
        var own = Path.Combine(temp.Path, "own-claude");
        await File.WriteAllTextAsync(own, "");

        config.Update(c => c.MaxRunMinutes = 17);
        clis.FollowSettings().ShouldBeFalse();
        config.Update(c => c.AgentClis["claude-code"] = new AgentCliPath { Path = own });
        clis.FollowSettings().ShouldBeTrue();

        await clis.Settled;
        (Of(clis, "claude-code").Path, Of(clis, "claude-code").Source).ShouldBe((own, "setting"));
        CommandResolver.TryFind("claude").ShouldBe(own);
        clis.FollowSettings().ShouldBeFalse();
    }

    [Fact]
    public async Task CB3177_the_clients_own_change_of_a_path_is_not_followed_a_second_time()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var (clis, paths, config, _) = TwoApps(temp);
        using var __ = config;
        var followed = 0;
        config.Changed += _ => followed += clis.FollowSettings() ? 1 : 0;
        var own = Path.Combine(temp.Path, "own-claude");
        await File.WriteAllTextAsync(own, "");

        await paths.SetAsync("claude-code", own);
        paths.Clear("claude-code");

        followed.ShouldBe(0);
    }

    [Fact]
    public async Task CB3177_an_app_put_in_a_known_folder_by_hand_is_found_by_the_recheck()
    {
        using var scope = CommandResolver.Isolate();
        using var temp = new TempDir();
        var (clis, _, config, detected) = TwoApps(temp);
        using var __ = config;
        File.Delete(detected);
        await clis.RecheckAsync();
        Of(clis, "claude-code").Available.ShouldBeFalse();

        await File.WriteAllTextAsync(detected, "");
        (await clis.CheckNowAsync("claude"))!.Path.ShouldBe(detected);
        await clis.RecheckAsync();

        Of(clis, "claude-code").Available.ShouldBeTrue();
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
