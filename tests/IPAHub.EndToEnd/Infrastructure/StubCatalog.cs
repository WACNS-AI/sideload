using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace IPAHub.EndToEnd.Infrastructure;

/// <summary>The awkward strings the layout tests feed the pages. Every length is exact (checked when the type loads).</summary>
public static class LongStrings
{
    /// <summary>60 characters without a space or any other break opportunity.</summary>
    public static readonly string Name60 = Exactly(Repeat("StubbedUnbrokenSourceName", 60), 60);

    /// <summary>200 characters of ordinary words.</summary>
    public static readonly string Name200 = Exactly(Words("Stubbed repository with a very long name made of ordinary words ", 200), 200);

    /// <summary>4000 characters of sentences, with a 120-character unbroken token in the middle.</summary>
    public static readonly string Description4000 = Exactly(
        Words("Stubbed description for layout tests. It goes on for a long time and says nothing in particular. ", 1900)
        + " " + Repeat("UnbrokenDescriptionToken", 120) + " "
        + Words("The rest of the stubbed description follows, sentence after sentence, until four thousand characters. ", 1978), 4000);

    /// <summary>40 characters, under the reserved <c>.invalid</c> top-level domain: it can never be fetched.</summary>
    public static readonly string Host40 = Exactly(Repeat("stubbed-forty-character-hostname-", 32).TrimEnd('-').PadRight(32, 'x') + ".invalid", 40);

    /// <summary>300 characters, https, on <see cref="Host40"/>.</summary>
    public static readonly string Url300 = Url("/stubbed/", 300);

    /// <summary>100 characters in bundle-identifier form.</summary>
    public static readonly string BundleId100 = Exactly(("test.stubbed." + Repeat("verylongbundleidentifier.", 100))[..99] + "x", 100);

    /// <summary>64 hexadecimal characters.</summary>
    public static readonly string Hash64 = Exactly(Repeat("0123456789abcdef", 64), 64);

    /// <summary>An https URL on <see cref="Host40"/> that starts with <paramref name="pathStart"/> and is exactly
    /// <paramref name="length"/> characters long (padded in the query string, so the path stays what was asked for).</summary>
    public static string Url(string pathStart, int length)
    {
        var head = "https://" + Host40 + pathStart + (pathStart.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "token=";
        return Exactly(head + Repeat("stubbedquerystringvalue", length - head.Length), length);
    }

    public static string Exactly(string value, int length) =>
        value.Length == length ? value : throw new InvalidOperationException($"Fixture string is {value.Length} characters, expected {length}.");

    private static string Repeat(string unit, int length)
    {
        var sb = new StringBuilder(length + unit.Length);
        while (sb.Length < length) sb.Append(unit);
        return sb.ToString(0, length);
    }

    private static string Words(string sentence, int length)
    {
        var text = Repeat(sentence, length);
        return text[^1] == ' ' ? text[..^1] + "." : text;
    }
}

/// <summary>
/// A small stubbed catalog for the pages' GET /api/v1 requests: sources (with the fields of contract 1.1), a summary,
/// one source's detail, health (50 samples) and apps, one app with variants, sources and versions, categories and
/// repositories. Every id is in a range the live site does not use and every host is under <c>.invalid</c>. It is
/// test data: tests that use it say so in their names (<c>…_with_stubbed_…</c>).
/// <para>
/// /sources and /sources/summary apply the <c>q</c>, <c>status</c>, <c>trust</c> and <c>category</c> of the request
/// the way the API does (contract 1.1 and 1.2), so a filter the stubbed sources do not match gives an empty page and
/// zero counts. Sort and cursor are not modelled: every answer is one page in the catalog's own order.
/// </para>
/// </summary>
public sealed class StubCatalog
{
    public const long FirstSourceId = 900_001;
    public const long AppId = 700_001;
    public const long VerifiedVariantId = 710_001;
    public const long BetaVariantId = 710_002;
    public const long UnknownVariantId = 710_003;

    public static readonly IReadOnlyList<string> Statuses = ["Active", "Degraded", "Offline"];
    public static readonly IReadOnlyList<string> Trusts = ["PublisherVerified", "CommunityReviewed", "Unreviewed"];
    public static readonly IReadOnlyList<(string Slug, string Name)> Categories =
    [
        ("games", "Games"), ("apps", "Apps"), ("emulators", "Emulators"), ("utilities", "Utilities"),
        ("developer-tools", "Developer tools"), ("unknown", "Uncategorized"),
    ];

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly bool _long;
    private readonly List<JsonObject> _sources = [];

