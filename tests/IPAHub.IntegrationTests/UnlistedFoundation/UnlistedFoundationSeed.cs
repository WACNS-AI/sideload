using System.Text;
using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.UnlistedFoundation;

/// <summary>Seeding and inspection helpers of the unlisted-source foundation tests: sources through
/// <see cref="SourceRepository"/>, observations through <see cref="CatalogWriter"/>, a clock that moves forward with every
/// observation, and generic row dumps for "nothing changed" comparisons.</summary>
internal sealed class UnlistedFoundationSeed(MySqlFixture db)
{
    public static readonly DateTimeOffset Nov1 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    public SourceRepository Sources { get; } = new(db.Db);
    public CatalogWriter Writer { get; } = new(db.Db);
    public CatalogReader Reader => new(db.Db, Options.Create(new CatalogOptions()), Clock);

    /// <summary>A unique lower-case marker, also usable inside a bundle id, a host name, a tag slug and a FULLTEXT word.</summary>
    public static string Marker() => "zqm" + Guid.NewGuid().ToString("N")[..12];

    public static string Bundle(string prefix) => $"org.unl.{prefix}.{Guid.NewGuid():N}"[..40];

    public async Task<SourceRecord> SourceAsync(SourceVisibility visibility, RightsState rights = RightsState.Permitted, string? name = null,
        TrustState trust = TrustState.Unreviewed, SourceStatus status = SourceStatus.Active)
    {
        var id = await Sources.InsertAsync(new SourceRecord
        {
            Name = name ?? "Unlisted foundation fixture",
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = status,
            TrustState = trust,
            RightsState = rights,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = Clock.GetUtcNow(),
            Visibility = visibility,
        }, CancellationToken.None);
        return (await Sources.GetAsync(id, CancellationToken.None))!;
    }

    public async Task<SourceRecord> ReloadAsync(SourceRecord source) => (await Sources.GetAsync(source.Id, CancellationToken.None))!;

    public static NormalizedVersion Version(string url, string version = "1.0", DateTimeOffset? date = null, string? minOs = null,
        string? changelog = null, long? size = 1000, string? sha = null) =>
        new(version, "", date ?? Nov1, url, UrlCanonicalizer.Hash(url), size, minOs, sha, changelog, "meta-" + UrlCanonicalizer.Hash(url)[..16]);

    /// <summary>A plain listing; callers add stated fields with <c>with</c>.</summary>
    public static NormalizedListing Listing(string bundle, string name, string variantKey = "default", params NormalizedVersion[] versions) => new()
    {
        CanonicalBundleId = bundle,
        Name = name,
        OriginalName = name,
        VariantKey = variantKey,
        VariantLabel = name,
        Modification = ModificationType.Unknown,
        Category = AppCategory.Games,
        Versions = versions,
    };

    /// <summary>A listing whose every stated field carries <paramref name="marker"/> (the name only when asked: the variant
    /// key a normalizer derives from a name would then differ from another source's).</summary>
    public static NormalizedListing Marked(string bundle, string marker, string name, string variantKey, params NormalizedVersion[] versions) =>
        Listing(bundle, name, variantKey, versions) with
        {
            VariantLabel = name + " " + marker,
            Modification = ModificationType.Modified,
            Category = AppCategory.Emulators,
            Developer = "Dev " + marker,
            DeveloperKey = "dev" + marker,
            Subtitle = "Subtitle " + marker,
            Description = "Description " + marker,
            IconUrl = $"https://{marker}.example.net/icon.png",
            Screenshots = [$"https://{marker}.example.net/s1.png", $"https://{marker}.example.net/s2.png"],
            Tags = ["Tag" + marker, "Other " + marker],
        };

