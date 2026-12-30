using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// The JSON array returned by <c>GET https://api.github.com/repos/{owner}/{repo}/releases</c> (or the single object of
/// <c>/releases/latest</c> / <c>/releases/tags/{tag}</c>). Each non-draft release with an <c>.ipa</c> asset is one version:
/// <c>tag_name</c> → version, <c>published_at</c> → date, asset <c>browser_download_url</c>/<c>size</c>/<c>digest</c>,
/// <c>body</c> → changelog. Prereleases form a separate "beta" variant. The release JSON has no bundle ID or app name,
/// so they come from the source's settings (<see cref="AdapterContext"/>); without a bundle ID the parse fails.
/// Without an icon in the settings, the icon is the repository owner's GitHub picture.
/// Field mapping and research notes: docs/formats/source-formats.md.
/// </summary>
public sealed class GitHubReleasesAdapter : ISourceAdapter
{
    public SourceFormat Format => SourceFormat.GitHubReleases;
    public string Version => "github-releases/2";

    public const string BetaVariant = "beta";

    /// <summary>An array whose sampled objects all have <c>tag_name</c> and an <c>assets</c> array scores 90 (60 when
    /// only some do); a single such object scores 80.</summary>
    public int Detect(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object) return IsRelease(root) ? 80 : 0;
        if (root.ValueKind != JsonValueKind.Array) return 0;

        int sampled = 0, releases = 0;
        foreach (var e in root.EnumerateArray())
        {
            if (sampled >= 5) break;
            sampled++;
            if (IsRelease(e)) releases++;
        }

