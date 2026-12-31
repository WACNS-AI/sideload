using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.Catalog;

public sealed class DuplicateListingsTests
{
    private static ListingFile F(long variant, string file, bool publisher = false, long app = 1, string bundle = "com.a") =>
        new(app, bundle, variant, file, publisher);

    [Fact]
    public void A_listing_with_only_files_of_another_repeats_it()
    {
        var r = DuplicateListings.Find([F(9, "latest"), F(1, "latest"), F(1, "old")]);
        Assert.Equal(1, Assert.Single(r).Value);
        Assert.True(r.ContainsKey(9));
    }

    [Fact]
    public void Different_mods_of_one_bundle_id_stay_separate() => Assert.Empty(DuplicateListings.Find([F(1, "stock"), F(2, "mod")]));

    [Fact]
    public void Sharing_some_files_is_not_enough() =>
        Assert.Empty(DuplicateListings.Find([F(1, "shared"), F(1, "one"), F(2, "shared"), F(2, "two")]));

    [Fact]
    public void Equal_listings_keep_the_older_one() => Assert.Equal(3, DuplicateListings.Find([F(7, "x"), F(3, "x")])[7]);

    [Fact]
    public void An_official_listing_is_never_absorbed_by_an_unofficial_one()
    {
        Assert.Empty(DuplicateListings.Find([F(1, "app"), F(1, "extra"), F(2, "app", publisher: true)]));
        Assert.Equal(2, DuplicateListings.Find([F(1, "app"), F(2, "app", publisher: true)])[1]);
    }

    [Fact]
    public void Other_applications_and_bundle_ids_are_never_compared() =>
        Assert.Empty(DuplicateListings.Find([F(1, "x"), F(2, "x", app: 2), F(3, "x", bundle: "com.b")]));
}
