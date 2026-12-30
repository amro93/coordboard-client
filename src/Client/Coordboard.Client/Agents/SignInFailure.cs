using System.Text.RegularExpressions;
using Coordboard.Client.Config;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-2483: whether an agent app says that it is not signed in on this computer. Only its own error is asked (an error event,
/// or a plain line of a run that did nothing yet), never the agent's text or a tool's output: those may quote any such words.
/// </summary>
public static partial class SignInFailure
{
    public static bool Is(string? error) =>
        !string.IsNullOrWhiteSpace(error)
        && SignInWords().IsMatch(error)
        // Another server refused the app (an MCP server, the board): the app itself may be signed in.
        && !OtherServer().IsMatch(error);

    /// <summary>
    /// The reason for the board and the log, in our own words: the app's text can name an account or a key. "signed out" is
    /// what the board's setup page looks for.
    /// </summary>
    public static string Reason(string app)
    {
        var key = DefaultAdapters.NormalizeApp(app);
        var name = CliInstallCatalog.TryGet(key)?.DisplayName ?? app;
        return $"signed out: {name} is not signed in on this computer"
            + (Command(key) is { } command ? $"; run `{command}` there and sign in" : "; sign in to it there");
    }

    /// <summary>The command that signs a person in to the app, if one is known.</summary>
    internal static string? Command(string key) => key switch
    {
        "claude-code" => "claude auth login",
        "kilo-code" => "kilo auth login",
        _ => CliInstallCatalog.TryGet(key)?.SignIn.FirstOrDefault(),
    };

    [GeneratedRegex(
        @"not (logged|signed) in|not authenticated|(please|need to|must) (log|sign) ?in|(please )?run [`'""]?/login|login required|authentication (required|failed)|authentication_error|"
        + @"(codex|claude|kilo|opencode)( auth)? login\b|(invalid|incorrect|missing) (x-)?api[ -]key|oauth token (has )?(expired|been revoked)|\b401\b.{0,20}unauthori[sz]ed",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SignInWords();

    [GeneratedRegex(@"\bmcp\b|coordboard", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherServer();
}