        if (releases == 0) return 0;
        return releases == sampled ? 90 : 60;
    }

    private static bool IsRelease(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object &&
        JsonRead.Prop(e, "tag_name") is { ValueKind: JsonValueKind.String } &&
        JsonRead.Prop(e, "assets") is { ValueKind: JsonValueKind.Array };

    public ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null)
    {
        if (root.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            throw new SourceFormatException("Root is neither a release array nor a release object.");
        if (root.ValueKind == JsonValueKind.Object && !IsRelease(root))
            throw new SourceFormatException("Root object is not a GitHub release (needs 'tag_name' and 'assets').");

        context ??= AdapterContext.Empty;
        if (!BundleIdentifier.IsValid(context.BundleId))
            throw new SourceFormatException(
                "GitHub releases source needs a bundle ID in its settings (SettingsJson: {\"bundleId\": \"com.example.app\"}).");
        var name = context.Name ?? context.SourceName;
        if (name is null)
            throw new SourceFormatException("GitHub releases source needs an app name in its settings (SettingsJson: {\"name\": \"…\"}).");

        var issues = new ParseIssueCollector(limits.MaxIssues);
        var stable = new List<ParsedVersion>();
        var beta = new List<ParsedVersion>();
        var releases = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];
        int index = -1, drafts = 0, withoutIpa = 0;
        var versionLimitReported = false;
        JsonElement? newest = null;

        foreach (var rel in releases)
        {
            index++;
            var path = $"[{index}]";
            if (rel.ValueKind != JsonValueKind.Object)
            {
                issues.Add(path, "not_object", "Release is not an object.");
                continue;
            }

            if (JsonRead.Bool(rel, "draft") == true)
            {
                drafts++;
                continue;
            }

            var prerelease = JsonRead.Bool(rel, "prerelease") == true;
            if (prerelease && !context.IncludePrereleases) continue;

            var target = prerelease ? beta : stable;
            if (target.Count >= limits.MaxVersionsPerEntry)
            {
                if (!versionLimitReported)
                    issues.Add(path, "version_limit", $"Kept the first {limits.MaxVersionsPerEntry} releases per variant.");
                versionLimitReported = true;
                continue;
            }

            var tag = JsonRead.Str(rel, AdapterSupport.Cap(limits, 100), "tag_name");
            if (tag is null)
            {
                issues.Add(path, "missing_tag", "Release has no tag_name.");
                continue;
            }

            var asset = PickAsset(rel, context.AssetPattern, path, issues);
            if (asset is null)
            {
                withoutIpa++;
                continue;
            }

            target.Add(new ParsedVersion(
                tag,
                null,
                JsonRead.Date(rel, "published_at", "created_at"),
                asset.Value.Url,
                asset.Value.Size,
                null,
                asset.Value.Sha256,
                JsonRead.Str(rel, AdapterSupport.Cap(limits, 8000), "body")));
            newest ??= rel;
        }

        if (drafts > 0) issues.Add("$", "drafts_skipped", $"Skipped {drafts} draft releases.");
        if (withoutIpa > 0) issues.Add("$", "no_ipa_asset", $"{withoutIpa} releases have no usable https .ipa asset.");

        var entries = new List<ParsedEntry>();
        var icon = context.IconUrl ?? OwnerPicture(newest);
        var raw = newest is { } n ? JsonRead.Subset(n, ["html_url"]) : null;
        ParsedEntry Entry(IReadOnlyList<ParsedVersion> versions, string? variant) => new()
        {
            Name = name,
            BundleId = context.BundleId!,
            ExternalEntryId = variant is null ? context.BundleId : $"{context.BundleId}#{variant}",
            Developer = context.Developer,
            Subtitle = context.Subtitle,
            Description = context.Description,
            IconUrl = icon,
            CategoryHint = context.Category,
            ModificationHint = context.Modification,
            VariantHint = variant,
            Versions = versions,
            RawJson = raw,
        };

        if (stable.Count > 0 && limits.MaxEntries > 0) entries.Add(Entry(stable, null));
        if (beta.Count > 0 && entries.Count < limits.MaxEntries) entries.Add(Entry(beta, BetaVariant));
        if (entries.Count == 0 && index >= 0 && stable.Count + beta.Count == 0)
            issues.Add("$", "no_versions", "No release has a usable .ipa asset.");

        var meta = new ParsedSourceMeta(name, context.BundleId, context.Description, icon, null, "github-releases");
        return new ParsedSource(Format, Version, meta, entries, issues.ToList(), []);
    }

    /// <summary><c>https://github.com/{owner}.png</c>, GitHub's address for an account's picture, from the release's
    /// <c>html_url</c>; null when that is not a github.com repository address.</summary>
    private static string? OwnerPicture(JsonElement? release)
    {
        if (release is not { } r || JsonRead.Url(r, "html_url") is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) || uri.Segments.Length < 3) return null;
        var owner = uri.Segments[1].TrimEnd('/');
        return owner.Length is > 0 and <= 39 && owner.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') ? $"https://github.com/{owner}.png" : null;
    }

    private readonly record struct Asset(string Url, long? Size, string? Sha256);

    /// <summary>The release's .ipa asset: the first (in GitHub's order) whose name matches the source's asset pattern,
    /// or the first .ipa when no pattern is set. Several candidates are reported, never merged or guessed between.</summary>
    private static Asset? PickAsset(JsonElement rel, string? pattern, string path, ParseIssueCollector issues)
    {
        Asset? chosen = null;
        var candidates = 0;
        var scanned = 0;
        foreach (var a in JsonRead.Array(rel, "assets"))
        {
            if (++scanned > 500) break;
            if (a.ValueKind != JsonValueKind.Object) continue;
            var assetName = JsonRead.Str(a, 300, "name");
            if (assetName is null || !assetName.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)) continue;
            if (pattern is not null && !AdapterSupport.WildcardMatch(assetName, pattern)) continue;
            if (JsonRead.Str(a, 32, "state") is { } state && !string.Equals(state, "uploaded", StringComparison.OrdinalIgnoreCase)) continue;
            var url = JsonRead.Url(a, "browser_download_url");
            if (url is null) continue;
            candidates++;
            chosen ??= new Asset(url, JsonRead.Size(a, "size"), JsonRead.Sha256(a, "digest"));
        }

        if (candidates > 1)
            issues.Add(path, "multiple_ipa_assets", $"{candidates} .ipa assets; used the first. Set 'assetPattern' to choose.");
        return chosen;
    }
}
