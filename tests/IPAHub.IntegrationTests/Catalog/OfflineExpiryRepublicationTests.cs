using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Catalog;

/// <summary>
/// <see cref="CatalogReader.MarkDirtyIfOfflineExpiredAsync"/>: when an Offline source's freshness window ends after the
/// current publication, the catalog turns dirty so the stale listings leave the published files; nothing else does.
/// Every test starts from a clean catalog, one current publication and no other publishable source.
/// </summary>
public sealed class OfflineExpiryRepublicationTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    private CatalogReader Reader => new(db.Db, Options.Create(new CatalogOptions()), _clock);

    private async Task ExecAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, args);
    }

    /// <summary>Takes the sources of earlier tests out of publication (the class shares one database).</summary>
    private Task IsolateAsync() => ExecAsync("UPDATE Sources SET Status = 'Disabled'");

    /// <summary>A clean catalog and one current publication taken at <paramref name="publishedAt"/>.</summary>
    private async Task ResetAsync(DateTimeOffset publishedAt)
    {
        await ExecAsync("UPDATE Publications SET State = 'Superseded' WHERE State = 'Current'");
        await ExecAsync("""
            INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt, CompletedAt)
            SELECT Revision, 'Current', @generation, @at, @at FROM CatalogState WHERE Id = 1
            """, new { generation = $"it-{Guid.NewGuid():N}", at = publishedAt.UtcDateTime });
        await ExecAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");
    }

    /// <summary>A source with one eligible listing, then set to <paramref name="status"/> with the given last success.</summary>
    private async Task<long> SourceAsync(SourceStatus status, DateTimeOffset? lastSuccessAt, bool withListing = true)
    {
        var repo = new SourceRepository(db.Db);
        var id = await repo.InsertAsync(new SourceRecord
        {
            Name = "Expiry fixture",
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = _clock.GetUtcNow(),
        }, CancellationToken.None);
        if (withListing)
        {
            var bundle = $"org.it.ox.{Guid.NewGuid():N}"[..36];
            var url = $"https://dl.example.com/{bundle}/1.0.ipa";
            await new CatalogWriter(db.Db).ApplyObservationAsync((await repo.GetAsync(id, CancellationToken.None))!,
            [
                new NormalizedListing
                {
                    CanonicalBundleId = bundle, Name = "Expiry", OriginalName = "Expiry", VariantKey = "default", VariantLabel = "Expiry",
                    Modification = ModificationType.Unknown, Category = AppCategory.Utilities,
                    Versions = [new("1.0", "", null, url, UrlCanonicalizer.Hash(url), 1000, null, null, null, "meta")],
                },
            ], _clock.GetUtcNow(), CancellationToken.None);
        }

        await ExecAsync("UPDATE Sources SET Status = @status, LastSuccessAt = @at WHERE Id = @id",
            new { status = status.ToString(), at = lastSuccessAt?.UtcDateTime, id });
        return id;
    }

    private async Task<(long Revision, DateTimeOffset? DirtySince)> StateAsync() => await Reader.GetAsync(CancellationToken.None);

    [MySqlFact]
    public async Task An_offline_source_aging_out_after_the_publication_marks_the_catalog_dirty_once()
    {
        var now = _clock.GetUtcNow();
        await IsolateAsync();
        // Published two days ago, when the source (last success 29 days before that) was still inside its 30 days.
        await SourceAsync(SourceStatus.Offline, now.AddDays(-31));
        await ResetAsync(now.AddDays(-2));
        var (before, _) = await StateAsync();

        Assert.True(await Reader.MarkDirtyIfOfflineExpiredAsync(now, CancellationToken.None));
        var (revision, dirtySince) = await StateAsync();
        Assert.Equal(before + 1, revision);
        Assert.Equal(now, dirtySince);

        // Already dirty: the pending publication covers it, so the revision does not move again.
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.False(await Reader.MarkDirtyIfOfflineExpiredAsync(_clock.GetUtcNow(), CancellationToken.None));
        Assert.Equal((revision, (DateTimeOffset?)now), await StateAsync());

        // Once a publication taken after the expiry is current and the catalog is clean, nothing is left to mark.
        await ResetAsync(_clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.False(await Reader.MarkDirtyIfOfflineExpiredAsync(_clock.GetUtcNow(), CancellationToken.None));
        Assert.Null((await StateAsync()).DirtySince);
    }

    [MySqlFact]
    public async Task An_offline_source_that_never_succeeded_ages_out_from_its_creation()
    {
        var now = _clock.GetUtcNow();
        await IsolateAsync();
        await SourceAsync(SourceStatus.Offline, null); // created now
        await ResetAsync(now);

        Assert.False(await Reader.MarkDirtyIfOfflineExpiredAsync(now.AddDays(29), CancellationToken.None));
        Assert.True(await Reader.MarkDirtyIfOfflineExpiredAsync(now.AddDays(31), CancellationToken.None));
    }

    [MySqlFact]
    public async Task Sources_whose_listings_did_not_change_do_not_mark_the_catalog_dirty()
    {
        var now = _clock.GetUtcNow();
        await IsolateAsync();
        await SourceAsync(SourceStatus.Offline, now.AddDays(-20));              // still fresh
        await SourceAsync(SourceStatus.Offline, now.AddDays(-60));              // already out when it was published
        await SourceAsync(SourceStatus.Active, now.AddDays(-31));               // only Offline sources age out
        await SourceAsync(SourceStatus.Degraded, now.AddDays(-31));
        await SourceAsync(SourceStatus.Offline, now.AddDays(-31), withListing: false); // nothing published
        var quarantined = await SourceAsync(SourceStatus.Offline, now.AddDays(-31));
        await ExecAsync("UPDATE Sources SET TrustState = 'Quarantined' WHERE Id = @quarantined", new { quarantined });
        var absent = await SourceAsync(SourceStatus.Offline, now.AddDays(-31));
        await ExecAsync("UPDATE VersionSources SET AbsentSince = @at WHERE SourceId = @absent", new { at = now.AddDays(-8).UtcDateTime, absent });
        await ResetAsync(now.AddDays(-2));
        var (before, _) = await StateAsync();

        Assert.False(await Reader.MarkDirtyIfOfflineExpiredAsync(now, CancellationToken.None));
        Assert.Equal((before, (DateTimeOffset?)null), await StateAsync());
    }

    [MySqlFact]
    public async Task Nothing_is_marked_before_the_first_publication()
    {
        var now = _clock.GetUtcNow();
        await IsolateAsync();
        await SourceAsync(SourceStatus.Offline, now.AddDays(-31));
        await ExecAsync("UPDATE Publications SET State = 'Superseded' WHERE State = 'Current'");
        await ExecAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");

        Assert.False(await Reader.MarkDirtyIfOfflineExpiredAsync(now, CancellationToken.None));
    }
}
