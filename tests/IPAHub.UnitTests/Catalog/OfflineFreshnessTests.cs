using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.Catalog;

/// <summary>The Offline freshness window of the publication snapshot (<see cref="CatalogOptions.OfflineFreshnessDays"/>).</summary>
public sealed class OfflineFreshnessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 30, 0, TimeSpan.FromHours(3));

    [Fact]
    public void The_window_defaults_to_thirty_days_counted_in_utc()
    {
        var options = new CatalogOptions();
        Assert.Equal(30, options.OfflineFreshnessDays);
        var cutoff = options.OfflineCutoff(Now);
        Assert.Equal(DateTimeKind.Utc, cutoff.Kind);
        Assert.Equal(new DateTime(2026, 11, 18, 6, 30, 0, DateTimeKind.Utc), cutoff);
    }

    [Fact]
    public void The_window_is_configurable_and_never_reaches_into_the_future()
    {
        Assert.Equal(Now.UtcDateTime.AddDays(-60), new CatalogOptions { OfflineFreshnessDays = 60 }.OfflineCutoff(Now));
        Assert.Equal(Now.UtcDateTime, new CatalogOptions { OfflineFreshnessDays = -5 }.OfflineCutoff(Now));
    }

    [Fact]
    public void The_sql_condition_ages_only_offline_sources_from_their_last_success_or_creation()
    {
        Assert.Equal("(s.Status <> 'Offline' OR COALESCE(s.LastSuccessAt, s.CreatedAt) > @offlineCutoff)", CatalogReader.OfflineFresh("s"));
    }
}
