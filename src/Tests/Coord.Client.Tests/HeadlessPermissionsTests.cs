using System.Text.Json.Nodes;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>CB-2304: a headless Claude agent gets its command rules only after the sponsor's one approval.</summary>
public sealed class HeadlessPermissionsTests
{
    [Fact]
    public void Merge_keeps_other_rules_and_adds_the_git_push_deny()
    {
        var merged = JsonNode.Parse(HeadlessPermissions.Merge(
            """{"model":"opus","permissions":{"allow":["Bash(npm:*)"],"deny":["mcp__board"]}}""",
            ["Read", "Bash(git:*)"],
            HeadlessPermissions.DenyRules))!;

        merged["model"]!.GetValue<string>().ShouldBe("opus");
        merged["permissions"]!["allow"]!.AsArray().Select(n => n!.GetValue<string>())
            .ShouldBe(["Bash(npm:*)", "Read", "Bash(git:*)"]);
        merged["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>())
            .ShouldBe(["mcp__board", "Bash(git push:*)", "PowerShell(git push:*)"]);
    }

    [Fact]
    public void Merge_is_idempotent_and_never_removes_a_deny_rule()
    {
        var once = HeadlessPermissions.Merge(null, ["Read"], HeadlessPermissions.DenyRules);
        HeadlessPermissions.Merge(once, ["Read"], HeadlessPermissions.DenyRules).ShouldBe(once);
    }

    [Fact]
    public void The_approval_is_off_by_default_and_survives_a_copy_of_the_config()
    {
        new ClientConfig().HeadlessPermissionsApproved.ShouldBeFalse();
        new ClientConfig { HeadlessPermissionsApproved = true }.Clone().HeadlessPermissionsApproved.ShouldBeTrue();
    }

    [Fact]
    public void Apply_without_the_sponsor_approval_writes_nothing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cb2304-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            HeadlessPermissions.Apply(folder, ["Read"], sponsorApproved: false).ShouldBe(HeadlessPermissionResult.Refused);
            File.Exists(Path.Combine(folder, ".claude", "settings.local.json")).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Apply_with_the_approval_writes_the_rules_into_the_agent_folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cb2304-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            HeadlessPermissions.Apply(folder, ["Read"], sponsorApproved: true).ShouldBe(HeadlessPermissionResult.Written);
            var written = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, ".claude", "settings.local.json")))!;
            written["permissions"]!["allow"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldContain("Read");
            written["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldContain("Bash(git push:*)");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
