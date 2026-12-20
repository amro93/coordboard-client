using System.Text.Json.Nodes;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-2176: the client turns Kilo's auto-approve on in the session's kilo.json without overwriting explicit rules.</summary>
public sealed class KiloAutoApproveTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cb2176-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Ensure_adds_the_three_tool_allows_and_reports_the_change_once()
    {
        var path = Path.Combine(_dir, "kilo.json");

        KiloAutoApprove.Ensure(path, enabled: true).ShouldBeTrue();
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var tool in new[] { "edit", "bash", "webfetch" })
        {
            root["permission"]![tool]!.GetValue<string>().ShouldBe("allow");
        }

        KiloAutoApprove.IsOn(path).ShouldBeTrue();
        KiloAutoApprove.Ensure(path, enabled: true).ShouldBeFalse("nothing left to add");
    }

    [Fact]
    public void Ensure_keeps_an_explicit_deny_or_ask_and_the_board_permission()
    {
        var path = Path.Combine(_dir, "kilo.json");
        File.WriteAllText(path, """
            {"permission":{"edit":"deny","bash":{"git push*":"deny"},"coordboard_*":"allow"}}
            """);

        KiloAutoApprove.Ensure(path, enabled: true).ShouldBeTrue();

        var root = JsonNode.Parse(File.ReadAllText(path))!;
        root["permission"]!["edit"]!.GetValue<string>().ShouldBe("deny");
        root["permission"]!["bash"]!["git push*"]!.GetValue<string>().ShouldBe("deny");
        root["permission"]!["webfetch"]!.GetValue<string>().ShouldBe("allow");
        root["permission"]!["coordboard_*"]!.GetValue<string>().ShouldBe("allow");
        KiloAutoApprove.IsOn(path).ShouldBeFalse("an explicit deny keeps auto-approve off");
    }

    [Fact]
    public void Ensure_does_nothing_when_opt_out_and_IsOn_accepts_the_wildcard_allow()
    {
        var path = Path.Combine(_dir, "kilo.json");

        KiloAutoApprove.Ensure(path, enabled: false).ShouldBeFalse();
        File.Exists(path).ShouldBeFalse();

        File.WriteAllText(path, """{"permission":{"*":"allow"}}""");
        KiloAutoApprove.IsOn(path).ShouldBeTrue();
    }
}
