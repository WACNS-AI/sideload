using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources;

/// <summary>Collects parse issues up to <see cref="ParseLimits.MaxIssues"/>, then records one "issue_limit" issue.</summary>
public sealed class ParseIssueCollector(int max)
{
    private readonly List<ParseIssue> _issues = [];
    private bool _truncated;

    public int Dropped { get; private set; }

    public void Add(string path, string code, string message)
    {
        if (_issues.Count < Math.Max(0, max))
        {
            _issues.Add(new ParseIssue(path, code, message));
            return;
        }

        Dropped++;
        _truncated = true;
    }

    public IReadOnlyList<ParseIssue> ToList()
    {
        if (!_truncated) return _issues.ToList();
        return [.. _issues, new ParseIssue("$", "issue_limit", $"{Dropped} further issues were not recorded.")];
    }
}

/// <summary>What the first few objects of an <c>apps</c> array look like; shared by AltStore and ESign detection so the
/// two agree on the boundary between them.</summary>
public sealed record AppsShape(
    bool HasAppsArray,
    int Objects,
    int WithVersionsArray,
    int WithBundleId,
    int WithDown,
    int WithDownloadUrl,
    int WithESignAppMarkers,
    bool RootHasESignMarkers,
    bool RootHasSourceUrl,
    bool RootHasIdentity,
    bool RootHasScarletMeta)
{
    public const int SampleSize = 10;

    /// <summary>App keys seen in ESign-style repositories and not in the AltStore schema (unverified; see docs/formats).</summary>
    public static readonly string[] ESignAppMarkers = ["down", "lock", "isLanZouCloud", "versionType"];
    /// <summary>Root keys seen in ESign-style repositories and not in the AltStore schema (unverified; see docs/formats).</summary>
    public static readonly string[] ESignRootMarkers = ["sourceicon", "payURL", "unlockURL"];

    public bool AllFlat => Objects > 0 && WithVersionsArray == 0;

    public static AppsShape Of(JsonElement root)
    {
        // Exact-case "apps": a Scarlet section named "Apps" is not an AltStore/ESign apps array.
        if (root.ValueKind != JsonValueKind.Object || JsonRead.PropExact(root, "apps") is not { ValueKind: JsonValueKind.Array } apps)
            return new AppsShape(false, 0, 0, 0, 0, 0, 0, false, false, false, false);

        int objects = 0, versions = 0, bundle = 0, down = 0, dl = 0, markers = 0, scanned = 0;
        foreach (var app in apps.EnumerateArray())
        {
            if (++scanned > SampleSize * 5 || objects >= SampleSize) break;
            if (app.ValueKind != JsonValueKind.Object) continue;
            objects++;
            if (JsonRead.Prop(app, "versions") is { ValueKind: JsonValueKind.Array }) versions++;
            if (JsonRead.FirstProp(app, "bundleIdentifier", "bundleID", "bundleId") is { ValueKind: JsonValueKind.String }) bundle++;
            if (JsonRead.Prop(app, "down") is { ValueKind: JsonValueKind.String }) down++;
            if (JsonRead.Prop(app, "downloadURL") is { ValueKind: JsonValueKind.String }) dl++;
            if (ESignAppMarkers.Any(k => JsonRead.Has(app, k))) markers++;
        }

        return new AppsShape(true, objects, versions, bundle, down, dl, markers,
            ESignRootMarkers.Any(k => JsonRead.Has(root, k)),
            JsonRead.Prop(root, "sourceURL") is { ValueKind: JsonValueKind.String },
            JsonRead.FirstProp(root, "name", "identifier") is { ValueKind: JsonValueKind.String },
            JsonRead.PropExact(root, "META") is { ValueKind: JsonValueKind.Object });
    }
}

