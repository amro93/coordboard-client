using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-416: the local action log (client state db) the Agents drawer and the Audit page read.</summary>
public sealed class ConsoleActionLogTests
{
    [Fact]
    public void Actions_are_kept_per_agent_oldest_first_and_removed_with_the_project()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coord-actions-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            using var store = new AgentStateStore(Path.Combine(dir, AgentStateStore.FileName));
            var now = DateTimeOffset.UtcNow;
            store.AddAction("BIM", "dev-agent", now, "pause", "paused", true);
            store.AddAction("BIM", "dev-agent", now.AddSeconds(1), "fresh", "fresh session on the next wake", true);
            store.AddAction("BIM", "other", now, "wake", "Started", true);

            var mine = store.Actions("BIM", "dev-agent");
            mine.Select(a => a.Action).ShouldBe(["pause", "fresh"]);
            mine[0].Ok.ShouldBeTrue();
            store.Actions("BIM", "other").Single().Action.ShouldBe("wake");
            store.Actions("OTHER").ShouldBeEmpty();

            store.DeleteProject("BIM");
            store.Actions("BIM").ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void An_in_memory_store_keeps_them_for_the_tests()
    {
        using var store = AgentStateStore.InMemory();
        store.AddAction("BIM", "dev-agent", DateTimeOffset.UtcNow, "pause", "paused", true);
        store.Actions("BIM", "dev-agent").Single().Result.ShouldBe("paused");
        store.Actions("BIM").Single().Action.ShouldBe("pause");
    }
}