    private StubCatalog(bool longStrings, int sources)
    {
        _long = longStrings;
        for (var i = 0; i < sources; i++) _sources.Add(longStrings ? LongSource(i) : OrdinarySource(i));
    }

    /// <summary>
    /// Sources with a 60-character unbroken name, a 200-character name, 4000-character descriptions, 300-character
    /// URLs, no icons, every status and trust value (the first nine rows are the nine combinations), in rows 0, 4
    /// and 8 no successful fetch yet, and in row 5 the optional count fields missing; an app with a 100-character
    /// bundle ID and 64-character hashes.
    /// </summary>
    public static StubCatalog WithLongStrings(int sources = 9) => new(true, sources);

    /// <summary>Sources with ordinary 30-character names and one-line descriptions, all healthy. With 0 sources: a
    /// catalog without sources (empty pages, <c>total</c> and <c>matching</c> 0, every facet count 0).</summary>
    public static StubCatalog Ordinary(int sources = 12) => new(false, sources);

    /// <summary>Gives the source in row <paramref name="index"/> another fetch status. Returns this catalog.</summary>
    public StubCatalog WithStatus(int index, string status)
    {
        if (!Statuses.Contains(status)) throw new ArgumentOutOfRangeException(nameof(status), status, "Not a source status.");
        _sources[index]["status"] = status;
        return this;
    }

    /// <summary>Gives the source in row <paramref name="index"/> another published app count: 0 (it lists nothing
    /// that is published, so it has no category either) or null (the count and the categories are not known).
    /// Returns this catalog.</summary>
    public StubCatalog WithPublishedApps(int index, int? apps)
    {
        if (apps is not (null or 0)) throw new ArgumentOutOfRangeException(nameof(apps), apps, "Only 0 and null (unknown) are modelled.");
        _sources[index]["publishedAppCount"] = apps;
        _sources[index]["categories"] = apps is null ? null : new JsonArray();
        return this;
    }

    public IReadOnlyList<long> SourceIds => _sources.Select(s => s["id"]!.GetValue<long>()).ToList();

    public string SourceName(long id) => Source(id)["name"]!.GetValue<string>();

    /// <summary>Ids of the sources that have never been fetched successfully (<c>lastSuccessAt</c> null).</summary>
    public IReadOnlyList<long> NeverFetchedIds =>
        _sources.Where(s => s["lastSuccessAt"] is null).Select(s => s["id"]!.GetValue<long>()).ToList();

    /// <summary>Ids of the sources whose optional fields (published app count, categories, rights, last fetch,
    /// consecutive failures) are null: unknown, not zero.</summary>
    public IReadOnlyList<long> UnknownCountIds =>
        _sources.Where(s => s["publishedAppCount"] is null).Select(s => s["id"]!.GetValue<long>()).ToList();

    /// <summary>Answers the catalog's paths on this session's page; every other /api/v1 path still goes to the site.</summary>
    public Task InstallAsync(PageSession session) => session.StubApiAsync(Answer);

    /// <summary>The stubbed answer for a GET of this URL, or null when the catalog does not cover the path.</summary>
    public StubAnswer? Answer(Uri url)
    {
        var path = url.AbsolutePath["/api/v1".Length..].TrimEnd('/');
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (parts)
        {
            case ["sources"]: return Page(Matching(url));
            case ["sources", "summary"]: return StubAnswer.Json(Summary(url));
            case ["sources", var id] when long.TryParse(id, CultureInfo.InvariantCulture, out var sourceId):
                return Known(sourceId) ? StubAnswer.Json(Detail(sourceId)) : NotFound("The source");
            case ["sources", var id, "health"] when long.TryParse(id, CultureInfo.InvariantCulture, out var sourceId):
                return Known(sourceId) ? StubAnswer.Json(Health(sourceId)) : NotFound("The source");
            case ["sources", var id, "apps"] when long.TryParse(id, CultureInfo.InvariantCulture, out var sourceId):
                return Known(sourceId) ? Page(Apps()) : NotFound("The source");
            case ["apps", var id] when long.TryParse(id, CultureInfo.InvariantCulture, out _): return StubAnswer.Json(App());
            case ["apps", _, "sources"]: return StubAnswer.Json(AppSources());
            case ["apps", _, "variants"]: return StubAnswer.Json(Variants());
            case ["apps", _, "versions"]: return Page(Versions(QueryValue(url, "variant")));
            case ["categories"]: return StubAnswer.Json(CategoryList());
            case ["repositories"]: return StubAnswer.Json(Repositories());
            case ["tags"]: return StubAnswer.Json(new JsonArray());
            default: return null;
        }
    }

