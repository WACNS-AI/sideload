using System.Text.Json;
using IPAHub.Application.Sources.Releases;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// What the release lists of code hosting services (GitHub, GitLab) have in common: each published release with an
/// <c>.ipa</c> file is a version of the app in it. The release JSON does not say which app a file holds, so ingestion opens
/// the files (<see cref="ListFiles"/>, <see cref="Ports.IAppFileReader"/>) and gives the answer back in
/// <see cref="AdapterContext.Apps"/>: a renamed file is still the same app, and a file of another app is an app of its own
/// (ADR 0017). The source's settings describe its own app; without a bundle ID there the parse fails. Without
/// <see cref="AdapterContext.Apps"/> each release gives one file, picked by name, of the source's own app.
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
    /// <summary>The release's usable .ipa files in the service's order. <paramref name="all"/>: also those that only count
    /// when no other file has the right name.</summary>
    protected abstract IEnumerable<ReleaseFile> Files(JsonElement release, AdapterContext context, bool all);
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
        var groups = new List<Group>();
        var index = -1;
        int drafts = 0, withoutIpa = 0, unlisted = 0;
        var versionLimitReported = false;

        foreach (var rel in Releases(root))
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

            var tag = JsonRead.Str(rel, AdapterSupport.Cap(limits, 100), "tag_name");
            if (tag is null)
            {
                issues.Add(path, "missing_tag", "Release has no tag_name.");
                continue;
            }

            var picked = Pick(rel, context, path, issues, ref unlisted);
            if (picked.Count == 0) withoutIpa++;
            foreach (var (app, file) in picked)
            {
                var id = app is null || app.Own ? context.BundleId! : app.EntryId;
                var group = groups.Find(g => g.Id == id && g.Prerelease == prerelease);
                if (group is null) groups.Add(group = new Group(id, app, prerelease, rel));
                if (group.Versions.Count >= limits.MaxVersionsPerEntry)
                {
                    if (!versionLimitReported)
                        issues.Add(path, "version_limit", $"Kept the first {limits.MaxVersionsPerEntry} releases per variant.");
                    versionLimitReported = true;
                    continue;
                }

                group.Versions.Add(new ParsedVersion(
                    tag,
                    null,
                    JsonRead.Date(rel, DateNames),
                    file.Url,
                    file.Size,
                    null,
                    file.Sha256,
                    JsonRead.Str(rel, AdapterSupport.Cap(limits, 8000), ChangelogName)));
            }
        }

        if (drafts > 0) issues.Add("$", "drafts_skipped", $"Skipped {drafts} {UnpublishedName} releases.");
        if (withoutIpa > 0)
            issues.Add("$", "no_ipa_asset", context.Apps is null ? $"{withoutIpa} releases have no usable https .ipa asset."
                : $"{withoutIpa} releases have no app file that can be listed.");

        // The source's own app comes first, each app's stable releases before its beta.
        var entries = groups
            .OrderBy(g => g.App is { Own: false }).ThenBy(g => groups.FindIndex(x => x.Id == g.Id)).ThenBy(g => g.Prerelease)
            .Take(limits.MaxEntries)
            .Select(g =>
            {
                var other = g.App is { Own: false } app ? app : null;
                var described = other is null or { Successor: true };
                return new ParsedEntry
                {
                    Name = other?.Name ?? name,
                    BundleId = other?.BundleId ?? context.BundleId!,
                    ExternalEntryId = g.Prerelease ? $"{g.Id}#{BetaVariant}" : g.Id,
                    Developer = context.Developer,
                    // The settings describe the source's own app; what they say is not known of another one.
                    Subtitle = described ? context.Subtitle : null,
                    Description = described ? context.Description : null,
                    IconUrl = other is null ? context.IconUrl ?? g.App?.IconUrl : other.IconUrl,
                    CategoryHint = described ? context.Category : null,
                    ModificationHint = context.Modification,
                    VariantHint = g.Prerelease ? BetaVariant : null,
                    Versions = g.Versions,
                    RawJson = RawFields(g.Newest),
                };
            }).ToList();
        if (entries.Count == 0 && index >= 0)
            issues.Add("$", "no_versions", unlisted == 0 ? "No release has a usable .ipa asset."
                : $"None of the {unlisted} app files found can be listed. The App files page says why.");

        var meta = new ParsedSourceMeta(name, context.BundleId, context.Description, context.IconUrl ?? entries.FirstOrDefault()?.IconUrl, null, Kind);
        // The message of an empty parse is its first issue: the one that says why comes first.
        var found = issues.ToList();
        return new ParsedSource(Format, Version, meta, entries, unlisted == 0 ? found : found.OrderBy(i => i.Code != "no_versions").ToList(), []);
    }

    /// <summary>One app (and channel) of the document while its versions are collected.</summary>
    private sealed record Group(string Id, ListedApp? App, bool Prerelease, JsonElement Newest)
    {
        public List<ParsedVersion> Versions { get; } = [];
    }

    private static IEnumerable<JsonElement> Releases(JsonElement root) =>
        root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : [root];

    /// <summary>How many releases the document holds.</summary>
    public static int Count(JsonElement root) => root.ValueKind == JsonValueKind.Array ? root.GetArrayLength() : 1;

    /// <summary>Every app file of the document's published releases, whatever its name, in the document's order.</summary>
    public IReadOnlyList<AppFile> ListFiles(JsonElement root, AdapterContext context)
    {
        var files = new List<AppFile>();
        var index = -1;
        foreach (var rel in Releases(root))
        {
            index++;
            if (rel.ValueKind != JsonValueKind.Object || IsUnpublished(rel) || (IsPrerelease(rel) && !context.IncludePrereleases)) continue;
            if (JsonRead.Str(rel, 100, "tag_name") is not { } tag) continue;
            var picked = Files(rel, context, all: false).FirstOrDefault(f => Matches(f, context))?.Url;
            files.AddRange(Files(rel, context, all: true).Select(f => new AppFile(AppFile.KeyOf(f.Url, f.Size, f.Sha256), f.Name, f.Url, f.Size, tag,
                JsonRead.Date(rel, DateNames), index, f.Url == picked)));
        }

        return files.DistinctBy(f => f.Key).ToList();
    }

    protected sealed record ReleaseFile(string Name, string Url, long? Size = null, string? Sha256 = null);

    protected static bool IsIpa(string? name) => name is not null && name.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase);

    protected static bool Matches(ReleaseFile file, AdapterContext context) =>
        context.AssetPattern is not { } pattern || AdapterSupport.WildcardMatch(file.Name, pattern);

    /// <summary>The files of a release to list, at most one per app. Without <see cref="AdapterContext.Apps"/>: the first .ipa
    /// (in the service's order) whose name matches the source's asset pattern, or the first .ipa when no pattern is set;
    /// several candidates are reported, never merged or guessed between.</summary>
    private List<(ListedApp? App, ReleaseFile File)> Pick(JsonElement rel, AdapterContext context, string path, ParseIssueCollector issues, ref int unlisted)
    {
        if (context.Apps is { } apps)
        {
            var listed = new List<(ListedApp?, ReleaseFile)>();
            foreach (var file in Files(rel, context, all: true).DistinctBy(f => f.Url))
            {
                if (apps.TryGetValue(AppFile.KeyOf(file.Url, file.Size, file.Sha256), out var app)) listed.Add((app, file));
                else unlisted++;
            }

            return listed;
        }

        var candidates = Files(rel, context, all: false).Where(f => Matches(f, context)).ToList();
        if (candidates.Count > 1)
            issues.Add(path, "multiple_ipa_assets", $"{candidates.Count} .ipa assets; used the first. Set 'assetPattern' to choose.");
        return candidates.Take(1).Select(f => ((ListedApp?)null, f)).ToList();
    }
}
