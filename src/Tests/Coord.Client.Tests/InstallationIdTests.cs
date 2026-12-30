using System.Web;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-4139: the client sends an id of its installation with each sign-in, so the board (CB-3759) gives a retry the agent of its
/// first approval and another computer of the same name an agent of its own. Real client.json files in a temporary folder.
/// </summary>
public sealed class InstallationIdTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cb4139-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string FileOf(string computer) => Path.Combine(_dir, computer, "client.json");

    /// <summary>A client that starts with this computer's client.json; the first one writes it as `connect` does.</summary>
    private ConfigStore Start(string computer)
    {
        var store = new ConfigStore(FileOf(computer));
        if (!store.Current.IsConfigured)
        {
            store.Update(c => (c.Server, c.Project, c.DeviceName) = ("https://board.test", "BIM", "same-name"));
        }

        return store;
    }

    private static SignInService SignIn(ConfigStore config, FakeServerApi api) =>
        new(api, config, CredentialVault.InMemory(), new FakeTimeProvider(HostHarness.Start));

    private static async Task<string?> InBrowserAsync(ConfigStore config, Guid? computer = null) =>
        HttpUtility.ParseQueryString((await SignIn(config, new FakeServerApi()).BeginBrowserAsync("BIM", "same-name", computer, default)).Url.Query)["installation"];

    private static async Task<string?> WithCodeAsync(ConfigStore config)
    {
        var api = new FakeServerApi();
        await SignIn(config, api).BeginDeviceAsync("BIM", "same-name", default);
        return api.DeviceAuthorizationRequests.Single().Form["installation"];
    }

    [Fact]
    public async Task Both_ways_send_the_same_id_also_after_a_restart_and_for_a_second_project()
    {
        using var config = Start("a");
        var id = await InBrowserAsync(config);
        id.ShouldNotBeNullOrWhiteSpace();
        id.Length.ShouldBeLessThanOrEqualTo(80);
        (await WithCodeAsync(config)).ShouldBe(id);
        (await InBrowserAsync(config, Guid.NewGuid())).ShouldBe(id, "a computer that signs in again");

        using var restarted = Start("a");
        (await WithCodeAsync(restarted)).ShouldBe(id);

        var second = new EnrolmentConfig { Server = "https://board.test", Project = "TWO" };
        restarted.Update(c => c.Projects.Add(second));
        (await InBrowserAsync(restarted.ForEnrolment(second.Key))).ShouldBe(id);
    }

    [Fact]
    public async Task The_first_sign_in_may_be_for_a_further_project_its_id_is_the_computers()
    {
        using var config = Start("a"); // connected before the client had such an id
        var second = new EnrolmentConfig { Server = "https://board.test", Project = "TWO" };
        config.Update(c => c.Projects.Add(second));

        var id = await WithCodeAsync(config.ForEnrolment(second.Key));

        id.ShouldNotBeNullOrWhiteSpace();
        config.Current.Installation.ShouldBe(id);
        using var restarted = Start("a");
        (await InBrowserAsync(restarted)).ShouldBe(id);
    }

    [Fact]
    public async Task Two_computers_send_different_ids()
    {
        using var a = Start("a");
        using var b = Start("b");
        (await WithCodeAsync(a)).ShouldNotBe(await WithCodeAsync(b));
    }

    [Fact]
    public async Task The_id_is_in_the_file_before_the_board_is_asked()
    {
        using var config = Start("a");
        config.Current.Installation.ShouldBeNull("a client that never signed in has none, so copies of its image get one each");
        File.ReadAllText(FileOf("a")).ShouldNotContain("installation");
        var api = new FakeServerApi { DeviceAuthorizationResponder = () => throw new HttpRequestException("the board went away") };

        await Should.ThrowAsync<HttpRequestException>(() => SignIn(config, api).BeginDeviceAsync("BIM", "same-name", default));

        using var restarted = Start("a");
        restarted.Current.Installation.ShouldNotBeNullOrWhiteSpace();
        (await WithCodeAsync(restarted)).ShouldBe(restarted.Current.Installation);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123456789012345678901")]
    public async Task An_id_the_board_could_not_keep_is_replaced_once(string written)
    {
        using var config = Start("a");
        config.Update(c => c.Installation = written);

        var id = await InBrowserAsync(config);

        id.ShouldNotBe(written);
        id!.Length.ShouldBe(32);
        (await WithCodeAsync(config)).ShouldBe(id);
    }
}
