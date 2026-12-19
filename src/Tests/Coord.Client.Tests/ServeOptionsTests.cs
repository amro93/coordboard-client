using Coordboard.Client;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2083: serve accepts only --config and --port; any other argument is refused instead of starting a client.</summary>
public sealed class ServeOptionsTests
{
    [Fact]
    public void Known_options_and_their_values_pass()
    {
        ServeOptions.FirstUnknown([]).ShouldBeNull();
        ServeOptions.FirstUnknown(["--config", "client.json"]).ShouldBeNull();
        ServeOptions.FirstUnknown(["--port", "7790"]).ShouldBeNull();
        ServeOptions.FirstUnknown(["--config", "client.json", "--port", "7790"]).ShouldBeNull();
        // A value that looks like an option belongs to the option before it.
        ServeOptions.FirstUnknown(["--config", "--odd-name.json"]).ShouldBeNull();
        // A missing value is PortOption's error, not an unknown option.
        ServeOptions.FirstUnknown(["--port"]).ShouldBeNull();
    }

    [Fact]
    public void Unknown_options_are_named()
    {
        ServeOptions.FirstUnknown(["--bogus"]).ShouldBe("--bogus");
        ServeOptions.FirstUnknown(["--config", "client.json", "--bogus"]).ShouldBe("--bogus");
        ServeOptions.FirstUnknown(["--version", "--config", "client.json"]).ShouldBe("--version");
        ServeOptions.FirstUnknown(["-x"]).ShouldBe("-x");
        ServeOptions.FirstUnknown(["stray"]).ShouldBe("stray");
    }
}
