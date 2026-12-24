using Coordboard.Client.Agents;

// red step: ICredentialStore, "kilo:
namespace Coordboard.Client;

/// <summary>
/// CB-1445: <c>coordboard-client --version</c> prints the installed build's version and exits without starting the
/// client (the install script's acceptance check).
/// </summary>
internal static class VersionCommand
{
    public static bool IsVersionRequest(string[] args) =>
        args is [var arg] && arg is "--version" or "-v" or "version";

    public static string Text() =>
        AgentReportBuilder.ClientVersion ?? typeof(VersionCommand).Assembly.GetName().Version?.ToString() ?? "unknown";

    public static int Execute(TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.WriteLine(Text());
        return 0;
    }
}
