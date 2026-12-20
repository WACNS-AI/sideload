using System.Net;
using Dapper;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.IntegrationTests.UnlistedFoundation;
using Microsoft.AspNetCore.Mvc.Testing;
using static IPAHub.IntegrationTests.Admin.AdminTestData;
using static IPAHub.IntegrationTests.UnlistedFoundation.UnlistedFoundationSeed;

namespace IPAHub.IntegrationTests.UnlistedFinal.CatalogSql;

/// <summary>
/// Final review of unlisted sources, catalog and SQL side: a placeholder merged into a public application is found by
/// neither the bundle search nor the merge redirect; a split of a placeholder stays a placeholder; an Unlisted source's
/// own observation withholds the display fields it filled while Listed (so a lost sweep is repaired); a quick
/// Unlisted -> Listed -> Unlisted leaves the private feed its rows; relisting hides the unlisted-era link check times,
/// fetch history, quality and source times; a private feed URL never becomes a candidate or a source.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class CatalogSqlFinalReviewTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly AdminActor Actor = new("moderator", null, "corr-catalog-sql");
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
        _seed.ScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = @bundle ORDER BY Id LIMIT 1", new { bundle });

    private static string Text(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ placeholder merged into a public application

    [MySqlFact]
    public async Task A_placeholder_merged_into_a_public_app_is_found_neither_by_its_bundle_id_nor_by_a_redirect()
    {
        var marker = Marker();
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var publicBundle = Bundle("mbpa");
        var otherBundle = Bundle("mbpo");
        var hidden = Bundle("mbph");
        await _seed.ApplyAsync(listed,
            Listing(publicBundle, "Merge target", "default", Version($"https://dl.example.com/{publicBundle}/1.0.ipa")),
            Listing(otherBundle, "Merge other", "default", Version($"https://dl.example.com/{otherBundle}/1.0.ipa")));
        await _seed.ApplyAsync(unlisted, Marked(hidden, marker, "Merge hidden", "default", MarkedVersion(hidden, marker)));
        var publicId = await AppIdAsync(publicBundle);
        var otherId = await AppIdAsync(otherBundle);
        var placeholderId = await AppIdAsync(hidden);
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE Id = @placeholderId", new { placeholderId }));

        // The admin merges the placeholder into the public application (allowed: only the target is checked), and, as a
        // control, an ordinary public application too.
        foreach (var source in new[] { placeholderId, otherId })
        {
            var merged = await Admin.MergeAsync(new MergeApplicationsRequest(source, publicId, "same app"), Actor, CancellationToken.None);
            Assert.True(merged.IsOk, merged.Error);
        }

        using var factory = new HostFactory(db);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Control: the bundle id of a merged public application finds the target, and its id redirects there.
        Assert.Equal([publicId], (await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={otherBundle}")).Items.Select(a => a.Id));
        var redirect = await client.GetAsync($"/api/v1/apps/{Text(otherId)}");
        Assert.Equal(HttpStatusCode.TemporaryRedirect, redirect.StatusCode);

        // The placeholder's bundle id answers as a bundle id that never existed, in search, the list (relevance and name
        // order) and the merge redirect.
        var never = Bundle("mbpn");
        foreach (var bundle in new[] { hidden, never })
        {
            Assert.Empty((await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={bundle}")).Items);
            Assert.Empty((await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/apps?q={bundle}")).Items);
            Assert.Empty((await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/apps?q={bundle}&sort=name")).Items);
        }

        var unknown = await client.GetAsync("/api/v1/apps/999999999999");
        var hiddenAnswer = await client.GetAsync($"/api/v1/apps/{Text(placeholderId)}");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, hiddenAnswer.StatusCode);
        Assert.Null(hiddenAnswer.Headers.Location);
        Assert.Null(await _seed.ScalarAsync<long?>(CatalogQueries.MergeTargetSql, new { id = placeholderId, grace = Grace }));

        // Once a Listed source lists that bundle id it is adopted and is an ordinary merged application again.
        await _seed.ApplyAsync(listed, Listing(hidden, "Merge hidden", "default", Version($"https://dl.example.com/{hidden}/1.0.ipa")));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE Id = @placeholderId", new { placeholderId }));
        Assert.Equal(publicId, await _seed.ScalarAsync<long?>(CatalogQueries.MergeTargetSql, new { id = placeholderId, grace = Grace }));
    }

    // ------------------------------------------------------------------ split of a placeholder

    [MySqlFact]
    public async Task The_split_of_a_placeholder_is_a_placeholder_and_can_be_no_merge_target()
    {
        var marker = Marker();
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var publicBundle = Bundle("splp");
        var hidden = Bundle("splh");
        await _seed.ApplyAsync(listed, Listing(publicBundle, "Split public", "default", Version($"https://dl.example.com/{publicBundle}/1.0.ipa")));
        await _seed.ApplyAsync(unlisted,
            Marked(hidden, marker, "Split hidden", "one", MarkedVersion(hidden, marker, "1.0")),
            Marked(hidden, marker, "Split hidden", "two", MarkedVersion(hidden, marker, "2.0")));
        var placeholderId = await AppIdAsync(hidden);
        var publicId = await AppIdAsync(publicBundle);
        var variants = await _seed.ListAsync<long>("SELECT Id FROM Variants WHERE ApplicationId = @placeholderId ORDER BY Id", new { placeholderId });
        Assert.Equal(2, variants.Count);

        var split = await Admin.SplitAsync(new SplitApplicationRequest(placeholderId, [variants[1]], "Split off", "distinct mod"), Actor,
            CancellationToken.None);
        Assert.True(split.IsOk, split.Error);
        var splitId = split.Value!.Id;
        Assert.NotEqual(placeholderId, splitId);
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE Id = @splitId", new { splitId }));
        // The admin answer says so.
        Assert.True(split.Value.UnlistedOnly);

        // So a public application cannot be merged into it, and nothing publishes it.
        var refused = await Admin.MergeAsync(new MergeApplicationsRequest(publicId, splitId, "same app"), Actor, CancellationToken.None);
        Assert.Equal(AdminStatus.Conflict, refused.Status);
        Assert.Null(await _seed.ScalarAsync<long?>("SELECT MergedIntoId FROM Applications WHERE Id = @publicId", new { publicId }));
        Assert.Empty(await _seed.ListAsync<long>($"SELECT a.Id FROM Applications a WHERE a.Id = @splitId AND {PublishedFilter.AppPublished("a")}",
            new { splitId, grace = Grace }));

        // A Listed source that lists the split-off variant adopts the application like any placeholder: a new creation time.
        _seed.Clock.Advance(TimeSpan.FromHours(1));
        var adoptedAt = _seed.Clock.GetUtcNow().AddMinutes(5).UtcDateTime;
        await _seed.ApplyAsync(listed, Listing(hidden, "Split hidden", "two", Version($"https://dl.example.com/{hidden}/2.0.ipa", "2.0")));
        var adopted = await _seed.SingleAsync<(bool UnlistedOnly, DateTime CreatedAt)>(
            "SELECT UnlistedOnly, CreatedAt FROM Applications WHERE Id = @splitId", new { splitId });
        Assert.False(adopted.UnlistedOnly);
        Assert.Equal(adoptedAt, adopted.CreatedAt);
    }

    // ------------------------------------------------------------------ the sweep made durable by the observation

    [MySqlFact]
    public async Task An_unlisted_sources_own_observation_withholds_the_display_fields_it_filled_while_listed()
    {
        var marker = Marker();
        var provider = await _seed.SourceAsync(SourceVisibility.Listed);
        var filler = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = Bundle("swpd");
        await _seed.ApplyAsync(provider, Listing(bundle, "Sweep App", "default", Version($"https://dl.example.com/{bundle}/p.ipa")));
        await _seed.ApplyAsync(filler, Marked(bundle, marker, "Sweep App", "default", MarkedVersion(bundle, marker)));
        var appId = await AppIdAsync(bundle);
        var before = await _seed.SingleAsync<(long? DisplaySourceId, long? DescriptionSourceId, long? SubtitleSourceId, long? IconSourceId)>(
            "SELECT DisplaySourceId, DescriptionSourceId, SubtitleSourceId, IconSourceId FROM Applications WHERE Id = @appId", new { appId });
        Assert.Equal(provider.Id, before.DisplaySourceId);
        Assert.Equal(filler.Id, before.DescriptionSourceId);
        Assert.Equal(filler.Id, before.SubtitleSourceId);
        Assert.Equal(filler.Id, before.IconSourceId);

        // The filler becomes Unlisted, and the best-effort sweep after the commit never runs (a restart, an error).
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        await TransitionAsync(filler.Id, SourceVisibility.Listed, SourceVisibility.Unlisted);
        Assert.Equal("Description " + marker,
            await _seed.ScalarAsync<string?>("SELECT Description FROM Applications WHERE Id = @appId", new { appId }));
        var revision = (await _seed.CatalogStateAsync()).Revision;

        // Its forced observation, now as an Unlisted source, drops what it filled; the provider's own display stays.
        var result = await _seed.ApplyAsync(await _seed.ReloadAsync(filler), Marked(bundle, marker, "Sweep App", "default", MarkedVersion(bundle, marker)));
        Assert.True(result.CatalogChanged);
        var after = await _seed.SingleAsync<(string Name, string? Subtitle, string? Description, string? IconUrl, long? DeveloperId, long? DisplaySourceId,
            long? SubtitleSourceId, long? DescriptionSourceId, long? IconSourceId, long? DeveloperSourceId)>("""
            SELECT Name, Subtitle, Description, IconUrl, DeveloperId, DisplaySourceId, SubtitleSourceId, DescriptionSourceId, IconSourceId, DeveloperSourceId
            FROM Applications WHERE Id = @appId
            """, new { appId });
        Assert.Equal("Sweep App", after.Name);
        Assert.Equal(provider.Id, after.DisplaySourceId);
        Assert.Null(after.Subtitle);
        Assert.Null(after.Description);
        Assert.Null(after.IconUrl);
        Assert.Null(after.DeveloperId);
        Assert.Null(after.SubtitleSourceId);
        Assert.Null(after.DescriptionSourceId);
        Assert.Null(after.IconSourceId);
        Assert.Null(after.DeveloperSourceId);
        Assert.True((await _seed.CatalogStateAsync()).Revision > revision);
        var snapshot = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        var app = Assert.Single(snapshot.Apps, a => a.BundleId == bundle);
        Assert.DoesNotContain(marker, app.Description ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain(marker, app.Subtitle ?? "", StringComparison.Ordinal);

        // A second observation changes nothing more.
        Assert.False((await _seed.ApplyAsync(await _seed.ReloadAsync(filler), Marked(bundle, marker, "Sweep App", "default", MarkedVersion(bundle, marker))))
            .CatalogChanged);
    }

    [MySqlFact]
    public async Task An_unlisted_observation_still_changes_no_display_it_did_not_fill()
    {
        var marker = Marker();
        var provider = await _seed.SourceAsync(SourceVisibility.Listed);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var bundle = Bundle("swpn");
        await _seed.ApplyAsync(provider, Listing(bundle, "Untouched App", "default", Version($"https://dl.example.com/{bundle}/p.ipa"))
            with { Description = "Provider description" });
        var rows = await _seed.SharedRowsAsync(bundle);
        await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Untouched App", "default", MarkedVersion(bundle, marker)));
        await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Untouched App", "default", MarkedVersion(bundle, marker)));
        Assert.Equal("Provider description", await _seed.ScalarAsync<string?>("SELECT Description FROM Applications WHERE CanonicalBundleId = @bundle",
            new { bundle }));
        var applications = await _seed.DumpAsync("SELECT a.* FROM Applications a WHERE a.CanonicalBundleId = @bundle", new { bundle });
        Assert.StartsWith(applications, rows, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ Unlisted -> Listed -> Unlisted

    [MySqlFact]
    public async Task Going_back_to_unlisted_before_the_forced_observation_makes_the_held_rows_eligible_again()
    {
        var permitted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var restricted = await _seed.SourceAsync(SourceVisibility.Unlisted, RightsState.Restricted);
        var bundle = Bundle("bkun");
        await _seed.ApplyAsync(permitted, Listing(bundle, "Back App", "default", Version($"https://dl.example.com/{bundle}/a.ipa")));
        await _seed.ApplyAsync(restricted, Listing(bundle, "Back App", "default", Version($"https://dl.example.com/{bundle}/b.ipa")));
        Task<string> EligibilityAsync(long sourceId) =>
            _seed.ScalarAsync<string>("SELECT Eligibility FROM VersionSources WHERE SourceId = @sourceId", new { sourceId });
        Assert.Equal("Eligible", await EligibilityAsync(permitted.Id));
        Assert.Equal("PendingReview", await EligibilityAsync(restricted.Id));

        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        await TransitionAsync(permitted.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        await TransitionAsync(restricted.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        Assert.Equal("PendingReview", await EligibilityAsync(permitted.Id));

        // Back to Unlisted before any observation: the private feed has its rows again at once.
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        await TransitionAsync(permitted.Id, SourceVisibility.Listed, SourceVisibility.Unlisted);
        await TransitionAsync(restricted.Id, SourceVisibility.Listed, SourceVisibility.Unlisted);
        Assert.Equal("Eligible", await EligibilityAsync(permitted.Id));
        // Rights that do not permit it keep the row held, as before.
        Assert.Equal("PendingReview", await EligibilityAsync(restricted.Id));
        // Moderation decisions are left alone.
        await _seed.ExecAsync("UPDATE VersionSources SET Eligibility = 'Excluded' WHERE SourceId = @id", new { id = permitted.Id });
        await TransitionAsync(permitted.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        await TransitionAsync(permitted.Id, SourceVisibility.Listed, SourceVisibility.Unlisted);
        Assert.Equal("Excluded", await EligibilityAsync(permitted.Id));
    }

    // ------------------------------------------------------------------ unlisted-era times after relisting

    [MySqlFact]
    public async Task Relisting_hides_the_unlisted_era_link_checks_fetch_history_and_quality()
    {
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var other = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = Bundle("rlst");
        await _seed.ApplyAsync(source, Listing(bundle, "Relist App", "default", Version($"https://dl.example.com/{bundle}/a.ipa")));
        await _seed.ApplyAsync(other, Listing(bundle, "Relist App", "default", Version($"https://dl.example.com/{bundle}/b.ipa")));
        var unlistedEra = _seed.Clock.GetUtcNow().AddDays(-3).UtcDateTime;
        await _seed.ExecAsync("UPDATE DownloadLinks SET LastCheckedAt = @unlistedEra, State = 'Available', NextCheckAt = @later WHERE SourceId IN @ids",
            new { unlistedEra, later = unlistedEra.AddDays(30), ids = new[] { source.Id, other.Id } });
        foreach (var id in new[] { source.Id, other.Id })
            await _seed.ExecAsync("""
                INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, HttpStatus, Result, Bytes, EntryCount)
                VALUES (@id, @unlistedEra, 10, 200, 'Changed', 1234, 1), (@id, @later, 10, 200, 'Unchanged', 1234, 1)
                """, new { id, unlistedEra, later = unlistedEra.AddDays(1) });
        await _seed.ExecAsync("UPDATE Sources SET QualityScore = 87.5, QualitySamples = 12 WHERE Id IN @ids", new { ids = new[] { source.Id, other.Id } });

        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        var now = _seed.Clock.GetUtcNow().UtcDateTime;
        await TransitionAsync(source.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);

        var link = await _seed.SingleAsync<(DateTime? LastCheckedAt, DateTime? NextCheckAt, string State, DateTime FirstSeenAt)>(
            "SELECT LastCheckedAt, NextCheckAt, State, FirstSeenAt FROM DownloadLinks WHERE SourceId = @id", new { id = source.Id });
        Assert.Null(link.LastCheckedAt);
        Assert.Equal(now, link.NextCheckAt);
        Assert.Equal(now, link.FirstSeenAt);
        Assert.Equal("Available", link.State);
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM SourceFetchHistory WHERE SourceId = @id", new { id = source.Id }));
        var quality = await _seed.SingleAsync<(decimal? QualityScore, int QualitySamples)>(
            "SELECT QualityScore, QualitySamples FROM Sources WHERE Id = @id", new { id = source.Id });
        Assert.Null(quality.QualityScore);
        Assert.Equal(0, quality.QualitySamples);

        // Another source keeps all of it.
        Assert.Equal(unlistedEra, await _seed.ScalarAsync<DateTime?>("SELECT LastCheckedAt FROM DownloadLinks WHERE SourceId = @id", new { id = other.Id }));
        Assert.Equal(2, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM SourceFetchHistory WHERE SourceId = @id", new { id = other.Id }));
        Assert.Equal(87.5m, await _seed.ScalarAsync<decimal?>("SELECT QualityScore FROM Sources WHERE Id = @id", new { id = other.Id }));

        // After its forced observation the public health answer has no unlisted-era sample.
        await _seed.ApplyAsync(await _seed.ReloadAsync(source),
            Listing(bundle, "Relist App", "default", Version($"https://dl.example.com/{bundle}/a.ipa")));
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var health = await ApiSeed.GetAsync<SourceHealthDto>(client, $"/api/v1/sources/{Text(source.Id)}/health");
        Assert.DoesNotContain(health.Recent, s => s.StartedAt.UtcDateTime < now);
    }

    [MySqlFact]
    public async Task Relisting_shows_no_unlisted_era_creation_change_success_or_fetch_time_on_the_public_source()
    {
        var marker = Guid.NewGuid().ToString("N")[..12];
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted, name: "Relisted " + marker);
        var never = await _seed.SourceAsync(SourceVisibility.Listed, name: "Never relisted " + marker);
        var unlistedEra = _seed.Clock.GetUtcNow().AddDays(-3).UtcDateTime;
        await _seed.ExecAsync("""
            UPDATE Sources SET CreatedAt = @unlistedEra, LastChangedAt = @unlistedEra, LastSuccessAt = @unlistedEra,
              LastFetchAt = @unlistedEra WHERE Id IN @ids
            """, new { unlistedEra, ids = new[] { source.Id, never.Id } });

        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        var now = _seed.Clock.GetUtcNow().UtcDateTime;
        await TransitionAsync(source.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        Assert.Equal(now, await _seed.ScalarAsync<DateTime?>("SELECT ListedSince FROM Sources WHERE Id = @id", new { id = source.Id }));
        // The stored values stay as they are (admin views, the offline window and the scheduler read them).
        Assert.Equal(unlistedEra, await _seed.ScalarAsync<DateTime>("SELECT CreatedAt FROM Sources WHERE Id = @id", new { id = source.Id }));

        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var detail = await ApiSeed.GetAsync<SourceDetail>(client, $"/api/v1/sources/{Text(source.Id)}");
        Assert.Equal(now, detail.CreatedAt.UtcDateTime);
        Assert.Null(detail.Source.LastChangedAt);
        Assert.Null(detail.Source.LastSuccessAt);
        Assert.Null(detail.Source.LastFetchAt);
        var plain = await ApiSeed.GetAsync<SourceDetail>(client, $"/api/v1/sources/{Text(never.Id)}");
        Assert.Equal(unlistedEra, plain.CreatedAt.UtcDateTime);
        Assert.Equal(unlistedEra, plain.Source.LastChangedAt?.UtcDateTime);
        Assert.Equal(unlistedEra, plain.Source.LastSuccessAt?.UtcDateTime);

        // The last-change order uses the value it shows: the relisted source counts as never changed, so it comes last.
        var page = await ApiSeed.GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={marker}&sort=ChangedDesc");
        Assert.Equal([never.Id, source.Id], page.Items.Select(i => i.Id));
        Assert.Null(page.Items[1].LastChangedAt);

        // The published source directory leaves the unlisted-era last success out too.
        var snapshot = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        Assert.Null(Assert.Single(snapshot.Sources, x => x.Id == source.Id).LastSuccessAt);
        Assert.Equal(unlistedEra, Assert.Single(snapshot.Sources, x => x.Id == never.Id).LastSuccessAt?.UtcDateTime);

        // Times from after the change are shown again.
        var later = now.AddMinutes(5);
        await _seed.ExecAsync("UPDATE Sources SET LastChangedAt = @later, LastSuccessAt = @later, LastFetchAt = @later WHERE Id = @id",
            new { later, id = source.Id });
        detail = await ApiSeed.GetAsync<SourceDetail>(client, $"/api/v1/sources/{Text(source.Id)}");
        Assert.Equal(later, detail.Source.LastChangedAt?.UtcDateTime);
        Assert.Equal(later, detail.Source.LastSuccessAt?.UtcDateTime);
        Assert.Equal(later, detail.Source.LastFetchAt?.UtcDateTime);
        Assert.Equal(now, detail.CreatedAt.UtcDateTime);
    }

    [MySqlFact]
    public async Task A_fetch_that_started_while_unlisted_and_finished_after_relisting_is_not_public_history()
    {
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted, name: "Late fetch " + Guid.NewGuid().ToString("N")[..8]);
        // Wall-clock times: the host reads the 7-day availability window from the real clock.
        var wall = DateTime.UtcNow;
        var started = Micro(wall.AddMinutes(-2));
        var listedAt = Micro(wall.AddMinutes(-1));
        var after = Micro(wall.AddSeconds(-10));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        await using (var tx = await c.BeginTransactionAsync())
        {
            await c.ExecuteAsync("SELECT Id FROM Sources WHERE Id = @id FOR UPDATE", new { id = source.Id }, tx);
            await SourceVisibilityTransitions.ApplyAsync(c, tx, source.Id, SourceVisibility.Unlisted, SourceVisibility.Listed, listedAt, CancellationToken.None);
            await tx.CommitAsync();
        }

        // The fetch that was running during the transition records its row afterwards, with its original start time.
        await _seed.ExecAsync("""
            INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, HttpStatus, Result, Bytes, EntryCount)
            VALUES (@id, @started, 10, 200, 'Changed', 4321, 1), (@id, @after, 10, 200, 'Unchanged', 4321, 1)
            """, new { id = source.Id, started, after });

        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var health = await ApiSeed.GetAsync<SourceHealthDto>(client, $"/api/v1/sources/{Text(source.Id)}/health");
        var sample = Assert.Single(health.Recent);
        Assert.Equal(after, sample.StartedAt.UtcDateTime);
        Assert.Equal(1, health.Samples);
        Assert.True(listedAt < after);
    }

    private static DateTime Micro(DateTime t) => new(t.Ticks - t.Ticks % 10, DateTimeKind.Utc);

    // ------------------------------------------------------------------ a private feed URL as a source

    [MySqlFact]
    public async Task A_private_feed_url_is_never_added_or_approved_as_a_source()
    {
        var feedUrl = PrivateFeedRoutes.Url("https://hub.test", PrivateFeedToken.Generate().Token, "altstore");
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");

        var create = await op.PostJson("/sources", new { url = feedUrl, reason = "add it", visibility = "Unlisted" });
        var createBody = await create.Content.ReadAsStringAsync();
        Assert.True(create.StatusCode == HttpStatusCode.BadRequest, createBody);
        Assert.Contains(PrivateFeedUrlGuard.Refusal, createBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ihf_", createBody, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM Sources WHERE CanonicalUrl LIKE '%/private/%'"));

        // A candidate stored before the guard existed is not approved.
        var candidate = await CandidateAsync(db.Db, feedUrl);
        var approve = await op.PostJson($"/candidates/{Text(candidate)}/approve", new { reason = "looks fine", rights = "Permitted" });
        var approveBody = await approve.Content.ReadAsStringAsync();
        Assert.True(approve.StatusCode == HttpStatusCode.Conflict, approveBody);
        Assert.Contains(PrivateFeedUrlGuard.Refusal, approveBody, StringComparison.Ordinal);
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM Sources WHERE CanonicalUrl LIKE '%/private/%'"));
        Assert.Equal("PendingReview", await _seed.ScalarAsync<string>("SELECT State FROM DiscoveryCandidates WHERE Id = @candidate", new { candidate }));

        // The public submission route refuses it before anything is stored.
        var submit = await ApiSeed.PostAsync(factory.CreateClient(), "/api/v1/sources/submit", new SubmitSourceRequest(feedUrl, null, null, true));
        Assert.Equal(HttpStatusCode.BadRequest, submit.StatusCode);
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM DiscoveryCandidates WHERE Url LIKE '%/private/%'"));
    }
}