    /* ---------- sources ---------- */

    private static JsonObject OrdinarySource(int i)
    {
        var n = (i + 1).ToString("00", CultureInfo.InvariantCulture);
        return SourceJson(FirstSourceId + i,
            name: LongStrings.Exactly("Ordinary Stubbed Source No. " + n, 30),
            url: $"https://repo{n}.stubbed.invalid/apps.json",
            status: "Active",
            trust: Trusts[i % 3],
            description: "Stubbed source with an ordinary one-line description.",
            lastSuccessAt: Now.AddMinutes(-(20 + i)),
            lastChangedAt: Now.AddDays(-(1 + i)),
            entryCount: 40 + i,
            publishedApps: 30 + i,
            failures: 0);
    }

    private static JsonObject LongSource(int i)
    {
        var name = (i % 3) switch
        {
            0 => LongStrings.Name60,
            1 => LongStrings.Name200,
            _ => "Stubbed source " + (i + 1).ToString(CultureInfo.InvariantCulture),
        };
        var neverFetched = i % 4 == 0;
        return SourceJson(FirstSourceId + i,
            name: name,
            url: LongStrings.Url300,
            status: Statuses[i % 3],
            trust: Trusts[i / 3 % 3],
            description: i % 5 == 3 ? null : LongStrings.Description4000,
            lastSuccessAt: neverFetched ? null : Now.AddHours(-(3 + i)),
            lastChangedAt: i % 2 == 0 ? null : Now.AddDays(-(40 + i)),
            entryCount: 123_456 + i,
            // Row 5 has the fields of contract 1.1 missing: a client shows them as unknown or leaves them out.
            publishedApps: i == 5 ? null : 98_765 + i,
            failures: i == 5 ? null : i % 3 == 0 ? 0 : 17 + i);
    }

    private static JsonObject SourceJson(long id, string name, string url, string status, string trust, string? description,
        DateTimeOffset? lastSuccessAt, DateTimeOffset? lastChangedAt, int entryCount, int? publishedApps, int? failures)
    {
        var games = (publishedApps ?? 0) / 2;
        return new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["url"] = url,
            ["format"] = "AltStore",
            ["status"] = status,
            ["trust"] = trust,
            ["iconUrl"] = null,
            ["description"] = description,
            ["entryCount"] = entryCount,
            ["lastSuccessAt"] = Iso(lastSuccessAt),
            ["lastChangedAt"] = Iso(lastChangedAt),
            ["qualityScore"] = lastSuccessAt is null ? null : 82.4,
            ["qualityBand"] = lastSuccessAt is null ? "Unknown" : "Good",
            ["qualitySamples"] = lastSuccessAt is null ? 0 : 50,
            ["lastFetchAt"] = publishedApps is null ? null : Iso(Now.AddMinutes(-12)),
            ["consecutiveFailures"] = failures,
            ["rights"] = publishedApps is null ? null : "Permitted",
            ["publishedAppCount"] = publishedApps,
            ["categories"] = publishedApps is not { } apps ? null : new JsonArray(
                new JsonObject { ["slug"] = "games", ["name"] = "Games", ["appCount"] = games },
                new JsonObject { ["slug"] = "apps", ["name"] = "Apps", ["appCount"] = apps - games - 1 },
                new JsonObject { ["slug"] = "developer-tools", ["name"] = "Developer tools", ["appCount"] = 1 }),
        };
    }

    private JsonObject Source(long id) => _sources.First(s => s["id"]!.GetValue<long>() == id);

    private bool Known(long id) => _sources.Any(s => s["id"]!.GetValue<long>() == id);

    private static bool HasStatus(JsonObject source, string status) => source["status"]!.GetValue<string>() == status;

    private static bool HasTrust(JsonObject source, string trust) => source["trust"]!.GetValue<string>() == trust;

    /// <summary>At least one published app in that category (contract 1.1).</summary>
    private static bool InCategory(JsonObject source, string slug) =>
        source["categories"] is JsonArray categories
        && categories.Any(c => c!["slug"]!.GetValue<string>() == slug && c["appCount"]!.GetValue<int>() > 0);

