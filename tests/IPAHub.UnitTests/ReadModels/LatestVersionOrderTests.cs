using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.ReadModels;

/// <summary>The API's latest version follows the rule of the exports: version ordering first, dates only to break ties.</summary>
public class LatestVersionOrderTests
{
    private static readonly DateTime Today = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);

    private static VersionRank V(long id, string version, string build = "", DateTime? released = null, DateTime? firstSeen = null) =>
        new(version, build, released, firstSeen ?? Today, id);

    private static long LatestId(params VersionRank[] rows) => LatestVersionOrder.Latest(rows, r => r).Id;

    [Fact]
    public void An_undated_older_version_first_seen_today_does_not_outrank_a_dated_newer_one() =>
        // First ingestion: 2.0 is dated 2026-11-01, 1.0 has no date and is first seen now (later than 2026-11-01).
        Assert.Equal(2, LatestId(V(1, "1.0"), V(2, "2.0", released: new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))));

    [Fact]
    public void An_official_version_is_the_latest_whatever_number_another_source_states()
    {
        Assert.Equal(1, LatestId(V(1, "2.10.1") with { Official = true }, V(2, "2.10.11", released: Today), V(3, "Latest")));
        Assert.Equal(2, LatestId(V(1, "2.10.1") with { Official = true }, V(2, "2.10.2") with { Official = true }));
    }

    [Fact]
    public void Version_ordering_decides_before_any_date()
    {
        Assert.Equal(1, LatestId(V(1, "1.10", released: Today.AddYears(-1)), V(2, "1.9", released: Today)));
        Assert.Equal(1, LatestId(V(1, "v10.1"), V(2, "10.1b2", released: Today), V(3, "9.99", released: Today), V(4, "beta 11", released: Today)));
    }

    [Fact]
    public void The_build_number_breaks_a_tie_on_the_version_by_version_ordering() =>
        Assert.Equal(1, LatestId(V(1, "3.0", "10", released: Today.AddDays(-9)), V(2, "3.0", "9", released: Today)));

    [Fact]
    public void Equal_versions_go_to_the_newer_release_date_then_first_seen_then_id()
    {
        // "1.2" and "1.2.0" are equal versions (trailing zeros ignored): a known date beats an unknown one, newer beats older.
        Assert.Equal(2, LatestId(V(1, "1.2", released: null, firstSeen: Today.AddDays(1)), V(2, "1.2.0", released: Today.AddDays(-30))));
        Assert.Equal(1, LatestId(V(1, "1.2", released: Today), V(2, "1.2.0", released: Today.AddDays(-1))));
        Assert.Equal(1, LatestId(V(1, "1.2", firstSeen: Today), V(2, "1.2", firstSeen: Today.AddDays(-1))));
        Assert.Equal(7, LatestId(V(3, "1.2"), V(7, "1.2"), V(5, "1.2")));
    }

    [Fact]
    public void The_candidate_key_is_the_leading_number_after_an_optional_v_and_is_a_parameterless_expression()
    {
        var sql = LatestVersionOrder.LeadingNumberSql("ver.VersionRaw");
        Assert.Equal("(CASE WHEN ver.VersionRaw REGEXP '^[vV]?[0-9]' THEN CAST(LEFT(REGEXP_SUBSTR(ver.VersionRaw, '[0-9]+'), 18) AS UNSIGNED) END)", sql);
        Assert.DoesNotContain("@", sql, StringComparison.Ordinal);
    }
}
