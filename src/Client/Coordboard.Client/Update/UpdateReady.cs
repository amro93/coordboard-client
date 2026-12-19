using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Coordboard.Client.Update;

/// <summary>CB-2086: the readiness acknowledgement a started build writes once it is listening.</summary>
public sealed record UpdateReadyAck(string Version, int Pid);

/// <summary>
/// CB-2086: the one-time handshake between the update helper and the new build it started. The helper writes a random
/// token beside client.json before starting the new build; the new build reads and deletes it at startup and, once it is
/// listening, writes an acknowledgement there (its version and process id). The helper polls that acknowledgement file, so
/// readiness needs no loopback TCP connection (some sandboxes deny one from .NET), no OS credential store, no CLI secret
/// and no local state endpoint. The new build also answers <c>GET /api/local/update-ready</c> to that token, and the
/// helper keeps that HTTP check as a fallback.
/// </summary>
public static class UpdateReady
{
    public const string FileName = "update-ready.token";
    public const string AckFileName = "update-ready.ack";
    public const string Header = "X-Coordboard-Update-Ready";

    private static readonly JsonSerializerOptions AckJson = new(JsonSerializerDefaults.Web);

    /// <summary>The token file beside the config/pointer file at <paramref name="path"/>.</summary>
    public static string PathFor(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        return Path.Combine(dir, FileName);
    }

    /// <summary>The acknowledgement file beside the token.</summary>
    public static string AckPathFor(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        return Path.Combine(dir, AckFileName);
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

    /// <summary>Removes the token and acknowledgement left by an update attempt (cleanup before a start, after success, failure or rollback).</summary>
    public static void Discard(string path, Action<string>? log = null)
    {
        DiscardFile(PathFor(path), log);
        DiscardFile(AckPathFor(path), log);
    }

    /// <summary>
    /// Writes the acknowledgement for a build that consumed the helper's token, called only once the build is listening.
    /// Written atomically (temp file + move) and readable by this user only; best effort, never fails the start.
    /// </summary>
    public static bool Acknowledge(string configPath, string? version, int pid, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        var target = AckPathFor(configPath);
        var temp = $"{target}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new UpdateReadyAck(version.Trim(), pid), AckJson));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(temp, target, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            log?.Invoke($"could not write the update readiness acknowledgement {target}: {e.Message}");
            return false;
        }
    }

    /// <summary>The acknowledgement the new build wrote for this update; null when there is none or it is malformed.</summary>
    public static UpdateReadyAck? ReadAck(string path)
    {
        try
        {
            var file = AckPathFor(path);
            if (!File.Exists(file)) return null;
            var ack = JsonSerializer.Deserialize<UpdateReadyAck>(File.ReadAllText(file), AckJson);
            return ack is { Version: { Length: > 0 }, Pid: > 0 } ? ack : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static bool Matches(string? expected, string? given) =>
        !string.IsNullOrEmpty(expected) && !string.IsNullOrEmpty(given)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));

    private static void DiscardFile(string file, Action<string>? log)
    {
        try
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"could not remove {file}: {e.Message}");
        }
    }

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
public sealed class UpdateReadyGate(string? token, string? configPath = null)
{
    public string? Token { get; } = string.IsNullOrWhiteSpace(token) ? null : token.Trim();

    public string? ConfigPath { get; } = string.IsNullOrWhiteSpace(configPath) ? null : configPath;

    public bool IsAuthorized(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Token is not null && request.Headers.TryGetValue(UpdateReady.Header, out var given)
            && UpdateReady.Matches(Token, given.ToString());
    }

    /// <summary>Writes the readiness acknowledgement the update helper polls; does nothing when this start was not an update.</summary>
    public void Acknowledge(string? version, int pid)
    {
        if (Token is not null && ConfigPath is not null)
        {
            UpdateReady.Acknowledge(ConfigPath, version, pid);
        }
    }
}
