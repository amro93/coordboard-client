using System.Text.Json;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-3462: the port the running client really listens on, left in <c>client-port.json</c> beside <c>client.json</c>. The
/// client reads its port once, at its start; the number in client.json can change afterwards (settings page, setup,
/// a hand edit), and a command that then read it there looked for the client on a port nothing listens on. The entry
/// counts only while a client holds the instance lock of the same config, so one a crashed client left behind is ignored.
/// </summary>
public static class ListeningPort
{
    public const string FileName = "client-port.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>What a running client leaves behind: its port, its process and when it began to listen.</summary>
    public sealed record Entry(int Port, int Pid, DateTimeOffset Since);

    public static string PathFor(string configPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, FileName);

    /// <summary>Written by the client once it listens. A failure is returned, not thrown: the client runs without the entry.</summary>
    public static string? Write(string configPath, int port, int pid, DateTimeOffset since)
    {
        try
        {
            var path = PathFor(configPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Entry(port, pid, since), Json));
            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    /// <summary>Removed by the client that wrote it, when it stops. Another client's entry is left alone.</summary>
    public static void Clear(string configPath, int pid)
    {
        try
        {
            if (ReadFile(configPath) is { } entry && entry.Pid == pid)
            {
                File.Delete(PathFor(configPath));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The entry stays; it is ignored once the lock is free.
        }
    }

    /// <summary>
    /// Removes an entry whoever wrote it. Only for the start that has just taken the instance lock: whatever is there then
    /// was left by a client that ended without clearing it.
    /// </summary>
    public static void Discard(string configPath)
    {
        try
        {
            File.Delete(PathFor(configPath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Overwritten when this client listens.
        }
    }

    /// <summary>
    /// The port of the client that runs with this config, or null: no entry, an unreadable one, or one whose client has ended
    /// (nobody holds the instance lock).
    /// </summary>
    public static int? Read(string configPath, Func<string, bool>? lockHeld = null) =>
        ReadFile(configPath) is { } entry && (lockHeld ?? ClientInstanceLock.IsHeld)(configPath) ? entry.Port : null;

    /// <summary>The entry as it is in the file, also when its client has ended (for naming the port in a reason); else null.</summary>
    public static Entry? ReadFile(string configPath)
    {
        try
        {
            var path = PathFor(configPath);
            if (!File.Exists(path))
            {
                return null;
            }

            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(path), Json);
            return entry is { Port: >= 1 and <= 65535 } ? entry : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
