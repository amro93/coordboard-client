using Coordboard.Client.Local;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2083: an attach refused for an agent this client has not loaded names the real reason.</summary>
public sealed class AttachRefusalTests
{
    private static readonly Guid Here = Guid.Parse("01a24aa4-3800-727a-95a2-fc370c29dc72");
    private static readonly Guid Elsewhere = Guid.Parse("01a21b3e-0000-7000-8000-000000000001");

    [Fact]
    public void Home_on_this_device_says_not_loaded_yet_and_retry()
    {
        var info = new AgentHomeInfo("cb-monitor", true, "agent", Here, "ZEPHYRUS-G16 (CB)");
        var text = AttachRefusal.Detail("cb-monitor", "CB", info, Here);
        text.ShouldContain("homed on this device");
        text.ShouldContain("retry");
        text.ShouldNotContain("not this device");
    }

    [Fact]
    public void Home_on_another_device_names_it()
    {
        var info = new AgentHomeInfo("cb-monitor", true, "agent", Elsewhere, "amro-G3-3590");
        AttachRefusal.Detail("cb-monitor", "CB", info, Here)
            .ShouldBe($"Agent 'cb-monitor' is homed on 'amro-G3-3590' ({Elsewhere}), not this device.");
    }

    [Fact]
    public void Missing_agent_and_missing_home_keep_their_messages()
    {
        AttachRefusal.Detail("ghost", "CB", new AgentHomeInfo("ghost", false, null, null, null), Here)
            .ShouldBe("Agent 'ghost' does not exist on project CB.");
        AttachRefusal.Detail("new-one", "CB", new AgentHomeInfo("new-one", true, "agent", null, null), Here)
            .ShouldContain("has no home device yet");
        // An unenrolled client (no device id) never claims the home is here.
        AttachRefusal.Detail("cb-monitor", "CB", new AgentHomeInfo("cb-monitor", true, "agent", Here, "ZEPHYRUS-G16 (CB)"), null)
            .ShouldContain("not this device");
    }
}
