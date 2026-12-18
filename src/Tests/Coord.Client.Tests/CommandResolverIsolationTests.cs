using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1318: CommandResolver.Isolate gives one async flow its own configured paths, so a test that asserts the resolver
/// isn't broken by another test class's registry seeding or clearing the process-wide ones in parallel.
/// </summary>
public sealed class CommandResolverIsolationTests
{
    private static string TempExe()
    {
        var path = Path.Combine(Path.GetTempPath(), "cb1318-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllText(path, "");
        return path;
    }

    [Fact]
    public async Task A_scope_keeps_its_own_paths_and_never_sees_a_clear_from_outside()
    {
        var command = "cb1318-" + Guid.NewGuid().ToString("N");
        var inside = TempExe();
        var outside = TempExe();
        try
        {
            CommandResolver.SetConfigured(command, outside);
            using (CommandResolver.Isolate())
            {
                CommandResolver.TryFind(command).ShouldBeNull(); // a scope starts empty
                CommandResolver.SetConfigured(command, inside);

                // Work started inside (an await, a Task.Run) inherits the scope.
                (await Task.Run(() => CommandResolver.TryFind(command)).ConfigureAwait(true)).ShouldBe(inside);
                CommandResolver.TryFind(command).ShouldBe(inside);
            }

            CommandResolver.TryFind(command).ShouldBe(outside); // the process-wide entry is untouched
        }
        finally
        {
            CommandResolver.SetConfigured(command, null);
            File.Delete(inside);
            File.Delete(outside);
        }
    }

    [Fact]
    public void A_clear_outside_the_scope_does_not_reach_inside()
    {
        var command = "cb1318-" + Guid.NewGuid().ToString("N");
        var inside = TempExe();
        try
        {
            using var scope = CommandResolver.Isolate();
            CommandResolver.SetConfigured(command, inside);
            var cleared = new Thread(() => CommandResolver.SetConfigured(command, null)); // a thread with no scope
            cleared.UnsafeStart();
            cleared.Join();
            CommandResolver.TryFind(command).ShouldBe(inside);
        }
        finally
        {
            File.Delete(inside);
        }
    }

    [Fact]
    public void A_nested_scope_restores_the_outer_one()
    {
        var command = "cb1318-" + Guid.NewGuid().ToString("N");
        var outer = TempExe();
        var inner = TempExe();
        try
        {
            using var scope = CommandResolver.Isolate();
            CommandResolver.SetConfigured(command, outer);
            using (CommandResolver.Isolate())
            {
                CommandResolver.SetConfigured(command, inner);
                CommandResolver.TryFind(command).ShouldBe(inner);
            }

            CommandResolver.TryFind(command).ShouldBe(outer);
        }
        finally
        {
            File.Delete(outer);
            File.Delete(inner);
        }
    }
}
