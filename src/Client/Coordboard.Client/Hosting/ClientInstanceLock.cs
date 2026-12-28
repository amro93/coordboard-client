using System.Diagnostics;

namespace Coordboard.Client.Hosting;

/// <summary>
/// One running client per config (the default config is one per user and computer): an exclusive lock on
/// <c>client.lock</c> beside <c>client.json</c>, held for the client's life. The OS releases it when the client exits or
/// crashes, so a stale lock never blocks a start. Two starts at once (a login autostart and a hand start, say) cannot both
/// get past it, which the port check alone allowed.
/// </summary>
public sealed class ClientInstanceLock : IDisposable
{
    public const string FileName = "client.lock";

    /// <summary>A start waits this long for a client that is exiting (an update hand-over, a restart) to let go.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan RetryEvery = TimeSpan.FromMilliseconds(200);

    private readonly FileStream _file;

    private ClientInstanceLock(FileStream file, string path)
    {
        _file = file;
        Path = path;
    }

    public string Path { get; }

    public static string PathFor(string configPath) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(configPath))!, FileName);

    /// <summary>The lock, or null when another client holds it for this config (after waiting up to <paramref name="wait"/>).</summary>
    public static ClientInstanceLock? TryAcquire(string configPath, TimeSpan wait)
    {
        var path = PathFor(configPath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                // FileShare.None is an exclusive lock on every OS (flock on Unix), per open, so it also holds within one process.
                var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new ClientInstanceLock(file, path);
            }
            catch (IOException) when (watch.Elapsed < wait)
            {
                Thread.Sleep(RetryEvery);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// CB-3462: whether a client holds the lock for this config right now, without taking it: a read-only open that shares
    /// the file is refused exactly while the exclusive open of <see cref="TryAcquire"/> is alive.
    /// </summary>
    public static bool IsHeld(string configPath)
    {
        var path = PathFor(configPath);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose() => _file.Dispose();
}
