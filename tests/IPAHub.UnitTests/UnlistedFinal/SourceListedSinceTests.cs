using IPAHub.Application.Ports;

namespace IPAHub.UnitTests.UnlistedFinal;

/// <summary>SourceRecord.SinceListed: a time of a relisted source is published only when it is not earlier than the time
/// the source became Listed again.</summary>
public sealed class SourceListedSinceTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_source_that_was_never_relisted_shows_every_time()
    {
        var never = new SourceRecord { Name = "n", CanonicalUrl = "https://example.com/a.json" };
        Assert.Equal(Since.AddDays(-30), never.SinceListed(Since.AddDays(-30)));
        Assert.Null(never.SinceListed(null));
    }

    [Fact]
    public void A_relisted_source_hides_times_from_before_it_became_listed()
    {
        var relisted = new SourceRecord { Name = "r", CanonicalUrl = "https://example.com/b.json", ListedSince = Since };
        Assert.Null(relisted.SinceListed(Since.AddTicks(-1)));
        Assert.Equal(Since, relisted.SinceListed(Since));
        Assert.Equal(Since.AddMinutes(1), relisted.SinceListed(Since.AddMinutes(1)));
        Assert.Null(relisted.SinceListed(null));
    }
}
