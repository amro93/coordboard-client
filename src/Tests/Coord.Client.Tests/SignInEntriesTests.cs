using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3675: every place where a person signs this client in, and the way it takes. They all go through <c>DeviceConnect</c>:
/// the browser where one can open, the short code elsewhere or when picked, no question at all for a computer that is
/// connected. A new entry that starts a sign-in another way, or is not on this list, fails here. README, "Signing in".
/// </summary>
public sealed partial class SignInEntriesTests
{
    private static readonly string[] Entries =
    [
        // First connect, connect after an update or a restart, and after a lost sign-in, in the window the client starts in.
        "Program.cs: RunHereAsync",
        // The same command in another window while the client runs.
        "Local/LocalApi.cs: AskAsync(request, ct)",
        // Sign in on the client's own page, also after a lost sign-in; the cloud script's "signin --browser".
        "Local/LocalApi.cs: AskAsync(new Setup.ConnectRequest(c.Server, c.Project, null, way), ct)",
        // The setup wizard in the terminal.
        "Setup/ClientSetupBackend.cs: AskAsync(new ConnectRequest(config.Current.Server, config.Current.Project, null, code ? ConnectWays.Code : null), ct)",
    ];

    [Fact]
    public void Every_sign_in_starts_through_the_one_shared_way()
    {
        var root = SourceRoot();
        List<string> starts = [];
        foreach (var (file, text) in Sources(root))
        {
            foreach (Match m in StartsSignIn().Matches(text))
            {
                starts.Add($"{file}: {(m.Value.StartsWith("RunHere", StringComparison.Ordinal) ? "RunHereAsync" : m.Value)}");
            }

            if (file is not ("Setup/DeviceConnect.cs" or "Auth/SignInService.cs"))
            {
                Regex.IsMatch(text, @"\b(BeginBrowserAsync|BeginDeviceAsync|WaitDeviceAsync)\(|grant-type:device_code|\[""response_type""\]")
                    .ShouldBeFalse($"{file} signs in by itself: use DeviceConnect");
            }
        }

        starts.Order(StringComparer.Ordinal).ShouldBe(Entries.Order(StringComparer.Ordinal));
    }

    private static IEnumerable<(string File, string Text)> Sources(string root) =>
        Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(f => (File: Path.GetRelativePath(root, f).Replace('\\', '/'), Path: f))
            .Where(f => !f.File.StartsWith("bin/", StringComparison.Ordinal) && !f.File.StartsWith("obj/", StringComparison.Ordinal) && f.File != "Setup/DeviceConnect.cs")
            .Select(f => (f.File, File.ReadAllText(f.Path)));

    private static string SourceRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "Client", "Coordboard.Client"));

    [GeneratedRegex(@"(?<=\b[cC]onnect\.)AskAsync\(.*?, ct\)|(?<=DeviceConnect>\(\)\.)(AskAsync|RunHereAsync)\(")]
    private static partial Regex StartsSignIn();
}
