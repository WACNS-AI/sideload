using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.ReadModels;

/// <summary>
/// The preferred download link of a version (<see cref="CatalogQueries.PreferredLink"/>): the link the exports choose
/// under the current catalog. The rule mirrors the private <c>CatalogReader.CompareLink</c> (a publisher-verified
/// source's link unless it is known to be broken, then available, then the lowest source id), with the link id as the last tie-break, among links whose
/// source is not Offline past the freshness window.
/// </summary>
public sealed class PreferredLinkTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = new CatalogOptions().OfflineCutoff(new DateTimeOffset(Now));

    private static CatalogQueries.LinkRow Link(long id, long sourceId, string state = "Unknown", string trust = "Unreviewed", string status = "Active",
        DateTime? lastSuccess = null, DateTime? created = null) => new()
    {
        Id = id,
        VersionId = 1,
        SourceId = sourceId,
        SourceName = "Source " + sourceId,
        Url = $"https://dl.example.com/{id}.ipa",
        State = state,
        SourceTrust = trust,
        SourceStatus = status,
        SourceLastSuccessAt = lastSuccess,
        SourceCreatedAt = created ?? Now.AddDays(-400),
    };

    [Fact]
    public void An_available_link_beats_an_unavailable_one_even_from_a_verified_source_with_a_lower_id()
    {
        var links = new[] { Link(10, 1, "Unavailable", "PublisherVerified"), Link(11, 2, "Available") };
        Assert.Equal(11, CatalogQueries.PreferredLink(links, Cutoff)!.Id);
        Assert.Equal(11, CatalogQueries.PreferredLink(links.AsEnumerable().Reverse(), Cutoff)!.Id);
    }

    [Fact]
    public void A_publisher_verified_source_beats_a_lower_source_id()
    {
        var links = new[] { Link(10, 1), Link(11, 2, trust: "CommunityReviewed"), Link(12, 3, trust: "PublisherVerified") };
        Assert.Equal(12, CatalogQueries.PreferredLink(links, Cutoff)!.Id);
    }

    [Fact]
    public void An_unchecked_link_of_the_publisher_beats_another_sources_available_one() =>
        Assert.Equal(12, CatalogQueries.PreferredLink([Link(10, 1, "Available"), Link(12, 3, trust: "PublisherVerified")], Cutoff)!.Id);

    [Fact]
    public void Then_the_lowest_source_id_and_then_the_lowest_link_id()
    {
        Assert.Equal(21, CatalogQueries.PreferredLink([Link(20, 5), Link(21, 4), Link(22, 9)], Cutoff)!.Id);
        Assert.Equal(30, CatalogQueries.PreferredLink([Link(31, 4), Link(30, 4), Link(32, 4)], Cutoff)!.Id);
    }

    [Fact]
    public void Only_available_counts_as_available()
    {
        foreach (var state in new[] { "Unknown", "Unavailable" })
            Assert.Equal(41, CatalogQueries.PreferredLink([Link(40, 1, state), Link(41, 2, "Available")], Cutoff)!.Id);
    }

    [Fact]
    public void A_link_of_an_offline_source_past_the_window_is_never_preferred()
    {
        var stale = Link(50, 1, "Available", "PublisherVerified", "Offline", lastSuccess: Now.AddDays(-31));
        var neverFetched = Link(51, 2, "Available", "PublisherVerified", "Offline", lastSuccess: null, created: Now.AddDays(-45));
        var live = Link(52, 3);
        Assert.Equal(52, CatalogQueries.PreferredLink([stale, neverFetched, live], Cutoff)!.Id);
        Assert.Null(CatalogQueries.PreferredLink([stale, neverFetched], Cutoff));
        Assert.Null(CatalogQueries.PreferredLink([], Cutoff));

        // Inside the window an Offline source still exports, counted from its last success or else its creation.
        Assert.Equal(53, CatalogQueries.PreferredLink([Link(53, 1, status: "Offline", lastSuccess: Now.AddDays(-29))], Cutoff)!.Id);
        Assert.Equal(54, CatalogQueries.PreferredLink([Link(54, 1, status: "Offline", created: Now.AddDays(-2))], Cutoff)!.Id);
        // Active and Degraded sources are not aged, whatever their last success.
        Assert.Equal(55, CatalogQueries.PreferredLink([Link(55, 1, status: "Degraded", lastSuccess: Now.AddDays(-300))], Cutoff)!.Id);
    }

    [Fact]
    public void The_offline_window_is_the_one_of_the_exports()
    {
        // CatalogReader.OfflineFresh: Status <> 'Offline' OR COALESCE(LastSuccessAt, CreatedAt) > @offlineCutoff.
        Assert.False(CatalogQueries.Exported(Link(1, 1, status: "Offline", lastSuccess: Cutoff), Cutoff));
        Assert.True(CatalogQueries.Exported(Link(1, 1, status: "Offline", lastSuccess: Cutoff.AddTicks(10)), Cutoff));
        Assert.False(CatalogQueries.Exported(Link(1, 1, status: "Offline", created: Cutoff.AddDays(-1)), Cutoff));
        Assert.True(CatalogQueries.Exported(Link(1, 1, status: "Active", created: Cutoff.AddDays(-1)), Cutoff));
    }

    [Fact]
    public void Downloads_mark_exactly_one_link_and_list_it_first_then_official_available_source_id()
    {
        var links = new[]
        {
            Link(60, 7, "Unavailable"),
            Link(61, 6, "Available"),
            Link(62, 5, "Available", "PublisherVerified", "Offline", lastSuccess: Now.AddDays(-90)), // best by rank, but not exported
            Link(63, 4, "Unknown", "PublisherVerified"),
            Link(64, 3, "Unknown"),
            Link(65, 8, "Available", "PublisherVerified"),
        };
        var downloads = CatalogQueries.Downloads(links, Cutoff);
        Assert.Equal([65L, 62L, 63L, 61L, 64L, 60L], downloads.Select(d => d.Id));
        Assert.Equal([true, false, false, false, false, false], downloads.Select(d => d.Preferred));
        Assert.Equal("PublisherVerified", downloads[0].SourceTrust);
        Assert.Equal("Unreviewed", downloads[3].SourceTrust);
        Assert.Equal(["Available", "Available", "Unknown", "Available", "Unknown", "Unavailable"], downloads.Select(d => d.State));
    }

    [Fact]
    public void Downloads_mark_none_when_no_link_qualifies_and_keep_every_link()
    {
        var downloads = CatalogQueries.Downloads(
            [Link(70, 2, status: "Offline", lastSuccess: Now.AddDays(-40)), Link(71, 1, "Available", status: "Offline", lastSuccess: Now.AddDays(-40))], Cutoff);
        Assert.Equal([71L, 70L], downloads.Select(d => d.Id));
        Assert.All(downloads, d => Assert.False(d.Preferred));
        Assert.Empty(CatalogQueries.Downloads([], Cutoff));
    }

    [Fact]
    public void The_observed_hash_is_reported_as_before()
    {
        var link = Link(80, 1);
        link.Sha256Claimed = new string('a', 64);
        var claimed = Assert.Single(CatalogQueries.Downloads([link], Cutoff));
        Assert.Equal((new string('a', 64), false), (claimed.Sha256, claimed.Sha256Observed));
        link.Sha256Observed = new string('b', 64);
        var observed = Assert.Single(CatalogQueries.Downloads([link], Cutoff));
        Assert.Equal((new string('b', 64), true), (observed.Sha256, observed.Sha256Observed));
    }
}
