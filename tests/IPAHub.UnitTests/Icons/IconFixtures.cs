using System.IO.Compression;
using System.Text;

namespace IPAHub.UnitTests.Icons;

/// <summary>Files made with Python (zlib, plistlib), independently of the code under test.</summary>
internal static class IconFixtures
{
    /// <summary>4x5 RGBA in Apple's PNG variant, one row per PNG filter (0 to 4), alpha 0, 85, 128 and 255 across, and a
    /// tEXt chunk. The pixel at (x, y) was (40x+10y, 200-20y, 17xy) before its colors were multiplied by alpha.</summary>
    public static byte[] ApplePng => Convert.FromBase64String("iVBORw0KGgoAAAAEQ2dCSVAAIAIr1bN/AAAADUlIRFIAAAAEAAAABQgGAAAAYq1N2wAAAAh0RVh0c2VjcmV0AHgL95j1AAAARElEQVRjYAABZ95QhhSNBoYTFf8ZQXw2G8FQbjkZbaWo0HomkADrT2YGwW+sDMZvuBiYQQI8orzaUuzCYr6Spg4sYC0/WeAqAO+OyroAAAAASUVORK5CYII=");

    /// <summary>A binary Info.plist naming the icons AppIcon29x29 and AppIcon60x60.</summary>
    public static byte[] BinaryInfo => Convert.FromBase64String("YnBsaXN0MDDVAQIDBAUGDxAlKF1DRkJ1bmRsZUljb25zXxASQ0ZCdW5kbGVJZGVudGlmaWVyVE1hbnleVUlEZXZpY2VGYW1pbHlhVA3RBwhfEBNDRkJ1bmRsZVByaW1hcnlJY29u0gkKCw5fEBFDRkJ1bmRsZUljb25GaWxlc18QEENGQnVuZGxlSWNvbk5hbWWiDA1cQXBwSWNvbjI5eDI5XEFwcEljb242MHg2MFdBcHBJY29uXxAPb3JnLmV4YW1wbGUuYXBwrxAUERITFBUWFxgZGhscHR4fICEiIyRSYTBSYTFSYTJSYTNSYTRSYTVSYTZSYTdSYThSYTlTYTEwU2ExMVNhMTJTYTEzU2ExNFNhMTVTYTE2U2ExN1NhMThTYTE5oiYnEAEQAmEA6QAIABMAIQA2ADsASgBNAFAAZgBrAH8AkgCVAKIArwC3AMkA4ADjAOYA6QDsAO8A8gD1APgA+wD+AQIBBgEKAQ4BEgEWARoBHgEiASYBKQErAS0AAAAAAAACAQAAAAAAAAApAAAAAAAAAAAAAAAAAAABMA==");

    public static byte[] XmlInfo(string body) => Encoding.UTF8.GetBytes(
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n"
        + "<plist version=\"1.0\"><dict>" + body + "</dict></plist>");

    public static byte[] Ipa(params (string Name, byte[] Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(content);
            }

        return ms.ToArray();
    }
}
