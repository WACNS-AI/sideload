using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// What the release lists of code hosting services (GitHub, GitLab) have in common: each published release with an
/// <c>.ipa</c> file is one version of one app. The release JSON has no bundle ID, app name or icon, so they come from the
/// source's settings (<see cref="AdapterContext"/>); without a bundle ID the parse fails. Without an icon in the settings
/// ingestion reads it from the app file (<see cref="Ports.IAppIconReader"/>).
/// </summary>
public abstract class ReleaseListAdapter : ISourceAdapter
{
    public const string BetaVariant = "beta";

    public abstract SourceFormat Format { get; }
    public abstract string Version { get; }

    /// <summary>The service's name, for messages.</summary>
    protected abstract string Service { get; }
    /// <summary>The format's name in the parsed source's metadata.</summary>
    protected abstract string Kind { get; }
    /// <summary>What the service calls a release that is not published yet.</summary>
    protected abstract string UnpublishedName { get; }
    protected abstract string[] DateNames { get; }
    protected abstract string ChangelogName { get; }

    protected abstract bool IsRelease(JsonElement e);
    protected abstract bool IsUnpublished(JsonElement release);
    protected virtual bool IsPrerelease(JsonElement release) => false;
    /// <summary>The release's usable .ipa files in the service's order.</summary>
    protected abstract IEnumerable<ReleaseFile> Files(JsonElement release, AdapterContext context);
    protected abstract string? RawFields(JsonElement release);

    /// <summary>An array whose sampled objects all have the service's release shape scores 90 (60 when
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

    public ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null)
    {
        if (root.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            throw new SourceFormatException("Root is neither a release array nor a release object.");
        if (root.ValueKind == JsonValueKind.Object && !IsRelease(root))
            throw new SourceFormatException($"Root object is not a {Service} release (needs 'tag_name' and 'assets').");

        context ??= AdapterContext.Empty;
        if (!BundleIdentifier.IsValid(context.BundleId))
            throw new SourceFormatException(
                Service + " releases source needs a bundle ID in its settings (SettingsJson: {\"bundleId\": \"com.example.app\"}).");
        var name = context.Name ?? context.SourceName;
        if (name is null)
            throw new SourceFormatException(Service + " releases source needs an app name in its settings (SettingsJson: {\"name\": \"…\"}).");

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

            if (IsUnpublished(rel))
            {
                drafts++;
                continue;
            }

            var prerelease = IsPrerelease(rel);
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

            var asset = PickAsset(rel, context, path, issues);
            if (asset is null)
            {
                withoutIpa++;
                continue;
            }

            target.Add(new ParsedVersion(
                tag,
                null,
                JsonRead.Date(rel, DateNames),
                asset.Url,
                asset.Size,
                null,
                asset.Sha256,
                JsonRead.Str(rel, AdapterSupport.Cap(limits, 8000), ChangelogName)));
            newest ??= rel;
        }

        if (drafts > 0) issues.Add("$", "drafts_skipped", $"Skipped {drafts} {UnpublishedName} releases.");
        if (withoutIpa > 0) issues.Add("$", "no_ipa_asset", $"{withoutIpa} releases have no usable https .ipa asset.");

        var entries = new List<ParsedEntry>();
        var icon = context.IconUrl;
        var raw = newest is { } n ? RawFields(n) : null;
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

        var meta = new ParsedSourceMeta(name, context.BundleId, context.Description, icon, null, Kind);
        return new ParsedSource(Format, Version, meta, entries, issues.ToList(), []);
    }

    protected sealed record ReleaseFile(string Name, string Url, long? Size = null, string? Sha256 = null);

    protected static bool IsIpa(string? name) => name is not null && name.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase);

    protected static bool Matches(ReleaseFile file, AdapterContext context) =>
        context.AssetPattern is not { } pattern || AdapterSupport.WildcardMatch(file.Name, pattern);

    /// <summary>The release's .ipa file: the first (in the service's order) whose name matches the source's asset pattern,
    /// or the first .ipa when no pattern is set. Several candidates are reported, never merged or guessed between.</summary>
    private ReleaseFile? PickAsset(JsonElement rel, AdapterContext context, string path, ParseIssueCollector issues)
    {
        var candidates = Files(rel, context).Where(f => Matches(f, context)).ToList();
        if (candidates.Count > 1)
            issues.Add(path, "multiple_ipa_assets", $"{candidates.Count} .ipa assets; used the first. Set 'assetPattern' to choose.");
        return candidates.FirstOrDefault();
    }
}
