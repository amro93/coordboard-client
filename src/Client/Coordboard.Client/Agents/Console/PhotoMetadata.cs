using System.Buffers.Binary;

namespace Coordboard.Client.Agents.AgentConsole;

/// <summary>
/// CB-1758: takes the data about a picture out of it (where and with which camera it was taken, texts) before an agent gets
/// it. The picture itself is copied byte by byte, not encoded again, so it loses nothing. Of a JPEG only the direction to
/// show it in stays, else a photo of a phone would lie on its side.
/// </summary>
public static class PhotoMetadata
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly HashSet<string> PngDropped = new(StringComparer.Ordinal) { "eXIf", "tEXt", "zTXt", "iTXt", "tIME" };

    /// <summary>The picture without that data; other files come back as they are. Throws <see cref="InvalidDataException"/> for a picture that can't be read.</summary>
    public static byte[] Clean(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return Jpeg(data);
        if (data.AsSpan().StartsWith(PngSignature)) return Png(data);
        if (data.Length >= 12 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return WebP(data);
        return data;
    }

    private static byte[] Jpeg(byte[] d)
    {
        using var clean = new MemoryStream(d.Length);
        clean.Write(d, 0, 2);
        var at = 2;
        ushort direction = 1;
        var kept = new List<(int Start, int Length)>();
        var scanned = false;
        while (true)
        {
            while (at + 1 < d.Length && d[at] == 0xFF && d[at + 1] == 0xFF) at++; // fill bytes
            if (scanned && at >= d.Length) break; // cut off without its end: what is there stays
            if (at + 2 > d.Length || d[at] != 0xFF) throw new InvalidDataException("the JPEG is damaged");
            var marker = d[at + 1];
            if (scanned && marker == 0xD9)
            {
                // The end of the picture. A phone may keep a second one somewhere behind it, with its own data: it goes.
                kept.Add((at, 2));
                break;
            }

            // A start or an end where neither belongs: another picture may follow, with its own data.
            if (marker is 0xD8 or 0xD9 || at + 4 > d.Length) throw new InvalidDataException("the JPEG is damaged");
            var length = 2 + BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(at + 2));
            if (length < 4 || at + length > d.Length) throw new InvalidDataException("the JPEG is damaged");
            var body = d.AsSpan(at + 4, length - 4);
            if (marker == 0xE1 && body.StartsWith("Exif\0\0"u8)) direction = Direction(body[6..]) ?? direction;
            // Out: APP1 (Exif, XMP), APP3 to APP13 (camera makers, Photoshop) and comments. APP0, APP2 (colours) and APP14 stay.
            if (marker is not (0xE1 or (>= 0xE3 and <= 0xED) or 0xEF or 0xFE)) kept.Add((at, length));
            at += length;
            if (marker != 0xDA) continue;
            // The picture's data, to the next marker: its end, or tables and a further scan of a progressive picture.
            var data = at;
            at = EndOfScan(d, at);
            kept.Add((data, at - data));
            scanned = true;
        }

        if (direction != 1) clean.Write(DirectionOnly(direction));
        foreach (var (start, length) in kept) clean.Write(d, start, length);
        return clean.ToArray();
    }

    /// <summary>Where a scan's data ends: at the first marker that is not part of it (FF 00 is a byte of the picture, D0 to D7 restart it), or at the end of the file.</summary>
    private static int EndOfScan(byte[] d, int at)
    {
        for (; at + 1 < d.Length; at++)
        {
            if (d[at] == 0xFF && d[at + 1] is not (0x00 or (>= 0xD0 and <= 0xD7) or 0xFF)) return at;
        }

        return d.Length;
    }

    /// <summary>The value of Exif's orientation tag (0x0112), 1 to 8.</summary>
    private static ushort? Direction(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 14) return null;
        var little = tiff[0] == (byte)'I';
        ushort U16(ReadOnlySpan<byte> s) => little ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);
        var first = little ? BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]) : BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]);
        if (first > tiff.Length - 2) return null;
        var count = U16(tiff[(int)first..]);
        for (var i = 0; i < count; i++)
        {
            var entry = (int)first + 2 + (i * 12);
            if (entry + 12 > tiff.Length) return null;
            if (U16(tiff[entry..]) == 0x0112) return U16(tiff[(entry + 8)..]) is >= 1 and <= 8 and var v ? v : null;
        }

        return null;
    }

    private static byte[] DirectionOnly(ushort direction) =>
    [
        0xFF, 0xE1, 0x00, 0x22, .. "Exif\0\0"u8, .. "MM"u8, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08, // one entry, big-endian
        0x00, 0x01, 0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, 0x00, (byte)direction, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    ];

    private static byte[] Png(byte[] d)
    {
        using var clean = new MemoryStream(d.Length);
        clean.Write(d, 0, 8);
        for (var at = 8; at < d.Length;)
        {
            if (at + 12 > d.Length) throw new InvalidDataException("the PNG is damaged");
            var size = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at));
            if (size > d.Length - at - 12) throw new InvalidDataException("the PNG is damaged");
            var length = (int)size + 12;
            var type = System.Text.Encoding.ASCII.GetString(d, at + 4, 4);
            if (!PngDropped.Contains(type)) clean.Write(d, at, length);
            at += length;
            if (type == "IEND") break; // nothing behind the end
        }

        return clean.ToArray();
    }

    private static byte[] WebP(byte[] d)
    {
        using var clean = new MemoryStream(d.Length);
        clean.Write(d, 0, 12);
        for (var at = 12; at + 8 <= d.Length;)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(at + 4));
            var length = 8 + (long)size + (size & 1);
            if (at + 8 + (long)size > d.Length) throw new InvalidDataException("the WebP picture is damaged");
            var take = (int)Math.Min(length, d.Length - at);
            var type = System.Text.Encoding.ASCII.GetString(d, at, 4);
            if (type is not ("EXIF" or "XMP "))
            {
                var from = clean.Position;
                clean.Write(d, at, take);
                if (type == "VP8X" && size > 0)
                {
                    clean.Position = from + 8;
                    clean.WriteByte((byte)(d[at + 8] & ~0x0C)); // it says no Exif and no XMP follow
                    clean.Position = clean.Length;
                }
            }

            at += take;
        }

        var result = clean.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)(result.Length - 8));
        return result;
    }
}
