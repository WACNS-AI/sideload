using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using MySqlConnector;

namespace IPAHub.IntegrationTests.UnlistedFoundation;

/// <summary>Migration 0160: the new columns and their defaults, so the live sources stay Listed and the previous image
/// keeps working.</summary>
public sealed class UnlistedMigrationTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private sealed class ColumnRow
    {
        public string TableName { get; set; } = "";
        public string ColumnName { get; set; } = "";
        public string ColumnType { get; set; } = "";
        public string IsNullable { get; set; } = "";
        public string? ColumnDefault { get; set; }
    }

    private async Task<Dictionary<string, ColumnRow>> ColumnsAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<ColumnRow>("""
            SELECT TABLE_NAME AS TableName, COLUMN_NAME AS ColumnName, COLUMN_TYPE AS ColumnType, IS_NULLABLE AS IsNullable,
                   COLUMN_DEFAULT AS ColumnDefault
            FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE()
            """)).ToDictionary(r => $"{r.TableName}.{r.ColumnName}", StringComparer.OrdinalIgnoreCase);
    }

    [MySqlFact]
    public async Task The_new_columns_exist_with_their_defaults()
    {
        var cols = await ColumnsAsync();
        void Has(string key, string type, bool nullable, string? defaultValue)
        {
            Assert.True(cols.TryGetValue(key, out var col), key);
            Assert.Equal(type, col!.ColumnType, ignoreCase: true);
            Assert.Equal(nullable ? "YES" : "NO", col.IsNullable);
            Assert.Equal(defaultValue, col.ColumnDefault?.Trim('\''));
        }

        Has("Sources.Visibility", "varchar(32)", false, "Listed");
        Has("Sources.FeedTokenHash", "char(64)", true, null);
        Has("Sources.FeedTokenPrefix", "varchar(16)", true, null);
        Has("Sources.FeedTokenCreatedAt", "datetime(6)", true, null);
        Has("Applications.UnlistedOnly", "tinyint(1)", false, "0");
        Has("Variants.UnlistedOnly", "tinyint(1)", false, "0");
        Has("Versions.UnlistedOnly", "tinyint(1)", false, "0");
        Has("VersionSources.StatedReleaseDate", "datetime(6)", true, null);
        Has("VersionSources.StatedMinOS", "varchar(32)", true, null);
        Has("VersionSources.StatedChangelog", "text", true, null);
        Has("SourceListingMetadata.SourceId", "bigint", false, null);
        Has("SourceListingMetadata.VariantId", "bigint", false, null);
        Has("SourceListingMetadata.Name", "varchar(200)", false, null);
        Has("SourceListingMetadata.VariantLabel", "varchar(200)", false, null);
        Has("SourceListingMetadata.Developer", "varchar(200)", true, null);
        Has("SourceListingMetadata.Subtitle", "varchar(300)", true, null);
        Has("SourceListingMetadata.Description", "text", true, null);
        Has("SourceListingMetadata.IconUrl", "varchar(2048)", true, null);
        Has("SourceListingMetadata.Category", "varchar(32)", false, "Unknown");
        Has("SourceListingMetadata.ModificationType", "varchar(32)", false, "Unknown");
        Has("SourceListingMetadata.ScreenshotsJson", "json", true, null);
        Has("SourceListingMetadata.TagsJson", "json", true, null);
        Has("SourceListingMetadata.UpdatedAt", "datetime(6)", false, null);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var keys = (await c.QueryAsync<string>("""
            SELECT CONSTRAINT_NAME FROM information_schema.TABLE_CONSTRAINTS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SourceListingMetadata'
            """)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Superset(new HashSet<string>(["PRIMARY", "FK_SourceListingMetadata_Source", "FK_SourceListingMetadata_Variant"]), keys);
        Assert.Equal("utf8mb4_0900_ai_ci", await c.ExecuteScalarAsync<string>(
            "SELECT TABLE_COLLATION FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'SourceListingMetadata'"));
    }

    [MySqlFact]
    public async Task A_source_written_by_code_that_does_not_know_the_column_is_Listed()
    {
        var key = Guid.NewGuid().ToString("N");
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        // The previous image's INSERT: every column named, Visibility not among them.
        var id = await c.ExecuteScalarAsync<long>("""
            INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Format, Status, TrustState, RightsState, ActivityTier, CreatedAt, UpdatedAt)
            VALUES ('old image', @url, @hash, 'AltStore', 'Active', 'Unreviewed', 'Permitted', 'Normal', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { url = $"https://{key}.example.com/repo.json", hash = key + key });
        var source = await new SourceRepository(db.Db).GetAsync(id, CancellationToken.None);
        Assert.Equal(SourceVisibility.Listed, source!.Visibility);
        Assert.Null(source.FeedTokenPrefix);
        Assert.Null(source.FeedTokenCreatedAt);
        Assert.Equal("Listed", await c.ExecuteScalarAsync<string>("SELECT Visibility FROM Sources WHERE Id = @id", new { id }));
    }

    [MySqlFact]
    public async Task The_token_hash_index_allows_many_nulls_and_refuses_a_duplicate()
    {
        var seed = new UnlistedFoundationSeed(db);
        var a = await seed.SourceAsync(SourceVisibility.Unlisted);
        var b = await seed.SourceAsync(SourceVisibility.Unlisted);
        await seed.SourceAsync(SourceVisibility.Listed);
        Assert.True(await seed.ScalarAsync<int>("SELECT COUNT(*) FROM Sources WHERE FeedTokenHash IS NULL") >= 3);

        var hash = new string('a', 64);
        await seed.ExecAsync("UPDATE Sources SET FeedTokenHash = @hash WHERE Id = @id", new { hash, id = a.Id });
        var ex = await Assert.ThrowsAsync<MySqlException>(() => seed.ExecAsync("UPDATE Sources SET FeedTokenHash = @hash WHERE Id = @id", new { hash, id = b.Id }));
        Assert.Equal(MySqlErrorCode.DuplicateKeyEntry, ex.ErrorCode);
    }
}

/// <summary>The public rule (D1) against MySQL: an approved, Permitted, Unlisted source is in no public read.</summary>
public sealed class UnlistedRuleTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly UnlistedFoundationSeed _seed = new(db);

    [MySqlFact]
    public async Task The_snapshot_and_the_sql_predicate_leave_out_an_unlisted_source()
    {
        var marker = UnlistedFoundationSeed.Marker();
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted, name: "Hidden " + marker);
        var shared = UnlistedFoundationSeed.Bundle("rule");
        var only = $"org.unl.only.{marker}";
        var listedUrl = $"https://dl.example.com/{shared}/1.0.ipa";

        await _seed.ApplyAsync(unlisted,
            UnlistedFoundationSeed.Marked(shared, marker, "Rule App", "default", UnlistedFoundationSeed.MarkedVersion(shared, marker)),
            UnlistedFoundationSeed.Marked(only, marker, "Only " + marker, "only" + marker, UnlistedFoundationSeed.MarkedVersion(only, marker)));
        await _seed.ApplyAsync(listed, UnlistedFoundationSeed.Listing(shared, "Rule App", "default", UnlistedFoundationSeed.Version(listedUrl)));

        // The unlisted source's own rows are Eligible: only the visibility keeps them out.
        Assert.Equal(2, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM VersionSources WHERE SourceId = @id AND Eligibility = 'Eligible'",
            new { id = unlisted.Id }));

        var snapshot = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        Assert.DoesNotContain(snapshot.Sources, s => s.Id == unlisted.Id);
        Assert.Contains(snapshot.Sources, s => s.Id == listed.Id);
        Assert.DoesNotContain(snapshot.Apps, a => a.BundleId == only);
        var app = Assert.Single(snapshot.Apps, a => a.BundleId == shared);
        Assert.Equal([listed.Id], app.SourceIds);
        var version = Assert.Single(app.Versions);
        Assert.Equal(listedUrl, version.DownloadUrl);
        Assert.Equal(listed.Id, version.SourceId);
        Assert.DoesNotContain(marker, System.Text.Json.JsonSerializer.Serialize(snapshot), StringComparison.OrdinalIgnoreCase);

        // Every API query is built on PublishedFilter.
        var grace = PublishedFilter.Grace(_seed.Clock.GetUtcNow(), new CatalogOptions());
        var publicSources = await _seed.ListAsync<long>($"SELECT s.Id FROM Sources s WHERE {PublishedFilter.Source("s")}");
        Assert.Contains(listed.Id, publicSources);
        Assert.DoesNotContain(unlisted.Id, publicSources);
        var publicApps = await _seed.ListAsync<string>(
            $"SELECT a.CanonicalBundleId FROM Applications a WHERE a.CanonicalBundleId IN @bundles AND {PublishedFilter.AppPublished("a")}",
            new { bundles = new[] { shared, only }, grace });
        Assert.Equal([shared], publicApps);
        var publicListings = await _seed.ListAsync<long>($"""
            SELECT ver.Id FROM Versions ver {PublishedFilter.ListingJoins("ver", "x_")}
            JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
            WHERE a.CanonicalBundleId IN @bundles AND x_s.Id = @sid AND {PublishedFilter.Listing("x_")}
            """, new { bundles = new[] { shared, only }, sid = unlisted.Id, grace });
        Assert.Empty(publicListings);

        // Made Listed (bypassing the transition, which would hold its rows), the same rows would be public: the test is
        // about the visibility and nothing else. Its listing of the shared version shows; the application only it lists is
        // still a placeholder (UnlistedOnly = 1, no listed observation adopted it), which the public rule never shows.
        await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Listed' WHERE Id = @id", new { id = unlisted.Id });
        Assert.Contains(unlisted.Id, await _seed.ListAsync<long>($"SELECT s.Id FROM Sources s WHERE {PublishedFilter.Source("s")}"));
        var now = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        Assert.Contains(now.Sources, s => s.Id == unlisted.Id);
        Assert.Contains(unlisted.Id, Assert.Single(now.Apps, a => a.BundleId == shared).SourceIds);
        Assert.DoesNotContain(now.Apps, a => a.BundleId == only);
        Assert.True(await _seed.ScalarAsync<bool>("SELECT UnlistedOnly FROM Applications WHERE CanonicalBundleId = @only", new { only }));
        await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Unlisted' WHERE Id = @id", new { id = unlisted.Id });

        // A value the code does not know hides the source (fail closed), in SQL and in the in-code re-check. So does a
        // value Enum.TryParse would read as Listed but SQL (Visibility = 'Listed', NO PAD collation) does not: a number,
        // the name with a space around it.
        foreach (var odd in new[] { "Secret", "1", " Listed", "Listed " })
        {
            await _seed.ExecAsync("UPDATE Sources SET Visibility = @odd WHERE Id = @id", new { odd, id = unlisted.Id });
            var unknown = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
            Assert.DoesNotContain(unknown.Sources, s => s.Id == unlisted.Id);
            Assert.DoesNotContain(unknown.Apps, a => a.BundleId == only);
            Assert.Equal(SourceVisibility.Unlisted, (await _seed.ReloadAsync(unlisted)).Visibility);
        }

        await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Unlisted' WHERE Id = @id", new { id = unlisted.Id });
    }

    [MySqlFact]
    public async Task Display_metadata_supplied_by_a_now_unlisted_provider_is_not_published()
    {
        var provider = await _seed.SourceAsync(SourceVisibility.Listed);
        var other = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = UnlistedFoundationSeed.Bundle("disp");
        await _seed.ApplyAsync(provider, UnlistedFoundationSeed.Listing(bundle, "Display App", "default",
            UnlistedFoundationSeed.Version($"https://dl.example.com/{bundle}/p.ipa")) with { Description = "Provider words", Subtitle = "Provider sub" });
        await _seed.ApplyAsync(other, UnlistedFoundationSeed.Listing(bundle, "Display App", "default",
            UnlistedFoundationSeed.Version($"https://dl.example.com/{bundle}/o.ipa")));
        Assert.Equal("Provider words",
            (await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps.Single(a => a.BundleId == bundle).Description);

        await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Unlisted' WHERE Id = @id", new { id = provider.Id });
        var app = (await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps.Single(a => a.BundleId == bundle);
        Assert.Null(app.Description);
        Assert.Null(app.Subtitle);
        Assert.Equal([other.Id], app.SourceIds);

        // A value every SQL copy reads as not Listed is not Listed in the reader's display re-check either.
        foreach (var odd in new[] { "1", " Listed" })
        {
            await _seed.ExecAsync("UPDATE Sources SET Visibility = @odd WHERE Id = @id", new { odd, id = provider.Id });
            Assert.Null((await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps.Single(a => a.BundleId == bundle).Description);
        }

        await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Unlisted' WHERE Id = @id", new { id = provider.Id });

        // The listed source's next observation takes over the display (the provider is no longer publishable).
        await _seed.ApplyAsync(other, UnlistedFoundationSeed.Listing(bundle, "Display App", "default",
            UnlistedFoundationSeed.Version($"https://dl.example.com/{bundle}/o.ipa")) with { Description = "Other words" });
        Assert.Equal(other.Id, await _seed.ScalarAsync<long>("SELECT DisplaySourceId FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle }));
        Assert.Equal("Other words",
            (await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps.Single(a => a.BundleId == bundle).Description);
    }

    [MySqlFact]
    public async Task A_generation_built_with_a_source_that_is_now_unlisted_is_revoked()
    {
        var keep = await _seed.SourceAsync(SourceVisibility.Listed);
        var turned = await _seed.SourceAsync(SourceVisibility.Listed);
        var generation = "unl-" + Guid.NewGuid().ToString("N")[..12];
        var builtAt = _seed.Clock.GetUtcNow();
        await _seed.ExecAsync("INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt) VALUES (1, 'Superseded', @generation, @at)",
            new { generation, at = builtAt.UtcDateTime });

        var lookup = new MySqlGenerationRevocationLookup(db.Db);
        Assert.False((await lookup.GetAsync(generation, [keep.Id, turned.Id], CancellationToken.None)).SourceRevoked);

        var root = Path.Combine(Path.GetTempPath(), "ipahub-unl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, generation));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, generation, "sources.json"),
                $$"""{"sources":[{"id":{{keep.Id}}},{"id":{{turned.Id}}}]}""");
            var control = new MySqlPublicationControl(db.Db, new DirectoryStore(root));
            var publication = new PublicationRecord(1, 1, PublicationState.Superseded, generation, null, null, 0, 0, builtAt, builtAt, null);
            Assert.Null(await control.RevokedSinceAsync(publication, CancellationToken.None));

            _seed.Clock.Advance(TimeSpan.FromMinutes(1));
            await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Unlisted', UpdatedAt = @now WHERE Id = @id",
                new { id = turned.Id, now = _seed.Clock.GetUtcNow().UtcDateTime });

            Assert.True((await lookup.GetAsync(generation, [keep.Id, turned.Id], CancellationToken.None)).SourceRevoked);
            Assert.False((await lookup.GetAsync(generation, [keep.Id], CancellationToken.None)).SourceRevoked);
            var reason = await control.RevokedSinceAsync(publication, CancellationToken.None);
            Assert.NotNull(reason);
            Assert.Contains($"source {turned.Id}", reason, StringComparison.Ordinal);
            Assert.Contains("visibility Unlisted", reason, StringComparison.Ordinal);

            // The conservative rule for a generation whose sources are unknown counts the change too.
            Assert.True((await lookup.GetAsync(generation, CancellationToken.None)).LatestRevocationAt >= _seed.Clock.GetUtcNow());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [MySqlFact]
    public async Task Offline_expiry_ignores_an_unlisted_source()
    {
        var now = _seed.Clock.GetUtcNow();
        await _seed.ExecAsync("UPDATE Sources SET Status = 'Disabled'");
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var bundle = UnlistedFoundationSeed.Bundle("off");
        await _seed.ApplyAsync(source, UnlistedFoundationSeed.Listing(bundle, "Offline", "default",
            UnlistedFoundationSeed.Version($"https://dl.example.com/{bundle}/1.0.ipa")));
        await _seed.ExecAsync("UPDATE Sources SET Status = 'Offline', LastSuccessAt = @at WHERE Id = @id",
            new { at = now.AddDays(-31).UtcDateTime, id = source.Id });
        await _seed.ExecAsync("UPDATE Publications SET State = 'Superseded' WHERE State = 'Current'");
        await _seed.ExecAsync("""
            INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt, CompletedAt)
            SELECT Revision, 'Current', @generation, @at, @at FROM CatalogState WHERE Id = 1
            """, new { generation = $"it-{Guid.NewGuid():N}", at = now.AddDays(-2).UtcDateTime });
        await _seed.ExecAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");

        Assert.False(await _seed.Reader.MarkDirtyIfOfflineExpiredAsync(_seed.Clock.GetUtcNow(), CancellationToken.None));
        Assert.Null((await _seed.CatalogStateAsync()).DirtySince);

        // The same source Listed is what the check is for.
        await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Listed' WHERE Id = @id", new { id = source.Id });
        Assert.True(await _seed.Reader.MarkDirtyIfOfflineExpiredAsync(_seed.Clock.GetUtcNow(), CancellationToken.None));
        await _seed.ExecAsync("UPDATE Sources SET Status = 'Disabled' WHERE Id = @id", new { id = source.Id });
    }

    /// <summary>A publication store over a plain directory: only <see cref="Resolve"/> is used here.</summary>
    private sealed class DirectoryStore(string root) : IPublicationStore
    {
        public string? Resolve(string generation, string relativePath) =>
            Path.Combine(root, generation, relativePath) is var p && File.Exists(p) ? p : null;

        public IPublicationStaging Begin(string generation) => throw new NotSupportedException();
        public string? CurrentGeneration() => null;
        public void Activate(string generation) => throw new NotSupportedException();
        public bool Exists(string generation) => Directory.Exists(Path.Combine(root, generation));
        public string? ResolveCurrent(string relativePath) => null;
        public int Prune(int keep) => 0;
        public IReadOnlyList<string> ListGenerations() => [];
    }
}
