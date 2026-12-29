using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// Scarlet repository JSON: <c>{"META": {"repoName", "repoIcon"}, "&lt;Section&gt;": [ {name, version, down, dev, icon,
/// category, description, bundleID, screenshots, banner, contact, appstore, ...} ], ...}</c>. Every top-level array of
/// objects is a section. The section name becomes the category hint; a section (or item category) explicitly labelled
/// as tweaked/modded sets <see cref="ModificationType.Modified"/>. App names never do (spec §8).
/// Field mapping and research notes: docs/formats/source-formats.md.
/// </summary>
public sealed class ScarletAdapter : ISourceAdapter
{
    public SourceFormat Format => SourceFormat.Scarlet;
    public string Version => "scarlet/2";

    /// <summary>Top-level keys that are never app sections. Case-sensitive: "Apps" or "Featured" are plausible section
    /// names, while lower-case "apps"/"news"/"featured" are AltStore keys.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "META", "sources", "repos", "linkedSources", "apps", "news", "featured",
    };

    private static readonly string[] RawKeep = ["banner", "appstore", "contact", "enableBackup", "category", "devIcon", "debs"];
    private static readonly string[] DownloadKeys = ["down", "downloadURL", "download"];

    /// <summary>The <c>type</c> of a game in repositories that put everything in one <c>apps</c> section. Undocumented, but
    /// observed: all 87 apps AppTesters marks with it (December 2026) are games. No other code has a known meaning.</summary>
    private const string GameType = "2";

    /// <summary>A <c>META</c> object scores 50 (+10 with repoName); section arrays whose items carry Scarlet keys
    /// (<c>down</c>, <c>bundleID</c>, <c>dev</c>) add 30 (or score 60 alone). Without <c>META</c>, a lower-case root
    /// <c>apps</c> array means AltStore/ESign, not Scarlet.</summary>
    public int Detect(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return 0;
        var hasMeta = JsonRead.PropExact(root, "META") is { ValueKind: JsonValueKind.Object };
        if (!hasMeta && JsonRead.PropExact(root, "apps") is { ValueKind: JsonValueKind.Array }) return 5;

        var score = 0;
        if (JsonRead.PropExact(root, "META") is { ValueKind: JsonValueKind.Object } meta)
        {
            score += 50;
            if (JsonRead.FirstProp(meta, "repoName", "repoIcon") is not null) score += 10;
        }

        var scarletItems = 0;
        var sections = 0;
        foreach (var p in root.EnumerateObject())
        {
            if (sections >= 20) break;
            var name = JsonRead.SafeName(p);
            if (!IsSection(name, p.Value, hasMeta)) continue;
            sections++;
            foreach (var item in p.Value.EnumerateArray().Take(5))
                if (item.ValueKind == JsonValueKind.Object &&
                    (JsonRead.Has(item, "down") || JsonRead.Has(item, "bundleID") || JsonRead.Has(item, "dev")))
                    scarletItems++;
        }

        if (scarletItems > 0) score = score > 0 ? score + 30 : 60;
        return Math.Clamp(score, 0, 100);
    }

    public ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new SourceFormatException("Root is not a JSON object.");

        var metaObj = JsonRead.PropExact(root, "META") is { ValueKind: JsonValueKind.Object } m ? m : (JsonElement?)null;
        var hasMeta = metaObj is not null;
        var sectionList = new List<(string Name, JsonElement Items)>();
        foreach (var p in root.EnumerateObject())
        {
            var name = JsonRead.SafeName(p);
            if (name is null || !IsSection(name, p.Value, hasMeta)) continue;
            sectionList.Add((name, p.Value));
        }

        if (metaObj is null && sectionList.Count == 0)
            throw new SourceFormatException("No 'META' object and no section arrays.");

        var meta = new ParsedSourceMeta(
            metaObj is { } mo ? JsonRead.Str(mo, AdapterSupport.Cap(limits, 200), "repoName", "name") : null,
            metaObj is { } mi ? JsonRead.Str(mi, AdapterSupport.Cap(limits, 255), "repoIdentifier", "identifier") : null,
            metaObj is { } md ? JsonRead.Str(md, AdapterSupport.Cap(limits, 4000), "repoDescription", "description") : null,
            metaObj is { } mc ? JsonRead.Url(mc, "repoIcon", "icon") : null,
            metaObj is { } mw ? JsonRead.Url(mw, "repoWebsite", "website") : null,
            "scarlet");

        var issues = new ParseIssueCollector(limits.MaxIssues);
        var entries = new List<ParsedEntry>();
        var stopped = false;
        foreach (var (section, items) in sectionList)
        {
            var sectionLabel = JsonRead.Cap(section.Trim(), AdapterSupport.Cap(limits, 64));
            var index = -1;
            foreach (var item in items.EnumerateArray())
            {
                index++;
                if (entries.Count >= limits.MaxEntries)
                {
                    issues.Add(section, "entry_limit", $"Stopped after {limits.MaxEntries} entries.");
                    stopped = true;
                    break;
                }

                var path = $"{sectionLabel}[{index}]";
                if (item.ValueKind != JsonValueKind.Object)
                {
                    issues.Add(path, "not_object", "Entry is not an object.");
                    continue;
                }

                var entry = ParseItem(item, sectionLabel, path, limits, issues);
                if (entry is not null) entries.Add(entry);
            }

            if (stopped) break;
        }

        AdapterSupport.ReportDuplicateBundleIds(entries, issues);
        var linked = new List<string>(AdapterSupport.LinkedSources(root, limits.MaxLinkedSources, "sources", "repos", "linkedSources"));
        if (metaObj is { } ml)
            foreach (var url in AdapterSupport.LinkedSources(ml, limits.MaxLinkedSources, "sources", "repos"))
                if (linked.Count < limits.MaxLinkedSources && !linked.Contains(url)) linked.Add(url);
        return new ParsedSource(Format, Version, meta, entries, issues.ToList(), linked);
    }

    /// <summary>A top-level array that is not a reserved key. With a <c>META</c> object present the document is
    /// certainly Scarlet, so a section literally named "apps" is a section too.</summary>
    private static bool IsSection(string? name, JsonElement value, bool hasMeta) =>
        name is not null && value.ValueKind == JsonValueKind.Array &&
        (!Reserved.Contains(name) || (hasMeta && name == "apps"));

    private static ParsedEntry? ParseItem(JsonElement item, string section, string path, ParseLimits limits, ParseIssueCollector issues)
    {
        var name = JsonRead.Str(item, AdapterSupport.Cap(limits, 200), "name");
        if (name is null)
        {
            issues.Add(path, "missing_name", "App has no name.");
            return null;
        }

        var bundle = JsonRead.Str(item, BundleIdentifier.MaxLength, "bundleID", "bundleIdentifier", "bundleId");
        if (!BundleIdentifier.IsValid(bundle))
        {
            issues.Add(path, "bad_bundle_id", "App has no valid bundleID.");
            return null;
        }

        var versions = new List<ParsedVersion>();
        var vIndex = -1;
        foreach (var v in JsonRead.Array(item, "versions"))
        {
            vIndex++;
            if (versions.Count >= limits.MaxVersionsPerEntry)
            {
                issues.Add($"{path}.versions", "version_limit", $"Kept the first {limits.MaxVersionsPerEntry} versions.");
                break;
            }

            var pv = ParseVersion(v, limits, nested: true);
            if (pv is not null) versions.Add(pv);
            else issues.Add($"{path}.versions[{vIndex}]", "bad_version", "Version needs 'version' and an https 'down'.");
        }

        if (versions.Count == 0 && limits.MaxVersionsPerEntry > 0 && ParseVersion(item, limits, nested: false) is { } flat)
            versions.Add(flat);

        if (versions.Count == 0)
        {
            issues.Add(path, "no_versions", "App needs 'version' and an https 'down' link.");
            return null;
        }

        var itemCategory = JsonRead.Str(item, AdapterSupport.Cap(limits, 64), "category");
        var sectionIsModLabel = AdapterSupport.IsModifiedLabel(section);
        var modified = sectionIsModLabel || AdapterSupport.IsModifiedLabel(itemCategory);
        // The section name is the category hint. A "Tweaked"-style section says how the build was made, not what the
        // app is, so there the item's own category (when given) is the better hint; the modification is kept anyway.
        // "apps" is only the array's key there, so an item marked as a game (type 2) is one.
        var categoryHint = sectionIsModLabel && itemCategory is not null ? itemCategory
            : section == "apps" && JsonRead.Str(item, 16, "type") == GameType ? "Games"
            : section;

        var tags = new List<string> { section };
        if (itemCategory is not null && !string.Equals(itemCategory, section, StringComparison.OrdinalIgnoreCase)) tags.Add(itemCategory);

        return new ParsedEntry
        {
            Name = name,
            BundleId = bundle!,
            ExternalEntryId = JsonRead.Cap($"{section}/{bundle}", 191),
            Developer = JsonRead.Str(item, AdapterSupport.Cap(limits, 200), "dev", "developer", "developerName"),
            Subtitle = JsonRead.Str(item, AdapterSupport.Cap(limits, 300), "subtitle"),
            Description = JsonRead.Str(item, limits.MaxStringLength, "description", "localizedDescription"),
            IconUrl = JsonRead.Url(item, "icon", "iconURL"),
            CategoryHint = categoryHint,
            ModificationHint = modified ? ModificationType.Modified : ModificationType.Unknown,
            Screenshots = AdapterSupport.Screenshots(item, limits.MaxScreenshotsPerEntry),
            Tags = tags,
            Versions = versions,
            RawJson = JsonRead.Subset(item, RawKeep),
        };
    }

    private static ParsedVersion? ParseVersion(JsonElement v, ParseLimits limits, bool nested)
    {
        if (v.ValueKind != JsonValueKind.Object) return null;
        var version = JsonRead.Str(v, AdapterSupport.Cap(limits, 100), "version");
        var url = JsonRead.Url(v, DownloadKeys);
        if (version is null || url is null) return null;

        return new ParsedVersion(
            version,
            JsonRead.Str(v, AdapterSupport.Cap(limits, 100), "build", "buildVersion"),
            JsonRead.Date(v, "date", "versionDate"),
            url,
            JsonRead.Size(v, "size"),
            JsonRead.Str(v, AdapterSupport.Cap(limits, 32), "minOS", "minOSVersion"),
            JsonRead.Sha256(v, "sha256"),
            nested
                ? JsonRead.Str(v, AdapterSupport.Cap(limits, 8000), "description", "changelog", "localizedDescription")
                : JsonRead.Str(v, AdapterSupport.Cap(limits, 8000), "changelog", "versionDescription"));
    }
}
