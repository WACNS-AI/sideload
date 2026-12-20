using Dapper;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.UnlistedFoundation.UnlistedFoundationSeed;

namespace IPAHub.IntegrationTests.UnlistedFoundation;

/// <summary>
/// Placeholders (<c>UnlistedOnly = 1</c>) are never public, whatever made a listing row on them Eligible: the public
/// rule itself (<see cref="CatalogReader"/>, <see cref="PublishedFilter"/>) leaves them out, not only the writer's
/// adoption and the transition's hold. And a placeholder can never become a merge target.
/// </summary>
public sealed class UnlistedPlaceholderGuardTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly AdminActor Actor = new("moderator", null, "corr-unlisted");
    private readonly UnlistedFoundationSeed _seed = new(db);

    private AdminCatalogService Admin => new(db.Db, new AuditLog(db.Db), _seed.Clock);

    private DateTime Grace => PublishedFilter.Grace(_seed.Clock.GetUtcNow(), new CatalogOptions());

    private async Task TransitionAsync(long sourceId, SourceVisibility from, SourceVisibility to)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("SELECT Id FROM Sources WHERE Id = @sourceId FOR UPDATE", new { sourceId }, tx);
        await SourceVisibilityTransitions.ApplyAsync(c, tx, sourceId, from, to, _seed.Clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        await tx.CommitAsync();
    }

    private Task<long> AppIdAsync(string bundle) =>
        _seed.ScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle });

    /// <summary>Applications the public predicate (<see cref="PublishedFilter.AppPublished"/>) shows, of <paramref name="ids"/>.</summary>
    private Task<List<long>> PublishedAppsAsync(params long[] ids) => _seed.ListAsync<long>(
        $"SELECT a.Id FROM Applications a WHERE a.Id IN @ids AND {PublishedFilter.AppPublished("a")}", new { ids, grace = Grace });

    [MySqlFact]
    public async Task Placeholder_rows_are_not_made_eligible_by_an_include_and_stay_hidden_until_a_listed_observation_adopts_them()
    {
        var marker = Marker();
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var shared = Bundle("grds");
        var only = Bundle("grdo");
        await _seed.ApplyAsync(listed, Listing(shared, "Guard App", "default", Version($"https://dl.example.com/{shared}/1.0.ipa")));
        // A new version of a public application (a placeholder version) and an application only it lists (placeholders all).
        await _seed.ApplyAsync(source,
            Marked(shared, marker, "Guard App", "default", MarkedVersion(shared, marker, "1.0"), MarkedVersion(shared, marker, "2.0")),
            Marked(only, marker, "Guard only", "default", MarkedVersion(only, marker)));
        var placeholderVersions = await _seed.ListAsync<long>("""
            SELECT ver.Id FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
            WHERE a.CanonicalBundleId IN @bundles AND ver.UnlistedOnly = 1
            """, new { bundles = new[] { shared, only } });
        Assert.Equal(2, placeholderVersions.Count);

        // Made Listed: its rows are held until its next observation. A moderator includes the source before that
        // observation: only the row on the shared, non-placeholder version becomes Eligible; the rows on placeholders
        // stay held (AdminCatalogService.IncludePlaceholderGuard).
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        await TransitionAsync(source.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        var include = await Admin.ModerateAsync(
            new ModerationRequest(ModerationTargetTypes.Source, source.Id, ModerationActions.Include, "include before the observation", null),
            Actor, CancellationToken.None);
        Assert.True(include.IsOk, include.Error);
        Assert.Equal(1, include.Value!.Affected);
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM VersionSources WHERE SourceId = @id AND Eligibility = 'Eligible'",
            new { id = source.Id }));
        Assert.Equal(2, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM VersionSources WHERE SourceId = @id AND Eligibility = 'PendingReview'",
            new { id = source.Id }));

        // Rows on placeholders made Eligible some other way (a direct UPDATE): the public rule itself still hides them.
        await _seed.ExecAsync("UPDATE VersionSources SET Eligibility = 'Eligible' WHERE SourceId = @id", new { id = source.Id });

        // Neither the snapshot nor the SQL predicate publishes a placeholder.
        var snapshot = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        Assert.DoesNotContain(snapshot.Apps, a => a.BundleId == only);
        Assert.DoesNotContain(snapshot.Apps.Where(a => a.BundleId == shared).SelectMany(a => a.Versions), v => v.Version == "2.0");
        Assert.Contains(snapshot.Apps.Where(a => a.BundleId == shared).SelectMany(a => a.Versions), v => v.Version == "1.0");
        Assert.DoesNotContain(snapshot.Apps, a => a.Name == only);
        var sharedId = await AppIdAsync(shared);
        var onlyId = await AppIdAsync(only);
        Assert.Equal([sharedId], await PublishedAppsAsync(sharedId, onlyId));
        Assert.Empty(await _seed.ListAsync<long>(
            $"SELECT ver.Id FROM Versions ver WHERE ver.Id IN @ids AND {PublishedFilter.VersionPublished("ver")}", new { ids = placeholderVersions, grace = Grace }));
        Assert.Empty(await _seed.ListAsync<long>($"""
            SELECT ver.Id FROM Versions ver {PublishedFilter.ListingJoins("ver", "")}
            WHERE ver.Id IN @ids AND {PublishedFilter.Listing("")}
            """, new { ids = placeholderVersions, grace = Grace }));
        Assert.Equal(-1, await _seed.ScalarAsync<long>(
            $"SELECT {PublishedFilter.ListingMax("a", "lm_", "MAX(lm_ver.Id)", "-1")} FROM Applications a WHERE a.Id = @onlyId",
            new { onlyId, grace = Grace }));

        // Its next observation as a Listed source adopts them; then they are public, with its own listed metadata.
        await _seed.ApplyAsync(await _seed.ReloadAsync(source),
            Listing(shared, "Guard App", "default", Version($"https://dl.example.com/{shared}/s1.ipa", "1.0"),
                Version($"https://dl.example.com/{shared}/s2.ipa", "2.0")),
            Listing(only, "Guard only", "default", Version($"https://dl.example.com/{only}/1.0.ipa")));
        snapshot = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        Assert.Equal("Guard only", Assert.Single(snapshot.Apps, a => a.BundleId == only).Name);
        Assert.Contains(snapshot.Apps.Where(a => a.BundleId == shared).SelectMany(a => a.Versions), v => v.Version == "2.0");
        Assert.Equal([sharedId, onlyId], (await PublishedAppsAsync(sharedId, onlyId)).Order().ToList());
    }

    [MySqlFact]
    public async Task A_placeholder_application_cannot_be_a_merge_target_and_is_never_published_as_one()
    {
        var marker = Marker();
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var publicBundle = Bundle("mrgp");
        var hidden = Bundle("mrgh");
        await _seed.ApplyAsync(listed, Listing(publicBundle, "Merge public", "default", Version($"https://dl.example.com/{publicBundle}/1.0.ipa")));
        await _seed.ApplyAsync(source, Marked(hidden, marker, "Merge hidden", "default", MarkedVersion(hidden, marker)));
        var publicId = await AppIdAsync(publicBundle);
        var placeholderId = await AppIdAsync(hidden);

        var refused = await Admin.MergeAsync(new MergeApplicationsRequest(publicId, placeholderId, "same app"), Actor, CancellationToken.None);
        Assert.Equal(AdminStatus.Conflict, refused.Status);
        Assert.Null(await _seed.ScalarAsync<long?>("SELECT MergedIntoId FROM Applications WHERE Id = @publicId", new { publicId }));

        // The other way round is a merge like any other: the placeholder's own listings stay hidden under the target.
        var merged = await Admin.MergeAsync(new MergeApplicationsRequest(placeholderId, publicId, "same app"), Actor, CancellationToken.None);
        Assert.True(merged.IsOk, merged.Error);
        await Admin.UnmergeAsync(new UnmergeApplicationRequest(placeholderId, "undo"), Actor, CancellationToken.None);

        // A merge into a placeholder made some other way (direct SQL) still publishes nothing under the placeholder.
        await _seed.ExecAsync("UPDATE Applications SET MergedIntoId = @placeholderId WHERE Id = @publicId", new { placeholderId, publicId });
        var snapshot = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        Assert.DoesNotContain(snapshot.Apps, a => a.ApplicationId == placeholderId || a.Name == hidden);
        Assert.Empty(await PublishedAppsAsync(placeholderId, publicId));
        await _seed.ExecAsync("UPDATE Applications SET MergedIntoId = NULL WHERE Id = @publicId", new { publicId });
        Assert.Equal([publicId], await PublishedAppsAsync(placeholderId, publicId));
    }

    /// <summary>
    /// An include never makes a Listed source's row on a placeholder Eligible, whatever its target (each target type builds
    /// its own UPDATE); an Unlisted source's own rows on placeholders it may include (its private feed lists them).
    /// </summary>
    [MySqlTheory]
    [InlineData(ModerationTargetTypes.Observation)]
    [InlineData(ModerationTargetTypes.Version)]
    [InlineData(ModerationTargetTypes.Variant)]
    [InlineData(ModerationTargetTypes.Application)]
    [InlineData(ModerationTargetTypes.Source)]
    public async Task An_include_of_any_target_leaves_a_listed_sources_rows_on_placeholders_held(string target)
    {
        var marker = Marker();
        var relisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var bundle = Bundle("incg");
        var url = $"https://dl.example.com/{bundle}/{marker}.ipa";
        await _seed.ApplyAsync(relisted, Listing(bundle, "Include guard", "default", Version(url)));
        await _seed.ApplyAsync(unlisted, Listing(bundle, "Include guard", "default", Version(url)));
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        await TransitionAsync(relisted.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        // The other source's row was excluded earlier: an include of the same target lifts that one.
        await _seed.ExecAsync("UPDATE VersionSources SET Eligibility = 'Excluded' WHERE SourceId = @id", new { id = unlisted.Id });

        var ids = await _seed.SingleAsync<(long LinkId, long VersionId, long VariantId, long AppId)>("""
            SELECT l.Id, ver.Id, v.Id, a.Id FROM DownloadLinks l JOIN Versions ver ON ver.Id = l.VersionId JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId = @bundle AND l.SourceId = @sourceId
            """, new { bundle, sourceId = relisted.Id });
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT UnlistedOnly FROM Versions WHERE Id = @id", new { id = ids.VersionId }));
        var targetId = target switch
        {
            ModerationTargetTypes.Observation => ids.LinkId,
            ModerationTargetTypes.Version => ids.VersionId,
            ModerationTargetTypes.Variant => ids.VariantId,
            ModerationTargetTypes.Application => ids.AppId,
            _ => relisted.Id,
        };

        var include = await Admin.ModerateAsync(new ModerationRequest(target, targetId, ModerationActions.Include, "include", null), Actor,
            CancellationToken.None);
        Assert.True(include.IsOk, include.Error);

        Assert.Equal("PendingReview", await _seed.ScalarAsync<string>("SELECT Eligibility FROM VersionSources WHERE SourceId = @id",
            new { id = relisted.Id }));
        // A version, variant or application covers the unlisted source's row too (an observation or a source does not).
        if (target is ModerationTargetTypes.Version or ModerationTargetTypes.Variant or ModerationTargetTypes.Application)
            Assert.Equal("Eligible", await _seed.ScalarAsync<string>("SELECT Eligibility FROM VersionSources WHERE SourceId = @id",
                new { id = unlisted.Id }));
    }
}
