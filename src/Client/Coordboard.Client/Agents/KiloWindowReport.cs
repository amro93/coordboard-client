using System.Diagnostics;
using System.Globalization;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-2966: how the client learns that a Kilo window closed at once. A terminal says nothing about the command it runs (most
/// hand it to a server process and end themselves), so the window's <c>kilo-session --attach</c> writes a line to a small file
/// the client named (<see cref="Option"/>): when Kilo starts in it, and when it ends with the reason. No secret goes there.
/// </summary>
internal sealed class KiloWindowReport : IDisposable
{
    public const string Option = "--window-report";
    private const string OpenedLine = "opened";
    private const string EndedPrefix = "ended ";

    private readonly string _folder;

    private KiloWindowReport(string folder)
    {
        _folder = folder;
        FilePath = Path.Combine(folder, "window.txt");
    }

    public string FilePath { get; }

    /// <summary>Null when there is no place for the file: the window opens all the same, only without its report.</summary>
    public static KiloWindowReport? Create()
    {
        try
        {
            return new KiloWindowReport(Directory.CreateTempSubdirectory("coordboard-window-").FullName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>From the window's command: Kilo starts now.</summary>
    public static void Opened(string? file) => Write(file, OpenedLine);

    /// <summary>From the window's command: it ends, and why.</summary>
    public static void Ended(string? file, string reason) => Write(file, EndedPrefix + reason.ReplaceLineEndings(" "));

    /// <summary>
    /// Waits until the window's command says that it ended (<c>Ended</c>: why), or that Kilo started and it stayed for
    /// <paramref name="stays"/>. <c>Silent</c>: it said nothing within <paramref name="wait"/>.
    /// </summary>
    public async Task<(string? Ended, bool Silent)> WaitAsync(TimeSpan wait, TimeSpan stays, CancellationToken ct)
    {
        var since = Stopwatch.StartNew();
        TimeSpan? openedAt = null;
        while (true)
        {
            var lines = Read();
            if (lines.FirstOrDefault(l => l.StartsWith(EndedPrefix, StringComparison.Ordinal)) is { } ended)
            {
                return (ended[EndedPrefix.Length..], false);
            }

            if (openedAt is null && lines.Contains(OpenedLine)) openedAt = since.Elapsed;
            if (openedAt is { } at && since.Elapsed - at >= stays) return (null, false);
            if (openedAt is null && since.Elapsed >= wait) return (null, true);
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the window writes to it just now: a line of text stays in the temporary folder
        }
    }

    /// <summary>The lines written to their end so far.</summary>
    private string[] Read()
    {
        try
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            return text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return []; // not there yet
        }
    }

    private static void Write(string? file, string line)
    {
        if (string.IsNullOrWhiteSpace(file)) return;
        try
        {
            File.AppendAllText(file, string.Create(CultureInfo.InvariantCulture, $"{line}\n"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // the client has stopped waiting and took the folder away
        }
    }
}