    /// <summary>The sources that match the request's filters. <paramref name="without"/> names one filter to leave
    /// out: a facet is counted with the other three applied (contract 1.2).</summary>
    private List<JsonObject> Matching(Uri url, string? without = null)
    {
        string Filter(string name) => name == without ? "" : (QueryValue(url, name) ?? "").Trim();
        string q = Filter("q"), status = Filter("status"), trust = Filter("trust"), category = Filter("category");
        return _sources.Where(s =>
            (q.Length == 0 || s["name"]!.GetValue<string>().Contains(q, StringComparison.OrdinalIgnoreCase))
            && (status.Length == 0 || HasStatus(s, status))
            && (trust.Length == 0 || HasTrust(s, trust))
            && (category.Length == 0 || InCategory(s, category))).ToList();
    }

    private JsonObject Summary(Uri url)
    {
        JsonArray Count(string filter, IEnumerable<string> keys, Func<JsonObject, string, bool> match)
        {
            var candidates = Matching(url, without: filter);
            return new JsonArray(keys.Select(k => (JsonNode)new JsonObject { ["key"] = k, ["count"] = candidates.Count(s => match(s, k)) }).ToArray());
        }

        return new JsonObject
        {
            ["total"] = _sources.Count,
            ["matching"] = Matching(url).Count,
            ["byStatus"] = Count("status", Statuses, HasStatus),
            ["byTrust"] = Count("trust", Trusts, HasTrust),
            ["byCategory"] = Count("category", Categories.Select(c => c.Slug), InCategory),
            ["catalogRevision"] = 1,
        };
    }

    private JsonObject Detail(long id) => new()
    {
        ["source"] = Source(id).DeepClone(),
        ["website"] = _long ? LongStrings.Url("/stubbed/website/", 300) : "https://stubbed.invalid/",
        ["activityTier"] = "Normal",
        ["nextRunAt"] = Iso(Now.AddMinutes(45)),
        ["consecutiveFailures"] = Source(id)["consecutiveFailures"]?.GetValue<int>() ?? 0,
        ["createdAt"] = Iso(Now.AddDays(-400)),
    };

    /// <summary>50 samples, newest first as the API returns them, with every result kind.</summary>
    private JsonObject Health(long id)
    {
        string[] results = ["Changed", "Unchanged", "NotModified", "Unchanged", "TransientFailure", "Unchanged", "PermanentFailure", "Rejected"];
        var recent = new JsonArray();
        for (var i = 0; i < 50; i++)
        {
            var result = results[i % results.Length];
            var ok = result is "Changed" or "Unchanged" or "NotModified";
            recent.Add(new JsonObject
            {
                ["startedAt"] = Iso(Now.AddHours(-i * 3)),
                ["durationMs"] = _long ? 1_234_567 : 420 + i,
                ["httpStatus"] = ok ? (result == "NotModified" ? 304 : 200) : result == "Rejected" ? 200 : 503,
                ["result"] = result,
                ["bytes"] = ok && result != "NotModified" ? 9_876_543_210L : null,
                ["errorCode"] = ok ? null : _long ? "stubbed_error_code_that_is_long_and_has_no_break_opportunity_at_all" : "http_503",
                ["entryCount"] = ok ? 123_456 : null,
            });
        }
        return new JsonObject { ["sourceId"] = id, ["availabilityPercent"] = 62.5, ["samples"] = 50, ["recent"] = recent };
    }

    /* ---------- apps ---------- */

    private List<JsonObject> Apps()
    {
        var list = new List<JsonObject>();
        for (var i = 0; i < 6; i++)
        {
            list.Add(new JsonObject
            {
                ["id"] = AppId + i,
                ["name"] = !_long ? "Stubbed App " + (i + 1).ToString(CultureInfo.InvariantCulture) : i % 2 == 0 ? LongStrings.Name60 : LongStrings.Name200,
                ["bundleId"] = _long ? LongStrings.BundleId100 : "test.stubbed.app" + (i + 1).ToString(CultureInfo.InvariantCulture),
                ["developer"] = _long ? (i % 2 == 0 ? null : LongStrings.Name200) : "Stubbed Developer",
                ["subtitle"] = _long ? LongStrings.Name200 : "A stubbed app for layout tests",
                ["iconUrl"] = null,
                ["category"] = Categories[i % Categories.Count].Slug,
                ["latestVersion"] = _long ? "2026.12.18.1234567890-beta.42+build.9876543210.stubbed" : "1.2." + i.ToString(CultureInfo.InvariantCulture),
                ["latestReleaseDate"] = i % 3 == 0 ? null : Iso(Now.AddDays(-i)),
                ["variantCount"] = 1 + i % 3,
                ["sourceCount"] = 1 + i,
                ["verified"] = i % 2 == 0,
                ["qualityScore"] = i % 3 == 0 ? null : 71.5,
                ["updatedAt"] = Iso(Now.AddDays(-i)),
            });
        }
        return list;
    }

