using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.AdminUnlisted;

/// <summary>Seeding through the real repository and writer (as ingestion does) for the admin tests of unlisted sources.</summary>
internal sealed class AdminUnlistedSeed(MySqlFixture db)
{
    private readonly SourceRepository _sources = new(db.Db);
    private readonly CatalogWriter _writer = new(db.Db);

    public static string Bundle(string prefix) => "com." + prefix + "." + ApiSeed.Token();

    public Task<long> SourceAsync(SourceVisibility visibility, RightsState rights = RightsState.Permitted, SourceStatus status = SourceStatus.Active) =>
        _sources.InsertAsync(new SourceRecord
        {
            Name = "Admin unlisted " + ApiSeed.Token(),
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = status,
            TrustState = TrustState.Unreviewed,
            RightsState = rights,
            ActivityTier = ActivityTier.Normal,
            Visibility = visibility,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);

    /// <summary>Applies an observation of <paramref name="listings"/> by the source as it is now (its visibility included).</summary>
    public async Task<ObservationResult> ObserveAsync(long sourceId, params NormalizedListing[] listings)
    {
        var source = await _sources.GetAsync(sourceId, CancellationToken.None) ?? throw new InvalidOperationException("no source");
        return await _writer.ApplyObservationAsync(source, listings, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    /// <summary>A listing with one version 1.0 (release date, minimum OS and changelog stated) and the given display values.</summary>
    public static NormalizedListing Listing(string bundle, string host, string? description = "Stated description", IReadOnlyList<string>? tags = null) => new()
    {
        CanonicalBundleId = bundle,
        Name = "Name of " + bundle,
        OriginalName = "Name of " + bundle,
        VariantKey = "default",
        VariantLabel = "default",
        Modification = ModificationType.Unknown,
        Category = AppCategory.Games,
        Description = description,
        Tags = tags ?? [],
        Versions = [Version(bundle, host)],
    };

    private static NormalizedVersion Version(string bundle, string host)
    {
        var url = $"https://{host}/{bundle}/1.0.ipa";
        return new NormalizedVersion("1.0", "", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), url, UrlCanonicalizer.Hash(url), 1000, "15.0", null,
            "Stated changelog", "meta-1.0");
    }

    public async Task<T> ScalarAsync<T>(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    }

    public async Task<int> ExecuteAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteAsync(sql, args);
    }

    public async Task<List<T>> QueryAsync<T>(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<T>(sql, args)).ToList();
    }

    /// <summary>Eligibility of every listing row of the source for one bundle id.</summary>
    public Task<List<string>> EligibilityAsync(long sourceId, string bundle) => QueryAsync<string>("""
        SELECT vs.Eligibility FROM VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId
        JOIN Applications a ON a.Id = v.ApplicationId WHERE vs.SourceId = @sourceId AND a.CanonicalBundleId = @bundle
        """, new { sourceId, bundle });

    public Task<long> RevisionAsync() => ScalarAsync<long>("SELECT Revision FROM CatalogState WHERE Id = 1");

    public Task AddParseStateAsync(long sourceId) => ExecuteAsync("""
        INSERT INTO SourceParseState (SourceId, ParseFingerprint, AdapterVersion, UpdatedAt)
        VALUES (@sourceId, REPEAT('a', 64), 'test', UTC_TIMESTAMP(6))
        ON DUPLICATE KEY UPDATE UpdatedAt = UTC_TIMESTAMP(6)
        """, new { sourceId });

    public Task<int> ParseStateCountAsync(long sourceId) => ScalarAsync<int>("SELECT COUNT(*) FROM SourceParseState WHERE SourceId = @sourceId", new { sourceId });

    public Task<string?> JobStateAsync(string key) => ScalarAsync<string?>("SELECT State FROM ScheduledJobs WHERE IdempotencyKey = @key", new { key });

    public Task DeleteJobAsync(string key) => ExecuteAsync("DELETE FROM ScheduledJobs WHERE IdempotencyKey = @key", new { key });

    public Task<List<string>> TagsAsync(string bundle) => QueryAsync<string>("""
        SELECT t.Name FROM ApplicationTags at JOIN Tags t ON t.Id = at.TagId JOIN Applications a ON a.Id = at.ApplicationId
        WHERE a.CanonicalBundleId = @bundle ORDER BY t.Name
        """, new { bundle });
}
