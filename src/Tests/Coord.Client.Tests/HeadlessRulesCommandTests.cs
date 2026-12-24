using Coordboard.Client;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;

namespace Coord.Client.Tests;

/// <summary>CB-2304 (review item 1): the sponsor's yes is typed in a terminal on this device, and it holds only for the list shown.</summary>
public sealed class HeadlessRulesCommandTests
{
    private static (ConfigStore Store, string Folder, string Root) Setup()
    {
        var root = Directory.CreateTempSubdirectory("hrules").FullName;
        var folder = Path.Combine(root, "repo");
        Directory.CreateDirectory(folder);
        var store = new ConfigStore(Path.Combine(root, "client.json"));
        store.Update(c => c.Agents["claude-ze-4"] = new AgentLocalConfig { WorkDir = folder, App = "claude-code" });
        return (store, folder, root);
    }

    [Fact]
    public async Task Approve_without_a_terminal_is_refused_and_writes_nothing()
    {
        var (store, folder, root) = Setup();
        try
        {
            var output = new StringWriter();
            var error = new StringWriter();

            (await HeadlessRulesCommand.ExecuteAsync(["approve"], store, output, error, inputRedirected: true, TextReader.Null)).ShouldBe(2);
            error.ToString().ShouldContain("needs a terminal");
            store.Current.HeadlessPermissionsApproved.ShouldBeFalse();
            File.Exists(Path.Combine(folder, ".claude", "settings.local.json")).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Approve_with_anything_but_yes_writes_nothing()
    {
        var (store, folder, root) = Setup();
        try
        {
            (await HeadlessRulesCommand.ExecuteAsync(["approve"], store, new StringWriter(), new StringWriter(), inputRedirected: false, new StringReader("no\n"))).ShouldBe(1);
            store.Current.HeadlessPermissionsApproved.ShouldBeFalse();
            File.Exists(Path.Combine(folder, ".claude", "settings.local.json")).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_typed_yes_writes_the_shown_rules_for_the_agents_here_and_holds_for_that_list()
    {
        var (store, folder, root) = Setup();
        try
        {
            (await HeadlessRulesCommand.ExecuteAsync(["approve"], store, new StringWriter(), new StringWriter(), inputRedirected: false, new StringReader("yes\n"))).ShouldBe(0);

            store.Current.HeadlessPermissionsApproved.ShouldBeTrue();
            HeadlessPermissions.IsApproved(store.Current).ShouldBeTrue();
            HeadlessPermissions.HasRules(folder).ShouldBeTrue();

            // An approval for an older list is not in force: the flag alone gives no rules.
            store.Update(c => c.HeadlessPermissionsListHash = "older-list");
            HeadlessPermissions.IsApproved(store.Current).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Revoke_stops_further_writes_and_lists_the_files_that_remain()
    {
        var (store, folder, root) = Setup();
        try
        {
            await HeadlessRulesCommand.ExecuteAsync(["approve"], store, new StringWriter(), new StringWriter(), inputRedirected: false, new StringReader("yes\n"));
            var output = new StringWriter();

            (await HeadlessRulesCommand.ExecuteAsync(["revoke"], store, output, new StringWriter(), inputRedirected: false, TextReader.Null)).ShouldBe(0);

            store.Current.HeadlessPermissionsApproved.ShouldBeFalse();
            HeadlessPermissions.IsApproved(store.Current).ShouldBeFalse();
            output.ToString().ShouldContain(Path.Combine(folder, ".claude", "settings.local.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
