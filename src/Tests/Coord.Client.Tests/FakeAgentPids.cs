using System.Globalization;

namespace Coord.Client.Tests;

/// <summary>The ids the processes of fake-agent add to the file <c>FAKE_PIDS</c> names, one line each.</summary>
internal static class FakeAgentPids
{
    /// <summary>
    /// The ids written so far. CB-4047: a fake agent may be writing at this moment, which Windows allows only when the reader
    /// shares the file for writing; a last line without its end is not whole yet and is left out.
    /// </summary>
    public static int[] Read(string file)
    {
        if (!File.Exists(file)) return [];
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        return [.. text[..(text.LastIndexOf('\n') + 1)]
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => int.Parse(l, CultureInfo.InvariantCulture))];
    }
}

public sealed class FakeAgentPidsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cb4047-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void The_ids_are_read_while_another_one_is_being_written()
    {
        var file = Path.Combine(_dir, "pids.txt");
        FakeAgentPids.Read(file).ShouldBeEmpty();

        // Opened as File.AppendAllText in fake-agent does, and kept open in the middle of a line.
        using var writer = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        writer.Write("12\n34");
        FakeAgentPids.Read(file).ShouldBe([12]);

        writer.Write("5\n");
        FakeAgentPids.Read(file).ShouldBe([12, 345]);
    }
}
