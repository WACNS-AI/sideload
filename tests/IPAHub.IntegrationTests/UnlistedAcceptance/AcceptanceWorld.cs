using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace IPAHub.IntegrationTests.UnlistedAcceptance;

/// <summary>What one source states about one listing (one variant, one version, one download link).</summary>
internal sealed record StatedApp(
    string Bundle,
    string Name,
    string? Developer,
    string? Subtitle,
    string? Description,
    string? IconUrl,
    IReadOnlyList<string> Screenshots,
    IReadOnlyList<string> Tags,
    AppCategory Category,
    string Version,
    DateTimeOffset Released,
    long Size,
    string? Sha256,
    string? MinOs,
    string? Changelog,
    string DownloadUrl)
{
    public NormalizedListing ToListing() => new()
    {
        CanonicalBundleId = Bundle,
        Name = Name,
        OriginalName = Name,
        // The same key for every source, so a shared bundle id lands on one shared variant (ingestion derives the key
        // from the name; the acceptance seed keys every listing "default" like ApiSeed does, so the marker never enters
        // a variant key).
        VariantKey = "default",
        VariantLabel = Name,
        Modification = ModificationType.Unknown,
        Category = Category,
        Developer = Developer,
        DeveloperKey = Developer is null ? null : "dev-" + Developer.ToLowerInvariant().Replace(' ', '-'),
        Subtitle = Subtitle,
        Description = Description,
        IconUrl = IconUrl,
        Screenshots = Screenshots,
        Tags = Tags,
        Versions =
        [
            new NormalizedVersion(Version, "", Released, DownloadUrl, UrlCanonicalizer.Hash(DownloadUrl), Size, MinOs, Sha256, Changelog,
                "meta-" + Version + "-" + Bundle + "-" + Size.ToString(CultureInfo.InvariantCulture)),
        ],
    };
}

/// <summary>
/// The acceptance world (design section 12, D11): two public sources and one approved Unlisted source U whose name, URL,
/// app names, developer, description, changelog, icon, screenshot, tags and download host each carry a per-run marker.
/// U lists ONLY-U (only U lists it), SHARED-1 (U observes it first, the public source P1 afterwards) and SHARED-2 (P1
/// first, U afterwards). Every observation goes through the real <see cref="CatalogWriter"/> with explicit times: T0 for
/// the first round, T1 (ten minutes later) for the second.
/// </summary>
internal sealed class MarkerWorld
{
    public const string BaseUrl = "https://hub.test";

    /// <summary>Lower-case letters and digits: a FULLTEXT word, a bundle-id segment and a host label.</summary>
    public required string Marker { get; init; }

    /// <summary>A marker-free per-run token for public names and shared bundle ids.</summary>
    public required string Run { get; init; }

    public required long P1 { get; init; }
    public required long P2 { get; init; }
    public required long U { get; init; }
    public required string P1Name { get; init; }
    public required string P2Name { get; init; }
    public required string P2Url { get; init; }
    public required string UName { get; init; }
    public required string UUrl { get; init; }
    public required DateTimeOffset T0 { get; init; }
    public required DateTimeOffset T1 { get; init; }

    /// <summary>U's own statements.</summary>
    public required StatedApp OnlyU { get; init; }
    public required StatedApp Shared1 { get; init; }
    public required StatedApp Shared2 { get; init; }

    /// <summary>P1's statements of the shared applications (marker-free; no subtitle, changelog, minimum OS or hash).</summary>
    public required StatedApp PubShared1 { get; init; }
    public required StatedApp PubShared2 { get; init; }

    /// <summary>Applications only the public sources list: A1 (P1), B1 and B2 (P2).</summary>
    public required StatedApp A1 { get; init; }
    public required StatedApp B1 { get; init; }
    public required StatedApp B2 { get; init; }

    public long OnlyUAppId { get; private set; }
    public long Shared1AppId { get; private set; }
    public long Shared2AppId { get; private set; }
    public long A1AppId { get; private set; }
    public long B1AppId { get; private set; }
    public long B2AppId { get; private set; }

