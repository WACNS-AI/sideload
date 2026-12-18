using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.CatalogWriterFixes;

/// <summary>Which tags an application publishes: those of the sources that count for it.</summary>
public sealed class ApplicationTagRuleTests
{
    [Fact]
    public void Publishable_sources_that_list_the_application_count()
    {
        Assert.Equal(new HashSet<long> { 1, 3 }, ApplicationTagSync.Counting([(1, true), (2, false), (3, true)]));
    }

    [Fact]
    public void Every_listing_source_counts_while_none_is_publishable()
    {
        Assert.Equal(new HashSet<long> { 1, 2 }, ApplicationTagSync.Counting([(1, false), (2, false)]));
        Assert.Empty(ApplicationTagSync.Counting([]));
    }

    [Fact]
    public void Only_tags_of_counting_sources_are_published()
    {
        var published = ApplicationTagSync.Published(
            [(100, 1), (200, 2), (300, 4), (400, 1)],
            [(1, true), (2, false)],
            new HashSet<int> { 100, 200, 300 });

        // 200: its source is not publishable while 1 is; 300: its source no longer lists the application; 400: not managed.
        Assert.Equal(new HashSet<int> { 100 }, published);
    }
}
