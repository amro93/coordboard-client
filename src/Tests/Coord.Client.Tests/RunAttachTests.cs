using System.Net;
using Coordboard.Client;
using Coordboard.Client.Local;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-3279 (asked for by CB-665): what <c>coordboard-client run</c> does when the running client refuses the agent.</summary>
public sealed class RunAttachTests
{
    private const string Headless = "claude-dev-1 is run headless by this client";

    /// <summary>The running client: answers in turn and keeps what it was asked.</summary>
    private sealed class LocalClient(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var (status, body) = answers[Asked.Count - 1];
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private static async Task<(bool Attached, int ExitCode, string Error)> AttachAsync(LocalClient client, bool takeover = false, string? typed = null)
    {
        using var http = new HttpClient(client) { BaseAddress = new Uri("http://127.0.0.1:5080") };
        await using var error = new StringWriter();
        using var answers = typed is null ? null : new StringReader(typed);
        var (attached, exit) = await RunCommand.AttachAsync(http, "", new AttachRequest("claude-dev-1", 1, takeover), answers, error);
        attached?.Dispose();
        return (attached is not null, exit, error.ToString());
    }

    [Fact]
    public async Task A_refused_attach_prints_the_boards_reason_and_ends_with_4()
    {
        var result = await AttachAsync(new LocalClient((HttpStatusCode.Conflict, "Agent 'claude-dev-1' is homed on 'other-pc', not this device.")));

        result.Attached.ShouldBeFalse();
        result.ExitCode.ShouldBe(4);
        result.Error.ShouldContain("attach refused: Agent 'claude-dev-1' is homed on 'other-pc', not this device.");
    }

    [Theory]
    [InlineData("n", 1, false, 4)]
    [InlineData("y", 2, true, 0)]
    public async Task A_takeover_of_a_headless_run_asks_first(string typed, int asked, bool attached, int exit)
    {
        var client = new LocalClient((HttpStatusCode.Conflict, Headless), (HttpStatusCode.OK, "{}"));

        var result = await AttachAsync(client, takeover: true, typed);

        (result.Attached, result.ExitCode).ShouldBe((attached, exit));
        client.Asked.Count.ShouldBe(asked);
        client.Asked[^1].Contains("\"force\":true", StringComparison.Ordinal).ShouldBe(attached);
    }

    [Fact]
    public async Task A_takeover_refused_again_after_the_yes_ends_with_4()
    {
        var client = new LocalClient((HttpStatusCode.Conflict, Headless), (HttpStatusCode.Conflict, Headless));

        var result = await AttachAsync(client, takeover: true, "y");

        (result.Attached, result.ExitCode, client.Asked.Count).ShouldBe((false, 4, 2));
    }
}
