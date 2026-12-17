using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// ESign-style repository JSON: a root object with <c>name</c>/<c>identifier</c>/<c>sourceURL</c> and an <c>apps</c>
/// array whose entries carry flat version fields (<c>version</c>, <c>versionDate</c>, <c>downloadURL</c> or <c>down</c>,
/// <c>size</c>) — the AltStore legacy flat shape plus ESign-specific keys. A <c>versions</c> array, where present, is read
/// too, so this adapter is a superset of the flat AltStore mapping and a mis-detection loses nothing.
/// Field mapping and research notes: docs/formats/source-formats.md.
/// </summary>
public sealed class ESignAdapter : ISourceAdapter
{
    public SourceFormat Format => SourceFormat.ESign;
    public string Version => "esign/1";

    // A superset of AltStoreAdapter's RawKeep, so reading an AltStore legacy document as ESign loses nothing.
    private static readonly string[] RawKeep =
    [
        "tintColor", "category", "beta", "patreon", "appPermissions", "headerURL", "marketplaceID",
        "type", "lock", "isLanZouCloud", "versionType", "appType",
    ];
    private static readonly string[] DownloadKeys = ["downloadURL", "down", "download"];
    private static readonly string[] DateKeys = ["versionDate", "date", "updated", "updateDate"];

    /// <summary>
    /// Flat apps (no <c>versions</c> arrays) score 45, plus 30 for <c>down</c> links, 15 for a root <c>sourceURL</c>,
    /// 15 for ESign root keys and 10 for ESign app keys. So a flat document with <c>down</c> or <c>sourceURL</c> is ESign
    /// (≥ 60) and a bare flat document stays AltStore legacy (55). Any <c>versions</c> array caps the score at 40, and
    /// a root <c>META</c> object (Scarlet) at 20. The <c>apps</c> key must be lower-case.
    /// </summary>
    public int Detect(JsonElement root)
    {
        var shape = AppsShape.Of(root);
        if (!shape.HasAppsArray || shape.Objects == 0) return 0;
        if (shape.RootHasScarletMeta) return 20; // a Scarlet repo with a section literally named "apps"
        if (!shape.AllFlat) return shape.WithDown > 0 ? 40 : 20;
        if (shape.WithBundleId == 0 && shape.WithDown == 0 && shape.WithDownloadUrl == 0) return 10;

        var score = 45;
        if (shape.WithDown > 0) score += 30;
        if (shape.RootHasSourceUrl) score += 15;
        if (shape.RootHasESignMarkers) score += 15;
        if (shape.WithESignAppMarkers > 0) score += 10;
        return Math.Clamp(score, 0, 100);
    }

    public ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new SourceFormatException("Root is not a JSON object.");
        if (JsonRead.Prop(root, "apps") is not { ValueKind: JsonValueKind.Array } apps)
            throw new SourceFormatException("Missing 'apps' array.");

        var meta = new ParsedSourceMeta(
            JsonRead.Str(root, AdapterSupport.Cap(limits, 200), "name"),
            JsonRead.Str(root, AdapterSupport.Cap(limits, 255), "identifier"),
            JsonRead.Str(root, AdapterSupport.Cap(limits, 4000), "description", "subtitle", "message"),
            JsonRead.Url(root, "sourceicon", "iconURL", "sourceIcon", "icon"),
            JsonRead.Url(root, "website"),
            "esign-flat");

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
        var name = JsonRead.Str(app, AdapterSupport.Cap(limits, 200), "name", "appName");
        if (name is null)
        {
            issues.Add(path, "missing_name", "App has no name.");
            return null;
        }

        var bundle = JsonRead.Str(app, BundleIdentifier.MaxLength, "bundleIdentifier", "bundleID", "bundleId");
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

            var pv = ParseVersion(v, limits, nested: true);
            if (pv is not null) versions.Add(pv);
            else issues.Add($"{path}.versions[{vIndex}]", "bad_version", "Version needs 'version' and an https download URL.");
        }

        if (versions.Count == 0 && limits.MaxVersionsPerEntry > 0 && ParseVersion(app, limits, nested: false) is { } flat)
            versions.Add(flat);

        if (versions.Count == 0)
        {
            issues.Add(path, "no_versions", "App needs 'version' and an https 'downloadURL' or 'down'.");
            return null;
        }

        return new ParsedEntry
        {
            Name = name,
            BundleId = bundle!,
            ExternalEntryId = bundle,
            Developer = JsonRead.Str(app, AdapterSupport.Cap(limits, 200), "developerName", "developer", "dev"),
            Subtitle = JsonRead.Str(app, AdapterSupport.Cap(limits, 300), "subtitle"),
            Description = JsonRead.Str(app, limits.MaxStringLength, "localizedDescription", "description", "desc"),
            IconUrl = JsonRead.Url(app, "iconURL", "icon", "iconUrl"),
            CategoryHint = Category(app, limits),
            ModificationHint = AdapterSupport.IsModifiedLabel(Category(app, limits)) ? ModificationType.Modified : ModificationType.Unknown,
            VariantHint = JsonRead.Bool(app, "beta") == true ? "beta" : null,
            Screenshots = AdapterSupport.Screenshots(app, limits.MaxScreenshotsPerEntry, "screenshotURLs"),
            Versions = versions,
            RawJson = JsonRead.Subset(app, RawKeep),
        };
    }

    /// <summary>Textual <c>category</c> or <c>type</c>. Numeric type codes are not categories (their meaning is not
    /// documented), so they are kept only in RawJson.</summary>
    private static string? Category(JsonElement app, ParseLimits limits)
    {
        foreach (var key in new[] { "category", "type", "appType" })
        {
            if (JsonRead.Prop(app, key) is not { ValueKind: JsonValueKind.String }) continue;
            var s = JsonRead.Str(app, AdapterSupport.Cap(limits, 64), key);
            if (s is not null && !s.All(char.IsDigit)) return s;
        }

        return null;
    }

    private static ParsedVersion? ParseVersion(JsonElement v, ParseLimits limits, bool nested)
    {
        if (v.ValueKind != JsonValueKind.Object) return null;
        var version = JsonRead.Str(v, AdapterSupport.Cap(limits, 100), "version", "versionString");
        var url = JsonRead.Url(v, DownloadKeys);
        if (version is null || url is null) return null;

        return new ParsedVersion(
            version,
            JsonRead.Str(v, AdapterSupport.Cap(limits, 100), "buildVersion", "build"),
            JsonRead.Date(v, DateKeys),
            url,
            JsonRead.Size(v, "size"),
            JsonRead.Str(v, AdapterSupport.Cap(limits, 32), "minOSVersion", "minOS"),
            JsonRead.Sha256(v, "sha256"),
            nested
                ? JsonRead.Str(v, AdapterSupport.Cap(limits, 8000), "localizedDescription", "versionDescription", "changelog")
                : JsonRead.Str(v, AdapterSupport.Cap(limits, 8000), "versionDescription", "changelog"));
    }
}
