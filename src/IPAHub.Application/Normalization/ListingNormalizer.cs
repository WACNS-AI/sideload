using System.Security.Cryptography;
using System.Text;
using IPAHub.Application.Sources;
using IPAHub.Domain;

namespace IPAHub.Application.Normalization;

public sealed record NormalizedVersion(
    string VersionRaw,
    string BuildRaw,
    DateTimeOffset? ReleaseDate,
    string DownloadUrl,
    string DownloadUrlHash,
    long? SizeBytes,
    string? MinOS,
    string? Sha256Claimed,
    string? Changelog,
    string MetadataHash);

/// <summary>A parsed entry after cleaning, classification and variant keying; ready for the upsert.</summary>
public sealed record NormalizedListing
{
    public required string CanonicalBundleId { get; init; }
    public required string Name { get; init; }
    public required string OriginalName { get; init; }
    public required string VariantKey { get; init; }
    public required string VariantLabel { get; init; }
    public required ModificationType Modification { get; init; }
    public required AppCategory Category { get; init; }
    public string? ExternalEntryId { get; init; }
    public string? Developer { get; init; }
    public string? DeveloperKey { get; init; }
    public string? Subtitle { get; init; }
    public string? Description { get; init; }
    public string? IconUrl { get; init; }
    public IReadOnlyList<string> Screenshots { get; init; } = [];
    public IReadOnlyList<string> Tags { get; init; } = [];
    public required IReadOnlyList<NormalizedVersion> Versions { get; init; }
    public string? RawJson { get; init; }
}

/// <summary>
/// Cleans and keys parsed entries (spec §8). Variant key rules, in order:
/// 1. An explicit upstream variant hint ("beta", a section name) is part of the key.
/// 2. A Modified/OpenSource hint from the upstream is part of the key.
/// 3. The normalized display name is part of the key, so "YouTube" and "YouTube Plus" with the same bundle ID stay
///    separate variants; the same name from two sources lands on the same variant.
/// Names never decide the modification type (spec §8); only explicit upstream hints do.
/// Admins can merge or split variants afterwards; the rule version is recorded with each decision.
/// </summary>
public sealed class ListingNormalizer(Classifier classifier)
{
    public const string RuleVersion = "variant-key/1";

    public IReadOnlyList<NormalizedListing> Normalize(IEnumerable<ParsedEntry> entries)
    {
        var result = new List<NormalizedListing>();
        foreach (var e in entries)
        {
            var n = Normalize(e);
            if (n is not null) result.Add(n);
        }

        // One source may list the same variant twice; keep the first and merge versions (dedupe by version+build).
        return result
            .GroupBy(l => (l.CanonicalBundleId, l.VariantKey))
            .Select(g => g.Count() == 1 ? g.First() : g.First() with
            {
                Versions = g.SelectMany(x => x.Versions).DistinctBy(v => (v.VersionRaw, v.BuildRaw)).ToList(),
            })
            .ToList();
    }

    public NormalizedListing? Normalize(ParsedEntry e)
    {
        if (!BundleIdentifier.IsValid(e.BundleId)) return null;
        var name = TextNormalizer.Clean(e.Name, 200);
        if (name is null) return null;

        var versions = e.Versions
            .Where(v => v.DownloadUrl is not null)
            .Select(NormalizeVersion)
            .Where(v => v is not null)
            .Select(v => v!)
            .DistinctBy(v => (v.VersionRaw, v.BuildRaw))
            .ToList();
        if (versions.Count == 0) return null;

        var nameKey = TextNormalizer.NameKey(name);
        var hint = TextNormalizer.NameKey(e.VariantHint);
        var modPart = e.ModificationHint is ModificationType.Modified or ModificationType.OpenSource
            ? e.ModificationHint.ToString().ToLowerInvariant()
            : string.Empty;
        var keyParts = new[] { modPart, nameKey, hint }.Where(p => p.Length > 0);
        var variantKey = string.Join(':', keyParts);
        if (variantKey.Length == 0) variantKey = "default";
        if (variantKey.Length > 150) variantKey = variantKey[..100] + ":" + ShortHash(variantKey);

        var label = name;
        if (!string.IsNullOrEmpty(e.VariantHint)) label = $"{name} – {TextNormalizer.Clean(e.VariantHint, 60)}";

        var developer = TextNormalizer.Clean(e.Developer, 200);
        return new NormalizedListing
        {
            CanonicalBundleId = BundleIdentifier.Canonical(e.BundleId),
            Name = name,
            OriginalName = e.Name,
            VariantKey = variantKey,
            VariantLabel = TextNormalizer.Clean(label, 200)!,
            Modification = e.ModificationHint,
            Category = classifier.Classify(e),
            ExternalEntryId = TextNormalizer.Clean(e.ExternalEntryId, 191),
            Developer = developer,
            DeveloperKey = developer is null ? null : TextNormalizer.NameKey(developer) is { Length: > 0 } k ? k[..Math.Min(k.Length, 200)] : null,
            Subtitle = TextNormalizer.Clean(e.Subtitle, 300),
            Description = TextNormalizer.Clean(e.Description, 16_000, multiline: true),
            IconUrl = AccountPicture.Is(e.IconUrl) ? null : e.IconUrl,
            Screenshots = e.Screenshots,
            Tags = e.Tags.Select(t => TextNormalizer.Clean(t, 64)).Where(t => t is not null).Select(t => t!).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList(),
            Versions = versions,
            RawJson = e.RawJson,
        };
    }

    private static NormalizedVersion? NormalizeVersion(ParsedVersion v)
    {
        var version = TextNormalizer.Clean(v.VersionRaw, 100);
        if (version is null || v.DownloadUrl is null) return null;
        var build = TextNormalizer.Clean(v.BuildRaw, 100) ?? string.Empty;
        var size = v.SizeBytes is > 0 and < 50L * 1024 * 1024 * 1024 ? v.SizeBytes : null;
        var minOs = TextNormalizer.Clean(v.MinOS, 32);
        var changelog = TextNormalizer.Clean(v.Changelog, 8000, multiline: true);
        var metaHash = Sha($"{version}\n{build}\n{v.ReleaseDate:O}\n{v.DownloadUrl}\n{size}\n{minOs}\n{v.Sha256Claimed}\n{changelog}");
        return new NormalizedVersion(version, build, v.ReleaseDate, v.DownloadUrl, UrlCanonicalizer.Hash(v.DownloadUrl), size,
            minOs, v.Sha256Claimed, changelog, metaHash);
    }

    private static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static string ShortHash(string s) => Sha(s)[..16];
}