    public IReadOnlyList<StatedApp> UApps => [OnlyU, Shared1, Shared2];
    public IReadOnlyList<StatedApp> P1Apps => [A1, PubShared1, PubShared2];
    public IReadOnlyList<StatedApp> P2Apps => [B1, B2];

    /// <summary>The numbers the public seed alone gives: 5 applications, variants, versions and links; 2 sources.</summary>
    public const int PublicApps = 5;
    public const int PublicSources = 2;

    /// <summary>The strings no public surface may contain (case-insensitive), labelled for failure messages.</summary>
    public IReadOnlyList<(string Label, string Value)> Forbidden(params (string Label, string? Value)[] extra)
    {
        var list = new List<(string, string)>
        {
            ("the marker", Marker),
            ("U's name", UName),
            ("U's canonical URL", UUrl),
        };
        foreach (var (label, value) in extra)
            if (!string.IsNullOrEmpty(value)) list.Add((label, value));
        return list;
    }

    /// <summary>Seeds the world through SourceRepository and CatalogWriter, the way ingestion does.</summary>
    public static async Task<MarkerWorld> SeedAsync(MySqlFixture db)
    {
        var marker = "zzmk" + Guid.NewGuid().ToString("N")[..12];
        var run = "pub" + Guid.NewGuid().ToString("N")[..10];
        var upper = marker.ToUpperInvariant();
        var t1 = DateTimeOffset.UtcNow.AddMinutes(-10);
        var t0 = t1.AddMinutes(-10);

        StatedApp UApp(string bundle, string slug, AppCategory category, string version, int day, long size) => new(
            bundle,
            Name: $"{upper} {slug} Gizmo",
            Developer: $"Dev {marker} {slug}",
            Subtitle: $"Subtitle {marker} {slug}",
            Description: $"Description {marker} {slug}",
            IconUrl: $"https://{marker}.img.example.com/{slug}.png",
            Screenshots: [$"https://{marker}.img.example.com/{slug}-shot1.png"],
            Tags: [$"{marker}{slug}tag"],
            category,
            version,
            Released: new DateTimeOffset(2026, 10, day, 8, 30, 0, TimeSpan.Zero),
            Size: size,
            Sha256: Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(marker + slug))),
            MinOs: $"15.{day}",
            Changelog: $"Changelog {marker} {slug}",
            DownloadUrl: $"https://{marker}.dl.example.com/{slug}/{version}.ipa");

        StatedApp PubApp(string bundle, string name, AppCategory category, string version, int day, long size, string host) => new(
            bundle,
            Name: name,
            Developer: "Public Dev " + run,
            Subtitle: null,
            Description: "Public description of " + name,
            IconUrl: $"https://img.example.com/{bundle}.png",
            Screenshots: [],
            Tags: ["publictag" + run],
            category,
            version,
            Released: new DateTimeOffset(2026, 11, day, 12, 0, 0, TimeSpan.Zero),
            Size: size,
            Sha256: null,
            MinOs: null,
            Changelog: null,
            DownloadUrl: $"https://{host}/{bundle}/{version}.ipa");

        var shared1Bundle = $"com.{run}.shared1";
        var shared2Bundle = $"com.{run}.shared2";
        var sources = new SourceRepository(db.Db);
        var world = new MarkerWorld
        {
            Marker = marker,
            Run = run,
            T0 = t0,
            T1 = t1,
            P1Name = $"Public One {run}",
            P2Name = $"Public Two {run}",
            P2Url = $"https://{run}.two.example.com/feed.json",
            UName = $"Unlisted {upper} Source",
            UUrl = $"https://{marker}.src.example.com/feed.json",
            P1 = 0,
            P2 = 0,
            U = 0,
            OnlyU = UApp($"com.{marker}.only", "Only", AppCategory.Emulators, "3.1", 3, 311_111),
            Shared1 = UApp(shared1Bundle, "Shared1", AppCategory.Emulators, "2.0", 4, 222_221),
            Shared2 = UApp(shared2Bundle, "Shared2", AppCategory.Emulators, "5.0", 5, 555_551),
            PubShared1 = PubApp(shared1Bundle, $"Shared One {run}", AppCategory.Games, "2.0", 14, 2000, "pub1.dl.example.com"),
            PubShared2 = PubApp(shared2Bundle, $"Shared Two {run}", AppCategory.Utilities, "5.0", 15, 5000, "pub1.dl.example.com"),
            A1 = PubApp($"com.{run}.alpha", $"Alpha {run}", AppCategory.Games, "1.0", 10, 1000, "pub1.dl.example.com"),
            B1 = PubApp($"com.{run}.beta", $"Beta {run}", AppCategory.Games, "1.1", 11, 1100, "pub2.dl.example.com"),
            B2 = PubApp($"com.{run}.gamma", $"Gamma {run}", AppCategory.Apps, "1.2", 12, 1200, "pub2.dl.example.com"),
        };

        var p1 = await InsertSourceAsync(sources, world.P1Name, $"https://{run}.one.example.com/feed.json", SourceVisibility.Listed, t0);
        var p2 = await InsertSourceAsync(sources, world.P2Name, world.P2Url, SourceVisibility.Listed, t0);
        var u = await InsertSourceAsync(sources, world.UName, world.UUrl, SourceVisibility.Unlisted, t0);
        world = world.With(p1, p2, u);

        var writer = new CatalogWriter(db.Db);
        // Round one (T0): U first for SHARED-1, P1 first for SHARED-2.
        await ObserveAsync(sources, writer, u, t0, world.OnlyU, world.Shared1);
        await ObserveAsync(sources, writer, p1, t0.AddSeconds(1), world.A1, world.PubShared2);
        await ObserveAsync(sources, writer, p2, t0.AddSeconds(2), world.B1, world.B2);
        // Round two (T1): P1 now lists SHARED-1 too (after U), U now lists SHARED-2 too (after P1).
        await ObserveAsync(sources, writer, p1, t1, world.A1, world.PubShared1, world.PubShared2);
        await ObserveAsync(sources, writer, u, t1.AddSeconds(1), world.OnlyU, world.Shared1, world.Shared2);

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET State = 'Available', LastCheckedAt = UTC_TIMESTAMP(6) WHERE SourceId IN @ids",
                new { ids = new[] { p1, p2, u } });

        world.OnlyUAppId = await AppIdAsync(db, world.OnlyU.Bundle);
        world.Shared1AppId = await AppIdAsync(db, world.Shared1.Bundle);
        world.Shared2AppId = await AppIdAsync(db, world.Shared2.Bundle);
        world.A1AppId = await AppIdAsync(db, world.A1.Bundle);
        world.B1AppId = await AppIdAsync(db, world.B1.Bundle);
        world.B2AppId = await AppIdAsync(db, world.B2.Bundle);
        return world;
    }

    private MarkerWorld With(long p1, long p2, long u) => new()
    {
        Marker = Marker, Run = Run, T0 = T0, T1 = T1, P1Name = P1Name, P2Name = P2Name, P2Url = P2Url, UName = UName, UUrl = UUrl,
        P1 = p1, P2 = p2, U = u, OnlyU = OnlyU, Shared1 = Shared1, Shared2 = Shared2, PubShared1 = PubShared1, PubShared2 = PubShared2,
        A1 = A1, B1 = B1, B2 = B2,
    };

    private static Task<long> InsertSourceAsync(SourceRepository sources, string name, string url, SourceVisibility visibility, DateTimeOffset at) =>
        sources.InsertAsync(new SourceRecord
        {
            Name = name,
            CanonicalUrl = url,
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            Visibility = visibility,
            CreatedAt = at,
        }, CancellationToken.None);

    /// <summary>One observation of a source (its whole listing set) at <paramref name="at"/>, through the real writer,
    /// with the source record as it is now in the database (visibility included).</summary>
    public static async Task ObserveAsync(SourceRepository sources, CatalogWriter writer, long sourceId, DateTimeOffset at, params StatedApp[] apps)
    {
        var source = await sources.GetAsync(sourceId, CancellationToken.None) ?? throw new InvalidOperationException($"source {sourceId} missing");
        await writer.ApplyObservationAsync(source, apps.Select(a => a.ToListing()).ToList(), at, CancellationToken.None);
    }

    /// <summary>Observes U again (its three listings) at <paramref name="at"/> and marks its links Available, as ingestion
    /// and the link checker would after a refresh.</summary>
    public async Task ObserveUAgainAsync(MySqlFixture db, DateTimeOffset at)
    {
        await ObserveAsync(new SourceRepository(db.Db), new CatalogWriter(db.Db), U, at, OnlyU, Shared1, Shared2);
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE DownloadLinks SET State = 'Available' WHERE SourceId = @U", new { U });
    }

    private static async Task<long> AppIdAsync(MySqlFixture db, string bundle)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var id = await c.ExecuteScalarAsync<long?>("SELECT Id FROM Applications WHERE CanonicalBundleId = @bundle ORDER BY Id LIMIT 1", new { bundle });
        return id ?? throw new InvalidOperationException($"No application row for {bundle}: the writer did not record the observation.");
    }
}

