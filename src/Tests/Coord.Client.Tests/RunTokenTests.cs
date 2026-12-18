using Coordboard.Client;

namespace Coord.Client.Tests;

/// <summary>
/// CB-426: a headless agent (kilo run started by the client) starts the app's own MCP server as its child. That server
/// must use the run's token from the environment instead of attaching, which the client refuses for a run it started.
/// </summary>
public sealed class RunTokenTests
{
    private static Func<string, string?> Env(string? token, string? url, string? agent) => name => name switch
    {
        "COORDBOARD_AGENT_TOKEN" => token,
        "COORDBOARD_MCP_URL" => url,
        "COORDBOARD_AGENT" => agent,
        _ => null,
    };

    [Fact]
    public void Inside_the_agents_own_run_the_runs_token_is_used()
    {
        McpStdioCommand.RunToken("kilo-dev", Env("cbl_x", "http://127.0.0.1:7789/mcp?project=CB", "kilo-dev"))
            .ShouldBe(("http://127.0.0.1:7789/mcp?project=CB", "cbl_x"));
    }

    [Fact]
    public void Outside_a_run_or_in_another_agents_run_the_server_attaches_as_usual()
    {
        McpStdioCommand.RunToken("kilo-dev", Env(null, null, null)).ShouldBeNull();
        McpStdioCommand.RunToken("kilo-dev", Env("cbl_x", "http://127.0.0.1:7789/mcp", "claude-main")).ShouldBeNull();
        McpStdioCommand.RunToken("kilo-dev", Env("", "http://127.0.0.1:7789/mcp", "kilo-dev")).ShouldBeNull();
    }
}
