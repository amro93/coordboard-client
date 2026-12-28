using System.Buffers.Binary;
using System.Text;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Config;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>CB-1758: the files of a console prompt on the agent's computer: where they land, and what a picture no longer tells.</summary>
public sealed class PromptFilesTests : IDisposable
{
    private const string Handle = "claude-1";
    private const string Place = "GPS 24.7136 46.6753";

    private readonly string _work = Directory.CreateTempSubdirectory("cb1758-").FullName;
    private readonly HostHarness _h;
    private readonly FakeTimeProvider _clock = new();
    private readonly PromptFiles _files;
    private readonly Guid _command = Guid.NewGuid();

    public PromptFilesTests()
    {
        _h = new HostHarness(cfg => cfg.Agents[Handle] = new AgentLocalConfig { WorkDir = _work });
        _files = new PromptFiles(_h.Api, _h.Config, _clock);
    }

    public void Dispose()
    {
        _h.Dispose();
        Directory.Delete(_work, recursive: true);
    }

    private string Target => Path.Combine(_work, ".coordboard", "attachments", _command.ToString("N"));

    private PromptFile Board(string name, byte[] data)
    {
        var id = Guid.NewGuid();
        _h.Api.PromptFiles[id] = data;
        return new PromptFile(id, name, "application/octet-stream", data.Length);
    }

    private Task<(IReadOnlyList<LocalPromptFile> Files, string? Refusal)> FetchAsync(params PromptFile[] files) =>
        _files.FetchAsync("device-token", "BIM", Guid.NewGuid(), _command, Handle, files);

    [Fact]
    public async Task Files_land_only_in_the_prompts_own_folder_which_git_ignores()
    {
        Directory.CreateDirectory(Path.Combine(_work, ".git"));
        await File.WriteAllTextAsync(Path.Combine(_work, "notes.txt"), "my work");

        var (files, refusal) = await FetchAsync(Board("notes.txt", "one"u8.ToArray()), Board("notes.txt", "two"u8.ToArray()), Board("../../../evil.txt", "three"u8.ToArray()));

        refusal.ShouldBeNull();
        files.Select(f => f.Path).ShouldBe([Path.Combine(Target, "notes.txt"), Path.Combine(Target, "notes (2).txt"), Path.Combine(Target, "evil.txt")]);
        (await File.ReadAllTextAsync(files[1].Path)).ShouldBe("two");
        (await File.ReadAllTextAsync(Path.Combine(_work, "notes.txt"))).ShouldBe("my work");
        (await File.ReadAllLinesAsync(Path.Combine(_work, ".git", "info", "exclude"))).ShouldContain(".coordboard/attachments/");
    }

    [Fact]
    public async Task One_file_that_does_not_arrive_refuses_all_and_leaves_none()
    {
        var (files, refusal) = await FetchAsync(Board("a.txt", "x"u8.ToArray()), new PromptFile(Guid.NewGuid(), "gone.txt", "text/plain", 1));

        files.ShouldBeEmpty();
        refusal.ShouldNotBeNull().ShouldContain("did not arrive");
        Directory.Exists(Target).ShouldBeFalse();
    }