/// <summary>Collects every log event the host emits, rendered with the host's own formatter (CompactJsonFormatter).
/// Registered as a singleton <see cref="ILogEventSink"/> in the host's services (the contract's test seam: the logger
/// reads its sinks from the services, after the redacting enricher).</summary>
internal sealed class LogCapture : ILogEventSink
{
    private readonly ConcurrentQueue<(LogEvent Event, string Json)> _events = new();

    public void Emit(LogEvent logEvent)
    {
        using var w = new StringWriter(CultureInfo.InvariantCulture);
        new CompactJsonFormatter().Format(logEvent, w);
        _events.Enqueue((logEvent, w.ToString()));
    }

    public IReadOnlyList<(LogEvent Event, string Json)> Events => _events.ToArray();

    /// <summary>Every string value of a property with this name, at any depth of the event's properties.</summary>
    public static IEnumerable<string> StringsOf(LogEvent e, string property)
    {
        foreach (var (name, value) in e.Properties)
            foreach (var s in Strings(name, value, property))
                yield return s;
    }

    private static IEnumerable<string> Strings(string name, LogEventPropertyValue value, string wanted)
    {
        switch (value)
        {
            case ScalarValue { Value: string s } when string.Equals(name, wanted, StringComparison.Ordinal):
                yield return s;
                break;
            case SequenceValue seq:
                foreach (var item in seq.Elements)
                    foreach (var s in Strings(name, item, wanted)) yield return s;
                break;
            case StructureValue st:
                foreach (var p in st.Properties)
                    foreach (var s in Strings(p.Name, p.Value, wanted)) yield return s;
                break;
            case DictionaryValue dict:
                foreach (var (k, v) in dict.Elements)
                    foreach (var s in Strings(k.Value?.ToString() ?? "", v, wanted)) yield return s;
                break;
        }
    }
}

