using System.Security.Cryptography;
using System.Text;

namespace Coordboard.Client.Update;

/// <summary>
/// CB-2086: the one-time handshake between the update helper and the new build it started. The helper writes a random
/// token beside client.json before starting the new build; the new build reads and deletes it at startup and answers
/// <c>GET /api/local/update-ready</c> only to that token (with its version). The probe therefore never depends on the
/// OS credential store, the CLI secret or the slower local state endpoint just to learn that the new build is up.
/// </summary>
public static class UpdateReady
{
    public const string FileName = "update-ready.token";
    public const string Header = "X-Coordboard-Update-Ready";

    /// <summary>The token file beside the config/pointer file at <paramref name="path"/>.</summary>
    public static string PathFor(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        return Path.Combine(dir, FileName);
    }

    /// <summary>Writes a fresh token atomically (readable by this user only); null when the file could not be written.</summary>
    public static string? Issue(string path, Action<string>? log = null)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var target = PathFor(path);
        var temp = $"{target}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, token);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(temp, target, overwrite: true);
            return token;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            log?.Invoke($"could not write the update readiness token {target}: {e.Message}");
            return null;
        }
    }

    /// <summary>Reads and deletes the token the helper left for this start; null when there is none.</summary>
    public static string? Take(string configPath)
    {
        var path = PathFor(configPath);
        try
        {
            if (!File.Exists(path)) return null;
            var token = File.ReadAllText(path).Trim();
            File.Delete(path);
            return token.Length > 0 ? token : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Removes a token the new build did not take (the helper's cleanup after success, failure or rollback).</summary>
    public static void Discard(string path, Action<string>? log = null)
    {
        try
        {
            var file = PathFor(path);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"could not remove the update readiness token: {e.Message}");
        }
    }

    public static bool Matches(string? expected, string? given) =>
        !string.IsNullOrEmpty(expected) && !string.IsNullOrEmpty(given)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // best effort: a leftover temp file is never read
        }
    }
}

/// <summary>CB-2086: the readiness handshake of this client start (the token taken from the helper; normally none).</summary>
public sealed class UpdateReadyGate(string? token)
{
    public string? Token { get; } = string.IsNullOrWhiteSpace(token) ? null : token.Trim();

    public bool IsAuthorized(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Token is not null && request.Headers.TryGetValue(UpdateReady.Header, out var given)
            && UpdateReady.Matches(Token, given.ToString());
    }
}