    /// <summary>A version whose stated metadata carries <paramref name="marker"/>; its download host too.</summary>
    public static NormalizedVersion MarkedVersion(string bundle, string marker, string version = "1.0") =>
        Version($"https://{marker}.example.net/{bundle}/{version}.ipa", version, new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero), "99.1",
            "Changelog " + marker, 4242, new string('e', 64));

    public async Task<ObservationResult> ApplyAsync(SourceRecord source, params NormalizedListing[] listings)
    {
        Clock.Advance(TimeSpan.FromMinutes(5));
        return await Writer.ApplyObservationAsync(source, listings, Clock.GetUtcNow(), CancellationToken.None);
    }

    public async Task ExecAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, args);
    }

    public async Task<T> ScalarAsync<T>(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    }

    public async Task<T?> SingleAsync<T>(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleOrDefaultAsync<T>(sql, args);
    }

    public async Task<List<T>> ListAsync<T>(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<T>(sql, args)).ToList();
    }

    /// <summary>Every row of the query as text, column by column, leaving out the named columns.</summary>
    public async Task<string> DumpAsync(string sql, object? args, params string[] skip)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var sb = new StringBuilder();
        foreach (IDictionary<string, object?> row in await c.QueryAsync(sql, args))
        {
            foreach (var (key, value) in row)
                if (!skip.Contains(key, StringComparer.OrdinalIgnoreCase))
                    sb.Append(key).Append('=').Append(value switch
                    {
                        null => "NULL",
                        DateTime d => d.ToString("O"),
                        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
                    }).Append(';');
            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>The shared catalog rows of one bundle id (applications, variants, versions, screenshots, tags) and the
    /// shared dimension rows, as text; <c>LastSeenAt</c> left out.</summary>
    public async Task<string> SharedRowsAsync(string bundle) =>
        await DumpAsync("SELECT a.* FROM Applications a WHERE a.CanonicalBundleId = @bundle ORDER BY a.Id", new { bundle })
        + await DumpAsync("""
            SELECT v.* FROM Variants v JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId = @bundle ORDER BY v.Id
            """, new { bundle })
        + await DumpAsync("""
            SELECT ver.* FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
            WHERE a.CanonicalBundleId = @bundle ORDER BY ver.Id
            """, new { bundle }, "LastSeenAt")
        + await DumpAsync("""
            SELECT s.* FROM Screenshots s JOIN Applications a ON a.Id = s.ApplicationId WHERE a.CanonicalBundleId = @bundle ORDER BY s.Id
            """, new { bundle })
        + await DumpAsync("""
            SELECT t.* FROM ApplicationTags t JOIN Applications a ON a.Id = t.ApplicationId WHERE a.CanonicalBundleId = @bundle ORDER BY t.TagId
            """, new { bundle })
        + await DumpAsync("""
            SELECT t.* FROM ApplicationTagSources t JOIN Applications a ON a.Id = t.ApplicationId WHERE a.CanonicalBundleId = @bundle
            ORDER BY t.TagId, t.SourceId
            """, new { bundle })
        + await DumpAsync("SELECT * FROM Developers ORDER BY Id", null)
        + await DumpAsync("SELECT * FROM Tags ORDER BY Id", null);

    /// <summary>Rows of the shared tables (and the dimension tables) whose text carries <paramref name="marker"/>, by table.</summary>
    public async Task<IReadOnlyDictionary<string, int>> MarkerHitsAsync(string marker)
    {
        var like = "%" + marker + "%";
        var queries = new Dictionary<string, string>
        {
            ["Applications"] = "SELECT COUNT(*) FROM Applications WHERE CONCAT_WS('|', Name, CanonicalBundleId, Subtitle, Description, IconUrl) LIKE @like",
            ["Variants"] = "SELECT COUNT(*) FROM Variants WHERE CONCAT_WS('|', Label, VariantKey) LIKE @like",
            ["Versions"] = "SELECT COUNT(*) FROM Versions WHERE CONCAT_WS('|', VersionRaw, MinOS, Changelog) LIKE @like OR MinOS = '99.1'",
            ["VersionDates"] = "SELECT COUNT(*) FROM Versions WHERE ReleaseDate = '2001-02-03 04:05:06'",
            ["Developers"] = "SELECT COUNT(*) FROM Developers WHERE CONCAT_WS('|', Name, NameKey) LIKE @like",
            ["Tags"] = "SELECT COUNT(*) FROM Tags WHERE CONCAT_WS('|', Name, Slug) LIKE @like",
            ["Screenshots"] = "SELECT COUNT(*) FROM Screenshots WHERE Url LIKE @like",
            ["ApplicationTags"] = "SELECT COUNT(*) FROM ApplicationTags at JOIN Tags t ON t.Id = at.TagId WHERE t.Slug LIKE @like",
            ["ApplicationTagSources"] = "SELECT COUNT(*) FROM ApplicationTagSources ats JOIN Tags t ON t.Id = ats.TagId WHERE t.Slug LIKE @like",
        };
        var hits = new Dictionary<string, int>();
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        foreach (var (table, sql) in queries)
            if (await c.ExecuteScalarAsync<int>(sql, new { like }) is var n and > 0)
                hits[table] = n;
        return hits;
    }

    public async Task<(long Revision, DateTime? DirtySince)> CatalogStateAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<(long, DateTime?)>("SELECT Revision, DirtySince FROM CatalogState WHERE Id = 1");
    }
}
