using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// AltStore source format (https://faq.altstore.io/developers/make-a-source), also read by SideStore, Feather and
/// LiveContainer. Handles both the current shape (<c>versions[]</c>) and the legacy flat shape (<c>version</c>,
/// <c>versionDate</c>, <c>downloadURL</c> on the app object). Field mapping: docs/formats/source-formats.md.
/// </summary>
public sealed class AltStoreAdapter : ISourceAdapter
{
    public SourceFormat Format => SourceFormat.AltStore;
    public string Version => "altstore/2";

    private static readonly string[] RawKeep = ["tintColor", "category", "beta", "patreon", "appPermissions", "headerURL", "marketplaceID"];

    /// <summary>
    /// Any app with a <c>versions</c> array makes this AltStore (70–100). A document whose apps are all flat is the
    /// legacy AltStore shape (55) unless it carries ESign markers (<c>down</c> links, ESign root keys), where the ESign
    /// adapter scores higher. An empty <c>apps</c> array with a name or identifier is an empty AltStore source (55).
    /// The <c>apps</c> key must be lower-case, and a root <c>META</c> object (Scarlet) caps the score at 20.
    /// </summary>
    public int Detect(JsonElement root)
    {
        var shape = AppsShape.Of(root);
        if (!shape.HasAppsArray) return 0;
        if (shape.RootHasScarletMeta) return 20; // a Scarlet repo with a section literally named "apps"
        if (shape.Objects == 0) return shape.RootHasIdentity ? 55 : 35;

        if (shape.WithVersionsArray > 0)
        {
            var score = 70 + Math.Min(20, shape.WithBundleId * 4) + (JsonRead.Has(root, "identifier") ? 10 : 0);
            if (shape.WithDown > 0) score -= 10;
            return Math.Clamp(score, 0, 100);
        }

        if (shape.WithBundleId == 0) return 30;
        if (shape.WithDown > 0 || shape.RootHasESignMarkers || shape.WithESignAppMarkers > 0) return 25;
        return 55;
    }

    public ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new SourceFormatException("Root is not a JSON object.");
        if (JsonRead.Prop(root, "apps") is not { ValueKind: JsonValueKind.Array } apps)
            throw new SourceFormatException("Missing 'apps' array.");

        var hasVersions = apps.EnumerateArray().Take(AppsShape.SampleSize * 5)
            .Any(a => JsonRead.Prop(a, "versions") is { ValueKind: JsonValueKind.Array });
        var meta = new ParsedSourceMeta(
            JsonRead.Str(root, AdapterSupport.Cap(limits, 200), "name"),
            JsonRead.Str(root, AdapterSupport.Cap(limits, 255), "identifier"),
            JsonRead.Str(root, AdapterSupport.Cap(limits, 4000), "description", "subtitle"),
            JsonRead.Url(root, "iconURL"),
            JsonRead.Url(root, "website"),
            hasVersions ? "v2" : "v1");

        var issues = new ParseIssueCollector(limits.MaxIssues);
        var entries = new List<ParsedEntry>();
        var index = -1;
        foreach (var app in apps.EnumerateArray())
        {
            index++;
            if (entries.Count >= limits.MaxEntries)
            {
                issues.Add("apps", "entry_limit", $"Stopped after {limits.MaxEntries} entries.");
                break;
            }

            var path = $"apps[{index}]";
            if (app.ValueKind != JsonValueKind.Object)
            {
                issues.Add(path, "not_object", "Entry is not an object.");
                continue;
            }

            var entry = ParseApp(app, path, limits, issues);
            if (entry is not null) entries.Add(entry);
        }

