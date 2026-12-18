using Dapper;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;

namespace IPAHub.IntegrationTests.Storage;

/// <summary>
/// The storage queries against MySQL: source revocation for /g/{previous}/ decided by the sources a generation was
/// built with (not by Sources.UpdatedAt, which every fetch moves), and the rollback pin that pruning keeps.
/// One database for the class; each test uses its own rows.
/// </summary>
public sealed class StorageRevocationAndPinTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTime T = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);

    private async Task<long> InsertSourceAsync(string status, string trust, string rights, DateTime updatedAt)
    {
        var key = Guid.NewGuid().ToString("N");
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Status, TrustState, RightsState, CreatedAt, UpdatedAt)
            VALUES (@name, @url, @hash, @status, @trust, @rights, @t, @updatedAt);
            SELECT LAST_INSERT_ID();
            """, new { name = "s-" + key[..8], url = $"https://{key}.example.com/repo.json", hash = key + key, status, trust, rights, t = T, updatedAt });
    }

    private async Task InsertPublicationAsync(string generation, DateTime createdAt)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt) VALUES (1, 'Superseded', @generation, @createdAt)",
            new { generation, createdAt });
    }

    [MySqlFact]
    public async Task Source_revocation_comes_from_the_sources_a_generation_was_built_with_not_from_their_last_update()
    {
        var lookup = new MySqlGenerationRevocationLookup(db.Db);
        var generation = "rv-" + Guid.NewGuid().ToString("N")[..12];
        await InsertPublicationAsync(generation, T);

        var active = await InsertSourceAsync("Active", "Unreviewed", "Permitted", T.AddHours(9)); // fetched long after
        // Quarantined before the generation was built (so not in it), still fetched: UpdatedAt moves with every poll.
        var quarantinedEarlier = await InsertSourceAsync("Active", "Quarantined", "Permitted", T.AddHours(8));

        var info = await lookup.GetAsync(generation, [active], CancellationToken.None);
        Assert.Equal(new DateTimeOffset(T), info.CreatedAt);
        Assert.False(info.SourceRevoked);
        DateTime? latestModeration;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            latestModeration = await c.ExecuteScalarAsync<DateTime?>(
                "SELECT MAX(At) FROM ModerationActions WHERE Action IN ('takedown','exclude') AND ReversedAt IS NULL");
        // Only listing moderation has a revocation time: the quarantined source's last poll is not one.
        Assert.Equal(latestModeration is { } m ? new DateTimeOffset(DateTime.SpecifyKind(m, DateTimeKind.Utc)) : null, info.LatestRevocationAt);

        // The conservative rule for a generation whose sources are unknown still counts that poll.
        Assert.True((await lookup.GetAsync(generation, CancellationToken.None)).LatestRevocationAt >= new DateTimeOffset(T.AddHours(8)));

        // A source it was built with that is no longer publishable, or no longer exists, revokes it.
        Assert.True((await lookup.GetAsync(generation, [active, quarantinedEarlier], CancellationToken.None)).SourceRevoked);
        Assert.True((await lookup.GetAsync(generation, [active, long.MaxValue], CancellationToken.None)).SourceRevoked);
        var restricted = await InsertSourceAsync("Active", "Unreviewed", "Restricted", T);
        var retired = await InsertSourceAsync("Retired", "Unreviewed", "Permitted", T);
        Assert.True((await lookup.GetAsync(generation, [restricted], CancellationToken.None)).SourceRevoked);
        Assert.True((await lookup.GetAsync(generation, [retired], CancellationToken.None)).SourceRevoked);
        var offline = await InsertSourceAsync("Offline", "PublisherVerified", "Permitted", T);
        Assert.False((await lookup.GetAsync(generation, [active, offline], CancellationToken.None)).SourceRevoked);

        // An empty source list (empty catalog) has nothing to revoke; an unknown generation has no creation time.
        Assert.False((await lookup.GetAsync(generation, [], CancellationToken.None)).SourceRevoked);
        Assert.Null((await lookup.GetAsync("missing-" + generation, [active], CancellationToken.None)).CreatedAt);
    }

    [MySqlFact]
    public async Task Listing_takedowns_count_by_their_own_time_with_the_source_list()
    {
        var lookup = new MySqlGenerationRevocationLookup(db.Db);
        var generation = "md-" + Guid.NewGuid().ToString("N")[..12];
        await InsertPublicationAsync(generation, T);
        var source = await InsertSourceAsync("Active", "Unreviewed", "Permitted", T);
        var takedownAt = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc); // later than anything else in this database
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("INSERT INTO ModerationActions (At, Action, TargetType, TargetId, Reason, ReversedAt) VALUES (@at, 'takedown', 'variant', 1, 'r', NULL)",
                new { at = takedownAt });

        var info = await lookup.GetAsync(generation, [source], CancellationToken.None);
        Assert.Equal(new DateTimeOffset(takedownAt), info.LatestRevocationAt);
        Assert.False(info.SourceRevoked);
    }

    [MySqlFact]
    public async Task The_pin_names_its_publication_generation_and_pruning_keeps_it()
    {
        var pins = new MySqlPinnedGenerationSource(db.Db);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("DELETE FROM SystemSettings WHERE `Key` = @key", new { key = MySqlPublicationControl.PinKey });
        Assert.Null(pins.PinnedGeneration());

        var root = Path.Combine(Path.GetTempPath(), "ipahub-pin-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new FilePublicationStore(Options.Create(new StorageOptions { Root = root, RollbackAnchorHours = 0 }), TimeProvider.System, pins);
            var gens = Enumerable.Range(0, 4).Select(i => $"2026121{i}T080000-r{i}-{Guid.NewGuid().ToString("N")[..6]}").ToList();
            foreach (var g in gens)
            {
                using (var staging = store.Begin(g))
                {
                    staging.WriteFile("repo.json", s => s.Write("{}"u8));
                    staging.Seal();
                }

                store.Activate(g);
                await InsertPublicationAsync(g, T);
            }

            long pinnedId;
            await using (var c = await db.Db.OpenAsync(CancellationToken.None))
                pinnedId = await c.ExecuteScalarAsync<long>("SELECT Id FROM Publications WHERE Generation = @g", new { g = gens[0] });
            var control = new MySqlPublicationControl(db.Db, store);
            await control.SetPinAsync(new IPAHub.Application.Publication.PublicationPin(pinnedId, DateTimeOffset.UtcNow, "test"), CancellationToken.None);
            Assert.Equal(gens[0], pins.PinnedGeneration());

            Assert.Equal(1, store.Prune(keep: 1)); // gens[3] current, gens[2] replaced, gens[0] pinned; gens[1] goes
            Assert.Equal([gens[3], gens[2], gens[0]], store.ListGenerations());

            // A hand-edited pin that is not a publication id pins nothing.
            await using (var c = await db.Db.OpenAsync(CancellationToken.None))
                await c.ExecuteAsync("UPDATE SystemSettings SET Value = 'abc' WHERE `Key` = @key", new { key = MySqlPublicationControl.PinKey });
            Assert.Null(pins.PinnedGeneration());
            Assert.Equal(1, store.Prune(keep: 1));
            Assert.Equal([gens[3], gens[2]], store.ListGenerations());
        }
        finally
        {
            await using (var c = await db.Db.OpenAsync(CancellationToken.None))
                await c.ExecuteAsync("DELETE FROM SystemSettings WHERE `Key` = @key", new { key = MySqlPublicationControl.PinKey });
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [MySqlFact]
    public void A_store_built_from_database_options_reads_the_pin()
    {
        var source = MySqlPinnedGenerationSource.TryCreate(new IPAHub.Infrastructure.Persistence.DatabaseOptions { ConnectionString = db.ConnectionString });
        Assert.NotNull(source);
        Assert.Null(source.PinnedGeneration()); // no pin row in this test's scope
    }
}
