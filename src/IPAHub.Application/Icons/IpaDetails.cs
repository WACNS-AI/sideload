using System.IO.Compression;
using IPAHub.Application.Sources.Releases;
using IPAHub.Domain;

namespace IPAHub.Application.Icons;

/// <summary>What an app file says about itself. Null means the file does not state it. <c>Doubt</c>: why it looks copied or
/// modified, or is not for an iPhone.</summary>
public sealed record IpaDetails(string BundleId, string Name, string Version, string? Build, string? MinOS, byte[]? IconPng, string? Doubt = null)
{
    /// <summary>Reads the zip's directory, <c>Info.plist</c> and the icon, nothing else, so the stream can fetch just those
    /// parts of a remote file.</summary>
    /// <exception cref="InvalidDataException">Not a readable IPA, or one without a bundle ID or a version.</exception>
    public static async Task<IpaDetails> ReadAsync(Stream ipa, CancellationToken ct)
    {
        await using var zip = await ZipArchive.CreateAsync(ipa, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, ct);
        var (info, folder) = await IpaIcon.InfoAsync(zip, ct);
        var app = info as Dictionary<string, object?> ?? throw new InvalidDataException("Info.plist is not a dictionary.");
        string? Text(string key) => app.GetValueOrDefault(key) is string s && s.Trim() is { Length: > 0 } t ? t[..Math.Min(t.Length, 200)] : null;

        var bundle = Text("CFBundleIdentifier");
        if (!BundleIdentifier.IsValid(bundle)) throw new InvalidDataException("The app states no valid bundle ID.");
        var build = Text("CFBundleVersion");
        var version = Text("CFBundleShortVersionString") ?? build ?? throw new InvalidDataException("The app states no version.");
        var name = Text("CFBundleDisplayName") ?? Text("CFBundleName") ?? bundle!;
        return new IpaDetails(bundle!, name, version, build, Text("MinimumOSVersion"), await IpaIcon.IconAsync(zip, info, folder, ct),
            AppDoubts.InFile(zip.Entries.Select(e => e.FullName))
            ?? AppDoubts.InPlatforms((app.GetValueOrDefault("CFBundleSupportedPlatforms") as IEnumerable<object?>)?.OfType<string>()));
    }
}
