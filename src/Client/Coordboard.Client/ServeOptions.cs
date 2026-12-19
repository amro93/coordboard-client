namespace Coordboard.Client;

/// <summary>
/// CB-2083: the options <c>coordboard-client</c> (serve) accepts. Anything else used to fall through to serve and start a
/// client on the default client.json: <c>--bogus</c>, or <c>--version</c> on a build without it, started a second client
/// that enrolled as that config's device (seen 2026-12-19: it ran as another project's device on port 7788).
/// </summary>
internal static class ServeOptions
{
    private static readonly string[] WithValue = ["--config", "--port"];

    /// <summary>The first argument serve does not know, or null when every argument is a known option and its value.</summary>
    public static string? FirstUnknown(IReadOnlyList<string> rest)
    {
        ArgumentNullException.ThrowIfNull(rest);
        for (var i = 0; i < rest.Count; i++)
        {
            if (WithValue.Contains(rest[i], StringComparer.Ordinal))
            {
                i++;
                continue;
            }

            return rest[i];
        }

        return null;
    }
}
