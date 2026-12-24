using Coordboard.Client.Hosting;

namespace Coordboard.Client.Config;

/// <summary>
/// CB-2611: what stops this client from reading or writing its settings, as one plain line for the console, or null when
/// the settings can be used. Checked before a command runs, so a broken client.json or an unusable settings folder ends
/// with that line and exit 2 instead of an unhandled exception. Reads and changes nothing in client.json.
/// </summary>
public static class SettingsProblem
{
    public static string? Find(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        var folder = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".";
        var advice = $"The settings folder {folder} can't be used. Give this user write access to it, or pass --config with another file.";
        try
        {
            Directory.CreateDirectory(folder);
            // The instance lock file is the one the client writes to start: a folder that refuses it cannot be used.
            // A client that already runs holds it exclusively; that is no problem with the folder, so only denial counts.
            using var probe = new FileStream(ClientInstanceLock.PathFor(configPath), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e is UnauthorizedAccessException ? advice : $"{advice} ({e.Message})";
        }

        try
        {
            // The constructor reads the file and refuses a file that is not valid JSON, with a line that names it.
            _ = new ConfigStore(configPath);
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
        catch (UnauthorizedAccessException)
        {
            return $"{configPath} can't be read: give this user read access to it, or pass --config with another file.";
        }

        return null;
    }
}
