using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Domain;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.ReadModels;

/// <summary>The API's latest version follows the rule of the exports (version ordering, then build, then dates), and
/// anonymous reads stop at the database time limit instead of holding a pooled connection.</summary>
public sealed class LatestVersionAndTimeLimitTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    private static NormalizedVersion Build(string bundle, string version, string build, DateTimeOffset? released)
    {
        var url = $"https://dl.example.com/{bundle}/{version}-{build}.ipa";
        return new NormalizedVersion(version, build, released, url, UrlCanonicalizer.Hash(url), 1000, null, null, null, $"meta-{version}-{build}");
    }

    private static async Task<(string? Latest, DateTimeOffset? Released, IReadOnlyList<string?> VariantLatest)> ShownAsync(ReadModelHarness h, long id,
        string token)
    {
        var summary = (await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: token), CancellationToken.None)).Items.Single(a => a.Id == id);
        var detail = await h.Catalog.GetAppAsync(id, CancellationToken.None);
        var variants = await h.Catalog.GetVariantsAsync(id, CancellationToken.None);
        Assert.Equal(detail!.Variants.Select(v => v.LatestVersion), variants!.Select(v => v.LatestVersion));
        return (summary.LatestVersion, summary.LatestReleaseDate, detail.Variants.Select(v => v.LatestVersion).ToList());
    }

    [MySqlFact]
    public async Task An_undated_old_build_first_seen_today_is_not_the_latest()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var src = await _seed.SourceAsync($"Mixed {t}", RightsState.Permitted);
        var bundle = $"com.{t}.mixed";
        var dated = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-47), TimeSpan.Zero);
        // First ingestion: 1.0 has no date, so its release time is "first seen" = now, later than 2.0's real date.
        await _seed.ObserveAsync(src, Listing(bundle, $"{t} Mixed", versions: [Version(bundle, "2.0", dated), Version(bundle, "1.0")]));
        var id = await _seed.AppIdAsync(bundle);

        var shown = await ShownAsync(h, id, t);
        Assert.Equal("2.0", shown.Latest);
        Assert.Equal(dated, shown.Released);
        Assert.Equal(["2.0"], shown.VariantLatest);
    }

    [MySqlFact]
    public async Task The_publishers_version_is_the_latest_until_its_link_breaks()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var bundle = $"com.{t}.official";
        var publisher = await _seed.SourceAsync($"Publisher {t}", RightsState.Permitted, trust: TrustState.PublisherVerified);
        var list = await _seed.SourceAsync($"List {t}", RightsState.Permitted);
        await _seed.ObserveAsync(publisher, Listing(bundle, $"{t} App", versions: [Version(bundle, "2.10.1"), Version(bundle, "2.9")]));
        await _seed.ObserveAsync(list, Listing(bundle, $"{t} App", versions: [Version(bundle, "12.0", host: "list.example.com"), Version(bundle, "Latest", host: "list.example.com")]));
        var id = await _seed.AppIdAsync(bundle);
        var shown = await ShownAsync(h, id, t);
        Assert.Equal(("2.10.1", "2.10.1"), (shown.Latest, shown.VariantLatest.Single()));

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET State = 'Unavailable' WHERE SourceId = @publisher", new { publisher });
        await h.BumpRevisionAsync();
        shown = await ShownAsync(h, id, t);
        Assert.Equal(("Latest", "Latest"), (shown.Latest, shown.VariantLatest.Single()));
    }

    [MySqlFact]
    public async Task Version_ordering_then_build_decide_across_variants_and_candidates_keep_text_first_versions()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var src = await _seed.SourceAsync($"Order {t}", RightsState.Permitted);
        var bundle = $"com.{t}.order";
        var now = DateTimeOffset.UtcNow;
        var older = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-20), TimeSpan.Zero);
        var newer = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-2), TimeSpan.Zero);
        // Default variant: higher leading numbers lose to nothing but version ordering; "beta 11" starts with text and stays a
        // candidate, but a pre-release marker loses to a number. "v10.1" is 10.1, newer than its beta "10.1b2".
        await _seed.ObserveAsync(src,
            Listing(bundle, $"{t} Order", versions:
            [
                Version(bundle, "9.99", now), Version(bundle, "10.1b2", now), Version(bundle, "beta 11", now), Version(bundle, "v10.1", older),
            ]),
            // A second variant: the same version twice with different builds; build 10 is newer than build 9 whatever the dates.
            Listing(bundle, $"{t} Order", variantKey: "tweaked", modification: ModificationType.Modified, versions:
            [
                Build(bundle, "3.0", "9", newer), Build(bundle, "3.0", "10", older),
            ]));
        var id = await _seed.AppIdAsync(bundle);

        var shown = await ShownAsync(h, id, t);
        Assert.Equal("v10.1", shown.Latest);
        Assert.Equal(older, shown.Released);
        Assert.Equal(["v10.1", "3.0"], shown.VariantLatest);
        var tweaked = (await h.Catalog.GetVariantsAsync(id, CancellationToken.None))!.Single(v => v.Key == "tweaked");
        Assert.Equal(older, tweaked.LatestReleaseDate); // build 10, not the newer-dated build 9
    }

    [MySqlFact]
    public async Task The_summary_and_the_variants_agree_with_the_exports_rule_on_every_candidate()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var src = await _seed.SourceAsync($"Agree {t}", RightsState.Permitted);
        var bundle = $"com.{t}.agree";
        var day = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-5), TimeSpan.Zero);
        string[] raw = ["1.2", "1.2.0", "12", "2.0.1", "V3", "rc4", "release", "0.9", "100a", "99.9.9"];
        await _seed.ObserveAsync(src, Listing(bundle, $"{t} Agree", versions: raw.Select((v, i) => Version(bundle, v, i % 2 == 0 ? day.AddDays(-i) : null)).ToArray()));
        var id = await _seed.AppIdAsync(bundle);

        // Expected: the exports' rule over every published version, with the stored dates and first-seen times.
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var rows = (await c.QueryAsync<(long Id, string VersionRaw, string BuildRaw, DateTime? ReleaseDate, DateTime FirstSeenAt)>(
            "SELECT ver.Id, ver.VersionRaw, ver.BuildRaw, ver.ReleaseDate, ver.FirstSeenAt FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId WHERE v.ApplicationId = @id",
            new { id })).ToList();
        Assert.Equal(raw.Length, rows.Count);
        var expected = LatestVersionOrder.Latest(rows, r => new VersionRank(r.VersionRaw, r.BuildRaw, r.ReleaseDate, r.FirstSeenAt, r.Id));

        var shown = await ShownAsync(h, id, t);
        Assert.Equal(expected.VersionRaw, shown.Latest);
        Assert.Equal([expected.VersionRaw], shown.VariantLatest);
    }

    [MySqlFact]
    public async Task A_read_that_exceeds_the_database_time_limit_is_a_timeout_exception()
    {
        using var h = new ReadModelHarness(db);
        // The documented way MySQL interrupts a statement at MAX_EXECUTION_TIME: ER_QUERY_TIMEOUT.
        var e = await Assert.ThrowsAsync<ReadModelTimeoutException>(() => h.Catalog.ReadAsync((c, tx) => c.QueryAsync<int>(new CommandDefinition(
            "SELECT /*+ MAX_EXECUTION_TIME(50) */ 1 FROM CatalogState WHERE SLEEP(5) = 0", transaction: tx)), CancellationToken.None));
        Assert.IsType<MySqlConnector.MySqlException>(e.InnerException);
    }
}