    private JsonArray Variants() => new(
        Variant(VerifiedVariantId, "original", _long ? LongStrings.Name60 : "Original", "Original", "Verified", true, null,
            [FirstSourceId, FirstSourceId + 1, FirstSourceId + 2], [FirstSourceId]),
        Variant(BetaVariantId, "modified-beta", _long ? LongStrings.Name200 : "Modified (beta)", "Modified", "Unverified", false, "Beta",
            [FirstSourceId + 1], []),
        Variant(UnknownVariantId, "unknown", "Stubbed variant", "Unknown", "PublisherClaimed", false, null, [FirstSourceId + 2], []));

    private JsonObject Variant(long id, string key, string label, string modification, string provenance, bool verified, string? channel,
        long[] sourceIds, long[] verifiedSourceIds) => new()
    {
        ["id"] = id,
        ["key"] = key,
        ["label"] = label,
        ["modification"] = modification,
        ["provenance"] = provenance,
        ["verified"] = verified,
        ["latestVersion"] = _long ? "2026.12.18.1234567890-beta.42+build.9876543210.stubbed" : "1.2.3",
        ["latestReleaseDate"] = id == UnknownVariantId ? null : Iso(Now.AddDays(-2)),
        ["versionCount"] = 3,
        ["bundleId"] = _long ? LongStrings.BundleId100 : "test.stubbed.app1",
        ["channel"] = channel,
        ["sourceIds"] = new JsonArray(sourceIds.Select(i => (JsonNode)i).ToArray()),
        ["verifiedSourceIds"] = new JsonArray(verifiedSourceIds.Select(i => (JsonNode)i).ToArray()),
    };

    private JsonObject App() => new()
    {
        ["id"] = AppId,
        ["name"] = _long ? LongStrings.Name60 : "Stubbed App 1",
        ["bundleId"] = _long ? LongStrings.BundleId100 : "test.stubbed.app1",
        ["developer"] = _long ? LongStrings.Name200 : "Stubbed Developer",
        ["subtitle"] = _long ? LongStrings.Name200 : "A stubbed app for layout tests",
        ["description"] = _long ? LongStrings.Description4000 : "A stubbed description.",
        ["iconUrl"] = null,
        ["category"] = "games",
        ["tags"] = _long ? new JsonArray(LongStrings.Name60, "stubbed tag", LongStrings.Name200) : new JsonArray("stubbed tag"),
        ["screenshots"] = new JsonArray(),
        ["variants"] = Variants(),
        ["createdAt"] = Iso(Now.AddDays(-300)),
        ["updatedAt"] = Iso(Now.AddDays(-1)),
    };

    private JsonArray AppSources()
    {
        var rows = new JsonArray();
        for (var i = 0; i < Math.Min(3, _sources.Count); i++)
        {
            var source = _sources[i];
            rows.Add(new JsonObject
            {
                ["sourceId"] = source["id"]!.GetValue<long>(),
                ["sourceName"] = source["name"]!.GetValue<string>(),
                ["sourceUrl"] = source["url"]!.GetValue<string>(),
                ["trust"] = source["trust"]!.GetValue<string>(),
                ["versionCount"] = 3 + i,
                ["firstSeenAt"] = Iso(Now.AddDays(-200)),
                ["lastSeenAt"] = Iso(Now.AddHours(-5)),
                ["absent"] = i == 2,
                ["status"] = source["status"]!.GetValue<string>(),
                ["variantIds"] = i switch
                {
                    0 => new JsonArray(VerifiedVariantId),
                    1 => new JsonArray(VerifiedVariantId, BetaVariantId),
                    _ => new JsonArray(VerifiedVariantId, UnknownVariantId),
                },
            });
        }
        return rows;
    }