/// <summary>Helpers shared by the source adapters. Pure; never throw on any well-formed JSON.</summary>
public static class AdapterSupport
{
    /// <summary>Upstream labels that explicitly mark a section or category as modified builds. Matched as whole words
    /// against section/category labels only, never against app names (spec §8).</summary>
    private static readonly HashSet<string> ModifiedLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "tweaked", "tweaks", "tweak", "modded", "mods", "modified", "hacked", "hacks",
    };

    /// <summary>True when an upstream section/category label explicitly says its builds are modified.</summary>
    public static bool IsModifiedLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        foreach (var word in label.Split([' ', '&', '/', ',', '-', '_', '+', '(', ')', '.', ':'], StringSplitOptions.RemoveEmptyEntries))
            if (ModifiedLabels.Contains(word)) return true;
        return false;
    }

    /// <summary>Effective cap: the smaller of a field's own cap and <see cref="ParseLimits.MaxStringLength"/>.</summary>
    public static int Cap(ParseLimits limits, int fieldMax) => Math.Max(1, Math.Min(fieldMax, limits.MaxStringLength));

    /// <summary>Screenshot URLs from the common shapes: an array of strings or {imageURL} objects, an object keyed by
    /// device ("iphone"/"ipad"), plus any of <paramref name="extraArrays"/>. https only, de-duplicated, capped.</summary>
    public static IReadOnlyList<string> Screenshots(JsonElement app, int max, params string[] extraArrays)
    {
        var list = new List<string>();
        if (max <= 0) return list;

        void Add(JsonElement e)
        {
            if (list.Count >= max) return;
            var url = e.ValueKind == JsonValueKind.String ? JsonRead.UrlValue(JsonRead.SafeString(e)) : JsonRead.Url(e, "imageURL", "url");
            if (url is not null && !list.Contains(url)) list.Add(url);
        }

        void AddAll(JsonElement arr)
        {
            var seen = 0;
            foreach (var e in arr.EnumerateArray())
            {
                if (list.Count >= max || ++seen > max * 10) return;
                Add(e);
            }
        }

        var shots = JsonRead.Prop(app, "screenshots");
        if (shots is { ValueKind: JsonValueKind.Array } a) AddAll(a);
        else if (shots is { ValueKind: JsonValueKind.Object } o)
            foreach (var device in new[] { "iphone", "ipad" })
                if (JsonRead.Prop(o, device) is { ValueKind: JsonValueKind.Array } d)
                    AddAll(d);

        foreach (var key in extraArrays)
            if (JsonRead.Prop(app, key) is { ValueKind: JsonValueKind.Array } extra)
                AddAll(extra);
        return list;
    }

    /// <summary>Other repository URLs a document lists (aggregators), from arrays under <paramref name="keys"/> of
    /// strings or objects with a url/sourceURL/link. https only, de-duplicated, capped.</summary>
    public static IReadOnlyList<string> LinkedSources(JsonElement obj, int max, params string[] keys)
    {
        var list = new List<string>();
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (JsonRead.Prop(obj, key) is not { ValueKind: JsonValueKind.Array } arr) continue;
            var seen = 0;
            foreach (var e in arr.EnumerateArray())
            {
                if (list.Count >= max || ++seen > max * 10) break;
                var url = e.ValueKind == JsonValueKind.String
                    ? JsonRead.UrlValue(JsonRead.SafeString(e))
                    : JsonRead.Url(e, "url", "sourceURL", "source", "link", "repoURL");
                if (url is not null && set.Add(url)) list.Add(url);
            }
        }

        return list;
    }

    /// <summary>Reports (does not drop) bundle IDs listed more than once in one document. Distinct names under one
    /// bundle ID are legitimate variants (spec §8); exact repeats are merged later by the normalizer.</summary>
    public static void ReportDuplicateBundleIds(IReadOnlyList<ParsedEntry> entries, ParseIssueCollector issues)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var key = BundleIdentifier.Canonical(e.BundleId);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        foreach (var (bundle, n) in counts)
            if (n > 1)
                issues.Add("$", "duplicate_bundle_id", $"Bundle ID {bundle} is listed {n} times; kept as separate listings.");
    }

    /// <summary>Case-insensitive wildcard match (<c>*</c> any run, <c>?</c> one character), greedy with backtracking.</summary>
    public static bool WildcardMatch(string text, string pattern)
    {
        int t = 0, p = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t])))
            {
                t++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else return false;
        }

        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
