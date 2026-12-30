using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using IPAHub.Application.Icons;

namespace IPAHub.UnitTests.Icons;

/// <summary>Finding and converting the icon inside an app file (ADR 0015).</summary>
public class IconReadingTests
{
    /// <summary>Chunk types and the pixels of a PNG whose rows all use filter 1 (what the converter writes).</summary>
    private static (List<string> Types, byte[] Pixels) Decode(byte[] png, int stride, int channels)
    {
        var types = new List<string>();
        using var idat = new MemoryStream();
        for (var at = 8; at < png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            types.Add(Encoding.ASCII.GetString(png, at + 4, 4));
            if (types[^1] == "IDAT") idat.Write(png, at + 8, length);
            at += 12 + length;
        }

        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var pixels = new List<byte>();
        foreach (var row in raw.ToArray().Chunk(stride + 1))
        {
            Assert.Equal(1, row[0]);
            for (var i = 1; i <= stride; i++)
            {
                if (i > channels) row[i] += row[i - channels];
                pixels.Add(row[i]);
            }
        }

        return (types, pixels.ToArray());
    }

    [Fact]
    public void Apples_png_variant_becomes_an_ordinary_png_with_the_original_colors()
    {
        var png = IconPng.Normalize(IconFixtures.ApplePng);

        Assert.NotNull(png);
        var (types, p) = Decode(png!, 16, 4);
        Assert.Equal(["IHDR", "IDAT", "IEND"], types); // no CgBI, and no text of the untrusted file
        for (var y = 0; y < 5; y++)
            for (var x = 0; x < 4; x++)
            {
                var at = (y * 4 + x) * 4;
                int alpha = new[] { 0, 85, 128, 255 }[x];
                Assert.Equal(alpha, p[at + 3]);
                if (alpha == 0) continue;
                var tolerance = alpha == 255 ? 0 : 2; // multiplying by alpha rounded
                Assert.InRange(p[at], 40 * x + 10 * y - tolerance, 40 * x + 10 * y + tolerance);
                Assert.InRange(p[at + 1], 200 - 20 * y - tolerance, 200 - 20 * y + tolerance);
                Assert.InRange(p[at + 2], 17 * x * y - tolerance, 17 * x * y + tolerance);
            }
    }

    [Fact]
    public void An_ordinary_png_keeps_its_image_data_and_loses_the_rest()
    {
        var once = IconPng.Normalize(IconFixtures.ApplePng)!;
        Assert.Equal(once, IconPng.Normalize([.. once, .. "<script>"u8]));
    }

    [Fact]
    public void Damaged_or_oversized_images_are_no_icon()
    {
        var apple = IconFixtures.ApplePng;
        Assert.Null(IconPng.Normalize([]));
        Assert.Null(IconPng.Normalize("GIF89a"u8.ToArray()));
        for (var cut = 0; cut < apple.Length; cut++) Assert.Null(IconPng.Normalize(apple[..cut]));

        var huge = (byte[])apple.Clone();
        BinaryPrimitives.WriteInt32BigEndian(huge.AsSpan(8 + 16 + 8), 100_000); // the width, after the CgBI chunk
        Assert.Null(IconPng.Normalize(huge));
    }

    [Fact]
    public void Binary_property_list_is_read()
    {
        var info = Assert.IsType<Dictionary<string, object?>>(PropertyList.Parse(IconFixtures.BinaryInfo));
        Assert.Equal("org.example.app", info["CFBundleIdentifier"]);
        Assert.Equal("é", info["名"]);
        Assert.Equal(20, Assert.IsType<List<object?>>(info["Many"]).Count);
        Assert.Equal(["AppIcon29x29", "AppIcon60x60"], IpaIcon.Names(info));
    }

