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
public sealed class PromptFiles(IServerApi api, ConfigStore config, TimeProvider? clock = null)
{
    /// <summary>A download ends when no byte came for this long: the agent's other commands wait behind it.</summary>
    internal static readonly TimeSpan Silence = TimeSpan.FromSeconds(45);

    /// <summary>All files of one prompt together: 50 MB on a slow line take about eight minutes.</summary>
    internal static readonly TimeSpan AtMost = TimeSpan.FromMinutes(10);

    /// <summary>How often a slow download says that it goes on; the board calls a prompt lost after two minutes without a word.</summary>
    internal static readonly TimeSpan TellEvery = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public const string Folder = ".coordboard/attachments";
    private const string BadCharacters = "<>:\"/\\|?*";

    /// <summary>
    /// The files on this computer, or why not (then nothing of them is left here). <paramref name="progress"/> hears of a slow
    /// download; <paramref name="stop"/> is the person's Stop, which ends it at once.
    /// </summary>
    public async Task<(IReadOnlyList<LocalPromptFile> Files, string? Refusal)> FetchAsync(string token, string project, Guid device, Guid command, string handle,
        IReadOnlyList<PromptFile> files, CancellationToken ct = default, Func<string, Task>? progress = null, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) return ([], null);
        var work = config.Current.Agents.GetValueOrDefault(handle)?.WorkDir;
        if (string.IsNullOrWhiteSpace(work) || !Directory.Exists(work)) return ([], $"@{handle} has no folder on this computer yet, so its files have no place");
        var target = Path.Combine(work, ".coordboard", "attachments", command.ToString("N"));
        if (IsLink(Path.Combine(work, ".coordboard")) || IsLink(Path.Combine(work, ".coordboard", "attachments")))
            return ([], $"{Folder} in @{handle}'s folder leads somewhere else: remove that link");
        if (Directory.Exists(target)) return ([], "the files of this prompt are here already");
        using var silence = new CancellationTokenSource(Silence, _clock);
        using var atMost = new CancellationTokenSource(AtMost, _clock);
        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct, stop, silence.Token, atMost.Token);
        var saved = new List<LocalPromptFile>();
        var told = _clock.GetUtcNow();

        async ValueTask ArrivedAsync()
        {
            if (progress is not null && _clock.GetUtcNow() - told >= TellEvery)
            {
                silence.CancelAfter(Timeout.InfiniteTimeSpan); // the board's answer is not the file store's silence
                told = _clock.GetUtcNow();
                await TellAsync(progress, $"fetching the attached files ({saved.Count} of {files.Count} here)").ConfigureAwait(false);
            }

            silence.CancelAfter(Silence);
        }

        try
        {
            Directory.CreateDirectory(target);
            AgentLink.ExcludeFromGit(work, Folder + "/");
            foreach (var file in files)
            {
                using var bytes = new ArrivingStream(ArrivedAsync);
                silence.CancelAfter(Silence);
                await api.DownloadPromptFileAsync(token, project, device, command, file.Id, bytes, file.Size, end.Token).ConfigureAwait(false);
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
            if (stop.IsCancellationRequested) return ([], Stopped);
            var why = e is not OperationCanceledException ? e.Message
                : atMost.IsCancellationRequested ? $"they took longer than {AtMost.TotalMinutes:0} minutes"
                : $"nothing came for {Silence.TotalSeconds:0} seconds";
            return ([], $"the files did not arrive on this computer: {why}");
        }
    }

    /// <summary>The refusal of a prompt that a Stop ended before its files were here.</summary>
    internal const string Stopped = "it was stopped before its files were here";

    private static async Task TellAsync(Func<string, Task> progress, string what)
    {
        try
        {
            await progress(what).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ServerApiException or HttpRequestException or OperationCanceledException)
        {
            // The files still come. When the board doesn't hear of it, the prompt's own result tells it.
        }
    }

    /// <summary>Says when bytes arrive, whoever writes them.</summary>
    private sealed class ArrivingStream(Func<ValueTask> arrived) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            await arrived().ConfigureAwait(false);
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
