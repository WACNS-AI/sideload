using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.PrivateFeedRoute;

/// <summary>Seeds sources, observations and feed tokens through the real writers (SourceRepository, CatalogWriter), the
/// way ingestion and the admin API do.</summary>
internal sealed class PrivateFeedSeed(MySqlFixture db)
{
    private readonly SourceRepository _sources = new(db.Db);
    private readonly CatalogWriter _writer = new(db.Db);

    /// <summary>A unique lower-case marker usable in names, bundle ids and URLs.</summary>
    public static string Marker() => "pf" + Guid.NewGuid().ToString("N")[..10];

    public Task<long> SourceAsync(string name, SourceVisibility visibility, RightsState rights = RightsState.Permitted,
        SourceStatus status = SourceStatus.Active, TrustState trust = TrustState.Unreviewed) =>
        _sources.InsertAsync(new SourceRecord
        {
            Name = name,
            CanonicalUrl = $"https://upstream.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = status,
            TrustState = trust,
            RightsState = rights,
            ActivityTier = ActivityTier.Normal,
            Visibility = visibility,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);

    public async Task<SourceRecord> GetAsync(long id) =>
        await _sources.GetAsync(id, CancellationToken.None) ?? throw new InvalidOperationException("no source " + id);

    public async Task ObserveAsync(long sourceId, params NormalizedListing[] listings) =>
        await _writer.ApplyObservationAsync(await GetAsync(sourceId), listings, DateTimeOffset.UtcNow, CancellationToken.None);

    /// <summary>A new token for the source (replacing any), as the admin API sets it.</summary>
    public async Task<string> SetTokenAsync(long sourceId)
    {
        var generated = PrivateFeedToken.Generate();
        await db.Db.InTransactionAsync(async (c, tx) =>
        {
            await SourceRepository.SetFeedTokenAsync(c, tx, sourceId, generated.Hash, generated.Prefix, DateTime.UtcNow, CancellationToken.None);
            return 0;
        }, CancellationToken.None);
        return generated.Token;
    }

    public Task<bool> ClearTokenAsync(long sourceId) =>
        db.Db.InTransactionAsync((c, tx) => SourceRepository.ClearFeedTokenAsync(c, tx, sourceId, DateTime.UtcNow, CancellationToken.None),
            CancellationToken.None);

    /// <summary>Changes the visibility the way the admin API does: the Sources row locked, then the transition.</summary>
    public Task<VisibilityTransitionResult> SetVisibilityAsync(long sourceId, SourceVisibility from, SourceVisibility to) =>
        db.Db.InTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT Id FROM Sources WHERE Id = @sourceId FOR UPDATE", new { sourceId }, tx));
            return await SourceVisibilityTransitions.ApplyAsync(c, tx, sourceId, from, to, DateTime.UtcNow, CancellationToken.None);
        }, CancellationToken.None);

    public async Task<int> ExecAsync(string sql, object? param = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteAsync(sql, param);
    }

    public async Task<long> VariantIdAsync(string bundle)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>(
            "SELECT v.Id FROM Variants v JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId = @bundle ORDER BY v.Id LIMIT 1",
            new { bundle });
    }

    /// <summary>A listing with every stated field filled from <paramref name="name"/>.</summary>
    public static NormalizedListing Listing(string bundle, string name, string tag, params NormalizedVersion[] versions) => new()
    {
        CanonicalBundleId = bundle,
        Name = name,
        OriginalName = name,
        VariantKey = "default",
        VariantLabel = name,
        Modification = ModificationType.Unknown,
        Category = AppCategory.Utilities,
        Developer = "Developer " + name,
        DeveloperKey = "dev-" + tag + "-" + bundle,
        Subtitle = "Subtitle " + name,
        Description = "Description " + name,
        IconUrl = $"https://img.example.com/{tag}/icon.png",
        Screenshots = [$"https://img.example.com/{tag}/shot1.png", $"https://img.example.com/{tag}/shot2.png"],
        Tags = ["Tag " + tag],
        Versions = versions,
    };

    public static NormalizedVersion Version(string bundle, string version, string tag, DateTimeOffset? released = null, string? minOs = null,
        long? size = 1000, string? sha = null, string? changelog = null)
    {
        var url = $"https://{tag}.dl.example.com/{bundle}/{version}.ipa";
        return new NormalizedVersion(version, "", released, url, UrlCanonicalizer.Hash(url), size, minOs, sha, changelog, "meta-" + tag + "-" + version);
    }
}