/// <summary>Hosts, requests and assertions shared by the acceptance classes.</summary>
internal static class Acceptance
{
    public const string AdminBase = "/api/v1/admin";

    /// <summary>The one 404 body of the private route (contract section 6).</summary>
    public const string NotFoundBody = """{"type":"about:blank","title":"Not found","status":404}""";

    /// <summary>The one 429 body of the private route.</summary>
    public const string TooManyBody = """{"type":"about:blank","title":"Too many requests","status":429}""";

    public static readonly string[] ForbiddenPrivateHeaders =
        ["Access-Control-Allow-Origin", "Link", "ETag", "Last-Modified", "X-Generation", "X-Entries"];

    /// <summary>
    /// A host over <paramref name="host"/>'s database and storage root, with the private-feed budgets set (high by default,
    /// so a sweep is never throttled) and, when given, <paramref name="logs"/> registered as a log sink. Every call builds a
    /// new server with its own rate limiters.
    /// </summary>
    public static WebApplicationFactory<Program> Host(HostFactory host, LogCapture? logs = null, int perMinute = 100_000,
        int failuresPerWindow = 100_000, int failureWindowMinutes = 10) =>
        host.WithWebHostBuilder(b =>
        {
            b.UseSetting("RateLimits:PrivateFeedPerMinute", perMinute.ToString(CultureInfo.InvariantCulture));
            b.UseSetting("RateLimits:PrivateFeedFailuresPerWindow", failuresPerWindow.ToString(CultureInfo.InvariantCulture));
            b.UseSetting("RateLimits:PrivateFeedFailureWindowMinutes", failureWindowMinutes.ToString(CultureInfo.InvariantCulture));
            if (logs is not null) b.ConfigureTestServices(s => s.AddSingleton<ILogEventSink>(logs));
        });

