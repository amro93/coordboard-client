using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Local;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1568: an enrolment refusal names the project and tenant the person asked for, separates a typo, a wrong tenant
/// and missing access, and offers the projects that sign-in can open (never one it cannot). A malformed key is refused
/// before the browser sign-in.
/// </summary>
public sealed class EnrolRecoveryTests
{
    private static readonly Uri Server = new("https://board.test");

    private static string Jwt(string tenant)
    {
        var head = Base64Url.Encode("""{"alg":"none","typ":"JWT"}""");
        var body = Base64Url.Encode($$"""{"sub":"u1","tenant":"{{tenant}}"}""");
        return $"{head}.{body}.sig";
    }

    [Theory]
    [InlineData("BIM", "BIM")]
    [InlineData(" bim ", "BIM")]
    [InlineData("cb2", "CB2")]
    [InlineData("A1", "A1")]
    [InlineData("ABCDEFGHIJ", "ABCDEFGHIJ")]
    public void Valid_project_keys_are_trimmed_and_uppercased(string raw, string normalized)
    {
        ProjectKey.Problem(raw).ShouldBeNull();
        ProjectKey.Normalize(raw).ShouldBe(normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("A")]
    [InlineData("ABCDEFGHIJK")]
    [InlineData("EXP-ENS")]
    [InlineData("EXP ENS")]
    [InlineData("EXP_NS")]
    public void Invalid_project_keys_are_refused_with_the_format_rule(string raw)
    {
        var problem = ProjectKey.Problem(raw);

        problem.ShouldNotBeNull();
        problem!.ShouldContain("2-10 letters or digits");
    }

    [Fact]
    public void ProjectsApi_refuses_a_bad_key_before_the_sign_in_and_stores_a_good_one_uppercased()
    {
        var store = new ConfigStore(null, new ClientConfig());

        var refused = ProjectsApi.Add(store, "https://board.test", "EXP-ENS", "root", null);
        refused.ShouldNotBeNull();
        refused!.ShouldContain("2-10 letters or digits");
        store.Current.IsConfigured.ShouldBeFalse();

        ProjectsApi.Add(store, "https://board.test", "bim", "root", null).ShouldBeNull();
        store.Current.Project.ShouldBe("BIM");
        store.Current.Tenant.ShouldBe("root");
    }

    [Fact]
    public async Task Sign_in_refuses_a_malformed_saved_project_key_before_opening_the_browser()
    {
        var api = new FakeServerApi();
        var config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "EXP-ENS", Tenant = "root" });
        var signIn = new SignInService(api, config, CredentialVault.InMemory(), new FakeTimeProvider(HostHarness.Start));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => signIn.BeginBrowserAsync(config.Current.Project, null, null, default));

        error.Message.ShouldContain("2-10 letters or digits");
    }

    [Fact]
    public async Task Sign_in_pins_the_configured_tenant_in_the_authorize_request()
    {
        var api = new FakeServerApi();
        var config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", Tenant = "acme" });
        var signIn = new SignInService(api, config, CredentialVault.InMemory(), new FakeTimeProvider(HostHarness.Start));

        var url = (await signIn.BeginBrowserAsync(config.Current.Project, null, null, default)).Url;

        System.Web.HttpUtility.ParseQueryString(url.Query)["tenant"].ShouldBe("acme");
    }

    [Fact]
    public void The_signed_in_tenant_is_read_from_the_access_token_claims()
    {
        EnrolRecovery.TokenTenant(Jwt("acme")).ShouldBe("acme");
        EnrolRecovery.TokenTenant("not-a-jwt").ShouldBeNull();
        EnrolRecovery.TokenTenant(null).ShouldBeNull();
    }

    [Fact]
    public void A_typo_failure_names_the_entered_key_and_tenant_and_suggests_the_close_project()
    {
        var cfg = new ClientConfig { Server = Server.ToString(), Project = "EXPNS", Tenant = "root" };
        var accessible = new[] { new AccessibleProject("EXPENS", "Expenses"), new AccessibleProject("BIM", "Bim") };

        var d = EnrolRecovery.Diagnose(cfg, "POST ... 403: project EXPNS was not found, or you have no access to it", "root", accessible);

        d.SuggestedProject.ShouldBe("EXPENS");
        d.Causes.ShouldContain(c => c.Contains("looks like a spelling mistake", StringComparison.OrdinalIgnoreCase) && c.Contains("EXPENS"));
        d.Steps.ShouldContain(s => s.Contains("Check the spelling") && s.Contains("--project EXPENS"));
        d.Steps.ShouldContain(s => s.Contains("ask a project admin", StringComparison.OrdinalIgnoreCase));

        var html = EnrolRecovery.Render(cfg, EnrolRecovery.EnrolTitle, "POST ... 403: project EXPNS was not found, or you have no access to it",
            "root", accessible, intro: "The sign-in completed.");
        html.ShouldContain("EXPNS");
        html.ShouldContain("root");
        html.ShouldContain("EXPENS");
        html.ShouldContain("Check the spelling");
        html.ShouldContain("Back to the client");
    }

    [Fact]
    public void A_wrong_tenant_is_named_and_told_apart_from_a_missing_project()
    {
        var cfg = new ClientConfig { Server = Server.ToString(), Project = "EXPENS", Tenant = "root" };

        var d = EnrolRecovery.Diagnose(cfg, "403: project EXPENS was not found, or you have no access to it", "acme", []);

        d.TenantMismatch.ShouldBe("acme");
        d.Causes.ShouldContain(c => c.Contains("signed in to organisation", StringComparison.OrdinalIgnoreCase) && c.Contains("acme") && c.Contains("root"));
        d.Steps.ShouldContain(s => s.Contains("--tenant acme") || s.Contains("Sign in to \"root\""));
    }

    [Fact]
    public void A_no_access_failure_asks_an_admin_and_lists_only_the_projects_that_sign_in_can_open()
    {
        var cfg = new ClientConfig { Server = Server.ToString(), Project = "OPS", Tenant = "root" };
        var accessible = new[] { new AccessibleProject("BIM", "Bim") };

        var d = EnrolRecovery.Diagnose(cfg, "403: project OPS was not found, or you have no access to it", "root", accessible);

        d.SuggestedProject.ShouldBeNull();
        d.Causes.ShouldContain(c => c.Contains("ask a project admin", StringComparison.OrdinalIgnoreCase) || c.Contains("may not have access", StringComparison.OrdinalIgnoreCase));
        d.Steps.ShouldContain(s => s.Contains("ask a project admin", StringComparison.OrdinalIgnoreCase));
        d.Accessible.Select(p => p.Key).ShouldBe(["BIM"]);

        var html = EnrolRecovery.Render(cfg, EnrolRecovery.EnrolTitle, "403: project OPS was not found, or you have no access to it",
            "root", accessible);
        html.ShouldContain("Projects this sign-in can access");
        html.ShouldContain("BIM");
        html.ShouldNotContain("does not exist");
    }

    [Fact]
    public void An_invalid_saved_key_shows_the_format_guidance()
    {
        var cfg = new ClientConfig { Server = Server.ToString(), Project = "EXP-ENS", Tenant = "root" };

        var d = EnrolRecovery.Diagnose(cfg, "is not a valid project key", null, null);

        d.InvalidFormat.ShouldBeTrue();
        d.Causes.ShouldContain(c => c.Contains("not in the format", StringComparison.OrdinalIgnoreCase) && c.Contains("2-10 letters or digits"));
        d.Steps.ShouldContain(s => s.Contains("Fix the project key"));
    }

    [Fact]
    public void The_plain_text_summary_carries_the_same_guidance_for_the_console_enrol_action()
    {
        var cfg = new ClientConfig { Server = Server.ToString(), Project = "EXPNS", Tenant = "root" };

        var text = EnrolRecovery.Summary(cfg, "403: project EXPNS was not found, or you have no access to it", "root",
            [new AccessibleProject("EXPENS", "Expenses")]);

        text.ShouldContain("Project \"EXPNS\" in organisation \"root\"");
        text.ShouldContain("Likely causes:");
        text.ShouldContain("EXPENS");
        text.ShouldContain("Next steps:");
        text.ShouldContain("Projects this sign-in can access: EXPENS");
        text.ShouldContain("coordboard-client connect --server https://board.test/ --project EXPENS --tenant root");
    }

    [Fact]
    public void A_wrong_key_summary_gives_a_concrete_reconnect_command_for_each_accessible_project()
    {
        var cfg = new ClientConfig { Server = "https://api.coordboard.com", Project = "EXPNS", Tenant = "root" };
        var accessible = new[] { new AccessibleProject("QA1726", "QA 1726"), new AccessibleProject("CB", "Coordboard") };

        var text = EnrolRecovery.Summary(cfg, "403: project EXPNS was not found, or you have no access to it", "root", accessible);

        text.ShouldContain("Project \"EXPNS\" in organisation \"root\"");
        text.ShouldContain("Projects this sign-in can access: QA1726, CB");
        text.ShouldContain("coordboard-client connect --server https://api.coordboard.com --project QA1726 --tenant root");
        text.ShouldContain("coordboard-client connect --server https://api.coordboard.com --project CB --tenant root");
    }

    [Fact]
    public async Task The_callback_shows_the_recovery_page_when_enrolment_is_refused_and_lists_accessible_projects()
    {
        var api = new FakeServerApi
        {
            TokenResponder = _ => new OidcTokenResponse(Jwt("root"), 300, "refresh-1", null),
            EnrollFailure = new ServerApiException(403, "POST /api/v1/coord/projects/EXPNS/devices/enroll → 403: project EXPNS was not found, or you have no access to it"),
            AccessibleProjects = [new AccessibleProject("EXPENS", "Expenses"), new AccessibleProject("BIM", "Bim")],
        };
        var store = CredentialVault.InMemory();
        var config = new ConfigStore(null, new ClientConfig { Server = Server.ToString(), Project = "EXPNS", Tenant = "root" });
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = config,
            CredentialStore = store,
            ServerApi = api,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            CliFind = _ => null,
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<Coordboard.Client.Agents.CliInstall>>([]),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            Browser = new FakeBrowser(),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        var url = await OpenPageAsync(app);
        var state = System.Web.HttpUtility.ParseQueryString(url.Query)["state"]!;

        using var res = await client.GetAsync($"/callback?code=the-code&state={Uri.EscapeDataString(state)}");

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await res.Content.ReadAsStringAsync();
        html.ShouldContain("Device enrolment failed");
        html.ShouldContain("EXPNS");
        html.ShouldContain("root");
        html.ShouldContain("EXPENS");
        html.ShouldContain("Check the spelling");
        html.ShouldContain("Projects this sign-in can access");
        html.ShouldContain("BIM");
        config.Current.DeviceId.ShouldBeNull("nothing was enrolled");
        api.AccessibleProjectsCalls.ShouldBe(1);
    }

    [Fact]
    public async Task The_callback_shows_the_recovery_page_for_a_wrong_tenant()
    {
        var api = new FakeServerApi
        {
            TokenResponder = _ => new OidcTokenResponse(Jwt("acme"), 300, "refresh-1", null),
            EnrollFailure = new ServerApiException(403, "POST /api/v1/coord/projects/EXPENS/devices/enroll → 403: project EXPENS was not found, or you have no access to it"),
            AccessibleProjects = [],
        };
        var store = CredentialVault.InMemory();
        var config = new ConfigStore(null, new ClientConfig { Server = Server.ToString(), Project = "EXPENS", Tenant = "root" });
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = config,
            CredentialStore = store,
            ServerApi = api,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            CliFind = _ => null,
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<Coordboard.Client.Agents.CliInstall>>([]),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            Browser = new FakeBrowser(),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        var url = await OpenPageAsync(app);
        var state = System.Web.HttpUtility.ParseQueryString(url.Query)["state"]!;

        using var res = await client.GetAsync($"/callback?code=the-code&state={Uri.EscapeDataString(state)}");

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await res.Content.ReadAsStringAsync();
        html.ShouldContain("Device enrolment failed");
        html.ShouldContain("You are signed in to organisation");
        html.ShouldContain("acme");
        html.ShouldContain("root");
    }

    [Fact]
    public async Task A_valid_key_and_tenant_still_enrols_after_the_callback()
    {
        var api = new FakeServerApi
        {
            TokenResponder = _ => new OidcTokenResponse(Jwt("root"), 300, "refresh-1", null),
        };
        var store = CredentialVault.InMemory();
        var config = new ConfigStore(null, new ClientConfig { Server = Server.ToString(), Project = "bim", Tenant = "root" });
        await using var app = ClientApp.Build([], new ClientOverrides
        {
            Config = config,
            CredentialStore = store,
            ServerApi = api,
            Clock = new FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            CliFind = _ => null,
            CliInstalls = (_, _) => Task.FromResult<IReadOnlyList<Coordboard.Client.Agents.CliInstall>>([]),
            Admin = new LocalAdmin("admin-secret", "cli-secret"),
            Browser = new FakeBrowser(),
            RunWorker = false,
            ConfigureWebHost = w => w.UseTestServer(),
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://127.0.0.1:7788");
        var url = await OpenPageAsync(app);
        var state = System.Web.HttpUtility.ParseQueryString(url.Query)["state"]!;

        using var res = await client.GetAsync($"/callback?code=the-code&state={Uri.EscapeDataString(state)}");

        res.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        config.Current.DeviceId.ShouldNotBeNull();
        api.AccessibleProjectsCalls.ShouldBe(0);
    }

    /// <summary>The local page's Sign in: the address of the board's page.</summary>
    private static async Task<Uri> OpenPageAsync(Microsoft.AspNetCore.Builder.WebApplication app)
    {
        var c = app.Services.GetRequiredService<ConfigStore>().Current;
        var asked = await app.Services.GetRequiredService<Coordboard.Client.Setup.DeviceConnect>()
            .AskAsync(new Coordboard.Client.Setup.ConnectRequest(c.Server, c.Project, null));
        return asked.AuthorizeUrl!;
    }
}
