using System.Net;
using System.Text;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2012: the client's sign-in is a limited pass (list projects, connect this computer, set up agents). When the board
/// refuses it for something only a person does, the client says to do it in the browser instead of a raw 403.
/// </summary>
public sealed class ClientSignInRefusalTests
{
    private sealed class Answer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static HttpServerApi Api(HttpStatusCode status, string body)
    {
        var http = new HttpClient(new Answer(status, body));
        var config = new ConfigStore(null, new ClientConfig { Server = "http://127.0.0.1:1", Project = "CB", DeviceId = Guid.NewGuid() });
        return new HttpServerApi(http, config, retryBase: TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData("{\"error\":\"the coordboard client cannot do this: do it yourself in the board in your browser, signed in\"}")]
    [InlineData("{\"detail\":\"the coordboard client cannot do this: do it yourself in the board in your browser, signed in\"}")]
    public async Task The_boards_refusal_of_the_client_sign_in_says_to_use_the_browser(string body)
    {
        var ex = await Should.ThrowAsync<ServerApiException>(() => Api(HttpStatusCode.Forbidden, body).GetAccessibleProjectsAsync("user-token", CancellationToken.None));

        ex.IsForbidden.ShouldBeTrue();
        ex.Message.ShouldBe(ServerApiException.BrowserOnlyMessage);
        ex.Message.ShouldContain("in your browser");
    }

    [Fact]
    public async Task Another_403_keeps_the_boards_own_reason()
    {
        var ex = await Should.ThrowAsync<ServerApiException>(() =>
            Api(HttpStatusCode.Forbidden, "{\"error\":\"agents do not read devices\"}").GetAccessibleProjectsAsync("user-token", CancellationToken.None));

        ex.Message.ShouldContain("agents do not read devices");
        ex.Message.ShouldNotBe(ServerApiException.BrowserOnlyMessage);
    }
}