    public static HttpClient Anonymous(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    public static HttpClient As(WebApplicationFactory<Program> factory, string user, params string[] roles)
    {
        var c = Anonymous(factory);
        c.DefaultRequestHeaders.Add("X-Test-User", user);
        c.DefaultRequestHeaders.Add("X-Test-Roles", string.Join(',', roles));
        return c;
    }

    public static async Task<PublicationOutcome> PublishAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<PublicationService>().PublishAsync(CancellationToken.None, force: true);
        Assert.True(outcome.Published, "Publication failed: " + outcome.Error);
        return outcome;
    }

    public static string? CurrentGeneration(WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<IPublicationStore>().CurrentGeneration();

    // ------------------------------------------------------------------ leak assertions

    /// <summary>Fails naming the surface, the leaked string and where it sits when <paramref name="text"/> contains any
    /// forbidden value (ordinal, ignoring case).</summary>
    public static void AssertNoLeak(string surface, string text, IReadOnlyList<(string Label, string Value)> forbidden)
    {
        foreach (var (label, value) in forbidden)
        {
            var at = text.IndexOf(value, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            var from = Math.Max(0, at - 80);
            var snippet = text.Substring(from, Math.Min(text.Length - from, value.Length + 160));
            Assert.Fail($"{surface} leaked {label} ('{value}') at offset {at}: ...{snippet}...");
        }
    }

    /// <summary>GET <paramref name="url"/>, assert the status (so an error body never passes as "clean") and that the body
    /// leaks nothing. Returns the body.</summary>
    public static async Task<string> SweepAsync(HttpClient client, string url, HttpStatusCode expected,
        IReadOnlyList<(string Label, string Value)> forbidden)
    {
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"GET {url}: expected {(int)expected}, got {(int)response.StatusCode}: {Clip(body)}");
        AssertNoLeak($"GET {url}", body, forbidden);
        foreach (var (name, value) in AllHeaders(response))
            AssertNoLeak($"GET {url} header {name}", value, forbidden);
        return body;
    }

    public static string Clip(string s) => s.Length <= 600 ? s : s[..600] + "...";

    /// <summary>Every header of a response (response and content headers), values joined with ", ".</summary>
    public static Dictionary<string, string> AllHeaders(HttpResponseMessage r)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in r.Headers.NonValidated) all[h.Key] = string.Join(", ", h.Value);
        foreach (var h in r.Content.Headers.NonValidated) all[h.Key] = string.Join(", ", h.Value);
        return all;
    }

    /// <summary>The headers every response under /private carries, and those it never carries (contract section 6).</summary>
    public static void AssertPrivateHeaders(string surface, HttpResponseMessage r)
    {
        var h = AllHeaders(r);
        Assert.True(h.TryGetValue("Cache-Control", out var cc), $"{surface}: no Cache-Control");
        var directives = cc!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.True(directives.Contains("private", StringComparer.OrdinalIgnoreCase), $"{surface}: Cache-Control '{cc}' lacks private");
        Assert.True(directives.Contains("no-store", StringComparer.OrdinalIgnoreCase), $"{surface}: Cache-Control '{cc}' lacks no-store");
        Assert.False(directives.Contains("public", StringComparer.OrdinalIgnoreCase), $"{surface}: Cache-Control '{cc}' is public");
        Assert.True(h.TryGetValue("X-Robots-Tag", out var robots), $"{surface}: no X-Robots-Tag");
        Assert.Equal("noindex, nofollow", robots);
        Assert.True(h.TryGetValue("Referrer-Policy", out var referrer), $"{surface}: no Referrer-Policy");
        Assert.Equal("no-referrer", referrer);
        foreach (var name in ForbiddenPrivateHeaders)
            Assert.False(h.ContainsKey(name), $"{surface}: carries {name}: {h.GetValueOrDefault(name)}");
    }

    /// <summary>The headers of a response that must be identical between two uniform answers (all but Date and the
    /// correlation id, which differ per request).</summary>
    public static SortedDictionary<string, string> ComparableHeaders(HttpResponseMessage r)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in AllHeaders(r))
            if (!string.Equals(k, "Date", StringComparison.OrdinalIgnoreCase) && !string.Equals(k, "X-Correlation-Id", StringComparison.OrdinalIgnoreCase))
                sorted[k] = v;
        return sorted;
    }

    // ------------------------------------------------------------------ private feeds

    public sealed record IssuedToken(string Token, string Prefix, bool Rotated, IReadOnlyList<PrivateFeedLinkDto> Feeds);

    /// <summary>POST /admin/sources/{id}/feed-token as Owner; asserts the answer's shape (contract sections 5 and 6).</summary>
    public static async Task<IssuedToken> IssueTokenAsync(HttpClient owner, long sourceId, bool expectRotated)
    {
        using var response = await owner.PostAsJsonAsync($"{AdminBase}/sources/{sourceId}/feed-token", new { reason = "acceptance test feed" });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"POST feed-token for source {sourceId}: expected 200, got {(int)response.StatusCode}: {Clip(body)}");
        Assert.True(response.Headers.CacheControl?.NoStore == true, "The feed-token answer must carry Cache-Control: no-store.");
        var root = JsonDocument.Parse(body).RootElement;
        var token = root.GetProperty("token").GetString()!;
        Assert.True(PrivateFeedToken.TryNormalize(token, out var normal) && normal == token, $"Malformed token issued (prefix {PrivateFeedToken.PrefixOf(token)}).");
        Assert.Equal(sourceId, root.GetProperty("sourceId").GetInt64());
        Assert.Equal(PrivateFeedToken.PrefixOf(token), root.GetProperty("prefix").GetString());
        Assert.Equal(expectRotated, root.GetProperty("rotated").GetBoolean());
        var feeds = root.GetProperty("feeds").EnumerateArray()
            .Select(f => new PrivateFeedLinkDto(f.GetProperty("installer").GetString()!, f.GetProperty("url").GetString()!,
                f.TryGetProperty("addLink", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null))
            .ToList();
        Assert.Equal(InstallerKeys.All, feeds.Select(f => f.Installer));
        foreach (var f in feeds)
        {
            Assert.Equal(PrivateFeedRoutes.Url(MarkerWorld.BaseUrl, token, f.Installer), f.Url);
            Assert.Equal(PrivateFeedRoutes.AddLink(f.Installer, f.Url), f.AddLink);
        }

        return new IssuedToken(token, PrivateFeedToken.PrefixOf(token), root.GetProperty("rotated").GetBoolean(), feeds);
    }

    public static string FeedPath(string token, string installer) => PrivateFeedRoutes.Path(token, installer);

    /// <summary>A well-formed token nobody was ever given.</summary>
    public static string RandomToken() => PrivateFeedToken.Generate().Token;

    /// <summary>The listings of a feed body by bundle id, whatever the format (Scarlet: every section array).</summary>
    public static Dictionary<string, JsonElement> FeedEntries(string installer, JsonElement root)
    {
        var entries = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (installer == InstallerKeys.Scarlet)
        {
            foreach (var section in root.EnumerateObject())
            {
                if (section.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in section.Value.EnumerateArray()) entries[item.GetProperty("bundleID").GetString()!] = item.Clone();
            }
        }
        else
        {
            foreach (var item in root.GetProperty("apps").EnumerateArray()) entries[item.GetProperty("bundleIdentifier").GetString()!] = item.Clone();
        }

        return entries;
    }

    /// <summary>Asserts one listing of a feed carries U's own statement in the fields the format has.</summary>
    public static void AssertStated(string surface, string installer, JsonElement e, StatedApp s)
    {
        // A field U states must carry U's value; a field U leaves unknown must be absent (the formats omit unknowns).
        void IsIn(JsonElement obj, string? expected, string field)
        {
            var present = obj.TryGetProperty(field, out var v) && v.ValueKind != JsonValueKind.Null;
            if (expected is null)
            {
                Assert.False(present, $"{surface}: {s.Bundle}.{field} is '{v}', but U states none");
                return;
            }

            Assert.True(present, $"{surface}: {s.Bundle} has no '{field}'");
            Assert.True(v.GetString() == expected, $"{surface}: {s.Bundle}.{field} is '{v}', expected U's '{expected}'");
        }

        void Is(string? expected, string field) => IsIn(e, expected, field);

        void Shots(string field)
        {
            if (s.Screenshots.Count == 0)
            {
                Assert.False(e.TryGetProperty(field, out _), $"{surface}: {s.Bundle} has '{field}', but U states none");
                return;
            }

            Assert.True(e.TryGetProperty(field, out var arr), $"{surface}: {s.Bundle} has no '{field}'");
            Assert.Equal(s.Screenshots, arr.EnumerateArray().Select(x => x.GetString()));
        }

        switch (installer)
        {
            case InstallerKeys.Scarlet:
                Is(s.Name, "name");
                Is(s.Version, "version");
                Is(s.DownloadUrl, "down");
                Is(s.IconUrl, "icon");
                Is(s.Developer, "dev");
                Is(s.Description, "description");
                Is(s.Changelog, "changelog");
                Shots("screenshots");
                break;
            case InstallerKeys.ESign:
                Is(s.Name, "name");
                Is(s.Version, "version");
                Is(ExportJson.DateOnly(s.Released), "versionDate");
                Is(s.Changelog, "versionDescription");
                Is(s.Subtitle, "subtitle");
                Is(s.Description, "localizedDescription");
                Is(s.DownloadUrl, "downloadURL");
                Is(s.IconUrl, "iconURL");
                Is(s.Size.ToString(CultureInfo.InvariantCulture), "size");
                break;
            default:
                // The AltStore family: altstore, sidestore, feather, ksign, livecontainer.
                Is(s.Name, "name");
                Is(s.Developer, "developerName");
                Is(s.Subtitle, "subtitle");
                Is(s.Description, "localizedDescription");
                Is(s.IconUrl, "iconURL");
                Is(s.DownloadUrl, "downloadURL");
                Shots("screenshots");
                if (installer == InstallerKeys.LiveContainer) Shots("screenshotURLs");
                var versions = e.GetProperty("versions").EnumerateArray().ToList();
                Assert.True(versions.Count == 1, $"{surface}: {s.Bundle} has {versions.Count} versions, expected U's one");
                var v = versions[0];
                Assert.Equal(s.Version, v.GetProperty("version").GetString());
                Assert.True(v.GetProperty("date").GetString() == ExportJson.Date(s.Released),
                    $"{surface}: {s.Bundle} version date {v.GetProperty("date")} is not U's {ExportJson.Date(s.Released)}");
                IsIn(v, s.Changelog, "localizedDescription");
                IsIn(v, s.DownloadUrl, "downloadURL");
                Assert.True(v.TryGetProperty("size", out var size) && size.GetInt64() == s.Size,
                    $"{surface}: {s.Bundle} version size is '{size}', expected U's {s.Size}");
                IsIn(v, s.MinOs, "minOSVersion");
                IsIn(v, s.Sha256, "sha256");
                break;
        }
    }

    // ------------------------------------------------------------------ logs

    /// <summary>
    /// The captured log text contains no token used and no token hash (also tokens that were never valid, which are
    /// token-shaped all the same), and every RequestPath under /private reads /private/[redacted]/... At least one such
    /// RequestPath must have been captured, so a sink that receives nothing cannot pass.
    /// </summary>
    public static void AssertLogsClean(string scenario, LogCapture logs, IEnumerable<string> tokens)
    {
        var events = logs.Events;
        var secrets = new List<(string, string)>();
        foreach (var t in tokens.Distinct(StringComparer.Ordinal))
        {
            secrets.Add(("token " + PrivateFeedToken.PrefixOf(t) + "...", t));
            secrets.Add(("the hash of token " + PrivateFeedToken.PrefixOf(t) + "...", PrivateFeedToken.Hash(t)));
        }

        foreach (var (e, json) in events)
        {
            AssertNoLeak($"{scenario}: log event '{e.MessageTemplate.Text}'", json, secrets);
            // Any token-shaped string at all (random tokens of the 404 checks included).
            var shaped = System.Text.RegularExpressions.Regex.Match(json, "ihf_[0-9A-Fa-f]{9,}");
            Assert.False(shaped.Success, $"{scenario}: log event '{e.MessageTemplate.Text}' holds a token-shaped string ({PrivateFeedToken.PrefixOf(shaped.Value)}...)");
        }

        var privatePaths = events.SelectMany(e => LogCapture.StringsOf(e.Event, "RequestPath")).Where(PrivateFeedRoutes.IsPrivatePath).ToList();
        Assert.True(privatePaths.Count > 0, $"{scenario}: no log event with a RequestPath under /private was captured (is the log sink wired?)");
        foreach (var p in privatePaths)
            Assert.True(p.StartsWith(PrivateFeedRoutes.Prefix + "/" + PrivateFeedRoutes.RedactedSegment + "/", StringComparison.Ordinal),
                $"{scenario}: a logged RequestPath is not redacted: {p}");
    }

    // ------------------------------------------------------------------ files

    /// <summary>Every file under <paramref name="dir"/>, decompressed when it is a .gz or .br sibling, as text.</summary>
    public static IEnumerable<(string Path, string Text)> FilesUnder(string dir)
    {
        foreach (var path in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            byte[] bytes;
            using (var file = File.OpenRead(path))
            using (var ms = new MemoryStream())
            {
                Stream source = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(file, CompressionMode.Decompress)
                    : path.EndsWith(".br", StringComparison.OrdinalIgnoreCase) ? new BrotliStream(file, CompressionMode.Decompress)
                    : file;
                source.CopyTo(ms);
                if (!ReferenceEquals(source, file)) source.Dispose();
                bytes = ms.ToArray();
            }

            yield return (Path.GetRelativePath(dir, path), Encoding.UTF8.GetString(bytes));
        }
    }

    // ------------------------------------------------------------------ database

    /// <summary>Every row of <paramref name="table"/> as column name to text (null for NULL).</summary>
    public static async Task<List<Dictionary<string, string?>>> RowsAsync(MySqlFixture db, string table)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var rows = await c.QueryAsync($"SELECT * FROM {table}");
        return rows.Select(r => ((IDictionary<string, object?>)r).ToDictionary(
                kv => kv.Key,
                kv => kv.Value switch
                {
                    null or DBNull => null,
                    byte[] b => Encoding.UTF8.GetString(b),
                    DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
                    var o => Convert.ToString(o, CultureInfo.InvariantCulture),
                },
                StringComparer.OrdinalIgnoreCase))
            .ToList();
    }
}
