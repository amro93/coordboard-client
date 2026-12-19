using Coordboard.Client;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-1445: `coordboard-client --version` prints the build's version and exits without starting the client.</summary>
public sealed class VersionCommandTests
{
    [Fact]
    public void Version_flag_is_recognised_only_alone()
    {
        VersionCommand.IsVersionRequest(["--version"]).ShouldBeTrue();
        VersionCommand.IsVersionRequest(["-v"]).ShouldBeTrue();
        VersionCommand.IsVersionRequest(["version"]).ShouldBeTrue(); // CB-2083
        VersionCommand.IsVersionRequest([]).ShouldBeFalse();
        VersionCommand.IsVersionRequest(["serve"]).ShouldBeFalse();
        VersionCommand.IsVersionRequest(["--config", "client.json"]).ShouldBeFalse();
        VersionCommand.IsVersionRequest(["--version", "--config", "client.json"]).ShouldBeFalse();
    }

    [Fact]
    public void Version_text_prints_one_line_and_exits_zero()
    {
        using var output = new StringWriter();
        VersionCommand.Execute(output).ShouldBe(0);
        var text = output.ToString().TrimEnd('\r', '\n');
        text.ShouldBe(VersionCommand.Text());
        text.ShouldNotBeNullOrWhiteSpace();
        text.ShouldNotContain("\n");
        text.ShouldNotContain("\r");
    }
}