    [Fact]
    public async Task A_download_that_stands_still_ends_with_the_reason_and_leaves_nothing()
    {
        var started = new TaskCompletionSource();
        _h.Api.PromptFileComes = async (to, ct) =>
        {
            await to.WriteAsync("first bytes"u8.ToArray(), ct);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        var fetch = FetchAsync(Board("big.txt", "x"u8.ToArray()));
        await started.Task;
        _clock.Advance(PromptFiles.Silence);

        (await fetch.WaitAsync(TimeSpan.FromSeconds(20))).Refusal.ShouldBe("the files did not arrive on this computer: nothing came for 45 seconds");
        Directory.Exists(Target).ShouldBeFalse();
    }

    [Fact]
    public async Task A_slow_download_goes_on_and_says_so_until_it_takes_too_long()
    {
        var told = new List<string>();
        var parts = 6;
        _h.Api.PromptFileComes = async (to, ct) =>
        {
            for (var i = 0; i < parts; i++)
            {
                _clock.Advance(TimeSpan.FromSeconds(40));
                ct.ThrowIfCancellationRequested();
                await to.WriteAsync("x"u8.ToArray(), ct);
            }
        };
        Task<(IReadOnlyList<LocalPromptFile> Files, string? Refusal)> SlowAsync(Guid command) => _files.FetchAsync("device-token", "BIM", Guid.NewGuid(), command, Handle,
            [Board("slow.txt", "x"u8.ToArray())], CancellationToken.None, what =>
            {
                told.Add(what);
                throw new HttpRequestException("a board that doesn't answer is no reason to end it");
            });

        var (files, refusal) = await SlowAsync(_command);

        refusal.ShouldBeNull("four minutes, but never 45 seconds without a byte");
        (await File.ReadAllTextAsync(files.ShouldHaveSingleItem().Path)).ShouldBe("xxxxxx");
        told.Count.ShouldBe(6);
        told[0].ShouldBe("fetching the attached files (0 of 1 here)");

        parts = 100;
        (await SlowAsync(Guid.NewGuid())).Refusal.ShouldBe("the files did not arrive on this computer: they took longer than 10 minutes");
    }

    [Fact]
    public async Task A_damaged_picture_is_refused()
    {
        var (_, refusal) = await FetchAsync(Board("shot.jpg", [0xFF, 0xD8, 0xFF, 0xE1, 0xFF, 0xFF, 1]));

        refusal.ShouldNotBeNull().ShouldContain("damaged");
    }

    [Fact]
    public async Task A_link_out_of_the_agents_folder_is_not_followed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "making a link takes a special right on Windows");
        var outside = Directory.CreateTempSubdirectory("cb1758-out-").FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_work, ".coordboard"), outside);

            (await FetchAsync(Board("a.txt", "x"u8.ToArray()))).Refusal.ShouldNotBeNull().ShouldContain("leads somewhere else");
            Directory.GetFileSystemEntries(outside).ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Theory]
    [InlineData("NUL.txt", "_NUL.txt")]
    [InlineData(@"..\..\a.txt", "a.txt")]
    [InlineData("a:b.txt", "a_b.txt")]
    [InlineData("...", "file")]
    public void A_name_is_safe_on_every_system(string name, string safe) => PromptFiles.SafeName(name).ShouldBe(safe);

    // ---- pictures ----------------------------------------------------------------------------------------------

    private static byte[] Segment(byte marker, byte[] body)
    {
        var s = new byte[body.Length + 4];
        (s[0], s[1]) = (0xFF, marker);
        BinaryPrimitives.WriteUInt16BigEndian(s.AsSpan(2), (ushort)(body.Length + 2));
        body.CopyTo(s, 4);
        return s;
    }

    private static byte[] Exif(byte direction) =>
    [
        .. "Exif\0\0"u8, .. "II"u8, 0x2A, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, direction, 0, 0, 0, 0, 0, 0, 0, .. Encoding.ASCII.GetBytes(Place),
    ];

    private static byte[] Scan => [0xFF, 0xDA, 0, 4, 1, 2, 0x11, 0x22, 0x33, 0xFF, 0xD9];

    private static byte[] Jpeg(byte direction) =>
        [0xFF, 0xD8, .. Segment(0xE0, "JFIF\0"u8.ToArray()), .. Segment(0xE1, Exif(direction)), .. Segment(0xFE, Encoding.ASCII.GetBytes(Place)), .. Segment(0xDB, [1, 2, 3]), .. Scan];

    private static bool Tells(byte[] data) => data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Place)) >= 0;

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public void A_jpeg_loses_its_place_and_keeps_the_picture_and_its_direction(byte direction)
    {
        var photo = Jpeg(direction);
        Tells(photo).ShouldBeTrue();

        var clean = PhotoMetadata.Clean(photo);

        Tells(clean).ShouldBeFalse();
        clean.AsSpan().EndsWith((ReadOnlySpan<byte>)[.. Segment(0xDB, [1, 2, 3]), .. Scan]).ShouldBeTrue("the picture is copied byte by byte");
        (clean.AsSpan().IndexOf("Exif"u8) >= 0).ShouldBe(direction != 1);
        PhotoMetadata.Clean(clean).ShouldBe(clean, "cleaning again finds the same direction and changes nothing");
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 0xFF, 0xD9, 2 })]
    public void A_second_picture_behind_the_first_goes(byte[] between)
    {
        var clean = PhotoMetadata.Clean([.. Jpeg(1), .. between, .. Jpeg(1)]);

        Tells(clean).ShouldBeFalse();
        clean.ShouldBe(PhotoMetadata.Clean(Jpeg(1)));
    }

    [Fact]
    public void A_progressive_jpeg_stays_whole_and_loses_what_stands_between_its_scans()
    {
        // The data holds a stuffed FF, a restart and fill bytes; the table between the scans holds the bytes of an end.
        byte[] first = [0xFF, 0xD8, .. Segment(0xDB, [1, 2, 3]), .. Segment(0xDA, [1, 2]), 0x11, 0xFF, 0x00, 0xD9, 0xFF, 0xD0, 0x22];
        byte[] rest = [.. Segment(0xC4, [5, 0xFF, 0xD9, 6]), .. Segment(0xDA, [3, 4]), 0x33, 0xFF, 0xFF, 0xD9];

        PhotoMetadata.Clean([.. first, .. rest]).ShouldBe([.. first, .. rest]);
        PhotoMetadata.Clean([.. first, .. Segment(0xE1, Exif(1)), .. Segment(0xFE, Encoding.ASCII.GetBytes(Place)), .. rest, 0, 0, .. Jpeg(1)]).ShouldBe([.. first, .. rest]);
    }

    [Fact]
    public void A_jpeg_without_its_end_stays_as_it_is_and_one_with_another_inside_is_refused()
    {
        var cut = PhotoMetadata.Clean(Jpeg(1))[..^2];

        PhotoMetadata.Clean(cut).ShouldBe(cut);
        Should.Throw<InvalidDataException>(() => PhotoMetadata.Clean([.. cut, .. Jpeg(1)]));
    }

    private static byte[] Chunk(string type, byte[] body)
    {
        var c = new byte[body.Length + 12];
        BinaryPrimitives.WriteUInt32BigEndian(c, (uint)body.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(c, 4);
        body.CopyTo(c, 8);
        return c;
    }

    [Fact]
    public void A_png_loses_its_texts_and_what_stands_behind_its_end()
    {
        byte[] start = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Chunk("IHDR", new byte[13])];
        byte[] rest = [.. Chunk("IDAT", [1, 2, 3]), .. Chunk("IEND", [])];
        var place = Encoding.ASCII.GetBytes(Place);

        PhotoMetadata.Clean([.. start, .. Chunk("eXIf", place), .. Chunk("tEXt", place), .. rest, .. place]).ShouldBe([.. start, .. rest]);
    }

    [Fact]
    public void A_webp_loses_its_exif_and_no_longer_announces_it()
    {
        static byte[] Riff(string type, byte[] body)
        {
            var c = new byte[8 + body.Length + (body.Length & 1)];
            Encoding.ASCII.GetBytes(type).CopyTo(c, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(4), (uint)body.Length);
            body.CopyTo(c, 8);
            return c;
        }

        byte[] chunks = [.. Riff("VP8X", [0x0C, 0, 0, 0, 1, 0, 0, 1, 0, 0]), .. Riff("VP8 ", [1, 2, 3]), .. Riff("EXIF", Encoding.ASCII.GetBytes(Place))];
        byte[] picture = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, .. chunks];
        BinaryPrimitives.WriteUInt32LittleEndian(picture.AsSpan(4), (uint)(picture.Length - 8));

        var clean = PhotoMetadata.Clean(picture);

        Tells(clean).ShouldBeFalse();
        clean[20].ShouldBe((byte)0);
        BinaryPrimitives.ReadUInt32LittleEndian(clean.AsSpan(4)).ShouldBe((uint)(clean.Length - 8));
    }

    [Fact]
    public void Another_file_stays_as_it_is() => PhotoMetadata.Clean("hello"u8.ToArray()).ShouldBe("hello"u8.ToArray());
}
