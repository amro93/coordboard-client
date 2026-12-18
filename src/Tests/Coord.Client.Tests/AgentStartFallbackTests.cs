using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-721: when the launcher gives up starting an agent, the board's run recipe is the fallback — but only
/// when it names the agent's own app CLI, exists on this device, and carries no shell characters. The recipe is
/// executed as an argument list, never through a shell.</summary>
public sealed class AgentStartFallbackTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FakeExe(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "fake exe");
        return path;
    }

    private static AgentState Agent(string runCommand = null!, string? runArgs = null) =>
        new("kilo-1") { RunCommand = runCommand, RunArgs = runArgs };

    [Fact]
    public void ResolveRecipe_returns_null_when_agent_has_no_recipe()
    {
        var (recipe, reason) = AgentStartFallback.ResolveRecipe(Agent(), "kilo");

        recipe.ShouldBeNull();
        reason!.ShouldContain("no run recipe");
    }

    [Fact]
    public void ResolveRecipe_returns_null_when_command_has_shell_characters()
    {
        var agent = Agent("kilo; echo pwned");

        var (recipe, reason) = AgentStartFallback.ResolveRecipe(agent, "kilo");

        recipe.ShouldBeNull();
        reason!.ShouldContain("shell");
    }

    [Fact]
    public void ResolveRecipe_returns_null_when_command_not_found()
    {
        var agent = Agent("kilo-definitely-not-installed");

        var (recipe, reason) = AgentStartFallback.ResolveRecipe(agent, "kilo");

        recipe.ShouldBeNull();
        reason!.ShouldContain("not installed");
    }

    [Fact]
    public void ResolveRecipe_returns_null_when_command_is_not_the_agent_app()
    {
        var dir = TempDir();
        var other = FakeExe(dir, "other");
        var agent = Agent(other);

        var (recipe, reason) = AgentStartFallback.ResolveRecipe(agent, "kilo");

        recipe.ShouldBeNull();
        reason!.ShouldContain("not the kilo CLI");
    }

    [Fact]
    public void ResolveRecipe_returns_exe_and_split_args_when_recipe_valid()
    {
        var dir = TempDir();
        var kilo = FakeExe(dir, "kilo");
        var agent = Agent(kilo, "serve --port 47800");

        var (recipe, reason) = AgentStartFallback.ResolveRecipe(agent, "kilo");

        reason.ShouldBeNull();
        recipe.ShouldNotBeNull();
        recipe.ExePath.ShouldBe(kilo);
        recipe.Args.ShouldBe(["serve", "--port", "47800"]);
    }

    [Fact]
    public void ResolveRecipe_overload_resolves_an_explicit_recipe()
    {
        var dir = TempDir();
        var kilo = FakeExe(dir, "kilo");

        var (recipe, reason) = AgentStartFallback.ResolveRecipe(kilo, "serve --port 47800", "kilo-1", "kilo");

        reason.ShouldBeNull();
        recipe.ShouldNotBeNull();
        recipe.ExePath.ShouldBe(kilo);
        recipe.Args.ShouldBe(["serve", "--port", "47800"]);
    }

    [Fact]
    public void ResolveRecipe_overload_rejects_shell_characters_and_a_foreign_cli()
    {
        var (recipe, reason) = AgentStartFallback.ResolveRecipe("kilo; rm -rf /", null, "kilo-1", "kilo");
        recipe.ShouldBeNull();
        reason!.ShouldContain("shell");

        var dir = TempDir();
        var other = FakeExe(dir, "other");
        var (recipe2, reason2) = AgentStartFallback.ResolveRecipe(other, null, "kilo-1", "kilo");
        recipe2.ShouldBeNull();
        reason2!.ShouldContain("not the kilo CLI");
    }

    [Fact]
    public void SplitArgs_groups_quoted_args_and_keeps_shell_characters_inside_one_arg()
    {
        AgentStartFallback.SplitArgs("--dir \"C:\\My Folder\" --message \"a;b\" --port 47800")
            .ShouldBe(["--dir", @"C:\My Folder", "--message", "a;b", "--port", "47800"]);
    }

    [Fact]
    public void SplitArgs_returns_empty_for_blank()
    {
        AgentStartFallback.SplitArgs(null).ShouldBeEmpty();
        AgentStartFallback.SplitArgs("").ShouldBeEmpty();
        AgentStartFallback.SplitArgs("   ").ShouldBeEmpty();
    }
}
