namespace Coord.Client.Tests;

/// <summary>Throwaway (CB-3403): fails on Linux only. Never merged.</summary>
public sealed class ProbeCb3403Tests
{
    [Fact]
    public void Fails_on_Linux_only() => OperatingSystem.IsLinux().ShouldBeFalse();
}
