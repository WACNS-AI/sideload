using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Catalog;

/// <summary>
/// Moderation that sticks across ingestion and merges that never make listings vanish (spec §8, §10, §11), against real
/// MySQL. The class shares one database, so every test uses its own bundle ids and sources.
/// </summary>
public sealed class CatalogIntegrityTests(MySqlFixture db, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private static readonly AdminActor Actor = new("integration-test", null, null);

    private CatalogWriter Writer => new(db.Db);
    private CatalogReader Reader => new(db.Db, Options.Create(new CatalogOptions()));
    private AdminCatalogService Admin => new(db.Db, new JobQueue(db.Db), Reader, new AuditLog(db.Db), _clock);

    private static string Unique(string prefix) => $"org.it.{prefix}.{Guid.NewGuid():N}"[..40];

    private static NormalizedVersion Ver(string bundle, string key, string version) =>
        new(version, "", new DateTimeOffset(2026, 11, int.Parse(version.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture), 0, 0, 0, TimeSpan.Zero),
            $"https://dl.example.com/{bundle}/{key}/{version}.ipa", UrlCanonicalizer.Hash($"https://dl.example.com/{bundle}/{key}/{version}.ipa"),
            1000, null, null, null, "meta-" + version);

    private static NormalizedListing Listing(string bundle, string name, string key, params string[] versions) => new()
    {
        CanonicalBundleId = bundle,
        Name = name,
        OriginalName = name,
        VariantKey = key,
        VariantLabel = key,
        Modification = ModificationType.Unknown,
        Category = AppCategory.Games,
        Versions = versions.Select(v => Ver(bundle, key, v)).ToList(),
    };

    private async Task<SourceRecord> SourceAsync()
    {
        var repo = new SourceRepository(db.Db);
        var id = await repo.InsertAsync(new SourceRecord
        {
            Name = "Integrity fixture",
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = _clock.GetUtcNow(),
        }, CancellationToken.None);
        return (await repo.GetAsync(id, CancellationToken.None))!;
    }

    private async Task<ObservationResult> ApplyAsync(SourceRecord source, params NormalizedListing[] listings)
    {
        _clock.Advance(TimeSpan.FromMinutes(5));
        return await Writer.ApplyObservationAsync(source, listings, _clock.GetUtcNow(), CancellationToken.None);
    }

    private async Task ModerateAsync(string targetType, long targetId, string action)
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        var r = await Admin.ModerateAsync(new ModerationRequest(targetType, targetId, action, "Integration test moderation", null), Actor, CancellationToken.None);
        Assert.True(r.IsOk, r.Error);
    }

    private async Task<string> EligibilityAsync(string bundle, string key, string version, long sourceId)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<string>("""
            SELECT vs.Eligibility FROM VersionSources vs
            JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
            WHERE a.CanonicalBundleId = @bundle AND v.VariantKey = @key AND ver.VersionRaw = @version AND vs.SourceId = @sourceId
            """, new { bundle, key, version, sourceId });
    }

    private async Task<long> ScalarAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>(sql, args);
    }

    private Task<long> AppIdAsync(string bundle) => ScalarAsync("SELECT MIN(Id) FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle });

    private Task<long> VariantIdAsync(string bundle, string key) => ScalarAsync("""
        SELECT v.Id FROM Variants v JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId = @bundle AND v.VariantKey = @key
        """, new { bundle, key });

    private Task<long> LinkIdAsync(string bundle, string key, string version, long sourceId) => ScalarAsync("""
        SELECT l.Id FROM DownloadLinks l JOIN Versions ver ON ver.Id = l.VersionId JOIN Variants v ON v.Id = ver.VariantId
        JOIN Applications a ON a.Id = v.ApplicationId
        WHERE a.CanonicalBundleId = @bundle AND v.VariantKey = @key AND ver.VersionRaw = @version AND l.SourceId = @sourceId
        """, new { bundle, key, version, sourceId });

    private async Task<IReadOnlyList<ExportApp>> SnapshotAppsAsync() => (await Reader.LoadSnapshotAsync(_clock.GetUtcNow(), CancellationToken.None)).Apps;

    // ------------------------------------------------------------------ moderation sticks

    [MySqlFact]
    public async Task New_version_of_a_taken_down_application_is_taken_down_until_restored()
    {
        var src = await SourceAsync();
        var bundle = Unique("takedown");
        await ApplyAsync(src, Listing(bundle, "Taken", "default", "1.0"));
        var appId = await AppIdAsync(bundle);

        await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Takedown);
        var r = await ApplyAsync(src, Listing(bundle, "Taken", "default", "1.0", "2.0"));
        Assert.Equal(1, r.NewVersions);
        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "default", "1.0", src.Id));
        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "default", "2.0", src.Id));
        Assert.DoesNotContain(await SnapshotAppsAsync(), a => a.BundleId == bundle);

        await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Restore);
        await ApplyAsync(src, Listing(bundle, "Taken", "default", "1.0", "2.0", "3.0"));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "default", "2.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "default", "3.0", src.Id));
        Assert.Contains(await SnapshotAppsAsync(), a => a.BundleId == bundle);
    }

    [MySqlFact]
    public async Task Variant_exclusion_sticks_for_that_variant_only_and_include_lifts_it()
    {
        var src = await SourceAsync();
        var bundle = Unique("variant");
        await ApplyAsync(src, Listing(bundle, "Var", "default", "1.0"), Listing(bundle, "Var Plus", "plus", "1.0"));

        await ModerateAsync(ModerationTargetTypes.Variant, await VariantIdAsync(bundle, "plus"), ModerationActions.Exclude);
        await ApplyAsync(src, Listing(bundle, "Var", "default", "1.0", "2.0"), Listing(bundle, "Var Plus", "plus", "1.0", "2.0"));
        Assert.Equal("Excluded", await EligibilityAsync(bundle, "plus", "2.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "default", "2.0", src.Id));

        await ModerateAsync(ModerationTargetTypes.Variant, await VariantIdAsync(bundle, "plus"), ModerationActions.Include);
        await ApplyAsync(src, Listing(bundle, "Var", "default", "1.0", "2.0"), Listing(bundle, "Var Plus", "plus", "1.0", "2.0", "3.0"));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "plus", "3.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "plus", "2.0", src.Id));
    }

    [MySqlFact]
    public async Task Source_takedown_covers_new_listings_of_that_source_only()
    {
        var bad = await SourceAsync();
        var good = await SourceAsync();
        var bundle = Unique("source");
        await ApplyAsync(bad, Listing(bundle, "Src", "default", "1.0"));

        await ModerateAsync(ModerationTargetTypes.Source, bad.Id, ModerationActions.Takedown);
        var other = Unique("source-new");
        await ApplyAsync(bad, Listing(bundle, "Src", "default", "1.0", "2.0"), Listing(other, "Brand new", "default", "1.0"));
        await ApplyAsync(good, Listing(bundle, "Src", "default", "2.0"));

        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "default", "2.0", bad.Id));
        Assert.Equal("TakenDown", await EligibilityAsync(other, "default", "1.0", bad.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "default", "2.0", good.Id));
        var listed = Assert.Single(await SnapshotAppsAsync(), a => a.BundleId == bundle);
        Assert.Equal(new[] { good.Id }, listed.SourceIds);
    }

    [MySqlFact]
    public async Task Narrower_include_after_broader_exclusion_is_respected()
    {
        var src = await SourceAsync();
        var bundle = Unique("narrow");
        await ApplyAsync(src, Listing(bundle, "Narrow", "default", "1.0"), Listing(bundle, "Narrow Plus", "plus", "1.0"));

        await ModerateAsync(ModerationTargetTypes.Application, await AppIdAsync(bundle), ModerationActions.Exclude);
        await ModerateAsync(ModerationTargetTypes.Variant, await VariantIdAsync(bundle, "plus"), ModerationActions.Include);
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "plus", "1.0", src.Id));

        await ApplyAsync(src, Listing(bundle, "Narrow", "default", "1.0", "2.0"), Listing(bundle, "Narrow Plus", "plus", "1.0", "2.0"));
        Assert.Equal("Excluded", await EligibilityAsync(bundle, "default", "2.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "plus", "2.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "plus", "1.0", src.Id)); // the re-seen row is not re-excluded
    }

    [MySqlFact]
    public async Task Observation_exclusion_is_reapplied_to_a_stale_row_and_dirties_the_catalog()
    {
        var src = await SourceAsync();
        var mirror = await SourceAsync();
        var bundle = Unique("observation");
        await ApplyAsync(src, Listing(bundle, "Obs", "default", "1.0"));
        await ApplyAsync(mirror, Listing(bundle, "Obs", "default", "1.0"));

        await ModerateAsync(ModerationTargetTypes.Observation, await LinkIdAsync(bundle, "default", "1.0", src.Id), ModerationActions.Exclude);
        Assert.Equal("Excluded", await EligibilityAsync(bundle, "default", "1.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "default", "1.0", mirror.Id));

        // A row written before moderation stuck (the old writer published it again): the next observation repairs it.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE VersionSources SET Eligibility = 'Eligible' WHERE SourceId = @sid", new { sid = src.Id });
        var revision = await ScalarAsync("SELECT Revision FROM CatalogState WHERE Id = 1");
        var r = await ApplyAsync(src, Listing(bundle, "Obs", "default", "1.0"));
        Assert.True(r.CatalogChanged);
        Assert.Equal(0, r.NewVersions + r.NewLinks + r.MarkedAbsent);
        Assert.True(await ScalarAsync("SELECT Revision FROM CatalogState WHERE Id = 1") > revision);
        Assert.Equal("Excluded", await EligibilityAsync(bundle, "default", "1.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "default", "1.0", mirror.Id));

        // Seen again with nothing to repair: unchanged.
        Assert.False((await ApplyAsync(src, Listing(bundle, "Obs", "default", "1.0"))).CatalogChanged);
    }

    [MySqlFact]
    public async Task Takedown_is_never_downgraded_to_exclusion()
    {
        var src = await SourceAsync();
        var bundle = Unique("precedence");
        await ApplyAsync(src, Listing(bundle, "Prec", "default", "1.0"));
        await ModerateAsync(ModerationTargetTypes.Version, await ScalarAsync(
            "SELECT ver.Id FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId = @bundle",
            new { bundle }), ModerationActions.Takedown);
        await ModerateAsync(ModerationTargetTypes.Application, await AppIdAsync(bundle), ModerationActions.Exclude);

        await ApplyAsync(src, Listing(bundle, "Prec", "default", "1.0", "2.0"));
        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "default", "1.0", src.Id));
        Assert.Equal("Excluded", await EligibilityAsync(bundle, "default", "2.0", src.Id));
    }

    [MySqlFact]
    public async Task Restore_of_another_scope_does_not_lift_an_application_takedown_for_new_rows()
    {
        var src = await SourceAsync();
        var bundle = Unique("restore-scope");
        await ApplyAsync(src, Listing(bundle, "Scoped", "default", "1.0"));
        var appId = await AppIdAsync(bundle);

        await ModerateAsync(ModerationTargetTypes.Source, src.Id, ModerationActions.Takedown);
        await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Takedown);
        // The source restore reverses the source takedown only: the application takedown still stands (admin side).
        await ModerateAsync(ModerationTargetTypes.Source, src.Id, ModerationActions.Restore);
        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "default", "1.0", src.Id));

        // A row seen again and a new row of the application: still taken down (the writer does not replay the restore).
        await ApplyAsync(src, Listing(bundle, "Scoped", "default", "1.0", "2.0"), Listing(bundle, "Scoped Plus", "plus", "1.0"));
        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "default", "1.0", src.Id));
        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "default", "2.0", src.Id));
        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "plus", "1.0", src.Id));
        Assert.DoesNotContain(await SnapshotAppsAsync(), a => a.BundleId == bundle);

        // An application restore lifts it.
        await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Restore);
        await ApplyAsync(src, Listing(bundle, "Scoped", "default", "1.0", "2.0", "3.0"), Listing(bundle, "Scoped Plus", "plus", "1.0"));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "default", "3.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(bundle, "default", "2.0", src.Id));
    }

    [MySqlFact]
    public async Task Restore_of_another_scope_does_not_lift_a_variant_takedown_for_new_rows()
    {
        var src = await SourceAsync();
        var bundle = Unique("restore-variant");
        await ApplyAsync(src, Listing(bundle, "Var", "default", "1.0"));
        var appId = await AppIdAsync(bundle);

        await ModerateAsync(ModerationTargetTypes.Variant, await VariantIdAsync(bundle, "default"), ModerationActions.Takedown);
        // An application restore with no application takedown to reverse: the variant takedown stands.
        await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Restore);
        await ApplyAsync(src, Listing(bundle, "Var", "default", "1.0", "2.0"));
        Assert.Equal("TakenDown", await EligibilityAsync(bundle, "default", "2.0", src.Id));
    }

    // ------------------------------------------------------------------ merges

    [MySqlFact]
    public async Task Merged_application_is_followed_not_recreated_and_listed_under_its_target()
    {
        var src = await SourceAsync();
        var merged = Unique("merged");
        var target = Unique("target");
        await ApplyAsync(src, Listing(merged, "Merged Name", "default", "1.0"), Listing(target, "Target Name", "default", "1.0"));
        var mergedId = await AppIdAsync(merged);
        var targetId = await AppIdAsync(target);
        var mergedVariant = await VariantIdAsync(merged, "default");

        var m = await Admin.MergeAsync(new MergeApplicationsRequest(mergedId, targetId, "Integration test merge"), Actor, CancellationToken.None);
        Assert.True(m.IsOk, m.Error);

        // The identical document again: nothing new, nothing absent.
        var same = await ApplyAsync(src, Listing(merged, "Merged Name", "default", "1.0"), Listing(target, "Target Name", "default", "1.0"));
        Assert.Equal((0, 0, 0, 0, 0), (same.NewApplications, same.NewVariants, same.NewVersions, same.NewLinks, same.MarkedAbsent));

        // A new version and a new variant of the merged bundle: no new application.
        var more = await ApplyAsync(src, Listing(merged, "Merged Name", "default", "1.0", "2.0"), Listing(merged, "Merged Plus", "plus", "1.0"),
            Listing(target, "Target Name", "default", "1.0"));
        Assert.Equal(0, more.NewApplications);
        Assert.Equal(1, more.NewVariants);
        Assert.Equal(2, more.NewVersions);
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM Applications WHERE CanonicalBundleId = @merged", new { merged }));
        Assert.Equal(mergedId, await ScalarAsync("SELECT ApplicationId FROM Variants WHERE Id = @id", new { id = await VariantIdAsync(merged, "plus") }));
        Assert.Equal(new DateTime(2026, 11, 2), await ScalarDateAsync("SELECT LatestReleaseDate FROM Applications WHERE Id = @targetId", new { targetId }));

        var apps = await SnapshotAppsAsync();
        Assert.DoesNotContain(apps, a => a.ApplicationId == mergedId);
        var underTarget = apps.Where(a => a.ApplicationId == targetId).ToList();
        Assert.Equal(3, underTarget.Count);
        var moved = Assert.Single(underTarget, a => a.VariantId == mergedVariant);
        Assert.Equal("Target Name", moved.Name);
        Assert.Equal(merged, moved.BundleId); // the builds keep their real bundle id
        Assert.Equal(new[] { "2.0", "1.0" }, moved.Versions.Select(v => v.Version));

        // Public read model: the target is published through the merged variants even when its own listing is not.
        await ModerateAsync(ModerationTargetTypes.Variant, await VariantIdAsync(target, "default"), ModerationActions.Exclude);
        Assert.Equal(1, await PublishedCountAsync(targetId));
        Assert.Equal(0, await PublishedCountAsync(mergedId));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var listed = (await c.QueryAsync<long>($"SELECT v.Id FROM Variants v WHERE {PublishedFilter.VariantListedUnder("v", "@targetId")}",
                new { targetId })).ToHashSet();
            Assert.Contains(mergedVariant, listed);
            Assert.Contains(await VariantIdAsync(target, "default"), listed);
        }

        var un = await Admin.UnmergeAsync(new UnmergeApplicationRequest(mergedId, "Integration test unmerge"), Actor, CancellationToken.None);
        Assert.True(un.IsOk, un.Error);
        apps = await SnapshotAppsAsync();
        Assert.Contains(apps, a => a.ApplicationId == mergedId && a.VariantId == mergedVariant && a.Name == "Merged Name");
        Assert.DoesNotContain(apps, a => a.ApplicationId == targetId && a.VariantId == mergedVariant);
    }

    [MySqlFact]
    public async Task Merge_cycle_neither_crashes_nor_recreates_nor_publishes()
    {
        var src = await SourceAsync();
        var x = Unique("cycle-x");
        var y = Unique("cycle-y");
        await ApplyAsync(src, Listing(x, "X", "default", "1.0"), Listing(y, "Y", "default", "1.0"));
        var xId = await AppIdAsync(x);
        var yId = await AppIdAsync(y);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            // Only reachable by editing the database: the admin module refuses chained merges.
            await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = @yId WHERE Id = @xId", new { xId, yId });
            await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = @xId WHERE Id = @yId", new { xId, yId });
        }

        try
        {
            var r = await ApplyAsync(src, Listing(x, "X", "default", "1.0", "2.0"), Listing(y, "Y", "default", "1.0"));
            Assert.Equal(0, r.NewApplications);
            Assert.Equal(1, r.NewVersions);
            var apps = await SnapshotAppsAsync();
            Assert.DoesNotContain(apps, a => a.BundleId == x || a.BundleId == y);
            Assert.Equal(0, await PublishedCountAsync(xId) + await PublishedCountAsync(yId));
        }
        finally
        {
            await using var c = await db.Db.OpenAsync(CancellationToken.None);
            await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = NULL WHERE Id IN (@xId, @yId)", new { xId, yId });
        }
    }

    [MySqlFact]
    public async Task Public_api_answers_for_a_target_published_only_through_merged_variants()
    {
        var src = await SourceAsync();
        var merged = Unique("api-merged");
        var target = Unique("api-target");
        await ApplyAsync(src, Listing(merged, "Api Merged", "default", "1.0"), Listing(target, "Api Target", "default", "1.0"));
        var mergedId = await AppIdAsync(merged);
        var targetId = await AppIdAsync(target);
        Assert.True((await Admin.MergeAsync(new MergeApplicationsRequest(mergedId, targetId, "Integration test merge"), Actor, CancellationToken.None)).IsOk);
        await ModerateAsync(ModerationTargetTypes.Variant, await VariantIdAsync(target, "default"), ModerationActions.Exclude);

        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        foreach (var path in new[] { $"/api/v1/apps/{targetId}", $"/api/v1/apps/{targetId}/variants", $"/api/v1/apps/{targetId}/versions" })
        {
            var resp = await client.GetAsync(new Uri(path, UriKind.Relative));
            var body = await resp.Content.ReadAsStringAsync();
            output.WriteLine($"{path} -> {(int)resp.StatusCode} {body[..Math.Min(body.Length, 400)]}");
            Assert.True((int)resp.StatusCode < 500, path);
        }
    }

    [MySqlFact]
    public async Task New_version_of_an_application_merged_into_a_taken_down_target_is_taken_down()
    {
        var src = await SourceAsync();
        var merged = Unique("td-merged");
        var target = Unique("td-target");
        await ApplyAsync(src, Listing(merged, "Merged", "default", "1.0"), Listing(target, "Target", "default", "1.0"));
        var mergedId = await AppIdAsync(merged);
        var targetId = await AppIdAsync(target);
        Assert.True((await Admin.MergeAsync(new MergeApplicationsRequest(mergedId, targetId, "Integration test merge"), Actor, CancellationToken.None)).IsOk);

        await ModerateAsync(ModerationTargetTypes.Application, targetId, ModerationActions.Takedown);
        Assert.Equal("TakenDown", await EligibilityAsync(merged, "default", "1.0", src.Id));

        // New versions and a new variant of the merged application arrive taken down, like the target's own.
        var r = await ApplyAsync(src, Listing(merged, "Merged", "default", "1.0", "2.0"), Listing(merged, "Merged Plus", "plus", "1.0"),
            Listing(target, "Target", "default", "1.0", "2.0"));
        Assert.Equal(3, r.NewVersions);
        Assert.Equal("TakenDown", await EligibilityAsync(merged, "default", "1.0", src.Id));
        Assert.Equal("TakenDown", await EligibilityAsync(merged, "default", "2.0", src.Id));
        Assert.Equal("TakenDown", await EligibilityAsync(merged, "plus", "1.0", src.Id));
        Assert.Equal("TakenDown", await EligibilityAsync(target, "default", "2.0", src.Id));
        Assert.DoesNotContain(await SnapshotAppsAsync(), a => a.ApplicationId == targetId);

        // Restoring the target lifts the takedown for the merged application's new rows too.
        await ModerateAsync(ModerationTargetTypes.Application, targetId, ModerationActions.Restore);
        await ApplyAsync(src, Listing(merged, "Merged", "default", "1.0", "2.0", "3.0"), Listing(merged, "Merged Plus", "plus", "1.0"),
            Listing(target, "Target", "default", "1.0", "2.0"));
        Assert.Equal("Eligible", await EligibilityAsync(merged, "default", "3.0", src.Id));
        Assert.Equal("Eligible", await EligibilityAsync(merged, "default", "2.0", src.Id));
        Assert.Contains(await SnapshotAppsAsync(), a => a.ApplicationId == targetId && a.BundleId == merged);
    }

    [MySqlFact]
    public async Task Takedown_of_an_intermediate_hop_covers_new_versions_down_the_merge_chain_until_unmerged()
    {
        var src = await SourceAsync();
        var c1 = Unique("hop-c");
        var d1 = Unique("hop-d");
        var e1 = Unique("hop-e");
        await ApplyAsync(src, Listing(c1, "C", "default", "1.0"), Listing(d1, "D", "default", "1.0"), Listing(e1, "E", "default", "1.0"));
        var (cId, dId, eId) = (await AppIdAsync(c1), await AppIdAsync(d1), await AppIdAsync(e1));
        // Two hops (C into D into E): only reachable by editing the database, the admin module refuses chained merges.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = @dId WHERE Id = @cId", new { cId, dId });
            await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = @eId WHERE Id = @dId", new { dId, eId });
        }

        try
        {
            // The middle hop and the end of the chain each cover C's new rows.
            await ModerateAsync(ModerationTargetTypes.Application, dId, ModerationActions.Takedown);
            await ApplyAsync(src, Listing(c1, "C", "default", "1.0", "2.0"));
            Assert.Equal("TakenDown", await EligibilityAsync(c1, "default", "2.0", src.Id));
            await ModerateAsync(ModerationTargetTypes.Application, dId, ModerationActions.Restore);

            await ModerateAsync(ModerationTargetTypes.Application, eId, ModerationActions.Exclude);
            await ApplyAsync(src, Listing(c1, "C", "default", "1.0", "2.0", "3.0"));
            Assert.Equal("Excluded", await EligibilityAsync(c1, "default", "3.0", src.Id));
            await ModerateAsync(ModerationTargetTypes.Application, eId, ModerationActions.Include);

            // Taken down again, then unmerged: C is its own merge group again and its new rows follow its own actions.
            await ModerateAsync(ModerationTargetTypes.Application, dId, ModerationActions.Takedown);
            await using (var c = await db.Db.OpenAsync(CancellationToken.None))
                await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = NULL WHERE Id = @cId", new { cId });
            await ApplyAsync(src, Listing(c1, "C", "default", "1.0", "2.0", "3.0", "4.0"));
            Assert.Equal("Eligible", await EligibilityAsync(c1, "default", "4.0", src.Id));
        }
        finally
        {
            await using var c = await db.Db.OpenAsync(CancellationToken.None);
            await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = NULL WHERE Id IN (@cId, @dId)", new { cId, dId });
        }
    }

    [MySqlFact]
    public async Task Split_copies_the_display_provider_with_the_metadata_and_screenshots()
    {
        var provider = await SourceAsync();
        var mirror = await SourceAsync();
        var bundle = Unique("split-provider");
        NormalizedListing[] Doc() =>
        [
            Listing(bundle, "Split", "default", "1.0") with
            {
                Description = "Split description", IconUrl = "https://img.example.com/split.png", Screenshots = ["https://img.example.com/split-1.png"],
            },
            Listing(bundle, "Split Plus", "plus", "1.0"),
        ];
        await ApplyAsync(provider, Doc());
        await ApplyAsync(mirror, Doc());
        var appId = await AppIdAsync(bundle);
        Assert.Equal(provider.Id, await ScalarAsync("SELECT DisplaySourceId FROM Applications WHERE Id = @appId", new { appId }));

        var split = await Admin.SplitAsync(new SplitApplicationRequest(appId, [await VariantIdAsync(bundle, "plus")], "Split Plus App", "Integration test split"),
            Actor, CancellationToken.None);
        Assert.True(split.IsOk, split.Error);
        var created = split.Value!.Id;
        Assert.Equal(provider.Id, await ScalarAsync("SELECT DisplaySourceId FROM Applications WHERE Id = @created", new { created }));
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM Screenshots WHERE ApplicationId = @created AND SourceId = @sid",
            new { created, sid = provider.Id }));
        Assert.Equal("Split description", (await SnapshotAppsAsync()).First(a => a.ApplicationId == created).Description);

        // The copied metadata is judged by its provider, like the original's: once the provider may not publish, the new
        // application (still published through the mirror) is listed without it, not as legacy metadata.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET RightsState = 'Unknown' WHERE Id = @sid", new { sid = provider.Id });
        var listed = (await SnapshotAppsAsync()).First(a => a.ApplicationId == created);
        Assert.Equal(new[] { mirror.Id }, listed.SourceIds);
        Assert.Null(listed.Description);
        Assert.Null(listed.IconUrl);
    }

    private async Task<long> PublishedCountAsync(long appId) => await ScalarAsync(
        $"SELECT COUNT(*) FROM Applications a WHERE a.Id = @appId AND {PublishedFilter.AppPublished("a")}",
        new { appId, grace = PublishedFilter.Grace(_clock.GetUtcNow(), new CatalogOptions()) });

    private async Task<DateTime?> ScalarDateAsync(string sql, object args)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<DateTime?>(sql, args);
    }
}