    /// <summary>Three versions: three links with the same claimed hash (one preferred), two links of which one has no
    /// hash, and a version without links.</summary>
    private List<JsonObject> Versions(string? variant)
    {
        var variantId = long.TryParse(variant, CultureInfo.InvariantCulture, out var v) ? v : VerifiedVariantId;
        var available = Math.Min(3, _sources.Count);
        JsonObject Download(long id, int source, string? sha, bool preferred, string state) => new()
        {
            ["id"] = id,
            ["sourceId"] = _sources[source % available]["id"]!.GetValue<long>(),
            ["sourceName"] = _sources[source % available]["name"]!.GetValue<string>(),
            ["url"] = _long ? LongStrings.Url("/stubbed/download/app.ipa", 300) : "https://downloads.stubbed.invalid/app.ipa",
            ["sizeBytes"] = source == 1 ? null : 123_456_789L,
            ["sha256"] = sha,
            ["sha256Observed"] = false,
            ["state"] = state,
            ["lastCheckedAt"] = state == "Unknown" ? null : Iso(Now.AddHours(-7)),
            ["sourceTrust"] = _sources[source % available]["trust"]!.GetValue<string>(),
            ["preferred"] = preferred,
        };
        JsonObject Version(long id, string version, string? build, DateTimeOffset? released, string? minOS, string? changelog, JsonArray downloads) => new()
        {
            ["id"] = id,
            ["variantId"] = variantId,
            ["version"] = version,
            ["build"] = build,
            ["releaseDate"] = Iso(released),
            ["minOS"] = minOS,
            ["changelog"] = changelog,
            ["firstSeenAt"] = Iso(Now.AddDays(-9)),
            ["downloads"] = downloads,
        };
        var longVersion = "2026.12.18.1234567890-beta.42+build.9876543210.stubbed";
        return
        [
            Version(720_001, _long ? longVersion : "1.2.3", _long ? "98765432109876543210" : "45", Now.AddDays(-2), "15.0",
                _long ? LongStrings.Description4000 : "Stubbed changes.",
                new JsonArray(
                    Download(730_001, 0, LongStrings.Hash64, true, "Available"),
                    Download(730_002, 1, LongStrings.Hash64.ToUpperInvariant(), false, "Available"),
                    Download(730_003, 2, LongStrings.Hash64, false, "Unavailable"))),
            Version(720_002, "1.2.2", null, null, null, null,
                new JsonArray(
                    Download(730_004, 0, LongStrings.Hash64, true, "Unknown"),
                    Download(730_005, 1, null, false, "Expired"))),
            Version(720_003, "1.2.1", "1", Now.AddDays(-90), "14.0", null, new JsonArray()),
        ];
    }

    /* ---------- categories and repositories ---------- */

    private static JsonArray CategoryList() =>
        new(Categories.Select((c, i) => (JsonNode)new JsonObject { ["slug"] = c.Slug, ["name"] = c.Name, ["appCount"] = 123_456 - i }).ToArray());

    /// <summary>One static repository per installer (keys as the site writes them: "repo.sidestore") plus "repo".</summary>
    private JsonArray Repositories()
    {
        var list = new JsonArray();
        JsonObject Repo(string key, string title, string format) => new()
        {
            ["key"] = key,
            ["title"] = title,
            ["url"] = _long ? LongStrings.Url("/" + key + ".json", 300) : "https://stubbed.invalid/" + key + ".json",
            ["format"] = format,
            ["entries"] = 123_456,
            ["sizeBytes"] = 9_876_543_210L,
            ["description"] = _long ? LongStrings.Name200 : "Stubbed repository.",
        };
        list.Add(Repo("repo", _long ? LongStrings.Name60 : "All apps", "altstore"));
        foreach (var installer in InstallerInfo.All)
            list.Add(Repo("repo." + installer.Key, _long ? LongStrings.Name60 : installer.Label, installer.Key));
        return list;
    }

    /* ---------- helpers ---------- */

    private static StubAnswer Page(IEnumerable<JsonObject> items) => StubAnswer.Json(new JsonObject
    {
        ["items"] = new JsonArray(items.Select(i => i.DeepClone()).ToArray()),
        ["nextCursor"] = null,
        ["catalogRevision"] = 1,
    });

    private static StubAnswer NotFound(string what) => StubAnswer.Problem(404, "Not found", what + " was not found.");

    private static string? QueryValue(Uri url, string name) => System.Web.HttpUtility.ParseQueryString(url.Query)[name];

    private static JsonNode? Iso(DateTimeOffset? value) =>
        value is { } v ? v.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) : null;
}