    [Fact]
    public void Malformed_property_lists_are_invalid_data_and_never_hang()
    {
        var good = IconFixtures.BinaryInfo;
        for (var i = 8; i < good.Length; i++)
        {
            var bad = (byte[])good.Clone();
            bad[i] ^= 0xFF;
            try { PropertyList.Parse(bad); } catch (InvalidDataException) { }
        }

        // An array that contains itself twice.
        byte[] loop = [.. "bplist00"u8, 0xA2, 0, 0, 8, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 11];
        Assert.Throws<InvalidDataException>(() => PropertyList.Parse(loop));
        Assert.Throws<InvalidDataException>(() => PropertyList.Parse("<plist><dict>"u8.ToArray()));
        Assert.Throws<InvalidDataException>(() => PropertyList.Parse(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<array>", 5000)))));
    }

    /// <summary>An array of 200 references to one 100,000-character text: 120 KB that would become 40 MB in memory (a file of
    /// the allowed size could reach gigabytes).</summary>
    [Fact]
    public void A_text_referred_to_many_times_does_not_fill_the_memory()
    {
        const int references = 200, length = 100_000;
        byte[] bomb =
        [
            .. "bplist00"u8,
            0xAF, 0x10, references, .. Enumerable.Repeat((byte)1, references), // object 0, at 8
            0x5F, 0x12, 0, 1, 0x86, 0xA0, .. Enumerable.Repeat((byte)'a', length), // object 1, at 211
            0, 0, 0, 8, 0, 0, 0, 211,
            0, 0, 0, 0, 0, 0, 4, 1, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 1, 0x87, 0x79, // the table, at 211 + 6 + 100,000
        ];
        var before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Record.Exception(() => PropertyList.Parse(bomb));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8 * 1024 * 1024);
        Assert.Contains("too much text", Assert.IsType<InvalidDataException>(ex).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_largest_icon_named_by_the_app_is_used()
    {
        var info = IconFixtures.XmlInfo("<key>CFBundleIcons</key><dict><key>CFBundlePrimaryIcon</key><dict><key>CFBundleIconFiles</key>"
            + "<array><string>AppIcon60x60</string></array></dict></dict>");
        var small = IconPng.Normalize(IconFixtures.ApplePng)!;
        var ipa = IconFixtures.Ipa(
            ("Payload/A.app/Info.plist", info),
            ("Payload/A.app/AppIcon60x60@2x.png", IconFixtures.ApplePng),
            ("Payload/A.app/AppIcon60x60@3x.png", new byte[5000]), // larger, but damaged: the next one is used
            ("Payload/A.app/Splash.png", new byte[9000]),
            ("Payload/A.app/PlugIns/B.appex/Info.plist", "x"u8.ToArray()),
            ("Payload/A.app/PlugIns/B.appex/AppIcon60x60@3x.png", new byte[9000]));

        Assert.Equal(small, await IpaIcon.ReadAsync(new MemoryStream(ipa), CancellationToken.None));
    }

    [Fact]
    public async Task An_app_that_names_no_icon_uses_icon_png_or_has_none()
    {
        var info = IconFixtures.XmlInfo("<key>CFBundleName</key><string>A</string>");
        Assert.NotNull(await IpaIcon.ReadAsync(new MemoryStream(IconFixtures.Ipa(
            ("Payload/A.app/Info.plist", info), ("Payload/A.app/Icon.png", IconFixtures.ApplePng))), CancellationToken.None));
        Assert.Null(await IpaIcon.ReadAsync(new MemoryStream(IconFixtures.Ipa(
            ("Payload/A.app/Info.plist", info), ("Payload/A.app/Logo.png", IconFixtures.ApplePng))), CancellationToken.None));
    }

    [Fact]
    public async Task A_file_that_is_no_ipa_is_invalid_data()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => IpaIcon.ReadAsync(new MemoryStream(new byte[500]), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => IpaIcon.ReadAsync(new MemoryStream(IconFixtures.Ipa(("a.txt", [1]))), CancellationToken.None));
    }
}
