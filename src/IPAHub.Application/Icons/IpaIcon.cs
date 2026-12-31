using System.IO.Compression;
using System.Text.RegularExpressions;

namespace IPAHub.Application.Icons;

/// <summary>
/// Finds the app's icon in an IPA (a zip): the largest PNG in the app folder that <c>Info.plist</c> names as an icon.
/// Only the zip's directory, that list and the icon are read, so the stream can fetch just those parts of a remote file.
/// </summary>
public static partial class IpaIcon
{
    private const int MaxInfoBytes = 1024 * 1024;
    private const int MaxIconBytes = 3 * 1024 * 1024;
    private const int MaxCandidates = 3;

    [GeneratedRegex(@"^Payload/[^/]+\.app/Info\.plist$", RegexOptions.CultureInvariant)]
    private static partial Regex InfoPlist();

    /// <summary>The icon as an ordinary PNG, or null when the app has none that can be shown.</summary>
    /// <exception cref="InvalidDataException">The file is not a readable IPA.</exception>
    public static async Task<byte[]?> ReadAsync(Stream ipa, CancellationToken ct)
    {
        await using var zip = await ZipArchive.CreateAsync(ipa, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, ct);
        var (info, folder) = await InfoAsync(zip, ct);
        return await IconAsync(zip, info, folder, ct);
    }

    /// <summary>The parsed <c>Info.plist</c> of the app and the app's folder in the archive.</summary>
    /// <exception cref="InvalidDataException">The file is not a readable IPA.</exception>
    internal static async Task<(object? Info, string Folder)> InfoAsync(ZipArchive zip, CancellationToken ct)
    {
        var info = zip.Entries.FirstOrDefault(e => InfoPlist().IsMatch(e.FullName))
            ?? throw new InvalidDataException("No Payload/*.app/Info.plist.");
        return (PropertyList.Parse(await BytesAsync(info, MaxInfoBytes, ct) ?? throw new InvalidDataException("Info.plist is too large.")),
            info.FullName[..^"Info.plist".Length]);
    }

    internal static async Task<byte[]?> IconAsync(ZipArchive zip, object? info, string folder, CancellationToken ct)
    {
        var names = Names(info);
        var candidates = zip.Entries
            .Where(e => e.FullName.StartsWith(folder, StringComparison.Ordinal) && e.Name.Length == e.FullName.Length - folder.Length
                && e.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && e.Length <= MaxIconBytes
                && names.Any(n => e.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.Length).Take(MaxCandidates).ToList();
        foreach (var candidate in candidates)
            if (await BytesAsync(candidate, MaxIconBytes, ct) is { } file && IconPng.Normalize(file) is { } png)
                return png;
        return null;
    }

    /// <summary>The icon names of an <c>Info.plist</c>, without extension: files in the bundle start with one of them
    /// (<c>AppIcon60x60</c> → <c>AppIcon60x60@2x.png</c>). An app that states none uses <c>Icon.png</c>, as iOS does.</summary>
    internal static IReadOnlyList<string> Names(object? info)
    {
        var names = new List<object?>();
        if (info is Dictionary<string, object?> app)
        {
            foreach (var key in new[] { "CFBundleIcons", "CFBundleIcons~ipad" })
                if (app.GetValueOrDefault(key) is Dictionary<string, object?> icons
                    && icons.GetValueOrDefault("CFBundlePrimaryIcon") is Dictionary<string, object?> primary
                    && primary.GetValueOrDefault("CFBundleIconFiles") is List<object?> files)
                    names.AddRange(files);
            if (app.GetValueOrDefault("CFBundleIconFiles") is List<object?> old) names.AddRange(old);
            names.Add(app.GetValueOrDefault("CFBundleIconFile"));
        }

        var found = names.OfType<string>().Select(n => n.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n)
            .Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return found.Count > 0 ? found : ["Icon"];
    }

    /// <summary>The entry's content; null when it is longer than <paramref name="max"/>, whatever size it declares.</summary>
    private static async Task<byte[]?> BytesAsync(ZipArchiveEntry entry, int max, CancellationToken ct)
    {
        await using var content = await entry.OpenAsync(ct);
        using var bytes = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await content.ReadAsync(buffer, ct)) > 0)
        {
            if (bytes.Length + n > max) return null;
            bytes.Write(buffer, 0, n);
        }

        return bytes.ToArray();
    }
}
