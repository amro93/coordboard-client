namespace Coordboard.Client.Agents;

/// <summary>
/// CB-2375: how long one call to the board may take, step by step. A headless agent's approval_request waits on the board
/// for the PO (the project's Approval wait, 0 to 600 s, 120 by default). Every step on the way must wait longer than the
/// step behind it, so the agent gets the board's answer and never a timeout error of its own.
/// </summary>
public static class BoardCallLimits
{
    /// <summary>The longest Approval wait the board accepts (SetupService in the coordboard repository).</summary>
    public static readonly TimeSpan BoardWait = TimeSpan.FromSeconds(600);

    /// <summary>The client's proxy, waiting for the board.</summary>
    public static readonly TimeSpan Proxy = TimeSpan.FromMinutes(11);

    /// <summary>The stdio bridge (<c>coordboard-client mcp</c>), waiting for the proxy.</summary>
    public static readonly TimeSpan Bridge = TimeSpan.FromMinutes(12);

    /// <summary>The agent app, waiting for the bridge (or for the proxy, in a folder without the board server).</summary>
    public static readonly TimeSpan App = TimeSpan.FromMinutes(13);

    /// <summary>
    /// Claude Code's limit for an MCP tool call, in milliseconds. Unset, a request to an HTTP server ends after 60 s; a cloud
    /// environment may set 60 s for every server.
    /// </summary>
    public const string ClaudeVariable = "MCP_TOOL_TIMEOUT";

    /// <summary>The value for <see cref="ClaudeVariable"/>: what the client's own environment has when that is longer, else <see cref="App"/>.</summary>
    public static string ClaudeToolTimeout(string? inherited)
    {
        var ours = (long)App.TotalMilliseconds;
        return (long.TryParse(inherited, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var theirs) && theirs > ours ? theirs : ours)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