        AdapterSupport.ReportDuplicateBundleIds(entries, issues);
        return new ParsedSource(Format, Version, meta, entries, issues.ToList(),
            AdapterSupport.LinkedSources(root, limits.MaxLinkedSources, "sources", "repos"));
    }

    private static ParsedEntry? ParseApp(JsonElement app, string path, ParseLimits limits, ParseIssueCollector issues)
    {
        var name = JsonRead.Str(app, AdapterSupport.Cap(limits, 200), "name");
        var bundle = JsonRead.Str(app, BundleIdentifier.MaxLength, "bundleIdentifier", "bundleID");
        if (name is null)
        {
            issues.Add(path, "missing_name", "App has no name.");
            return null;
        }

        if (!BundleIdentifier.IsValid(bundle))
        {
            issues.Add(path, "bad_bundle_id", "App has no valid bundleIdentifier.");
            return null;
        }

        var versions = new List<ParsedVersion>();
        var vIndex = -1;
        foreach (var v in JsonRead.Array(app, "versions"))
        {
            vIndex++;
            if (versions.Count >= limits.MaxVersionsPerEntry)
            {
                issues.Add($"{path}.versions", "version_limit", $"Kept the first {limits.MaxVersionsPerEntry} versions.");
                break;
            }

            var pv = ParseVersion(v, $"{path}.versions[{vIndex}]", limits, issues);
            if (pv is not null) versions.Add(pv);
        }

        if (versions.Count == 0 && limits.MaxVersionsPerEntry > 0)
        {
            // Legacy flat shape.
            var flat = ParseVersion(app, path, limits, issues, legacy: true);
            if (flat is not null) versions.Add(flat);
        }

        if (versions.Count == 0)
        {
            issues.Add(path, "no_versions", "App has no usable version.");
            return null;
        }

        var beta = JsonRead.Bool(app, "beta");
        var category = JsonRead.Str(app, AdapterSupport.Cap(limits, 64), "category");
        return new ParsedEntry
        {
            Name = name,
            BundleId = bundle!,
            ExternalEntryId = bundle,
            Developer = JsonRead.Str(app, AdapterSupport.Cap(limits, 200), "developerName"),
            Subtitle = JsonRead.Str(app, AdapterSupport.Cap(limits, 300), "subtitle"),
            Description = JsonRead.Str(app, limits.MaxStringLength, "localizedDescription", "description"),
            IconUrl = JsonRead.Url(app, "iconURL"),
            CategoryHint = category,
            // Only an explicit upstream label ("Tweaked") marks a modified build; AltStore's own category enum has none.
            ModificationHint = AdapterSupport.IsModifiedLabel(category) ? ModificationType.Modified : ModificationType.Unknown,
            VariantHint = beta == true ? "beta" : null,
            Screenshots = AdapterSupport.Screenshots(app, limits.MaxScreenshotsPerEntry, "screenshotURLs"),
            Versions = versions,
            RawJson = JsonRead.Subset(app, RawKeep),
        };
    }

    private static ParsedVersion? ParseVersion(JsonElement v, string path, ParseLimits limits, ParseIssueCollector issues, bool legacy = false)
    {
        if (v.ValueKind != JsonValueKind.Object)
        {
            if (!legacy) issues.Add(path, "bad_version", "Version is not an object.");
            return null;
        }

        var version = JsonRead.Str(v, AdapterSupport.Cap(limits, 100), "version");
        var url = JsonRead.Url(v, "downloadURL");
        if (version is null || url is null)
        {
            if (!legacy) issues.Add(path, "bad_version", "Version needs 'version' and an https 'downloadURL'.");
            return null;
        }

        return new ParsedVersion(
            version,
            JsonRead.Str(v, AdapterSupport.Cap(limits, 100), "buildVersion"),
            legacy ? JsonRead.Date(v, "versionDate") : JsonRead.Date(v, "date", "versionDate"),
            url,
            JsonRead.Size(v, "size"),
            JsonRead.Str(v, AdapterSupport.Cap(limits, 32), "minOSVersion"),
            JsonRead.Sha256(v, "sha256"),
            JsonRead.Str(v, AdapterSupport.Cap(limits, 8000), legacy ? "versionDescription" : "localizedDescription"));
    }
}
