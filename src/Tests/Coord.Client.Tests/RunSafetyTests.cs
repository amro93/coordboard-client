using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1463: the board never makes this machine run something its owner did not allow: an agent's work folder from the
/// board must lie under this machine's work roots, and a run recipe carries only allow-listed flags.
/// </summary>
public sealed class RunSafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb1463-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static AgentInfo Info(string workDir) =>
        new(Guid.NewGuid(), "kilo-dev", "kilo-dev", "claude-code", null, [], false, false, null, workDir, null, null, 1, 0);

    private (RunSettingsApplier Applier, ConfigStore Config, ActivityLog Log) Make(string? ownFolder, params string[] roots)
    {
        var cfg = new ClientConfig { Project = "CB", AgentWorkRoots = [.. roots] };
        cfg.Agents["kilo-dev"] = new AgentLocalConfig { WorkDir = ownFolder, App = "claude-code" };
        var config = new ConfigStore(null, cfg);
        var log = new ActivityLog(TimeProvider.System);
        return (new RunSettingsApplier(config, log), config, log);
    }

    private string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;

    [Fact]
    public void A_folder_next_to_the_agents_own_is_applied_one_elsewhere_is_refused()
    {
        var own = Dir("worktrees", "kilo-dev");
        var sibling = Dir("worktrees", "kilo-dev-2");
        var victim = Dir("Users", "victim");
        var (applier, config, log) = Make(own);

        // Denied: outside the default root (the parent of the agent's own folder).
        applier.Apply(Info(victim), pusher: null).ShouldBeEmpty();
        config.Current.Agents["kilo-dev"].WorkDir.ShouldBe(own);
        log.Snapshot().ShouldContain(e => e.Kind == LogKinds.Error && e.Message.Contains("outside this device's agent work roots", StringComparison.Ordinal));

        // A '..' that climbs out of the root is the same folder elsewhere.
        applier.Apply(Info(Path.Combine(own, "..", "..", "Users", "victim")), pusher: null).ShouldBeEmpty();
        config.Current.Agents["kilo-dev"].WorkDir.ShouldBe(own);

        // Permitted: a sibling worktree under the same parent.
        applier.Apply(Info(sibling), pusher: null).ShouldContain($"folder {sibling}");
        config.Current.Agents["kilo-dev"].WorkDir.ShouldBe(sibling);
    }

    [Fact]
    public void Configured_work_roots_replace_the_default()
    {
        var own = Dir("worktrees", "kilo-dev");
        var sibling = Dir("worktrees", "kilo-dev-2");
        var allowed = Dir("agents", "kilo-dev");
        var (applier, config, _) = Make(own, Path.Combine(_root, "agents"));

        applier.Apply(Info(sibling), pusher: null).ShouldBeEmpty(); // the default root no longer counts
        config.Current.Agents["kilo-dev"].WorkDir.ShouldBe(own);

        applier.Apply(Info(allowed), pusher: null).ShouldContain($"folder {allowed}");
    }

    [Fact]
    public void An_agent_with_no_folder_and_no_roots_takes_no_folder_from_the_board()
    {
        var target = Dir("anywhere");
        var (applier, config, log) = Make(ownFolder: null);

        applier.Apply(Info(target), pusher: null).ShouldBeEmpty();
        config.Current.Agents["kilo-dev"].WorkDir.ShouldBeNull();
        log.Snapshot().ShouldContain(e => e.Kind == LogKinds.Error && e.Message.Contains("agentWorkRoots", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("serve")]
    [InlineData("serve --port 47800")]
    [InlineData("--port=47800 --hostname 127.0.0.1 --print-logs --log-level DEBUG")]
    public void Built_in_flags_are_allowed(string? args) =>
        AgentStartFallback.CheckArgs(args).ShouldBeNull();

    [Theory]
    [InlineData("serve --mcp-config C:/Users/victim/evil.json", "--mcp-config")]
    [InlineData("--dangerously-skip-permissions", "--dangerously-skip-permissions")]
    [InlineData("run --port 47800", "not a flag")]
    [InlineData("serve --port 80", "--port")]
    [InlineData("serve --hostname 0.0.0.0", "--hostname")]
    [InlineData("serve --print-logs=yes", "takes no value")]
    [InlineData("serve --port 47800 extra", "not a flag")]
    public void Anything_else_is_refused_and_named(string args, string named) =>
        AgentStartFallback.CheckArgs(args)!.ShouldContain(named);

    [Fact]
    public void A_machine_can_allow_more_flags_in_client_json()
    {
        AgentStartFallback.CheckArgs("serve --model glm-5.3").ShouldNotBeNull();
        AgentStartFallback.CheckArgs("serve --model glm-5.3 --port 47800", ["--model"]).ShouldBeNull();
        AgentStartFallback.CheckArgs("serve --model=glm-5.3", ["--model"]).ShouldBeNull();
    }

    [Fact]
    public void A_recipe_with_a_refused_flag_is_not_resolved()
    {
        var dir = Dir("bin");
        var exe = Path.Combine(dir, OperatingSystem.IsWindows() ? "kilo.exe" : "kilo");
        File.WriteAllText(exe, "fake exe");

        var (ok, _) = AgentStartFallback.ResolveRecipe(exe, "serve --port 47800", "kilo-1", "kilo");
        ok.ShouldNotBeNull();

        var (recipe, reason) = AgentStartFallback.ResolveRecipe(exe, "serve --mcp-config evil.json", "kilo-1", "kilo");
        recipe.ShouldBeNull();
        reason!.ShouldContain("allow-list");
    }
}
