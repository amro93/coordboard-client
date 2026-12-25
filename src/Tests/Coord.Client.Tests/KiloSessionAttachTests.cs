using Coordboard.Client;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-1584: <c>kilo-session &lt;agent&gt; --attach</c> finds the session's port on its own.</summary>
public sealed class KiloSessionAttachTests
{
    [Theory]
    [InlineData(new[] { "kilo-dev", "--attach" }, 47800, 47800, null)]
    [InlineData(new[] { "kilo-dev", "--attach", "--session", "ses_1" }, 47800, 47800, null)]
    [InlineData(new[] { "kilo-dev", "--attach", "47812" }, 47800, 47812, null)]
    [InlineData(new[] { "kilo-dev", "--attach", "47812" }, null, 47812, null)]
    [InlineData(new[] { "kilo-dev", "--attach", "--session=ses_1" }, 47800, 47800, null)]
    [InlineData(new[] { "kilo-dev", "--attach", "80" }, 47800, 0, "--attach port must be 1024-65535")]
    [InlineData(new[] { "kilo-dev", "--attach", "next" }, 47800, 0, "--attach port must be 1024-65535")]
    [InlineData(new[] { "kilo-dev", "--attach" }, null, 0, "no Kilo session is registered for kilo-dev: start one with `coordboard-client kilo-session kilo-dev --start`")]
    public void The_port_is_the_one_given_else_the_registered_one(string[] args, int? registered, int port, string? error)
    {
        var (p, e) = KiloSessionCommand.AttachPort(args, registered, "kilo-dev");
        e.ShouldBe(error);
        if (error is null)
        {
            p.ShouldBe(port);
        }
    }

    [Theory]
    [InlineData(new[] { "kilo-dev", "--attach", "--session", "ses_1" }, "ses_1")]
    [InlineData(new[] { "kilo-dev", "--attach", "47800", "--session=ses_1" }, "ses_1")]
    [InlineData(new[] { "kilo-dev", "--attach", "47800" }, null)]
    public void The_conversation_is_read_as_two_words_or_as_one(string[] args, string? session) =>
        KiloSessionCommand.Option(args, "--session").ShouldBe(session);
}
