using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// AltStore source format (https://faq.altstore.io/developers/make-a-source), also read by SideStore, Feather and
/// LiveContainer. Handles both the current shape (<c>versions[]</c>) and the legacy flat shape (<c>version</c>,
/// <c>versionDate</c>, <c>downloadURL</c> on the app object).
/// </summary>
public sealed class AltStoreAdapter : ISourceAdapter
{
    public SourceFormat Format => SourceFormat.AltStore;
    public string Version => "altstore/1";

    private static readonly string[] RawKeep = ["tintColor", "category", "beta", "patreon", "appPermissions", "headerURL", "marketplaceID"];

    public int Detect(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return 0;
        var apps = JsonRead.Prop(root, "apps");
        if (apps is not { ValueKind: JsonValueKind.Array } arr) return 0;
        var score = 30;
        foreach (var app in arr.EnumerateArray().Take(5))
        {
            if (JsonRead.Prop(app, "bundleIdentifier") is not null) score += 10;
            if (JsonRead.Prop(app, "versions") is { ValueKind: JsonValueKind.Array }) score += 10;
            if (JsonRead.Prop(app, "localizedDescription") is not null) score += 4;
            if (JsonRead.Prop(app, "down") is not null) score -= 10; // ESign marker
        }

        if (JsonRead.Prop(root, "identifier") is not null) score += 10;
        return Math.Clamp(score, 0, 100);
    }

    public ParsedSource Parse(JsonElement root, ParseLimits limits)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new SourceFormatException("Root is not a JSON object.");
        if (JsonRead.Prop(root, "apps") is not { ValueKind: JsonValueKind.Array } apps)
            throw new SourceFormatException("Missing 'apps' array.");

        var meta = new ParsedSourceMeta(
            JsonRead.Str(root, 200, "name"),
            JsonRead.Str(root, 255, "identifier"),
            JsonRead.Str(root, 4000, "description", "subtitle"),
            JsonRead.Url(root, "iconURL"),
            JsonRead.Url(root, "website"),
            JsonRead.Prop(root, "apps") is not null && apps.EnumerateArray().Any(a => JsonRead.Prop(a, "versions") is not null) ? "v2" : "v1");

        var issues = new List<ParseIssue>();
        var entries = new List<ParsedEntry>();
        var index = -1;
        foreach (var app in apps.EnumerateArray())
        {
            index++;
            if (entries.Count >= limits.MaxEntries)
            {
                issues.Add(new ParseIssue("apps", "entry_limit", $"Stopped after {limits.MaxEntries} entries."));
                break;
            }

            var path = $"apps[{index}]";
            if (app.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new ParseIssue(path, "not_object", "Entry is not an object."));
                continue;
            }

            var entry = ParseApp(app, path, limits, issues);
            if (entry is not null) entries.Add(entry);
        }

        return new ParsedSource(Format, Version, meta, entries, issues, LinkedSources(root));
    }

    private static ParsedEntry? ParseApp(JsonElement app, string path, ParseLimits limits, List<ParseIssue> issues)
    {
        var name = JsonRead.Str(app, 200, "name");
        var bundle = JsonRead.Str(app, BundleIdentifier.MaxLength, "bundleIdentifier", "bundleID");
        if (name is null)
        {
            issues.Add(new ParseIssue(path, "missing_name", "App has no name."));
            return null;
        }

        if (!BundleIdentifier.IsValid(bundle))
        {
            issues.Add(new ParseIssue(path, "bad_bundle_id", "App has no valid bundleIdentifier."));
            return null;
        }

        var versions = new List<ParsedVersion>();
        var vIndex = -1;
        foreach (var v in JsonRead.Array(app, "versions"))
        {
            vIndex++;
            if (versions.Count >= limits.MaxVersionsPerEntry) break;
            var pv = ParseVersion(v, $"{path}.versions[{vIndex}]", issues);
            if (pv is not null) versions.Add(pv);
        }

        if (versions.Count == 0)
        {
            // Legacy flat shape.
            var flat = ParseVersion(app, path, issues, legacy: true);
            if (flat is not null) versions.Add(flat);
        }

        if (versions.Count == 0)
        {
            issues.Add(new ParseIssue(path, "no_versions", "App has no usable version."));
            return null;
        }

        var bool_beta = JsonRead.Bool(app, "beta");
        return new ParsedEntry
        {
            Name = name,
            BundleId = bundle!,
            ExternalEntryId = bundle,
            Developer = JsonRead.Str(app, 200, "developerName"),
            Subtitle = JsonRead.Str(app, 300, "subtitle"),
            Description = JsonRead.Str(app, limits.MaxStringLength, "localizedDescription", "description"),
            IconUrl = JsonRead.Url(app, "iconURL"),
            CategoryHint = JsonRead.Str(app, 64, "category"),
            VariantHint = bool_beta == true ? "beta" : null,
            Screenshots = Screenshots(app, limits.MaxScreenshotsPerEntry),
            Versions = versions,
            RawJson = JsonRead.Subset(app, RawKeep),
        };
    }

    private static ParsedVersion? ParseVersion(JsonElement v, string path, List<ParseIssue> issues, bool legacy = false)
    {
        if (v.ValueKind != JsonValueKind.Object) return null;
        var version = JsonRead.Str(v, 100, "version");
        var url = JsonRead.Url(v, "downloadURL");
        if (version is null || url is null)
        {
            if (!legacy) issues.Add(new ParseIssue(path, "bad_version", "Version needs 'version' and an https 'downloadURL'."));
            return null;
        }

        var size = JsonRead.Long(v, "size");
        return new ParsedVersion(
            version,
            JsonRead.Str(v, 100, "buildVersion"),
            JsonRead.Date(v, legacy ? "versionDate" : "date", "versionDate"),
            url,
            size is > 0 ? size : null,
            JsonRead.Str(v, 32, "minOSVersion"),
            JsonRead.Sha256(v, "sha256"),
            JsonRead.Str(v, 8000, legacy ? "versionDescription" : "localizedDescription"));
    }

    private static IReadOnlyList<string> Screenshots(JsonElement app, int max)
    {
        var list = new List<string>();
        void Add(JsonElement e)
        {
            if (list.Count >= max) return;
            var url = e.ValueKind == JsonValueKind.String ? JsonRead.UrlValue(e.GetString()) : JsonRead.Url(e, "imageURL");
            if (url is not null && !list.Contains(url)) list.Add(url);
        }

        var shots = JsonRead.Prop(app, "screenshots");
        if (shots is { ValueKind: JsonValueKind.Array } a)
            foreach (var e in a.EnumerateArray()) Add(e);
        else if (shots is { ValueKind: JsonValueKind.Object } o)
            foreach (var device in new[] { "iphone", "ipad" })
                foreach (var e in JsonRead.Array(o, device)) Add(e);

        foreach (var e in JsonRead.Array(app, "screenshotURLs")) Add(e);
        return list;
    }

    private static IReadOnlyList<string> LinkedSources(JsonElement root)
    {
        // Some aggregators list other sources; AltStore itself has no standard field, so only a couple of common ones.
        var list = new List<string>();
        foreach (var key in new[] { "sources", "repos" })
            foreach (var e in JsonRead.Array(root, key))
            {
                var url = e.ValueKind == JsonValueKind.String ? JsonRead.UrlValue(e.GetString()) : JsonRead.Url(e, "url", "sourceURL");
                if (url is not null && list.Count < 1000) list.Add(url);
            }

        return list;
    }
}
