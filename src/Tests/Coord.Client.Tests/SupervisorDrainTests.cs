using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

public sealed class SupervisorDrainTests
{
    [Fact]
    public void Project_drain_affects_only_that_project_and_local_drain_affects_all()
    {
        var state = new SupervisorState();
        state.IsDraining("PROJ_A").ShouldBeFalse();
        state.IsDraining("PROJ_B").ShouldBeFalse();

        state.SetProjectDraining("PROJ_A", true);
        state.IsDraining("PROJ_A").ShouldBeTrue();
        state.IsDraining("PROJ_B").ShouldBeFalse();

        state.SetProjectDraining("PROJ_A", false);
        state.IsDraining("PROJ_A").ShouldBeFalse();

        state.LocalDraining = true;
        state.IsDraining("PROJ_A").ShouldBeTrue();
        state.IsDraining("PROJ_B").ShouldBeTrue();
        state.IsDraining().ShouldBeTrue();
    }

    [Fact]
    public void ServerApiException_recognises_409_conflict()
    {
        new ServerApiException(409, "supervisor_already_running").IsConflict.ShouldBeTrue();
        new ServerApiException(403, "forbidden").IsConflict.ShouldBeFalse();
    }
}
