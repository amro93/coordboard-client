using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>CB-1758: a file the board sent with a console prompt.</summary>
public sealed record PromptFile(Guid Id, string Name, string Type, long Size);

/// <summary>CB-1758: such a file on this computer: its bytes for the agent and its place in the agent's folder.</summary>
public sealed record LocalPromptFile(string Path, string Name, string Type, bool IsImage);

/// <summary>
/// CB-1758: brings the files of a console prompt into the agent's folder, only ever into
/// <c>.coordboard/attachments/&lt;prompt&gt;/</c>, which git ignores. The board has checked them; the names are made safe again
/// here all the same, nothing that is there is overwritten, and a picture loses its place and camera first.
/// </summary>
public sealed class PromptFiles(IServerApi api, ConfigStore config)
{
    public const string Folder = ".coordboard/attachments";
    private const string BadCharacters = "<>:\"/\\|?*";

    /// <summary>The files on this computer, or why not (then nothing of them is left here).</summary>
    public async Task<(IReadOnlyList<LocalPromptFile> Files, string? Refusal)> FetchAsync(string token, string project, Guid device, Guid command, string handle,
        IReadOnlyList<PromptFile> files, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) return ([], null);
        var work = config.Current.Agents.GetValueOrDefault(handle)?.WorkDir;
        if (string.IsNullOrWhiteSpace(work) || !Directory.Exists(work)) return ([], $"@{handle} has no folder on this computer yet, so its files have no place");
        var target = Path.Combine(work, ".coordboard", "attachments", command.ToString("N"));
        if (IsLink(Path.Combine(work, ".coordboard")) || IsLink(Path.Combine(work, ".coordboard", "attachments")))
            return ([], $"{Folder} in @{handle}'s folder leads somewhere else: remove that link");
        if (Directory.Exists(target)) return ([], "the files of this prompt are here already");
        try
        {
            Directory.CreateDirectory(target);
            AgentLink.ExcludeFromGit(work, Folder + "/");
            var saved = new List<LocalPromptFile>();
            foreach (var file in files)
            {
                using var bytes = new MemoryStream();
                await api.DownloadPromptFileAsync(token, project, device, command, file.Id, bytes, file.Size, ct).ConfigureAwait(false);
                var image = IsImage(file.Name);
                var data = image ? PhotoMetadata.Clean(bytes.ToArray()) : bytes.ToArray();
                var path = FreePath(target, SafeName(file.Name));
                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(data, ct).ConfigureAwait(false);
                }

                saved.Add(new LocalPromptFile(path, file.Name, image ? ImageType(file.Name) : file.Type, image));
            }

            return (saved, null);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or ServerApiException or HttpRequestException or OperationCanceledException)
        {
            Remove(target);
            ct.ThrowIfCancellationRequested();
            return ([], $"the files did not arrive on this computer: {e.Message}");
        }
    }

    /// <summary>Deletes the folder this class made for a prompt that is not run after all.</summary>
    private static void Remove(string target)
    {
        try
        {
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left behind: it is in the ignored folder and holds only what the person sent.
        }
    }

    public static bool IsImage(string name) => Path.GetExtension(name ?? "").ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp";

    private static string ImageType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    internal static string SafeName(string? name)
    {
        var last = (name ?? "").Replace('\\', '/').Split('/')[^1];
        var clean = new string([.. last.Select(c => char.IsControl(c) || BadCharacters.Contains(c, StringComparison.Ordinal) ? '_' : c)]).Trim(' ', '.');
        var stem = Path.GetFileNameWithoutExtension(clean).ToUpperInvariant();
        // Names Windows keeps for devices.
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]))) clean = "_" + clean;
        return clean.Length == 0 ? "file" : clean;
    }

    private static string FreePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
        return path;
    }

    private static bool IsLink(string path) => Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is not null;
}
