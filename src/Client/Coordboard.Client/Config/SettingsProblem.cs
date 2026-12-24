namespace Coordboard.Client.Config;

/// <summary>
/// CB-2611: what stops this client from reading or writing its settings, as one plain line for the console, or null when
/// the settings can be used. Checked before a command runs, so a broken client.json or an unusable settings folder ends
/// with that line and exit 2 instead of an unhandled exception. Changes nothing: no folder or file is kept, and client.json
/// and client.lock are never opened for writing here (a running client holds client.lock exclusively).
/// </summary>
public static class SettingsProblem
{
    /// <summary>The commands that save settings or start the client: their settings folder must take a file.</summary>
    private static readonly string[] WritingCommands = ["setup", "serve", "connect", "enroll"];

    public static string? Find(string configPath, string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var folder = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".";
        var advice = $"The settings folder {folder} can't be used. Give this user write access to it, or pass --config with another file.";

        // The folder the command needs. A folder that does not exist yet is created by the command, so it is judged by the
        // first folder that exists above it, which is where it would be created.
        var existing = folder;
        while (!Directory.Exists(existing))
        {
            if (File.Exists(existing))
            {
                return $"The settings folder {folder} is a file, not a folder. Rename or remove that file, or pass --config with another file.";
            }

            var parent = Path.GetDirectoryName(existing);
            if (parent is null || parent == existing) break;
            existing = parent;
        }

        if (Directory.Exists(existing) && WritingCommands.Contains(command))
        {
            // One file of its own name, created and removed again: the folder is left as it was.
            var probe = Path.Combine(existing, $".write-check-{Guid.NewGuid():N}");
            try
            {
                using (File.Create(probe))
                {
                }

                File.Delete(probe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return advice;
            }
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
