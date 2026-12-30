using System.Buffers.Binary;
using System.IO.Compression;

namespace IPAHub.Application.Icons;

/// <summary>
/// Turns an icon file of an app bundle into a PNG every browser shows. Xcode stores bundle images in Apple's own variant
/// of PNG (a leading <c>CgBI</c> chunk, raw deflate data, blue-green-red order, colors multiplied by alpha), which only
/// Apple's software reads: its pixels are converted back. An ordinary PNG keeps its pixels. Either way the file is written
/// anew from the chunks that matter for the picture, so nothing else in an untrusted file is ever served.
/// </summary>
public static class IconPng
{
    public const int MaxSide = 1024;

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The PNG, or null when the file is no usable icon (not a PNG, too large, damaged, or a rare variant).</summary>
    public static byte[]? Normalize(byte[] file)
    {
        try
        {
            return Convert(file);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return null;
        }
    }

    private static byte[]? Convert(byte[] file)
    {
        if (!file.AsSpan().StartsWith(Signature)) return null;
        var apple = false;
        byte[]? header = null;
        var kept = new List<(string Type, byte[] Data)>();
        using var idat = new MemoryStream();
        var ended = false;
        for (var at = Signature.Length; !ended && at + 12 <= file.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at));
            if (length > file.Length - at - 12) return null;
            var type = System.Text.Encoding.ASCII.GetString(file, at + 4, 4);
            var data = file.AsSpan(at + 8, (int)length);
            switch (type)
            {
                case "CgBI": apple = true; break;
                case "IHDR": header ??= data.ToArray(); break;
                case "IDAT": idat.Write(data); break;
                case "IEND": ended = true; break;
                case "PLTE" or "tRNS" or "sRGB" or "gAMA" or "cHRM" or "iCCP" when idat.Length == 0: kept.Add((type, data.ToArray())); break;
            }

            at += 12 + (int)length;
        }

        if (!ended || header is not { Length: 13 } || idat.Length == 0) return null;
        var width = BinaryPrimitives.ReadUInt32BigEndian(header);
        var height = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
        if (width is 0 or > MaxSide || height is 0 or > MaxSide) return null;

        var pixels = idat.ToArray();
        if (apple)
        {
            // 8-bit RGB or RGBA, not interlaced: what Xcode writes.
            if (header[8] != 8 || header[9] is not (2 or 6) || header[12] != 0) return null;
            pixels = FromApple(pixels, (int)width, (int)height, header[9] == 6 ? 4 : 3);
        }

        using var png = new MemoryStream();
        png.Write(Signature);
        WriteChunk(png, "IHDR", header);
        foreach (var (type, data) in kept) WriteChunk(png, type, data);
        WriteChunk(png, "IDAT", pixels);
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>Apple's image data as PNG image data: inflated, unfiltered, reordered to RGB(A), alpha division undone, and
    /// compressed again with the "Sub" filter on every row.</summary>
    private static byte[] FromApple(byte[] deflated, int width, int height, int channels)
    {
        var stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        using (var inflate = new DeflateStream(new MemoryStream(deflated), CompressionMode.Decompress))
            inflate.ReadExactly(raw);

        var none = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var row = raw.AsSpan(y * (stride + 1) + 1, stride);
            var above = y == 0 ? none : raw.AsSpan((y - 1) * (stride + 1) + 1, stride);
            Unfilter(raw[y * (stride + 1)], row, above, channels);
        }

        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            var line = new byte[stride + 1];
            line[0] = 1; // Sub
            for (var y = 0; y < height; y++)
            {
                var row = raw.AsSpan(y * (stride + 1) + 1, stride);
                for (var x = 0; x < stride; x += channels)
                {
                    (row[x], row[x + 2]) = (row[x + 2], row[x]);
                    if (channels == 4 && row[x + 3] is > 0 and < 255 and var alpha)
                        for (var i = 0; i < 3; i++) row[x + i] = (byte)Math.Min(255, (row[x + i] * 255 + alpha / 2) / alpha);
                }

                for (var i = 0; i < stride; i++) line[i + 1] = (byte)(row[i] - (i >= channels ? row[i - channels] : 0));
                z.Write(line);
            }
        }

        return packed.ToArray();
    }

    private static void Unfilter(byte filter, Span<byte> row, ReadOnlySpan<byte> above, int channels)
    {
        if (filter > 4) throw new InvalidDataException("Unknown PNG filter.");
        for (var i = 0; i < row.Length; i++)
        {
            int left = i >= channels ? row[i - channels] : 0, up = above[i], corner = i >= channels ? above[i - channels] : 0;
            row[i] += (byte)(filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                _ => Paeth(left, up, corner),
            });
        }
    }

    private static int Paeth(int left, int up, int corner)
    {
        int estimate = left + up - corner, a = Math.Abs(estimate - left), b = Math.Abs(estimate - up), c = Math.Abs(estimate - corner);
        return a <= b && a <= c ? left : b <= c ? up : corner;
    }

    internal static void WriteChunk(Stream png, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);
        var name = System.Text.Encoding.ASCII.GetBytes(type);
        png.Write(name);
        png.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(uint.MaxValue, name), data));
        png.Write(number);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320u : crc >> 1;
        }

        return crc;
    }
}
