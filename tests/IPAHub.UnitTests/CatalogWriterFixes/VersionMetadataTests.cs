using IPAHub.Application.Normalization;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.CatalogWriterFixes;

/// <summary>Version metadata: any source fills unknown fields, the version's authority also corrects known ones.</summary>
public sealed class VersionMetadataTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Early = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Late = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static NormalizedVersion Version(DateTimeOffset? date, string? minOs = "16.0", string? changelog = null) =>
        new("1.0", "", date, "https://dl.example.com/a.ipa", "hash", null, minOs, null, changelog, "meta");

    [Fact]
    public void Without_correction_only_unknown_fields_are_filled()
    {
        var stored = new VersionMetadata(Late, "14.0", null);
        var merged = VersionMetadata.Merge(stored, new VersionMetadata(Early, "16.0", "Fixes"), correct: false);
        Assert.Equal(new VersionMetadata(Late, "14.0", "Fixes"), merged);
    }

    [Fact]
    public void A_correction_replaces_known_values()
    {
        var stored = new VersionMetadata(Late, "14.0", "Old notes");
        var merged = VersionMetadata.Merge(stored, new VersionMetadata(Early, "16.0", "New notes"), correct: true);
        Assert.Equal(new VersionMetadata(Early, "16.0", "New notes"), merged);
    }

    [Fact]
    public void A_correction_never_erases_a_known_value_with_an_unknown_one()
    {
        var stored = new VersionMetadata(Late, "14.0", "Notes");
        Assert.Equal(stored, VersionMetadata.Merge(stored, new VersionMetadata(null, null, null), correct: true));
    }

    [Fact]
    public void Text_is_compared_ordinally()
    {
        Assert.NotEqual(new VersionMetadata(null, "16.0", "fixes"), new VersionMetadata(null, "16.0", "Fixes"));
        Assert.Equal(new VersionMetadata(null, "16.0", "Fixes"),
            VersionMetadata.Merge(new VersionMetadata(null, "16.0", "fixes"), new VersionMetadata(null, "16.0", "Fixes"), correct: true));
    }

    [Fact]
    public void Release_dates_are_kept_at_microsecond_precision()
    {
        var precise = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);
        var of = VersionMetadata.Of(Version(precise), Now);
        Assert.Equal(precise.UtcDateTime.AddTicks(-7), of.ReleaseDate);
        Assert.Equal(DateTimeKind.Utc, of.ReleaseDate!.Value.Kind);
        // Read back from the column it compares equal: no change is seen on the next observation.
        Assert.Equal(of, new VersionMetadata(of.ReleaseDate, "16.0", null));
    }

    [Fact]
    public void A_release_date_past_the_skew_after_the_observation_is_unknown()
    {
        Assert.Null(VersionMetadata.Of(Version(new DateTimeOffset(Now.AddDays(3))), Now).ReleaseDate);
        Assert.Equal(Now.AddDays(1), VersionMetadata.Of(Version(new DateTimeOffset(Now.AddDays(1))), Now).ReleaseDate);
    }
}
